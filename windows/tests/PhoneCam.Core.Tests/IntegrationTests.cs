using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using PhoneCam.Core.Connection;
using PhoneCam.Core.Security;
using PhoneCam.Core.Tests.Fakes;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Core.Tests;

/// <summary>Pełne przebiegi protokołu z symulatorem telefonu na loopbacku.</summary>
public sealed class IntegrationTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly IdentityStore _identity;
    private readonly TrustStore _trust;

    public IntegrationTests()
    {
        _identity = new IdentityStore(_dir.Path);
        _trust = new TrustStore(_dir.File("trusted.json"));
    }

    public void Dispose()
    {
        _identity.Dispose();
        _dir.Dispose();
    }

    private static ConnectionTarget Lan(FakePhoneServer s, string? expectedId = null) => new()
    {
        Transport = TransportKind.Lan,
        Host = "127.0.0.1",
        ControlPort = s.ControlPort,
        VideoPort = s.VideoPort,
        UseTls = true,
        ExpectedPhoneId = expectedId,
    };

    private static Func<PairingPrompt, CancellationToken, Task<string?>> Pins(ConcurrentQueue<PairingPrompt> log, params string?[] answers)
    {
        var queue = new ConcurrentQueue<string?>(answers);
        return (p, _) =>
        {
            log.Enqueue(p);
            return Task.FromResult(queue.TryDequeue(out var a) ? a : null);
        };
    }

    [Fact]
    public async Task FullFlow_PairVideoParamsPingAndTrustedReconnect()
    {
        await using var phone = new FakePhoneServer(useTls: true);
        var sink = new RecordingSink();
        var prompts = new ConcurrentQueue<PairingPrompt>();

        // 1. Pierwsze połączenie: pairing_required → PIN → hello_ok(paired) + server_proof.
        var session = await PhoneSession.ConnectAsync(Lan(phone), _identity, _trust, sink, Pins(prompts, "123 456"));
        var events = new ConcurrentQueue<PhoneEvent>();
        session.EventReceived += (_, e) => events.Enqueue(e);
        session.Start();

        Assert.Equal(AuthModes.Paired, session.Auth);
        Assert.Equal("Fake Pixel", session.Phone.DisplayName);
        var prompt = Assert.Single(prompts);
        Assert.Equal("fake-phone-1", prompt.PhoneId);
        Assert.Equal(1, prompt.Attempt);
        Assert.Null(prompt.ErrorMessage);
        Assert.Equal(PairingCrypto.ToHex(phone.CertificateFingerprint), _trust.Get("fake-phone-1")!.Fingerprint);
        Assert.Equal(_identity.FingerprintHex, phone.LastClientFingerprintHex);
        Assert.True(session.IsEncrypted);

        // 2. Kanał wideo: VIDEO_CONFIG + 10 klatek (pierwsza kluczowa), nieznany typ pominięty.
        await Wait.UntilAsync(() => sink.Packets.Count == 10, what: "10 klatek");
        var cfg = Assert.Single(sink.Configs);
        Assert.Equal(1280, cfg.Width);
        Assert.Equal(VideoCodec.H264, cfg.Codec);
        Assert.True(sink.Packets.First().IsKey);
        Assert.All(sink.Packets.Skip(1), p => Assert.False(p.IsKey));
        Assert.All(sink.Packets, p => Assert.Equal(1, p.ConfigId));
        Assert.Equal(cfg, session.VideoConfig);

        // 3. Capabilities i set_params.
        var caps = await session.GetCapabilitiesAsync();
        Assert.Equal(2, caps.Cameras.Count);
        Assert.Equal("Tył – szeroki", caps.Cameras[0].Label);

        var result = await session.SetParamsAsync(new StreamParams { Fps = 60, Night = true });
        Assert.True(result.Reconfigured);
        Assert.Equal(60, result.Applied.Fps);
        Assert.Single(result.Warnings);
        Assert.Equal(60, session.CurrentParams.Fps);

        var err = await Assert.ThrowsAsync<PhoneCamProtocolException>(() => session.SetParamsAsync(new StreamParams { Fps = 120 }));
        Assert.Equal(ProtocolErrorCode.UnsupportedParam, err.Code);
        Assert.Equal("fps", err.Param);
        Assert.Equal("Ta kamera nie obsługuje 120 FPS", err.UserMessage);

        await session.RequestKeyframeAsync();
        await session.TapFocusAsync(0.5, 1.7);
        var tap = (await phone.WaitForMessageAsync(MessageTypes.TapFocus)).As<TapFocusMessage>();
        Assert.Equal(1.0, tap.Y);

        // 4. Ping/pong i synchronizacja zegara (telefon ma zegar przesunięty o 5000 s).
        await Wait.UntilAsync(() => session.Clock.IsSynced, TimeSpan.FromSeconds(5), "synchronizacji zegara");
        Assert.InRange(session.Clock.OffsetUs, phone.PhoneClockOffsetUs - 50_000, phone.PhoneClockOffsetUs + 50_000);
        await Wait.UntilAsync(() => session.Stats.LastRttMs >= 0, TimeSpan.FromSeconds(5), "statystyk");

        // 5. Zdarzenia: params_changed aktualizuje parametry, thermal jest typowany.
        await phone.SendEventAsync(new EventMessage { Event = "params_changed", Params = new StreamParams { Fps = 24 }, Reason = "thermal" });
        await phone.SendEventAsync(new EventMessage { Event = "thermal", Status = "moderate", Action = "reduced", BatteryTempC = 42 });
        await Wait.UntilAsync(() => events.Count >= 2, what: "zdarzeń");
        Assert.Equal(24, session.CurrentParams.Fps);
        Assert.IsType<ThermalEvent>(events.Last());

        // 6. Ponowne połączenie tego samego PC: auth trusted, bez PIN-u.
        await session.DisposeAsync();
        Assert.True(session.IsClosed);
        Assert.True(sink.Resets >= 1);
        await using var again = await PhoneSession.ConnectAsync(Lan(phone, "fake-phone-1"), _identity, _trust, sink, Pins(prompts));
        again.Start();
        Assert.Equal(AuthModes.Trusted, again.Auth);
        Assert.Single(prompts);
        Assert.Equal(1, phone.PairingRequiredCount);
        Assert.NotNull(_trust.Get("fake-phone-1")!.LastConnectedAt);
    }

    [Fact]
    public async Task WrongPinThenCorrect_AndCancel()
    {
        await using var phone = new FakePhoneServer(useTls: true);
        var prompts = new ConcurrentQueue<PairingPrompt>();
        await using (var s = await PhoneSession.ConnectAsync(Lan(phone), _identity, _trust, new RecordingSink(),
                         Pins(prompts, "000000", "12", "123456")))
        {
            Assert.Equal(AuthModes.Paired, s.Auth);
        }
        var all = prompts.ToArray();
        Assert.Equal(3, all.Length);
        Assert.Equal(2, all[1].Attempt);
        Assert.Contains("Nieprawidłowy PIN", all[1].ErrorMessage);
        Assert.Equal(ErrorMessages.InvalidPinFormat, all[2].ErrorMessage);
        Assert.Equal(2, phone.CountReceived(MessageTypes.Pair)); // "12" odrzucone lokalnie, do telefonu doszły 2 próby

        // Anulowanie parowania: nowy PC (inna tożsamość) i odpowiedź null.
        using var dir2 = new TempDir();
        using var otherPc = new IdentityStore(dir2.Path);
        var ex = await Assert.ThrowsAsync<PhoneCamException>(() =>
            PhoneSession.ConnectAsync(Lan(phone), otherPc, new TrustStore(dir2.File("t.json")), new RecordingSink(), Pins(prompts)));
        Assert.Equal(ErrorKind.PairingCancelled, ex.Kind);
        var bye = await phone.WaitForMessageAsync(MessageTypes.Bye, afterCount: 1);
        Assert.Equal(ByeReasons.PairingCancelled, bye.As<ByeMessage>().Reason);

        // Bez callbacku PIN-u: błąd PairingRequired.
        ex = await Assert.ThrowsAsync<PhoneCamException>(() =>
            PhoneSession.ConnectAsync(Lan(phone), otherPc, new TrustStore(dir2.File("t2.json")), new RecordingSink(), null));
        Assert.Equal(ErrorKind.PairingRequired, ex.Kind);
    }

    [Fact]
    public async Task PinLockedAfterFiveFailures()
    {
        await using var phone = new FakePhoneServer(useTls: true);
        var prompts = new ConcurrentQueue<PairingPrompt>();
        var ex = await Assert.ThrowsAnyAsync<PhoneCamException>(() => PhoneSession.ConnectAsync(Lan(phone), _identity, _trust,
            new RecordingSink(), Pins(prompts, "111111", "222222", "333333", "444444", "555555", "666666")));
        Assert.Equal(ErrorKind.PinLocked, ex.Kind);
        Assert.Contains("30 sekund", ex.UserMessage);
        Assert.Null(_trust.Get(phone.PhoneId));
    }

    [Fact]
    public async Task ChangedPhoneCertificate_IsRejected()
    {
        await using (var phone = new FakePhoneServer(useTls: true))
        {
            await using var s = await PhoneSession.ConnectAsync(Lan(phone), _identity, _trust, new RecordingSink(),
                Pins(new ConcurrentQueue<PairingPrompt>(), "123456"));
        }
        // Ten sam telefon (id), ale nowy certyfikat – np. reinstalacja albo podszywanie.
        await using var impostor = new FakePhoneServer(useTls: true);
        impostor.TrustClient(_identity.FingerprintHex); // podszywający się "zna" PC i odpowiada trusted
        var prompts = new ConcurrentQueue<PairingPrompt>();

        var ex = await Assert.ThrowsAsync<PhoneCamException>(() =>
            PhoneSession.ConnectAsync(Lan(impostor), _identity, _trust, new RecordingSink(), Pins(prompts, "123456")));
        Assert.Equal(ErrorKind.CertificateChanged, ex.Kind);
        Assert.Contains("podszywa", ex.UserMessage);

        // Wczesny pinning (znany oczekiwany id) – odrzucenie jeszcze przed hello.
        int hellos = impostor.HelloCount;
        ex = await Assert.ThrowsAsync<PhoneCamException>(() =>
            PhoneSession.ConnectAsync(Lan(impostor, "fake-phone-1"), _identity, _trust, new RecordingSink(), Pins(prompts, "123456")));
        Assert.Equal(ErrorKind.CertificateChanged, ex.Kind);
        Assert.Equal(hellos, impostor.HelloCount);

        // Nawet gdy podszywający się żąda parowania, PC nie pyta o PIN.
        impostor.ForgetClients();
        ex = await Assert.ThrowsAsync<PhoneCamException>(() =>
            PhoneSession.ConnectAsync(Lan(impostor), _identity, _trust, new RecordingSink(), Pins(prompts, "123456")));
        Assert.Equal(ErrorKind.CertificateChanged, ex.Kind);
        Assert.Empty(prompts);
    }

    [Fact]
    public async Task BadServerProof_IsRejected()
    {
        await using var phone = new FakePhoneServer(useTls: true) { CorruptServerProof = true };
        var ex = await Assert.ThrowsAsync<PhoneCamException>(() => PhoneSession.ConnectAsync(Lan(phone), _identity, _trust,
            new RecordingSink(), Pins(new ConcurrentQueue<PairingPrompt>(), "123456")));
        Assert.Equal(ErrorKind.ServerProofInvalid, ex.Kind);
        Assert.Null(_trust.Get(phone.PhoneId));
    }

    [Fact]
    public async Task TrustedByPhoneButUnknownOnPc_RevokesAndRepairs()
    {
        await using var phone = new FakePhoneServer(useTls: true);
        phone.TrustClient(_identity.FingerprintHex);
        var ex = await Assert.ThrowsAsync<PhoneCamException>(() => PhoneSession.ConnectAsync(Lan(phone), _identity, _trust,
            new RecordingSink(), Pins(new ConcurrentQueue<PairingPrompt>(), "123456")));
        Assert.Equal(ErrorKind.TrustRevoked, ex.Kind);
        Assert.False(phone.IsClientTrusted(_identity.FingerprintHex));
        Assert.Equal(1, phone.CountReceived(MessageTypes.Unpair));
    }

    [Fact]
    public async Task PlainUsbStyleConnection_AuthLocal()
    {
        await using var phone = new FakePhoneServer(useTls: false);
        var sink = new RecordingSink();
        var target = new ConnectionTarget
        {
            Transport = TransportKind.Usb, Host = "127.0.0.1", ControlPort = phone.ControlPort, VideoPort = phone.VideoPort, UseTls = false,
        };
        await using var s = await PhoneSession.ConnectAsync(target, _identity, _trust, sink, null);
        s.Start();
        Assert.Equal(AuthModes.Local, s.Auth);
        Assert.False(s.IsEncrypted);
        Assert.Null(s.PhoneFingerprintHex);
        await Wait.UntilAsync(() => sink.Packets.Count == 10, what: "klatek");
        Assert.Empty(_trust.List());
    }

    [Fact]
    public async Task ConnectionRefused_HasPolishMessage()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        var target = new ConnectionTarget { Transport = TransportKind.Lan, Host = "127.0.0.1", ControlPort = port, VideoPort = port, UseTls = true };
        var ex = await Assert.ThrowsAsync<PhoneCamException>(() => PhoneSession.ConnectAsync(target, _identity, _trust, new RecordingSink(), null));
        Assert.Equal(ErrorKind.ConnectionRefused, ex.Kind);
        Assert.Contains("aplikacja PhoneCam", ex.UserMessage);

        var usb = target with { Transport = TransportKind.Usb, UseTls = false };
        ex = await Assert.ThrowsAsync<PhoneCamException>(() => PhoneSession.ConnectAsync(usb, _identity, _trust, new RecordingSink(), null));
        Assert.Equal(ErrorKind.AppNotRunning, ex.Kind);
    }

    [Fact]
    public async Task AdbForwardWithoutApp_AppNotRunning()
    {
        // adb forward przyjmuje połączenie i od razu je zamyka, gdy na telefonie nic nie słucha.
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        int port = ((IPEndPoint)l.LocalEndpoint).Port;
        var closer = Task.Run(async () =>
        {
            for (int i = 0; i < 2; i++)
            {
                using var c = await l.AcceptTcpClientAsync();
                c.Client.Shutdown(SocketShutdown.Both);
            }
        });
        var target = new ConnectionTarget { Transport = TransportKind.Usb, Host = "127.0.0.1", ControlPort = port, VideoPort = port, UseTls = false };
        var ex = await Assert.ThrowsAsync<PhoneCamException>(() => PhoneSession.ConnectAsync(target, _identity, _trust, new RecordingSink(), null));
        Assert.Equal(ErrorKind.AppNotRunning, ex.Kind);
        l.Stop();
    }

    [Fact]
    public async Task FrozenPhone_DetectedAfterFiveSeconds()
    {
        await using var phone = new FakePhoneServer(useTls: false);
        var target = new ConnectionTarget { Transport = TransportKind.Usb, Host = "127.0.0.1", ControlPort = phone.ControlPort, VideoPort = phone.VideoPort };
        await using var s = await PhoneSession.ConnectAsync(target, _identity, _trust, new RecordingSink(), null);
        s.Start();
        await Task.Delay(1500);
        Assert.False(s.IsClosed);
        phone.Responsive = false;
        var info = await s.Completion.WaitAsync(TimeSpan.FromSeconds(9));
        Assert.Equal(SessionCloseReason.Timeout, info.Reason);
        Assert.True(info.ShouldReconnect);
        await Assert.ThrowsAsync<PhoneCamException>(() => s.RequestKeyframeAsync());
    }

    [Fact]
    public async Task PhoneBye_ClosesWithReason()
    {
        await using var phone = new FakePhoneServer(useTls: false);
        var target = new ConnectionTarget { Transport = TransportKind.Usb, Host = "127.0.0.1", ControlPort = phone.ControlPort, VideoPort = phone.VideoPort };
        await using var s = await PhoneSession.ConnectAsync(target, _identity, _trust, new RecordingSink(), null);
        s.Start();
        await phone.SendByeAsync(ByeReasons.Replaced);
        var info = await s.Completion.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SessionCloseReason.PhoneBye, info.Reason);
        Assert.Equal(ByeReasons.Replaced, info.PhoneReason);
        Assert.False(info.ShouldReconnect);
        Assert.Contains("inny klient", info.Message);
    }

    [Fact]
    public async Task Manager_AutoReconnectsWithoutPinAndRestoresParams()
    {
        await using var phone = new FakePhoneServer(useTls: true);
        using var adb = new AdbClient(Path.Combine(_dir.Path, "brak-adb.exe"));
        await using var manager = new ConnectionManager(_identity, _trust, adb, new LanDiscovery(_trust));
        var prompts = new ConcurrentQueue<PairingPrompt>();
        manager.PinPrompt = Pins(prompts, "123456");
        var sink = new RecordingSink();
        manager.AddSink(sink);
        var states = new ConcurrentQueue<ConnectionState>();
        manager.StateChanged += (_, st) => states.Enqueue(st.State);
        int sessions = 0;
        manager.SessionStarted += (_, _) => Interlocked.Increment(ref sessions);

        Assert.True(await manager.ConnectLanAsync("127.0.0.1", phone.ControlPort, phone.VideoPort));
        Assert.Equal(ConnectionState.Connected, manager.State);
        Assert.Contains("Fake Pixel", manager.StatusText);
        Assert.Contains(ConnectionState.PairingRequired, states);
        Assert.NotNull(manager.Capabilities);
        Assert.Equal(1, sessions);

        var r = await manager.SetParamsAsync(new StreamParams { Zoom = 2.0, Torch = true });
        Assert.Equal(2.0, r.Applied.Zoom);
        await manager.SetParamsAsync(new StreamParams { Bitrate = 2_000_000 }, ParamSources.Abr);
        Assert.Equal(new StreamParams { Zoom = 2.0, Torch = true }, manager.UserParams);
        await Wait.UntilAsync(() => sink.Packets.Count == 10, what: "klatek");

        // Telefon "restartuje" usługę: parametry wracają do domyślnych, połączenie zrywa się.
        int setParamsBefore = phone.CountReceived(MessageTypes.SetParams);
        phone.ResetParams();
        phone.DropConnections();
        await Wait.UntilAsync(() => states.Contains(ConnectionState.Reconnecting), TimeSpan.FromSeconds(5), "Reconnecting");
        await Wait.UntilAsync(() => sessions == 2 && manager.State == ConnectionState.Connected, TimeSpan.FromSeconds(15), "ponownego połączenia");

        Assert.Single(prompts); // bez ponownego PIN-u
        Assert.Equal(AuthModes.Trusted, manager.Session!.Auth);
        Assert.True(sink.Resets >= 1);
        var restore = (await phone.WaitForMessageAsync(MessageTypes.SetParams, setParamsBefore)).As<SetParamsMessage>();
        Assert.Equal(ParamSources.User, restore.Source);
        await Wait.UntilAsync(() => phone.Params.Zoom == 2.0 && phone.Params.Torch == true, what: "przywrócenia parametrów");
        await Wait.UntilAsync(() => sink.Packets.Count == 20, what: "klatek po reconnect");

        // Rozłączenie przez użytkownika: bez reconnect.
        await manager.DisconnectAsync();
        Assert.Equal(ConnectionState.Disconnected, manager.State);
        Assert.Null(manager.Session);
        await Task.Delay(1500);
        Assert.Equal(ConnectionState.Disconnected, manager.State);
        Assert.Equal(2, phone.HelloCount);
    }

    [Fact]
    public async Task Manager_ConnectFailureNeverThrows_AndUnpair()
    {
        using var adb = new AdbClient(Path.Combine(_dir.Path, "brak-adb.exe"));
        await using var manager = new ConnectionManager(_identity, _trust, adb, null);

        Assert.False(await manager.ConnectUsbAsync("SERIAL"));
        Assert.Equal(ConnectionState.Failed, manager.State);
        Assert.Equal(ErrorKind.AdbNotFound, manager.Status.Error!.Kind);
        Assert.Contains("adb.exe", manager.StatusText);
        await Assert.ThrowsAsync<PhoneCamException>(() => manager.SetParamsAsync(new StreamParams { Fps = 30 }));

        await using var phone = new FakePhoneServer(useTls: true);
        manager.PinPrompt = Pins(new ConcurrentQueue<PairingPrompt>(), "123456");
        Assert.True(await manager.ConnectLanAsync("127.0.0.1", phone.ControlPort, phone.VideoPort));
        Assert.NotNull(_trust.Get(phone.PhoneId));

        await manager.RemoveTrustedPhoneAsync(phone.PhoneId);
        Assert.Null(_trust.Get(phone.PhoneId));
        Assert.False(phone.IsClientTrusted(_identity.FingerprintHex));
        await Wait.UntilAsync(() => manager.State == ConnectionState.Disconnected, TimeSpan.FromSeconds(5), "rozłączenia po unpair");
        Assert.Contains("odwołane", manager.StatusText);
    }
}
