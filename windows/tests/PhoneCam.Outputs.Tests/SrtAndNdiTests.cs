using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using FFmpeg.AutoGen;
using PhoneCam.Outputs.Common;
using PhoneCam.Outputs.Ndi;
using PhoneCam.Outputs.Srt;
using PhoneCam.Protocol;
using Xunit;

namespace PhoneCam.Outputs.Tests;

public class SrtTests
{
    private static readonly AudioStreamConfig Audio = new("aac", 48000, 1, 64000, TestMedia.AscLc48kMono);

    /// <summary>Minimalna poprawna ramka AAC-LC mono (cisza): SCE + ICS bez danych spektralnych.</summary>
    private static readonly byte[] SilentAacFrame = { 0x00, 0xC8, 0x00, 0x80, 0x23, 0x80 };

    private static void FeedStream(SrtOutput output, EncodedStream stream, bool withAudio, int loops, bool realtime, Func<bool>? stop = null)
    {
        var cfg = stream.Config();
        output.OnVideoConfig(cfg);
        if (withAudio) output.OnAudioConfig(Audio);
        for (int loop = 0; loop < loops && !(stop?.Invoke() ?? false); loop++)
        {
            foreach (var (data, key, ts) in stream.Frames)
            {
                long t = ts + loop * stream.Frames.Count * (1_000_000L / stream.Fps);
                output.OnVideoPacket(new VideoPacket(t, key, data, 0, cfg.ConfigId));
                if (withAudio) output.OnAudioPacket(new AudioPacket(t + 1000, SilentAacFrame, 0));
                if (realtime) Thread.Sleep(1000 / stream.Fps);
            }
        }
    }

    private static void WaitFor(Func<bool> cond, int timeoutMs, string what)
    {
        var until = Environment.TickCount64 + timeoutMs;
        while (!cond())
        {
            if (Environment.TickCount64 > until) throw new TimeoutException(what);
            Thread.Sleep(20);
        }
    }

