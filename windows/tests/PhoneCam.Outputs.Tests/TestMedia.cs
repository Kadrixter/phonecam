using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Outputs.Common;
using PhoneCam.Protocol;

namespace PhoneCam.Outputs.Tests;

/// <summary>Zakodowany strumień testowy w formacie, jaki wysyła telefon (CSD osobno, AU Annex-B).</summary>
public sealed record EncodedStream(string EncoderName, VideoCodec Codec, int Width, int Height, int Fps, byte[] Csd,
    IReadOnlyList<(byte[] Data, bool IsKey, long TimestampUs)> Frames)
{
    public VideoStreamConfig Config(int configId = 1) => new(configId, Codec, Width, Height, Fps, 1_000_000, false,
        "sdr", "bt709", "limited", 0, false, Csd);
}

public static unsafe class TestMedia
{
    /// <summary>Znany poprawny SPS/PPS H.264 Baseline 3.0 (częsty przykład z sprop-parameter-sets).</summary>
    public static readonly byte[] KnownSps = Convert.FromBase64String("Z0IAHpWoKA9k");
    public static readonly byte[] KnownPps = Convert.FromBase64String("aM48gA==");

    public static byte[] KnownCsd => Concat(new byte[] { 0, 0, 0, 1 }, KnownSps, new byte[] { 0, 0, 0, 1 }, KnownPps);

    /// <summary>AudioSpecificConfig AAC-LC 48 kHz mono.</summary>
    public static readonly byte[] AscLc48kMono = { 0x11, 0x88 };

    public static byte[] Concat(params byte[][] parts)
    {
        var res = new byte[parts.Sum(p => p.Length)];
        int pos = 0;
        foreach (var p in parts) { p.CopyTo(res, pos); pos += p.Length; }
        return res;
    }

    /// <summary>Sztuczny access unit: start code + nagłówek NAL + losowe bajty (bez sekwencji 00 00 0x).</summary>
    public static byte[] FakeNal(byte header, int payloadLength, int seed)
    {
        var rnd = new Random(seed);
        var nal = new byte[4 + 1 + payloadLength];
        nal[3] = 1;
        nal[4] = header;
        for (int i = 5; i < nal.Length; i++) nal[i] = (byte)rnd.Next(1, 256);
        return nal;
    }

    private static readonly object Gate = new();
    private static EncodedStream? _h264;
    private static bool _h264Tried;

    /// <summary>
    /// Prawdziwy strumień H.264 z enkodera dostępnego w buildzie FFmpeg (h264_mf albo sprzętowe).
    /// Null, gdy żaden enkoder nie działa na tej maszynie.
    /// </summary>
    public static EncodedStream? H264Stream()
    {
        lock (Gate)
        {
            if (_h264Tried) return _h264;
            _h264Tried = true;
            FFmpegLoader.EnsureLoaded();
            foreach (var name in new[] { "h264_mf", "h264_nvenc", "h264_qsv", "h264_amf" })
            {
                try
                {
                    _h264 = Encode(name, 320, 240, 30, 45);
                    if (_h264 != null) break;
                }
                catch (Exception)
                {
                    _h264 = null;
                }
            }
            return _h264;
        }
    }

