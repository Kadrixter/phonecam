using System.Net.Sockets;
using System.Text;
using PhoneCam.Core;
using PhoneCam.FakePhone;
using PhoneCam.Protocol;

Console.OutputEncoding = Encoding.UTF8;

Options options;
try
{
    options = Options.Parse(args);
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
if (options.Help)
{
    Console.WriteLine(Options.Usage);
    return 0;
}

// Biblioteki PhoneCam.Core logują do pliku aplikacji PhoneCam – tu tylko błędy, żeby nie zaśmiecać jej logu.
Log.MinLevel = LogLevel.Error;
TimerResolution.Raise();

if (!FFmpegLoader.TryLoad(out var ffError))
{
    Out.Error(ffError ?? "Nie udało się załadować FFmpeg.");
    Out.Error($"Oczekiwano bibliotek w {FFmpegLoader.FFmpegDirectory} (kopiowane przy budowaniu z windows\\third_party\\ffmpeg – uruchom tools\\fetch-deps.ps1).");
    return 1;
}

Out.Info("Sprawdzam enkodery sprzętowe...");
var probeLog = new List<string>();
var encoders = FakeCapabilities.ProbeEncoders(probeLog);
if (encoders.H264 == null)
{
    Out.Error("Brak działającego enkodera H.264 (NVENC/AMF/QSV/Media Foundation):");
    foreach (var l in probeLog) Out.Plain("  " + l);
    return 1;
}
var caps = FakeCapabilities.Build(encoders);

var cam0 = caps.Cameras[0];
var startSize = ParamValidator.SizeCaps(cam0, options.Width, options.Height);
if (startSize == null)
{
    Out.Error($"Kamera \"{cam0.Label}\" nie obsługuje {options.Width}x{options.Height}. Dostępne: {string.Join(", ", cam0.Sizes)}");
    return 2;
}
if (!startSize.Fps.Contains(options.Fps))
{
    Out.Error($"{options.Width}x{options.Height} nie obsługuje {options.Fps} FPS. Dostępne: {string.Join(", ", startSize.Fps)}");
    return 2;
}
var initialParams = StreamParams.Default with
{
    CameraId = cam0.Id,
    Width = options.Width,
    Height = options.Height,
    Fps = options.Fps,
    Bitrate = options.Bitrate ?? Options.DefaultBitrate(options.Width, options.Height),
};

PhoneIdentity identity;
try
{
    identity = PhoneIdentity.LoadOrCreate(options.DataDir, out bool created);
    if (created) Out.Info($"Utworzono nowy certyfikat telefonu w {options.DataDir}");
}
catch (Exception ex)
{
    Out.Error($"Nie udało się przygotować certyfikatu telefonu w {options.DataDir}: {ex.Message}");
    return 1;
}
var trust = new TrustedClients(options.DataDir);

var server = new PhoneServer(options, identity, trust, caps, encoders, initialParams);
try
{
    server.Start();
}
catch (SocketException ex)
{
    Out.Error($"Nie da się nasłuchiwać na {options.Bind}:{options.ControlPort}/{options.VideoPort}: {ex.Message}");
    Out.Error("Port zajęty? Inna kopia FakePhone albo inny program. Użyj --port.");
    await server.DisposeAsync();
    identity.Dispose();
    return 1;
}

DiscoveryResponder? discovery = null;
if (options.Discovery)
{
    try
    {
        discovery = new DiscoveryResponder(server, options);
        discovery.Start();
    }
    catch (SocketException ex)
    {
        Out.Warn($"Wykrywanie UDP {options.DiscoveryPort} niedostępne ({ex.Message}) – łącz się ręcznie po adresie IP.");
        discovery?.Dispose();
        discovery = null;
    }
}

Out.Plain("");
Out.Plain($"=== PhoneCam FakePhone: \"{options.Name}\" ===");
Out.Plain($"  id telefonu:   {identity.PhoneId}");
Out.Plain($"  odcisk:        {PairingCrypto.ToDisplay(identity.Fingerprint)}");
Out.Plain($"  nasłuch:       {options.Bind}:{options.ControlPort} (kontrola, TLS), {options.Bind}:{options.VideoPort} (wideo, TLS)");
Out.Plain($"  discovery:     {(discovery != null ? $"UDP {options.DiscoveryPort}" : "wyłączone")}");
Out.Plain($"  enkodery:      H.264 {encoders.H264}, H.265 {encoders.H265 ?? "brak"}, HEVC Main10 {encoders.H265Main10 ?? "brak"}");
Out.Plain($"  start:         {options.Width}x{options.Height}@{options.Fps} h264 {initialParams.Bitrate / 1000} kb/s");
Out.Plain($"  dane:          {options.DataDir} (zaufane PC: {trust.Count})");
Out.Plain("  capabilities:");
foreach (var line in FakeCapabilities.Describe(caps)) Out.Plain("  " + line);
Out.Plain("");
Out.Note($"PIN parowania: {server.Pin}");

bool interactive = !Console.IsInputRedirected;
if (interactive) Out.Plain("Klawisze: t – termika, e – błąd kamery, b – bye, u – zapomnij zaufane PC, p – stan, h – pomoc, q – wyjście");
else Out.Plain("Wejście przekierowane – polecenia t/e/b/u/p/h/q jako linie na stdin; koniec wejścia ich nie kończy (Ctrl+C albo zamknięcie procesu).");

using var quit = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    quit.Cancel();
};

// Polecenia: klawisze w konsoli albo linie z przekierowanego wejścia (skrypty testowe).
var commands = System.Threading.Channels.Channel.CreateUnbounded<char>();
if (!interactive)
{
    _ = Task.Run(async () =>
    {
        try
        {
            string? line;
            while ((line = await Console.In.ReadLineAsync()) != null)
            {
                line = line.Trim();
                if (line.Length > 0) commands.Writer.TryWrite(line[0]);
            }
        }
        catch (Exception) { /* zamknięte wejście – zostają tylko Ctrl+C / zamknięcie procesu */ }
    });
}

try
{
    while (!quit.IsCancellationRequested)
    {
        char? cmd = null;
        if (commands.Reader.TryRead(out var c)) cmd = c;
        else if (interactive)
        {
            try
            {
                if (Console.KeyAvailable) cmd = Console.ReadKey(intercept: true).KeyChar;
            }
            catch (InvalidOperationException)
            {
                interactive = false; // brak prawdziwej konsoli
            }
        }
        if (cmd == null)
        {
            try { await Task.Delay(100, quit.Token); } catch (OperationCanceledException) { }
            continue;
        }
        switch (char.ToLowerInvariant(cmd.Value))
        {
            case 't': await server.ToggleThermalAsync(); break;
            case 'e': _ = server.SimulateCameraErrorAsync(); break;
            case 'b': await server.ByeAsync(ByeReasons.UserStop); break;
            case 'u': server.ForgetClients(); break;
            case 'p': server.PrintStatus(); break;
            case 'h': Out.Plain(Options.Usage); break;
            case 'q': quit.Cancel(); break;
        }
    }
}
catch (Exception ex)
{
    Out.Error($"Nieoczekiwany błąd: {ex.GetType().Name}: {ex.Message}");
}

Out.Info("Zamykanie...");
discovery?.Dispose();
await server.DisposeAsync();
identity.Dispose();
Out.Info("Zakończono.");
return 0;
