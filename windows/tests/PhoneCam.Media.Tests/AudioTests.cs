using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Media.Audio;
using PhoneCam.Protocol;
using Xunit;
using Xunit.Abstractions;

namespace PhoneCam.Media.Tests;

public unsafe class AudioTests
{
    private readonly ITestOutputHelper _out;
    public AudioTests(ITestOutputHelper output) => _out = output;

    private sealed class SampleSink : IDecodedAudioSink
    {
        public readonly List<float> Samples = new();
        public int Channels, Rate, Calls;
        public long FirstTs = -1;

        public void OnAudioSamples(ReadOnlySpan<float> interleaved, int channels, int sampleRate, long timestampUs)
        {
            lock (Samples)
            {
                Samples.AddRange(interleaved.ToArray());
                Channels = channels; Rate = sampleRate; Calls++;
                if (FirstTs < 0) FirstTs = timestampUs;
            }
        }
    }

    /// <summary>Koduje sinus 1 kHz enkoderem AAC FFmpeg (surowe ramki, bez ADTS – jak telefon).</summary>
    private static (byte[] Asc, List<byte[]> Frames) EncodeSine(int rate, int channels, int frames)
    {
        FFmpegLoader.EnsureLoaded();
        var codec = ffmpeg.avcodec_find_encoder(AVCodecID.AV_CODEC_ID_AAC);
        Assert.True(codec != null);
        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        ctx->sample_rate = rate;
        ffmpeg.av_channel_layout_default(&ctx->ch_layout, channels);
        ctx->sample_fmt = AVSampleFormat.AV_SAMPLE_FMT_FLTP;
        ctx->bit_rate = 128_000;
        ctx->time_base = new AVRational { num = 1, den = rate };
        ctx->flags |= ffmpeg.AV_CODEC_FLAG_GLOBAL_HEADER;
        Assert.True(ffmpeg.avcodec_open2(ctx, codec, null) >= 0);
        var asc = new ReadOnlySpan<byte>(ctx->extradata, ctx->extradata_size).ToArray();
        var frame = ffmpeg.av_frame_alloc();
        frame->nb_samples = ctx->frame_size;
        frame->format = (int)ctx->sample_fmt;
        ffmpeg.av_channel_layout_copy(&frame->ch_layout, &ctx->ch_layout);
        frame->sample_rate = rate;
        ffmpeg.av_frame_get_buffer(frame, 0);
        var pkt = ffmpeg.av_packet_alloc();
        var list = new List<byte[]>();
        long n = 0;
        for (int i = 0; i < frames + 2; i++)
        {
            ffmpeg.av_frame_make_writable(frame);
            for (int c = 0; c < channels; c++)
            {
                float* d = (float*)frame->extended_data[c];
                for (int s = 0; s < frame->nb_samples; s++) d[s] = 0.5f * MathF.Sin(2 * MathF.PI * 1000 * (n + s) / rate);
            }
            frame->pts = n;
            n += frame->nb_samples;
            ffmpeg.avcodec_send_frame(ctx, frame);
            while (ffmpeg.avcodec_receive_packet(ctx, pkt) >= 0)
            {
                list.Add(new ReadOnlySpan<byte>(pkt->data, pkt->size).ToArray());
                ffmpeg.av_packet_unref(pkt);
            }
        }
        ffmpeg.av_packet_free(&pkt);
        ffmpeg.av_frame_free(&frame);
        ffmpeg.avcodec_free_context(&ctx);
        return (asc, list);
    }

    [Theory]
    [InlineData(48000, 1)]
    [InlineData(44100, 2)]
    public void Aac_is_decoded_to_interleaved_float(int rate, int channels)
    {
        var (asc, frames) = EncodeSine(rate, channels, 40);
        using var dec = new AudioDecoder();
        var sink = new SampleSink();
        dec.AddSink(sink);
        dec.OnConfig(new AudioStreamConfig("aac", rate, channels, 128_000, asc));
        long ts = 5_000_000;
        foreach (var f in frames)
        {
            dec.OnPacket(new AudioPacket(ts, f, PcClock.NowUs));
            ts += 1024L * 1_000_000 / rate;
            Thread.Sleep(1);
        }
        var until = Environment.TickCount64 + 3000;
        while (Environment.TickCount64 < until) { lock (sink.Samples) if (sink.Samples.Count >= 30 * 1024 * channels) break; Thread.Sleep(10); }

        lock (sink.Samples)
        {
            _out.WriteLine($"Próbek: {sink.Samples.Count}, wywołań {sink.Calls}, {sink.Rate} Hz x{sink.Channels}, pierwszy ts {sink.FirstTs}");
            Assert.Equal(channels, sink.Channels);
            Assert.Equal(rate, sink.Rate);
            Assert.Equal(5_000_000, sink.FirstTs);
            Assert.True(sink.Samples.Count >= 30 * 1024 * channels);
            // Pomijamy rozbieg kodeka; amplituda ~0,5 i częstotliwość ~1 kHz (przejścia przez zero).
            var mono = sink.Samples.Skip(4096 * channels).Where((_, i) => i % channels == 0).Take(rate / 2).ToArray();
            float peak = mono.Max(MathF.Abs);
            Assert.InRange(peak, 0.4f, 0.6f);
            int crossings = 0;
            for (int i = 1; i < mono.Length; i++) if (mono[i - 1] < 0 && mono[i] >= 0) crossings++;
            Assert.InRange(crossings, 480, 520); // 0,5 s * 1000 Hz
        }
    }

    [Fact]
    public void Monitor_lists_devices_and_plays_without_errors()
    {
        var devices = AudioMonitor.GetOutputDevices();
        foreach (var d in devices) _out.WriteLine(d.ToString());
        using var monitor = new AudioMonitor { Enabled = true, Volume = 0.05f };
        string? error = null;
        monitor.Error += e => error = e;
        var buf = new float[480 * 2];
        // 1 s audio podane w 50 ms paczkach co 10 ms – bufor rośnie, musi zostać przycięty do ~80 ms.
        for (int i = 0; i < 20; i++)
        {
            for (int s = 0; s < buf.Length / 2 * 5 / 5; s++) buf[2 * s] = buf[2 * s + 1] = 0.1f * MathF.Sin(s * 0.1f);
            for (int k = 0; k < 5; k++) monitor.OnAudioSamples(buf, 2, 48000, i * 50_000);
            Thread.Sleep(10);
        }
        if (devices.Count == 0) { _out.WriteLine("Brak urządzeń audio – sprawdzono tylko brak wyjątków"); return; }
        Assert.Null(error);
        Assert.True(monitor.TrimCount > 0, "Bufor nie został przycięty mimo narastania opóźnienia");
        Assert.True(monitor.BufferedMs <= AudioMonitor.MaxBufferedMs + 20, $"Zbuforowano {monitor.BufferedMs} ms");
        monitor.Enabled = false;
        Assert.Equal(0, monitor.BufferedMs);
    }
}
