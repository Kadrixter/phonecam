using System.Collections.Concurrent;
using System.Text;

namespace PhoneCam.Core;

public enum LogLevel { Debug, Info, Warn, Error }

/// <summary>
/// Prosty log do pliku: %LOCALAPPDATA%\PhoneCam\logs\phonecam-RRRRMMDD.log.
/// Zapis w tle (kolejka), trzymane 7 ostatnich plików. Bezpieczny wątkowo.
/// </summary>
public static class Log
{
    private static readonly BlockingCollection<string> Queue = new(new ConcurrentQueue<string>(), 10_000);
    private static readonly Thread Writer;
    private static string? _currentPath;
    private static StreamWriter? _stream;

    public static string Directory { get; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PhoneCam", "logs");

    public static LogLevel MinLevel { get; set; } = LogLevel.Info;

    /// <summary>Zdarzenie dla UI (np. konsola logów). Wołane z wątku piszącego.</summary>
    public static event Action<LogLevel, string>? Written;

    static Log()
    {
        System.IO.Directory.CreateDirectory(Directory);
        Cleanup();
        Writer = new Thread(WriteLoop) { IsBackground = true, Name = "PhoneCam.Log" };
        Writer.Start();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush();
    }

    public static void Debug(string tag, string msg) => Write(LogLevel.Debug, tag, msg);
    public static void Info(string tag, string msg) => Write(LogLevel.Info, tag, msg);
    public static void Warn(string tag, string msg, Exception? ex = null) => Write(LogLevel.Warn, tag, msg, ex);
    public static void Error(string tag, string msg, Exception? ex = null) => Write(LogLevel.Error, tag, msg, ex);

    public static void Write(LogLevel level, string tag, string msg, Exception? ex = null)
    {
        if (level < MinLevel) return;
        var sb = new StringBuilder(128);
        sb.Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(' ')
          .Append(level switch { LogLevel.Debug => "DBG", LogLevel.Info => "INF", LogLevel.Warn => "WRN", _ => "ERR" })
          .Append(" [").Append(tag).Append("] ").Append(msg);
        if (ex != null) sb.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message)
                          .Append(Environment.NewLine).Append(ex.StackTrace);
        var line = sb.ToString();
        Queue.TryAdd(line);
        try { Written?.Invoke(level, line); } catch { /* UI nie może wywalić logowania */ }
    }

    /// <summary>Czeka aż kolejka się opróżni (max 2 s).</summary>
    public static void Flush()
    {
        var until = DateTime.UtcNow.AddSeconds(2);
        while (Queue.Count > 0 && DateTime.UtcNow < until) Thread.Sleep(10);
        lock (Queue) { _stream?.Flush(); }
    }

    private static void WriteLoop()
    {
        foreach (var line in Queue.GetConsumingEnumerable())
        {
            try
            {
                lock (Queue)
                {
                    var path = Path.Combine(Directory, $"phonecam-{DateTime.Now:yyyyMMdd}.log");
                    if (path != _currentPath)
                    {
                        _stream?.Dispose();
                        _stream = new StreamWriter(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
                        _currentPath = path;
                    }
                    _stream!.WriteLine(line);
                    if (Queue.Count == 0) _stream.Flush();
                }
            }
            catch
            {
                // Brak miejsca / plik zablokowany – gubimy linię, aplikacja działa dalej.
            }
        }
    }

    private static void Cleanup()
    {
        try
        {
            foreach (var f in new DirectoryInfo(Directory).GetFiles("phonecam-*.log")
                         .OrderByDescending(f => f.Name).Skip(7))
                f.Delete();
        }
        catch { }
    }
}
