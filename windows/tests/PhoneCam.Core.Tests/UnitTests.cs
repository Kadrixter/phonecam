using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Net.Sockets;
using PhoneCam.Core.Connection;
using PhoneCam.Core.Security;
using PhoneCam.Core.Tests.Fakes;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Core.Tests;

public class ClockSyncTests
{
    [Fact]
    public void SingleSample()
    {
        var c = new ClockSync();
        Assert.False(c.IsSynced);
        c.AddSample(1000, 1200, 50_000);
        Assert.True(c.IsSynced);
        Assert.Equal(50_000 - 1100, c.OffsetUs);
        Assert.Equal(200, c.LastRttUs);
        Assert.Equal(1100, c.PhoneToPcUs(50_000));
        Assert.Equal(50_000, c.PcToPhoneUs(1100));
    }

    [Fact]
    public void MedianOfBestRttSamples()
    {
        var c = new ClockSync();
        const long trueOffset = 1_000_000;
        // 8 dobrych próbek (RTT 100 µs) z małym szumem i kilka złych (duże RTT, asymetria) – złe mają być pominięte.
        long[] noise = { -5, 3, 0, 2, -1, 4, -3, 1 };
        long t = 0;
        foreach (var n in noise)
        {
            c.AddSample(t, t + 100, t + 50 + trueOffset + n);
            t += 1_000_000;
        }
        for (int i = 0; i < 10; i++)
        {
            c.AddSample(t, t + 50_000, t + 45_000 + trueOffset);
            t += 1_000_000;
        }
        Assert.InRange(c.OffsetUs, trueOffset - 2, trueOffset + 2);
        Assert.Equal(100, c.MinRttUs);
        Assert.Equal(50_000, c.LastRttUs);
    }

    [Fact]
    public void WindowDropsOldSamples()
    {
        var c = new ClockSync();
        for (int i = 0; i < ClockSync.WindowSize; i++) c.AddSample(i * 10, i * 10 + 10, 1000);
        Assert.Equal(ClockSync.WindowSize, c.SampleCount);
        c.AddSample(0, 5, 2000);
        Assert.Equal(ClockSync.WindowSize, c.SampleCount);
        Assert.Equal(5, c.MinRttUs);
    }

    [Fact]
    public void NegativeRttIgnoredAndReset()
    {
        var c = new ClockSync();
        c.AddSample(100, 50, 1);
        Assert.False(c.IsSynced);
        c.AddSample(0, 10, 1);
        c.Reset();
        Assert.False(c.IsSynced);
        Assert.Equal(0, c.SampleCount);
    }
}

public class AdbParserTests
{
    [Fact]
    public void ParsesTypicalOutput()
    {
        const string output = """
            * daemon not running; starting now at tcp:5037
            * daemon started successfully
            List of devices attached
            R58M12345ABC           device usb:1-1 product:beyond1lteeea model:SM_G973F device:beyond1 transport_id:3
            emulator-5554          offline transport_id:1
            0123456789ABCDEF       unauthorized usb:1-2 transport_id:4
            192.168.1.20:5555      device product:husky model:Pixel_8_Pro device:husky transport_id:7

            """;
        var list = AdbDeviceListParser.Parse(output.Replace("\n", "\r\n"));
        Assert.Equal(4, list.Count);

        var s = list[0];
        Assert.Equal("R58M12345ABC", s.Serial);
        Assert.Equal(AdbDeviceState.Device, s.State);
        Assert.True(s.IsReady);
        Assert.Equal("SM G973F", s.Model);
        Assert.Equal("beyond1lteeea", s.Product);
        Assert.Equal("beyond1", s.DeviceName);
        Assert.Equal("3", s.TransportId);
        Assert.Equal("1-1", s.Usb);
        Assert.False(s.IsNetwork);
        Assert.Equal("SM G973F (R58M12345ABC)", s.DisplayName);
        Assert.Equal("", s.StatusMessage);

        Assert.Equal(AdbDeviceState.Offline, list[1].State);
        Assert.Contains("offline", list[1].StatusMessage);
        Assert.Equal(AdbDeviceState.Unauthorized, list[2].State);
        Assert.Contains("Zatwierdź debugowanie USB", list[2].StatusMessage);
        Assert.Equal("0123456789ABCDEF", list[2].DisplayName);
        Assert.True(list[3].IsNetwork);
        Assert.Equal("Pixel 8 Pro", list[3].Model);
    }

