using System.Collections.Concurrent;
using PhoneCam.Protocol;

namespace PhoneCam.Core.Tests.Fakes;

/// <summary>Katalog tymczasowy usuwany po teście.</summary>
public sealed class TempDir : IDisposable
{
    public TempDir()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "phonecam-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string File(string name) => System.IO.Path.Combine(Path, name);

    public void Dispose()
    {
        try { Directory.Delete(Path, true); } catch { /* pliki mogą być chwilowo zablokowane */ }
    }
}

/// <summary>Odbiorca mediów zapisujący wszystko, co dostał.</summary>
public sealed class RecordingSink : IMediaPacketSink
{
    public ConcurrentQueue<VideoStreamConfig> Configs { get; } = new();
    public ConcurrentQueue<VideoPacket> Packets { get; } = new();
    public ConcurrentQueue<AudioStreamConfig> AudioConfigs { get; } = new();
    public int Resets;

    public void OnVideoConfig(VideoStreamConfig config) => Configs.Enqueue(config);
    public void OnVideoPacket(in VideoPacket packet) => Packets.Enqueue(packet);
    public void OnAudioConfig(AudioStreamConfig config) => AudioConfigs.Enqueue(config);
    public void OnAudioPacket(in AudioPacket packet) { }
    public void OnStreamReset() => Interlocked.Increment(ref Resets);
}

/// <summary>Odbiorca, który zawsze rzuca wyjątek.</summary>
public sealed class ThrowingSink : IMediaPacketSink
{
    public void OnVideoConfig(VideoStreamConfig config) => throw new InvalidOperationException("test");
    public void OnVideoPacket(in VideoPacket packet) => throw new InvalidOperationException("test");
    public void OnAudioConfig(AudioStreamConfig config) => throw new InvalidOperationException("test");
    public void OnAudioPacket(in AudioPacket packet) => throw new InvalidOperationException("test");
    public void OnStreamReset() => throw new InvalidOperationException("test");
}

public static class Wait
{
    public static async Task UntilAsync(Func<bool> condition, TimeSpan? timeout = null, string? what = null)
    {
        var until = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (!condition())
        {
            if (DateTime.UtcNow > until) throw new TimeoutException($"Nie doczekano się: {what ?? "warunku"}");
            await Task.Delay(20);
        }
    }
}
