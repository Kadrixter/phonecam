using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using PhoneCam.Protocol;

namespace PhoneCam.FakePhone;

/// <summary>Wypisywanie do konsoli z godziną; bezpieczne wątkowo.</summary>
internal static class Out
{
    private static readonly object Gate = new();

    public static void Info(string msg) => Write(msg, null);
    public static void Note(string msg) => Write(msg, ConsoleColor.Cyan);
    public static void Good(string msg) => Write(msg, ConsoleColor.Green);
    public static void Warn(string msg) => Write(msg, ConsoleColor.Yellow);
    public static void Error(string msg) => Write(msg, ConsoleColor.Red);

    /// <summary>Linia bez godziny (nagłówki, pomoc).</summary>
    public static void Plain(string msg)
    {
        lock (Gate) Console.WriteLine(msg);
    }

    private static void Write(string msg, ConsoleColor? color)
    {
        lock (Gate)
        {
            var line = $"[{DateTime.Now:HH:mm:ss}] {msg}";
            if (color is { } c && !Console.IsOutputRedirected)
            {
                var old = Console.ForegroundColor;
                Console.ForegroundColor = c;
                Console.WriteLine(line);
                Console.ForegroundColor = old;
            }
            else Console.WriteLine(line);
        }
    }
}

/// <summary>
/// Zegar telefonu (µs): monotoniczny licznik od startu systemu, jak SystemClock.elapsedRealtimeNanos()/1000
/// na Androidzie. Timestampy klatek, pong.t_phone i HEARTBEAT używają tego samego zegara (PROTOCOL.md 3.3).
/// </summary>
internal static class PhoneClock
{
    private static readonly double TicksToUs = 1_000_000.0 / Stopwatch.Frequency;
    public static long NowUs => (long)(Stopwatch.GetTimestamp() * TicksToUs);
}

/// <summary>Dokładniejszy Thread.Sleep (1 ms) na czas działania narzędzia – równe tempo klatek przy 60/120 FPS.</summary>
internal static partial class TimerResolution
{
    [LibraryImport("winmm.dll")]
    private static partial uint timeBeginPeriod(uint uPeriod);

    public static void Raise()
    {
        try { timeBeginPeriod(1); } catch { /* bez winmm – tempo będzie mniej równe, ale działa */ }
    }
}

/// <summary>Opcje wiersza poleceń.</summary>
internal sealed class Options
{
    public string? Pin { get; private set; }
    public string Name { get; private set; } = "FakePhone (PC)";
    public int ControlPort { get; private set; } = ProtocolConstants.ControlTlsPort;
    public int VideoPort => ControlPort + 1;
    public int DiscoveryPort { get; private set; } = ProtocolConstants.DiscoveryUdpPort;
    public int Width { get; private set; } = 1280;
    public int Height { get; private set; } = 720;
    public int Fps { get; private set; } = 30;
    public int? Bitrate { get; private set; }
    public bool Discovery { get; private set; } = true;
    public IPAddress Bind { get; private set; } = IPAddress.Any;
    public string DataDir { get; private set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhoneCam.FakePhone");
    public bool Help { get; private set; }

    public const string Usage = """
        PhoneCam.FakePhone – udawany telefon PhoneCam w sieci lokalnej (do testów aplikacji na PC)

        Użycie: PhoneCam.FakePhone [opcje]

          --pin 123456        stały PIN parowania (domyślnie losowy, wypisywany w konsoli)
          --name "Nazwa"      nazwa telefonu w discovery i hello_ok (domyślnie "FakePhone (PC)")
          --port 47100        port kanału kontrolnego TLS; kanał wideo = port + 1
          --size 1280x720     rozdzielczość startowa (musi być obsługiwana przez kamerę "0")
          --fps 30            FPS startowe (15/24/30/60/120 – wg kamery "0" i rozdzielczości)
          --bitrate 4000000   bitrate startowy w bit/s (domyślnie zależnie od rozdzielczości)
          --no-discovery      nie odpowiadaj na wykrywanie UDP 47102
          --discovery-port N  port UDP wykrywania (domyślnie 47102)
          --bind 0.0.0.0      adres nasłuchu (np. 127.0.0.1 – tylko ten komputer, bez pytania zapory)
          --data-dir <kat.>   katalog na certyfikat i listę zaufanych PC
                              (domyślnie %LOCALAPPDATA%\PhoneCam.FakePhone)
          --help              ta pomoc

        Klawisze w konsoli (przy przekierowanym wejściu – te same litery jako linie na stdin):
          t  przegrzanie: event thermal (moderate, reduced) + params_changed; ponownie – powrót do normy
          e  błąd kamery (camera_error, kamera zajęta), po 3 s strumień wraca
          b  bye (user_stop) do podłączonego PC
          u  zapomnij wszystkie zaufane komputery (następne połączenie wymaga PIN-u)
          p  pokaż PIN i stan
          h  pomoc
          q  wyjście (bye shutdown)
        """;

    public static Options Parse(string[] args)
    {
        var o = new Options();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string Next()
            {
                if (i + 1 >= args.Length) throw new ArgumentException($"Opcja {a} wymaga wartości.");
                return args[++i];
            }
            switch (a.ToLowerInvariant())
            {
                case "--help" or "-h" or "/?" or "-?":
                    o.Help = true;
                    break;
                case "--pin":
                    o.Pin = PairingCrypto.NormalizePin(Next()) ?? throw new ArgumentException("PIN musi mieć 6 cyfr.");
                    break;
                case "--name":
                    o.Name = Next().Trim();
                    if (o.Name.Length == 0) throw new ArgumentException("Nazwa nie może być pusta.");
                    break;
                case "--port":
                    o.ControlPort = ParseInt(Next(), 1, 65534, "--port");
                    break;
                case "--discovery-port":
                    o.DiscoveryPort = ParseInt(Next(), 1, 65535, "--discovery-port");
                    break;
                case "--size":
                {
                    var v = Next();
                    var parts = v.ToLowerInvariant().Split('x');
                    if (parts.Length != 2) throw new ArgumentException($"Zły rozmiar '{v}' (oczekiwano np. 1280x720).");
                    o.Width = ParseInt(parts[0], 16, 8192, "--size");
                    o.Height = ParseInt(parts[1], 16, 8192, "--size");
                    break;
                }
                case "--fps":
                    o.Fps = ParseInt(Next(), 1, 240, "--fps");
                    break;
                case "--bitrate":
                    o.Bitrate = ParseInt(Next(), ParamValidator.MinBitrate, ParamValidator.MaxBitrate, "--bitrate");
                    break;
                case "--no-discovery":
                    o.Discovery = false;
                    break;
                case "--bind":
                {
                    var v = Next();
                    o.Bind = IPAddress.TryParse(v, out var ip) ? ip : throw new ArgumentException($"Zły adres IP '{v}'.");
                    break;
                }
                case "--data-dir":
                    o.DataDir = Path.GetFullPath(Next());
                    break;
                default:
                    throw new ArgumentException($"Nieznana opcja '{a}'. Pomoc: --help");
            }
        }
        return o;
    }

    private static int ParseInt(string s, int min, int max, string opt)
    {
        if (!int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < min || v > max)
            throw new ArgumentException($"Zła wartość {opt}: '{s}' (zakres {min}–{max}).");
        return v;
    }

    /// <summary>Domyślny bitrate dla rozdzielczości (jak presety na telefonie).</summary>
    public static int DefaultBitrate(int w, int h) => ((long)w * h) switch
    {
        >= 1920L * 1080 => 8_000_000,
        >= 1280L * 720 => 4_000_000,
        _ => 2_000_000,
    };
}