    private static EncodedStream? Encode(string encoderName, int w, int h, int fps, int frameCount)
    {
        var codec = ffmpeg.avcodec_find_encoder_by_name(encoderName);
        if (codec == null) return null;
        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        AVFrame* frame = null;
        AVPacket* pkt = null;
        try
        {
            ctx->width = w;
            ctx->height = h;
            ctx->time_base = new AVRational { num = 1, den = fps };
            ctx->framerate = new AVRational { num = fps, den = 1 };
            ctx->pix_fmt = AVPixelFormat.AV_PIX_FMT_NV12;
            ctx->bit_rate = 800_000;
            ctx->gop_size = 15;
            ctx->max_b_frames = 0;
            if (ffmpeg.avcodec_open2(ctx, codec, null) < 0) return null;

            frame = ffmpeg.av_frame_alloc();
            frame->width = w;
            frame->height = h;
            frame->format = (int)AVPixelFormat.AV_PIX_FMT_NV12;
            if (ffmpeg.av_frame_get_buffer(frame, 0) < 0) return null;
            pkt = ffmpeg.av_packet_alloc();

            var raw = new List<(byte[] Data, bool Key)>();
            for (int i = 0; i <= frameCount; i++)
            {
                AVFrame* toSend = null;
                if (i < frameCount)
                {
                    ffmpeg.av_frame_make_writable(frame);
                    for (int y = 0; y < h; y++)
                    {
                        byte* row = frame->data[0] + y * frame->linesize[0];
                        for (int x = 0; x < w; x++) row[x] = (byte)((x + y + i * 4) & 0xFF);
                    }
                    for (int y = 0; y < h / 2; y++)
                    {
                        byte* row = frame->data[1] + y * frame->linesize[1];
                        for (int x = 0; x < w; x += 2) { row[x] = (byte)(128 + i); row[x + 1] = (byte)(128 - y); }
                    }
                    frame->pts = i;
                    frame->pict_type = i % 15 == 0 ? AVPictureType.AV_PICTURE_TYPE_I : AVPictureType.AV_PICTURE_TYPE_NONE;
                    toSend = frame;
                }
                if (ffmpeg.avcodec_send_frame(ctx, toSend) < 0) return null;
                while (ffmpeg.avcodec_receive_packet(ctx, pkt) >= 0)
                {
                    var data = new Span<byte>(pkt->data, pkt->size).ToArray();
                    raw.Add((data, (pkt->flags & ffmpeg.AV_PKT_FLAG_KEY) != 0));
                    ffmpeg.av_packet_unref(pkt);
                }
            }
            if (raw.Count < frameCount / 2) return null;

            // Jak telefon: CSD (SPS/PPS) osobno, w AU bez zestawów parametrów.
            var csdParts = new List<byte[]>();
            if (ctx->extradata != null && ctx->extradata_size > 0)
                csdParts.AddRange(NalTools.ExtractNals(new ReadOnlySpan<byte>(ctx->extradata, ctx->extradata_size)));
            var frames = new List<(byte[], bool, long)>();
            long ts = 5_000_000_000; // dowolny zegar telefonu
            foreach (var (data, key) in raw)
            {
                var kept = new List<byte[]>();
                foreach (var nal in NalTools.ExtractNals(data))
                {
                    if (NalTools.IsParameterSet(VideoCodec.H264, nal[0]))
                    {
                        if (!csdParts.Any(p => p.AsSpan().SequenceEqual(nal))) csdParts.Add(nal);
                    }
                    else kept.Add(nal);
                }
                var au = Concat(kept.SelectMany(n => new[] { new byte[] { 0, 0, 0, 1 }, n }).ToArray());
                frames.Add((au, key, ts));
                ts += 1_000_000 / fps;
            }
            csdParts = csdParts.Where(p => NalTools.H264Type(p[0]) is 7 or 8).ToList();
            if (!csdParts.Any(p => NalTools.H264Type(p[0]) == 7) || !frames[0].Item2) return null;
            var csd = Concat(csdParts.SelectMany(n => new[] { new byte[] { 0, 0, 0, 1 }, n }).ToArray());
            return new EncodedStream(encoderName, VideoCodec.H264, w, h, fps, csd, frames);
        }
        finally
        {
            if (pkt != null) ffmpeg.av_packet_free(&pkt);
            if (frame != null) ffmpeg.av_frame_free(&frame);
            ffmpeg.avcodec_free_context(&ctx);
        }
    }

    /// <summary>Czyta plik/URL przez libavformat i zwraca opis strumieni: (typ, kodek, szer., wys.).</summary>
    public static List<(AVMediaType Type, AVCodecID Codec, int Width, int Height, int SampleRate)> Probe(string url,
        Dictionary<string, string>? options = null, int timeoutMs = 10_000)
    {
        FFmpegLoader.EnsureLoaded();
        AVFormatContext* fmt = ffmpeg.avformat_alloc_context();
        long deadline = Environment.TickCount64 + timeoutMs;
        AVIOInterruptCB_callback cb = _ => Environment.TickCount64 > deadline ? 1 : 0;
        fmt->interrupt_callback = new AVIOInterruptCB { callback = cb, opaque = null };
        AVDictionary* opts = null;
        if (options != null) foreach (var kv in options) ffmpeg.av_dict_set(&opts, kv.Key, kv.Value, 0);
        int ret = ffmpeg.avformat_open_input(&fmt, url, null, &opts);
        ffmpeg.av_dict_free(&opts);
        if (ret < 0) throw new InvalidOperationException($"avformat_open_input({url}) = {ret}");
        try
        {
            ret = ffmpeg.avformat_find_stream_info(fmt, null);
            if (ret < 0) throw new InvalidOperationException($"avformat_find_stream_info = {ret}");
            var res = new List<(AVMediaType, AVCodecID, int, int, int)>();
            for (int i = 0; i < fmt->nb_streams; i++)
            {
                var par = fmt->streams[i]->codecpar;
                res.Add((par->codec_type, par->codec_id, par->width, par->height, par->sample_rate));
            }
            GC.KeepAlive(cb);
            return res;
        }
        finally
        {
            ffmpeg.avformat_close_input(&fmt);
        }
    }
}
