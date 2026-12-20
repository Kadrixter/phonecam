using FFmpeg.AutoGen;

namespace PhoneCam.Core;

/// <summary>
/// Ładuje biblioteki FFmpeg 8.1 (shared) z katalogu "ffmpeg" obok aplikacji.
/// Wołać raz przed jakimkolwiek użyciem ffmpeg.* (Media i Outputs wołają to same).
/// </summary>
public static class FFmpegLoader
{
    private static readonly object Gate = new();
    private static bool _loaded;
    private static string? _error;

    public static string FFmpegDirectory => Path.Combine(AppContext.BaseDirectory, "ffmpeg");

    /// <summary>Zwraca true, gdy biblioteki są załadowane. Przy błędzie <paramref name="error"/> ma czytelny opis.</summary>
    public static bool TryLoad(out string? error)
    {
        lock (Gate)
        {
            if (_loaded) { error = null; return true; }
            if (_error != null) { error = _error; return false; }
            try
            {
                if (!File.Exists(Path.Combine(FFmpegDirectory, "avcodec-62.dll")))
                    throw new FileNotFoundException($"Brak bibliotek FFmpeg w {FFmpegDirectory}");
                ffmpeg.RootPath = FFmpegDirectory;
                var ver = ffmpeg.av_version_info();
                ffmpeg.av_log_set_level(ffmpeg.AV_LOG_WARNING);
                Log.Info("FFmpeg", $"Załadowano FFmpeg {ver} z {FFmpegDirectory}");
                _loaded = true;
                error = null;
                return true;
            }
            catch (Exception ex)
            {
                _error = $"Nie udało się załadować FFmpeg: {ex.Message}";
                Log.Error("FFmpeg", _error, ex);
                error = _error;
                return false;
            }
        }
    }

    public static void EnsureLoaded()
    {
        if (!TryLoad(out var err)) throw new InvalidOperationException(err);
    }
}