    [Fact]
    public void ParsesEmptyAndOddStates()
    {
        Assert.Empty(AdbDeviceListParser.Parse("List of devices attached\n\n"));
        var list = AdbDeviceListParser.Parse(
            "List of devices attached\nABC no permissions (user in plugdev group; are your udev rules wrong?); see [http://developer.android.com/tools/device.html] usb:1-1\nXYZ recovery\nQQQ authorizing transport_id:9\n");
        Assert.Equal(AdbDeviceState.NoPermissions, list[0].State);
        Assert.Equal(AdbDeviceState.Recovery, list[1].State);
        Assert.Equal(AdbDeviceState.Authorizing, list[2].State);
        Assert.Equal("9", list[2].TransportId);
    }

    [Fact]
    public void MapsAdbErrors()
    {
        Assert.Equal(ErrorKind.DeviceUnauthorized, AdbClient.MapDeviceError("X", "error: device unauthorized.\nThis adb server's $ADB_VENDOR_KEYS is not set").Kind);
        Assert.Equal(ErrorKind.DeviceNotFound, AdbClient.MapDeviceError("X", "error: device 'X' not found").Kind);
        Assert.Equal(ErrorKind.DeviceOffline, AdbClient.MapDeviceError("X", "error: device offline").Kind);
        Assert.Equal(ErrorKind.NoDevices, AdbClient.MapDeviceError("X", "error: no devices/emulators found").Kind);
    }

    [Fact]
    public async Task MissingAdb_GivesPolishError()
    {
        using var adb = new AdbClient(Path.Combine(Path.GetTempPath(), "nie-ma-takiego-adb.exe"));
        Assert.False(adb.IsAvailable);
        var ex = await Assert.ThrowsAsync<PhoneCamException>(() => adb.RunAsync(new[] { "version" }));
        Assert.Equal(ErrorKind.AdbNotFound, ex.Kind);
        Assert.Contains("adb.exe", ex.UserMessage);
    }

    [Fact]
    public async Task BundledAdb_VersionRuns()
    {
        string? path = null;
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d != null && path == null; d = d.Parent)
        {
            var candidate = Path.Combine(d.FullName, "third_party", "platform-tools", "adb.exe");
            if (File.Exists(candidate)) path = candidate;
        }
        if (path == null) return; // brak platform-tools w tym checkoucie
        using var adb = new AdbClient(path);
        var r = await adb.RunAsync(new[] { "version" });
        Assert.True(r.Success);
        Assert.Contains("Android Debug Bridge", r.StdOut);
    }

    [Fact]
    public void FreePort()
    {
        int p = AdbClient.GetFreeTcpPort();
        Assert.InRange(p, 1, 65535);
    }
}

public class TrustStoreTests
{
    private static ServerInfo Phone(string id, string name) => new() { Id = id, Name = name, Model = "Model " + name };