    [Fact]
    public void MuxToFile_ProducesValidTransportStream()
    {
        var stream = TestMedia.H264Stream();
        Assert.True(stream != null, "Brak działającego enkodera H.264 w FFmpeg (h264_mf)");
        var path = Path.Combine(Path.GetTempPath(), $"phonecam-srt-test-{Guid.NewGuid():N}.ts");
        try
        {
            using var output = new SrtOutput();
            Assert.True(output.StartRaw("file:" + path.Replace('\\', '/'), new Dictionary<string, string>(), includeAudio: true), output.Status);
            WaitFor(() => output.ClientCount == 1, 5000, "plik nie został otwarty");
            FeedStream(output, stream!, withAudio: true, loops: 2, realtime: false);
            WaitFor(() => output.TotalBytesSent > 10_000, 5000, "nic nie zapisano");
            Thread.Sleep(300);
            output.Stop();

            var info = TestMedia.Probe(path.Replace('\\', '/'));
            var v = info.Single(s => s.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
            Assert.Equal(AVCodecID.AV_CODEC_ID_H264, v.Codec);
            Assert.Equal(stream!.Width, v.Width);
            Assert.Equal(stream.Height, v.Height);
            var a = info.Single(s => s.Type == AVMediaType.AVMEDIA_TYPE_AUDIO);
            Assert.Equal(AVCodecID.AV_CODEC_ID_AAC, a.Codec);
            Assert.Equal(48000, a.SampleRate);
        }
        finally
        {
            try { File.Delete(path); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Listener_LoopbackReceiverSeesH264()
    {
        var stream = TestMedia.H264Stream();
        Assert.True(stream != null, "Brak działającego enkodera H.264 w FFmpeg (h264_mf)");
        int port = FreeUdpPort();
        using var output = new SrtOutput();
        Assert.True(output.Start(new SrtOutputOptions
        {
            Mode = SrtMode.Listener, Host = "127.0.0.1", Port = port, LatencyMs = 60,
            Passphrase = "tajne-haslo-123", KeyLength = 16, IncludeAudio = true,
        }), output.Status);
        Assert.True(output.IsRunning);

        bool stop = false;
        var feeder = Task.Run(() =>
        {
            // Dane płyną dopiero po połączeniu odbiorcy (wcześniej sink je pomija).
            while (!stop)
            {
                if (output.ClientCount == 0) { Thread.Sleep(20); continue; }
                FeedStream(output, stream!, withAudio: true, loops: 1000, realtime: true, stop: () => stop);
            }
        });
        try
        {
            var info = await Task.Run(() => TestMedia.Probe($"srt://127.0.0.1:{port}",
                new Dictionary<string, string>
                {
                    ["mode"] = "caller", ["passphrase"] = "tajne-haslo-123", ["pbkeylen"] = "16", ["latency"] = "60000",
                }, 20_000));
            var v = info.Single(s => s.Type == AVMediaType.AVMEDIA_TYPE_VIDEO);
            Assert.Equal(AVCodecID.AV_CODEC_ID_H264, v.Codec);
            Assert.Equal(stream!.Width, v.Width);
            Assert.Equal(stream.Height, v.Height);
            Assert.Contains(info, s => s.Type == AVMediaType.AVMEDIA_TYPE_AUDIO && s.Codec == AVCodecID.AV_CODEC_ID_AAC);
            Assert.True(output.TotalBytesSent > 0);

            // Po rozłączeniu odbiorcy listener wraca do nasłuchu.
            WaitFor(() => output.ClientCount == 0, 10_000, "nie wykryto rozłączenia odbiorcy");
            Assert.True(output.IsRunning);
        }
        finally
        {
            stop = true;
            await feeder;
            output.Stop();
        }
        Assert.False(output.IsRunning);
        Assert.Equal(OutputState.Stopped, output.State);
    }

    [Fact]
    public void Stop_InterruptsWaitingListener()
    {
        using var output = new SrtOutput();
        Assert.True(output.Start(new SrtOutputOptions { Mode = SrtMode.Listener, Host = "127.0.0.1", Port = FreeUdpPort() }), output.Status);
        Thread.Sleep(300);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        output.Stop();
        Assert.True(sw.ElapsedMilliseconds < 3000, $"Stop trwał {sw.ElapsedMilliseconds} ms");
        Assert.False(output.IsRunning);
    }

    [Fact]
    public void Options_Validation()
    {
        Assert.Null(new SrtOutputOptions().Validate());
        Assert.NotNull(new SrtOutputOptions { Passphrase = "krotkie" }.Validate());
        Assert.NotNull(new SrtOutputOptions { Passphrase = new string('x', 80) }.Validate());
        Assert.NotNull(new SrtOutputOptions { Passphrase = "dlugie-haslo-ok", KeyLength = 20 }.Validate());
        Assert.NotNull(new SrtOutputOptions { Mode = SrtMode.Caller, Host = "" }.Validate());
        Assert.Null(new SrtOutputOptions { Mode = SrtMode.Caller, Host = "10.0.0.5", StreamId = "abc" }.Validate());
        var o = new SrtOutputOptions { LatencyMs = 250, Passphrase = "dlugie-haslo-ok", KeyLength = 32 }.BuildAvOptions();
        Assert.Equal("250000", o["latency"]);
        Assert.Equal("32", o["pbkeylen"]);
        Assert.Equal("listener", o["mode"]);
    }

    [Fact]
    public void Sink_NeverThrows_WhenStoppedOrGarbage()
    {
        using var output = new SrtOutput();
        output.OnVideoPacket(new VideoPacket(1, true, new byte[] { 1, 2, 3 }, 0, 99));
        output.OnAudioPacket(new AudioPacket(1, new byte[] { 1 }, 0));
        output.OnStreamReset();
        Assert.False(output.IsRunning);
    }

    private static int FreeUdpPort()
    {
        using var s = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)s.Client.LocalEndPoint!).Port;
    }
}

public class NdiTests
{
    [Fact]
    public void MissingRuntime_GivesReadableStatus_NotException()
    {
        var missing = Path.Combine(Path.GetTempPath(), "brak-ndi-" + Guid.NewGuid().ToString("N"), "Processing.NDI.Lib.x64.dll");
        using var ndi = new NdiOutput(() => (NdiRuntime.TryLoad(new[] { missing }, out var e), e));
        Assert.False(ndi.IsRuntimeAvailable);
        Assert.Contains(NdiOutput.RuntimeDownloadUrl, ndi.RuntimeError);
        Assert.False(ndi.Start(new NdiOutputOptions()));
        Assert.Equal(OutputState.Error, ndi.State);
        Assert.Contains("NDI", ndi.Status);
        Assert.Contains("https://ndi.video/tools/", ndi.Status);
        Assert.False(ndi.IsRunning);
        // Sinki nie mogą rzucać, nawet gdy wyjście nie działa.
        ndi.OnDecodedFrame(new DecodedFrame { Width = 4, Height = 4, StrideY = 4, StrideUV = 4, Buffer = new byte[24], OffsetUV = 16 });
        ndi.OnAudioSamples(new float[] { 0.1f, 0.2f }, 2, 48000, 0);
        ndi.Stop();
        Assert.Equal(OutputState.Stopped, ndi.State);
    }

    [Fact]
    public void Attribution_IsDefined()
    {
        Assert.Equal("NDI® is a registered trademark of Vizrt NDI AB.", NdiOutput.Attribution);
        Assert.Equal("https://ndi.video/tools/", NdiOutput.RuntimeDownloadUrl);
    }

    [Fact]
    public void InteropStructs_MatchSdkLayout()
    {
        Assert.Equal(24, Marshal.SizeOf<NDIlib_send_create_t>());
        Assert.Equal(72, Marshal.SizeOf<NDIlib_video_frame_v2_t>());
        Assert.Equal(56, Marshal.SizeOf<NDIlib_audio_frame_v2_t>());
        Assert.Equal(64, Marshal.SizeOf<NDIlib_audio_frame_v3_t>());
        Assert.Equal(32, Marshal.OffsetOf<NDIlib_video_frame_v2_t>(nameof(NDIlib_video_frame_v2_t.timecode)).ToInt32());
        Assert.Equal(40, Marshal.OffsetOf<NDIlib_video_frame_v2_t>(nameof(NDIlib_video_frame_v2_t.p_data)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<NDIlib_video_frame_v2_t>(nameof(NDIlib_video_frame_v2_t.line_stride_in_bytes)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<NDIlib_audio_frame_v2_t>(nameof(NDIlib_audio_frame_v2_t.timecode)).ToInt32());
        Assert.Equal(0x3231564E, NdiConstants.FourCCVideoNV12); // 'N','V','1','2'
        Assert.Equal(0x70544C46, NdiConstants.FourCCAudioFLTP); // 'F','L','T','p'
    }

    [Fact]
    public void RealRuntime_WhenInstalled_CreatesSource()
    {
        using var ndi = new NdiOutput();
        if (!ndi.IsRuntimeAvailable) return; // NDI Runtime nie jest zainstalowany na tej maszynie
        Assert.True(ndi.Start(new NdiOutputOptions { SourceName = "PhoneCam test" }), ndi.Status);
        var frame = new DecodedFrame { Width = 64, Height = 32, StrideY = 64, StrideUV = 64, Buffer = new byte[64 * 48], OffsetUV = 64 * 32 };
        for (int i = 0; i < 5; i++) { ndi.OnDecodedFrame(frame); Thread.Sleep(20); }
        ndi.OnAudioSamples(new float[960], 2, 48000, 0);
        Thread.Sleep(1200);
        Assert.True(ndi.TotalBytesSent > 0);
        ndi.Stop();
    }
}
