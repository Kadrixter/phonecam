using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Connection;

public sealed partial class PhoneSession
{
    public static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan TlsTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan HandshakeReplyTimeout = TimeSpan.FromSeconds(10);

    private byte[]? _phoneFingerprint;

    private async Task HandshakeAsync(Func<PairingPrompt, CancellationToken, Task<string?>>? pinPrompt, CancellationToken ct)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _cts.Token);
        var token = linked.Token;

        var (client, stream, fp) = await OpenStreamAsync(_target.ControlPort, token).ConfigureAwait(false);
        _controlClient = client;
        _control = stream;
        _phoneFingerprint = fp;
        if (fp != null) PhoneFingerprintHex = PairingCrypto.ToHex(fp);

        // Wczesny pinning: znamy oczekiwany telefon i jego zapisany odcisk – nie wysyłamy nawet hello.
        if (_target.UseTls && _target.ExpectedPhoneId is { } expectedId && _trust.Get(expectedId) is { } known
            && !string.Equals(known.Fingerprint, PhoneFingerprintHex, StringComparison.OrdinalIgnoreCase))
        {
            throw CertificateChanged(known.Name);
        }

        _lastControlRxUs = PcClock.NowUs;
        _controlLoop = Task.Run(ControlLoopAsync);

        var hello = new HelloMessage { Client = _identity.CreateClientInfo(AppVersion) };
        var reply = await RequestAsync(hello, HandshakeReplyTimeout, token).ConfigureAwait(false);

        // Od teraz ping co 1 s – podtrzymuje sesję także wtedy, gdy użytkownik wpisuje PIN.
        _pingLoop = Task.Run(PingLoopAsync);

        HelloOkMessage ok;
        switch (reply.Type)
        {
            case MessageTypes.HelloOk:
                ok = Wrap(() => reply.As<HelloOkMessage>());
                await AcceptHelloOkAsync(ok, token).ConfigureAwait(false);
                break;
            case MessageTypes.PairingRequired:
                if (!_target.UseTls)
                    throw new PhoneCamException(ErrorKind.ProtocolError, "Telefon zażądał parowania na nieszyfrowanym połączeniu.");
                var pr = Wrap(() => reply.As<PairingRequiredMessage>());
                ok = await PairAsync(pr, pinPrompt, token).ConfigureAwait(false);
                break;
            default:
                throw new PhoneCamException(ErrorKind.ProtocolError, $"Nieoczekiwana odpowiedź na hello: '{reply.Type}'.");
        }

        Phone = ok.Server;
        Auth = ok.Auth;
        _sessionToken = DecodeBase64(ok.SessionToken, ProtocolConstants.SessionTokenLength, "session_token");
        Volatile.Write(ref _currentParams, StreamParams.Default.Merge(ok.Params));

        await OpenVideoAsync(token).ConfigureAwait(false);
    }

    /// <summary>Weryfikuje hello_ok bez parowania (auth trusted/local).</summary>
    private async Task AcceptHelloOkAsync(HelloOkMessage ok, CancellationToken ct)
    {
        CheckExpectedPhone(ok.Server);
        if (!_target.UseTls)
        {
            // Połączenie lokalne (USB bez szyfrowania) – nie ma czego weryfikować.
            return;
        }
        if (ok.Auth != AuthModes.Trusted)
            throw new PhoneCamException(ErrorKind.ProtocolError, $"Nieoczekiwany tryb uwierzytelnienia '{ok.Auth}' na połączeniu szyfrowanym.");

        var known = _trust.Get(ok.Server.Id);
        if (known == null)
        {
            // Telefon ufa temu PC, ale PC nie zna telefonu (np. użytkownik usunął go z listy na PC).
            // Bez PIN-u nie da się potwierdzić tożsamości telefonu – odwołujemy stare parowanie,
            // telefon zamknie sesję, a ponowne połączenie przejdzie przez PIN.
            Log.Warn(Tag, $"Telefon {ok.Server.DisplayName} ({ok.Server.Id}) twierdzi, że ufa temu PC, ale nie ma go na liście zaufanych – wysyłam unpair");
            try
            {
                var env = await RequestAsync(new UnpairMessage(), TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                ExpectType(env, MessageTypes.Ok);
            }
            catch (PhoneCamException ex) when (ex.Kind is ErrorKind.SessionClosed or ErrorKind.Timeout)
            {
                Log.Debug(Tag, $"unpair: {ex.Message}");
            }
            throw new PhoneCamException(ErrorKind.TrustRevoked, ErrorMessages.TrustRevoked);
        }
        if (!string.Equals(known.Fingerprint, PhoneFingerprintHex, StringComparison.OrdinalIgnoreCase))
            throw CertificateChanged(known.Name);
        _trust.MarkConnected(ok.Server.Id, ok.Server);
    }

    /// <summary>Parowanie PIN-em (2.6): pyta UI o PIN, wysyła proof, sprawdza server_proof.</summary>
    private async Task<HelloOkMessage> PairAsync(PairingRequiredMessage pr, Func<PairingPrompt, CancellationToken, Task<string?>>? pinPrompt, CancellationToken ct)
    {
        CheckExpectedPhone(pr.Server);
        var known = _trust.Get(pr.Server.Id);
        if (known != null && !string.Equals(known.Fingerprint, PhoneFingerprintHex, StringComparison.OrdinalIgnoreCase))
            throw CertificateChanged(known.Name);
        if (pinPrompt == null)
            throw new PhoneCamException(ErrorKind.PairingRequired, ErrorMessages.PairingRequired);

        var nonce = DecodeBase64(pr.Nonce, ProtocolConstants.PairingNonceLength, "nonce");
        var fpPhone = _phoneFingerprint!;
        var fpPc = _identity.Fingerprint;
        string? lastError = null;
        for (int attempt = 1; ; attempt++)
        {
            var prompt = new PairingPrompt
            {
                PhoneName = pr.Server.DisplayName,
                PhoneModel = pr.Server.Model,
                PhoneId = pr.Server.Id,
                PhoneFingerprint = PairingCrypto.ToDisplay(fpPhone),
                Attempt = attempt,
                ErrorMessage = lastError,
            };
            string? input;
            try
            {
                input = await pinPrompt(prompt, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (IsClosed)
            {
                throw new PhoneCamException(ErrorKind.SessionClosed, ClosedInfo?.Message ?? ErrorMessages.SessionClosed);
            }
            catch (OperationCanceledException)
            {
                input = null;
            }
            ThrowIfClosed();
            if (input == null)
            {
                await ByeAsync(ByeReasons.PairingCancelled).ConfigureAwait(false);
                throw new PhoneCamException(ErrorKind.PairingCancelled, ErrorMessages.PairingCancelled);
            }
            var pin = PairingCrypto.NormalizePin(input);
            if (pin == null)
            {
                lastError = ErrorMessages.InvalidPinFormat;
                continue;
            }

            var proof = PairingCrypto.ComputeProof(pin, nonce, fpPhone, fpPc);
            ControlEnvelope env;
            try
            {
                env = await RequestAsync(new PairMessage { Proof = Convert.ToBase64String(proof) }, HandshakeReplyTimeout, ct).ConfigureAwait(false);
            }
            catch (PhoneCamProtocolException ex) when (ex.Code == ProtocolErrorCode.PinInvalid)
            {
                Log.Info(Tag, $"Zły PIN (próba {attempt})");
                lastError = ex.UserMessage;
                continue;
            }
            ExpectType(env, MessageTypes.HelloOk);
            var ok = Wrap(() => env.As<HelloOkMessage>());
            if (!PairingCrypto.VerifyServerProof(ok.ServerProof, pin, nonce, fpPhone, fpPc))
            {
                Log.Error(Tag, $"Niezgodny server_proof od {ok.Server.DisplayName} – możliwy atak MITM");
                throw new PhoneCamException(ErrorKind.ServerProofInvalid, ErrorMessages.ServerProofInvalid);
            }
            CheckExpectedPhone(ok.Server);
            _trust.AddOrUpdate(ok.Server, PhoneFingerprintHex!);
            Log.Info(Tag, $"Sparowano z {ok.Server.DisplayName}, odcisk {PairingCrypto.ToDisplay(fpPhone)}");
            return ok;
        }
    }

    private void CheckExpectedPhone(ServerInfo server)
    {
        if (_target.ExpectedPhoneId is { } id && !string.IsNullOrEmpty(server.Id) && server.Id != id)
            throw new PhoneCamException(ErrorKind.WrongPhone, ErrorMessages.WrongPhone);
    }

    private static PhoneCamException CertificateChanged(string phoneName)
    {
        Log.Error(Tag, $"Odcisk certyfikatu telefonu {phoneName} jest inny niż zapisany – połączenie odrzucone");
        return new PhoneCamException(ErrorKind.CertificateChanged, ErrorMessages.CertificateChanged);
    }

    private static byte[] DecodeBase64(string? value, int expectedLength, string field)
    {
        try
        {
            var b = Convert.FromBase64String(value ?? "");
            if (b.Length == expectedLength) return b;
        }
        catch (FormatException) { }
        throw new PhoneCamException(ErrorKind.ProtocolError, $"Telefon przysłał nieprawidłowe pole '{field}'.");
    }

    /// <summary>Otwiera kanał wideo (2.7): TCP (+TLS z tym samym certyfikatem), "PCV1" + token.</summary>
    private async Task OpenVideoAsync(CancellationToken ct)
    {
        var (client, stream, fp) = await OpenStreamAsync(_target.VideoPort, ct).ConfigureAwait(false);
        _videoClient = client;
        _video = stream;
        if (_target.UseTls && (fp == null || !PairingCrypto.FixedTimeEquals(fp, _phoneFingerprint)))
            throw CertificateChanged(Phone.DisplayName);

        var hello = new byte[4 + ProtocolConstants.SessionTokenLength];
        ProtocolConstants.VideoChannelMagic.CopyTo(hello);
        _sessionToken!.CopyTo(hello, 4);
        await stream.WriteAsync(hello, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        _lastVideoRxUs = PcClock.NowUs;
        _videoThread = new Thread(VideoLoop)
        {
            IsBackground = true,
            Name = "PhoneCam.VideoReader",
            Priority = ThreadPriority.AboveNormal,
        };
        _videoThread.Start();
    }

    /// <summary>Połączenie TCP z limitem czasu, opcjonalnie TLS z certyfikatem klienta. Zwraca też odcisk certyfikatu telefonu.</summary>
    private async Task<(TcpClient client, Stream stream, byte[]? fingerprint)> OpenStreamAsync(int port, CancellationToken ct)
    {
        var client = new TcpClient { NoDelay = true, ReceiveBufferSize = 1 << 20 };
        try
        {
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(ConnectTimeout);
                try
                {
                    await client.ConnectAsync(_target.Host, port, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new PhoneCamException(ErrorKind.Timeout, ErrorMessages.Timeout);
                }
            }
            Stream stream = client.GetStream();
            if (!_target.UseTls) return (client, stream, null);

            var cert = _identity.Certificate;
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            var options = new SslClientAuthenticationOptions
            {
                TargetHost = "phonecam",
                EnabledSslProtocols = SslProtocols.Tls13 | SslProtocols.Tls12,
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                ClientCertificates = new X509CertificateCollection { cert },
                // Telefon ma certyfikat samopodpisany – akceptujemy dowolny na poziomie TLS,
                // a tożsamość sprawdzamy sami (pinning odcisku + PIN, PROTOCOL.md 2.6).
                RemoteCertificateValidationCallback = (_, _, _, _) => true,
                LocalCertificateSelectionCallback = (_, _, _, _, _) => cert,
            };
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(TlsTimeout);
                try
                {
                    await ssl.AuthenticateAsClientAsync(options, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    ssl.Dispose();
                    throw new PhoneCamException(ErrorKind.Timeout, ErrorMessages.Timeout);
                }
                catch
                {
                    ssl.Dispose();
                    throw;
                }
            }
            var remote = ssl.RemoteCertificate;
            if (remote == null)
            {
                ssl.Dispose();
                throw new PhoneCamException(ErrorKind.ProtocolError, ErrorMessages.TlsFailed);
            }
            Log.Debug(Tag, $"TLS {ssl.SslProtocol} {ssl.NegotiatedCipherSuite} z {_target.Host}:{port}");
            return (client, ssl, PairingCrypto.Fingerprint(remote.GetRawCertData()));
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }
}