    [Fact]
    public void AddRenameRemovePersist()
    {
        using var dir = new TempDir();
        var path = dir.File("trusted.json");
        var store = new TrustStore(path);
        int changes = 0;
        store.Changed += (_, _) => changes++;

        store.AddOrUpdate(Phone("a", "Pixel"), "AABB");
        store.AddOrUpdate(Phone("b", "Galaxy"), "ccdd");
        Assert.Equal(2, store.List().Count);
        Assert.Equal("aabb", store.Get("a")!.Fingerprint);
        Assert.True(store.IsTrusted("a", "AABB"));
        Assert.False(store.IsTrusted("a", "ccdd"));
        Assert.Equal("b", store.GetByFingerprint("CCDD")!.Id);

        Assert.True(store.Rename("a", "  Mój telefon "));
        Assert.False(store.Rename("zzz", "x"));
        Assert.Throws<ArgumentException>(() => store.Rename("a", "   "));

        // Ponowne parowanie zachowuje nazwę nadaną przez użytkownika, zmienia odcisk.
        store.AddOrUpdate(Phone("a", "Pixel"), "eeff");
        Assert.Equal("Mój telefon", store.Get("a")!.Name);
        Assert.Equal("eeff", store.Get("a")!.Fingerprint);

        store.MarkConnected("b");
        Assert.NotNull(store.Get("b")!.LastConnectedAt);

        var reloaded = new TrustStore(path);
        Assert.Equal(2, reloaded.List().Count);
        Assert.Equal("Mój telefon", reloaded.Get("a")!.Name);
        Assert.Equal("Pixel", reloaded.Get("a")!.DeviceName);

        Assert.True(reloaded.Remove("a"));
        Assert.False(reloaded.Remove("a"));
        Assert.Single(new TrustStore(path).List());
        Assert.True(changes >= 5);
        Assert.Empty(Directory.GetFiles(dir.Path, "*.tmp"));
    }

    [Fact]
    public void CorruptFileStartsEmpty()
    {
        using var dir = new TempDir();
        var path = dir.File("trusted.json");
        File.WriteAllText(path, "{to nie jest json");
        var store = new TrustStore(path);
        Assert.Empty(store.List());
        Assert.True(File.Exists(path + ".broken"));
        store.AddOrUpdate(Phone("x", "X"), "01");
        Assert.Single(new TrustStore(path).List());
    }
}

public class IdentityStoreTests
{
    [Fact]
    public void CreatesAndReloadsSameIdentity()
    {
        using var dir = new TempDir();
        string fp, id;
        using (var s = new IdentityStore(dir.Path))
        {
            fp = s.FingerprintHex;
            id = s.InstallId;
            Assert.True(s.Certificate.HasPrivateKey);
            Assert.NotNull(s.Certificate.GetECDsaPrivateKey());
            Assert.Equal(64, fp.Length);
        }
        Assert.True(File.Exists(Path.Combine(dir.Path, "identity.pfx")));
        // Hasło w pliku jest zaszyfrowane DPAPI – nie może być czytelnym base64 o długości 44.
        var keyBytes = File.ReadAllBytes(Path.Combine(dir.Path, "identity.key"));
        Assert.True(keyBytes.Length > 100);
        using (var s2 = new IdentityStore(dir.Path))
        {
            Assert.Equal(fp, s2.FingerprintHex);
            Assert.Equal(id, s2.InstallId);
            var ci = s2.CreateClientInfo("1.2.3");
            Assert.Equal(id, ci.Id);
            Assert.Equal("windows", ci.Platform);
            s2.Regenerate();
            Assert.NotEqual(fp, s2.FingerprintHex);
        }
    }

    [Fact]
    public void CorruptKeyFileRegenerates()
    {
        using var dir = new TempDir();
        string fp;
        using (var s = new IdentityStore(dir.Path)) fp = s.FingerprintHex;
        File.WriteAllBytes(Path.Combine(dir.Path, "identity.key"), new byte[] { 1, 2, 3 });
        using var s2 = new IdentityStore(dir.Path);
        Assert.NotEqual(fp, s2.FingerprintHex);
        Assert.True(s2.Certificate.HasPrivateKey);
    }
}

public class MediaSinkHubTests
{
    private static VideoStreamConfig Cfg(int id) =>
        new(id, VideoCodec.H264, 640, 480, 30, 1, false, "sdr", "bt709", "limited", 0, false, Array.Empty<byte>());

    [Fact]
    public void ThrowingSinkDoesNotBreakOthers()
    {
        var hub = new MediaSinkHub();
        var bad = new ThrowingSink();
        var good = new RecordingSink();
        hub.Add(bad);
        hub.Add(good);
        hub.Add(good); // duplikat ignorowany
        Assert.Equal(2, hub.Sinks.Count);
        hub.OnVideoConfig(Cfg(1));
        for (int i = 0; i < 100; i++) hub.OnVideoPacket(new VideoPacket(i, i == 0, new byte[] { 1 }, 0, 1));
        hub.OnStreamReset();
        Assert.Single(good.Configs);
        Assert.Equal(100, good.Packets.Count);
        Assert.Equal(1, good.Resets);
        Assert.True(hub.Remove(bad));
        Assert.False(hub.Remove(bad));
    }

    [Fact]
    public void LateSinkGetsCurrentConfig()
    {
        var hub = new MediaSinkHub();
        hub.OnVideoConfig(Cfg(5));
        var late = new RecordingSink();
        hub.Add(late);
        Assert.Equal(5, Assert.Single(late.Configs).ConfigId);
        hub.OnStreamReset();
        Assert.Null(hub.CurrentVideoConfig);
        var later = new RecordingSink();
        hub.Add(later);
        Assert.Empty(later.Configs);
    }
}

public class LanDiscoveryTests
{
    [Fact]
    public void BroadcastAddress()
    {
        Assert.Equal(IPAddress.Parse("192.168.1.255"), LanDiscovery.GetBroadcast(IPAddress.Parse("192.168.1.37"), IPAddress.Parse("255.255.255.0")));
        Assert.Equal(IPAddress.Parse("10.0.255.255"), LanDiscovery.GetBroadcast(IPAddress.Parse("10.0.3.4"), IPAddress.Parse("255.255.0.0")));
        Assert.Null(LanDiscovery.GetBroadcast(IPAddress.Parse("169.254.1.1"), IPAddress.Parse("255.255.0.0")));
        Assert.Null(LanDiscovery.GetBroadcast(IPAddress.Parse("10.1.1.1"), IPAddress.Parse("255.255.255.255")));
        Assert.Contains(IPAddress.Broadcast, new LanDiscovery().GetTargets());
    }

    [Fact]
    public async Task FindsFakePhoneOnLoopback()
    {
        using var responder = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        int port = ((IPEndPoint)responder.Client.LocalEndPoint!).Port;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int queries = 0;
        var respond = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult r;
                try { r = await responder.ReceiveAsync(cts.Token); } catch { return; }
                var q = ProtocolJson.Deserialize<DiscoverMessage>(r.Buffer.AsSpan());
                if (q?.Type != "discover") continue;
                Interlocked.Increment(ref queries);
                var a = new AnnounceMessage { Name = "Pixel testowy", Model = "Pixel", Id = "phone-xyz", ControlPort = 1234, VideoPort = 1235, Fingerprint = "ABCD" };
                await responder.SendAsync(ProtocolJson.SerializeToUtf8(a), r.RemoteEndPoint, cts.Token);
                // Śmieci i duplikat – mają zostać zignorowane.
                await responder.SendAsync("nie json"u8.ToArray(), r.RemoteEndPoint, cts.Token);
                await responder.SendAsync(ProtocolJson.SerializeToUtf8(a), r.RemoteEndPoint, cts.Token);
            }
        });

        using var dir = new TempDir();
        var trust = new TrustStore(dir.File("t.json"));
        trust.AddOrUpdate(new ServerInfo { Id = "phone-xyz", Name = "P" }, "abcd");
        using var discovery = new LanDiscovery(trust) { Port = port, ExtraTargets = new[] { IPAddress.Loopback } };
        int changed = 0;
        discovery.PhonesChanged += (_, _) => Interlocked.Increment(ref changed);

        var list = await discovery.ScanOnceAsync(TimeSpan.FromMilliseconds(1500));
        var p = Assert.Single(list);
        Assert.Equal("phone-xyz", p.Id);
        Assert.Equal("Pixel testowy", p.DisplayName);
        Assert.Equal(IPAddress.Loopback, p.Address);
        Assert.Equal(1234, p.ControlPort);
        Assert.True(p.IsTrusted);
        Assert.Single(discovery.Phones);
        Assert.True(changed >= 1);
        Assert.True(queries >= 1);

        var found = await discovery.FindByIdAsync("phone-xyz", TimeSpan.FromSeconds(3));
        Assert.NotNull(found);
        Assert.Null(await discovery.FindByIdAsync("inny", TimeSpan.FromMilliseconds(600)));
        cts.Cancel();
        await respond;
    }
}
