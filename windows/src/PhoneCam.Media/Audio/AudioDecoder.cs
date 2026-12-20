using FFmpeg.AutoGen;
using PhoneCam.Core;
using PhoneCam.Protocol;

namespace PhoneCam.Media.Audio;

/// <summary>
/// Dekoder AAC (FFmpeg, extradata = AudioSpecificConfig) -> float32 przeplecione (swresample)
/// -> odbiorcy <see cref="IDecodedAudioSink"/>. Własny wątek i ograniczona kolejka:
/// przy zatorze wyrzuca najstarsze pakiety (audio nie może narastać opóźnieniem).
/// </summary>
public sealed unsafe class AudioDecoder : IDisposable
{
    private const string Tag = "Audio";
    private const int MaxQueuedPackets = 25; // ~0,5 s przy 48 kHz / 1024 próbki

    private readonly object _gate = new();
    private readonly Queue<(AudioStreamConfig? Config, AudioPacket Packet, bool Reset)> _queue = new();
    private readonly Thread _thread;
    private IDecodedAudioSink[] _sinks = Array.Empty<IDecodedAudioSink>();
    private volatile bool _stop;

    private AVCodecContext* _ctx;
    private AVPacket* _pkt;
    private AVFrame* _frame;
    private SwrContext* _swr;
    private int _swrRate, _swrChannels, _swrFormat;
    private float[] _buffer = new float[4096];
    private long _packets, _dropped, _errors;

    public AudioDecoder()
    {
        FFmpegLoader.EnsureLoaded();
        _thread = new Thread(Run) { IsBackground = true, Name = "PhoneCam.AudioDecode", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public AudioStreamConfig? CurrentConfig { get; private set; }
    public long PacketsTotal => Interlocked.Read(ref _packets);
    public long PacketsDropped => Interlocked.Read(ref _dropped);
    public long DecodeErrors => Interlocked.Read(ref _errors);

    public void AddSink(IDecodedAudioSink sink)
    {
        lock (_gate)
        {
            if (Array.IndexOf(_sinks, sink) < 0) _sinks = _sinks.Append(sink).ToArray();
        }
    }

    public void RemoveSink(IDecodedAudioSink sink)
    {
        lock (_gate) _sinks = _sinks.Where(s => !ReferenceEquals(s, sink)).ToArray();
    }

    /// <summary>Wołane z wątku sieci – nie blokuje.</summary>
    public void OnConfig(AudioStreamConfig config)
    {
        lock (_gate)
        {
            _queue.Enqueue((config, default, false));
            Monitor.Pulse(_gate);
        }
    }

    /// <summary>Wołane z wątku sieci – nie blokuje.</summary>
    public void OnPacket(in AudioPacket packet)
    {
        Interlocked.Increment(ref _packets);
        lock (_gate)
        {
            if (_stop) return;
            int packets = 0;
            foreach (var item in _queue) if (item.Config == null && !item.Reset) packets++;
            if (packets >= MaxQueuedPackets)
            {
                // Usuń najstarszy pakiet (konfiguracje i resety zostają).
                var kept = _queue.ToArray();
                _queue.Clear();
                bool removed = false;
                foreach (var item in kept)
                {
                    if (!removed && item.Config == null && !item.Reset) { removed = true; continue; }
                    _queue.Enqueue(item);
                }
                Interlocked.Increment(ref _dropped);
            }
            _queue.Enqueue((null, packet, false));
            Monitor.Pulse(_gate);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _queue.Clear();
            _queue.Enqueue((null, default, true));
            Monitor.Pulse(_gate);
        }
    }

    private void Run()
    {
        while (!_stop)
        {
            (AudioStreamConfig? Config, AudioPacket Packet, bool Reset) item;
            lock (_gate)
            {
                if (_queue.Count == 0) Monitor.Wait(_gate, 500);
                if (_stop) break;
                if (_queue.Count == 0) continue;
                item = _queue.Dequeue();
            }
            try
            {
                if (item.Reset) { CloseCodec(); CurrentConfig = null; }
                else if (item.Config != null) OpenCodec(item.Config);
                else Decode(item.Packet);
            }
            catch (Exception ex)
            {
                Interlocked.Increment(ref _errors);
                Log.Error(Tag, "Błąd dekodowania audio", ex);
            }
        }
        CloseCodec();
    }

    private void OpenCodec(AudioStreamConfig cfg)
    {
        CloseCodec();
        CurrentConfig = cfg;
        if (!string.Equals(cfg.Codec, "aac", StringComparison.OrdinalIgnoreCase))
        {
            Log.Warn(Tag, $"Nieobsługiwany kodek audio: {cfg.Codec}");
            return;
        }
        var codec = ffmpeg.avcodec_find_decoder(AVCodecID.AV_CODEC_ID_AAC);
        if (codec == null) { Log.Error(Tag, "FFmpeg nie ma dekodera AAC"); return; }
        var ctx = ffmpeg.avcodec_alloc_context3(codec);
        if (cfg.AudioSpecificConfig.Length > 0)
        {
            ctx->extradata = FFmpegUtil.CopyToAvBuffer(cfg.AudioSpecificConfig, out var size);
            ctx->extradata_size = size;
        }
        ctx->sample_rate = cfg.SampleRate;
        ffmpeg.av_channel_layout_default(&ctx->ch_layout, Math.Max(1, cfg.Channels));
        ctx->pkt_timebase = new AVRational { num = 1, den = 1_000_000 };
        int ret = ffmpeg.avcodec_open2(ctx, codec, null);
        if (ret < 0)
        {
            ffmpeg.avcodec_free_context(&ctx);
            Log.Error(Tag, $"Nie udało się otworzyć dekodera AAC: {FFmpegUtil.ErrorText(ret)}");
            return;
        }
        _ctx = ctx;
        _pkt = ffmpeg.av_packet_alloc();
        _frame = ffmpeg.av_frame_alloc();
        Log.Info(Tag, $"Dekoder audio AAC: {cfg.SampleRate} Hz, kanały {cfg.Channels}, {cfg.Bitrate / 1000} kb/s");
    }

    private void Decode(in AudioPacket packet)
    {
        if (_ctx == null || packet.Data.IsEmpty) return;
        int ret = ffmpeg.av_new_packet(_pkt, packet.Data.Length);
        if (ret < 0) return;
        packet.Data.Span.CopyTo(new Span<byte>(_pkt->data, packet.Data.Length));
        _pkt->pts = packet.TimestampUs;
        ret = ffmpeg.avcodec_send_packet(_ctx, _pkt);
        ffmpeg.av_packet_unref(_pkt);
        if (ret < 0 && ret != FFmpegUtil.ErrorEagain)
        {
            if (Interlocked.Increment(ref _errors) % 50 == 1)
                Log.Warn(Tag, $"Błąd dekodowania pakietu AAC: {FFmpegUtil.ErrorText(ret)}");
            return;
        }
        while (ffmpeg.avcodec_receive_frame(_ctx, _frame) >= 0)
        {
            Deliver(_frame);
            ffmpeg.av_frame_unref(_frame);
        }
    }

    private void Deliver(AVFrame* f)
    {
        int channels = f->ch_layout.nb_channels;
        int rate = f->sample_rate;
        if (channels <= 0 || rate <= 0 || f->nb_samples <= 0) return;
        if (_swr == null || _swrRate != rate || _swrChannels != channels || _swrFormat != f->format)
        {
            if (_swr != null) { var s = _swr; ffmpeg.swr_free(&s); _swr = null; }
            SwrContext* swr = null;
            AVChannelLayout outLayout;
            ffmpeg.av_channel_layout_default(&outLayout, channels);
            int r = ffmpeg.swr_alloc_set_opts2(&swr, &outLayout, AVSampleFormat.AV_SAMPLE_FMT_FLT, rate,
                &f->ch_layout, (AVSampleFormat)f->format, rate, 0, null);
            if (r < 0 || ffmpeg.swr_init(swr) < 0)
            {
                ffmpeg.swr_free(&swr);
                Log.Error(Tag, "Nie udało się utworzyć konwertera próbek (swresample)");
                return;
            }
            _swr = swr; _swrRate = rate; _swrChannels = channels; _swrFormat = f->format;
        }

        int maxOut = f->nb_samples + 64;
        if (_buffer.Length < maxOut * channels) _buffer = new float[maxOut * channels];
        int got;
        fixed (float* outBuf = _buffer)
        {
            byte* outPtr = (byte*)outBuf;
            got = ffmpeg.swr_convert(_swr, &outPtr, maxOut, f->extended_data, f->nb_samples);
        }
        if (got <= 0) return;

        long ts = f->pts != ffmpeg.AV_NOPTS_VALUE ? f->pts : f->best_effort_timestamp;
        var span = new ReadOnlySpan<float>(_buffer, 0, got * channels);
        foreach (var sink in Volatile.Read(ref _sinks))
        {
            try { sink.OnAudioSamples(span, channels, rate, ts); }
            catch (Exception ex) { Log.Warn(Tag, $"Odbiorca audio {sink.GetType().Name} zgłosił wyjątek", ex); }
        }
    }

    private void CloseCodec()
    {
        if (_ctx != null) { var c = _ctx; ffmpeg.avcodec_free_context(&c); _ctx = null; }
        if (_pkt != null) { var p = _pkt; ffmpeg.av_packet_free(&p); _pkt = null; }
        if (_frame != null) { var f = _frame; ffmpeg.av_frame_free(&f); _frame = null; }
        if (_swr != null) { var s = _swr; ffmpeg.swr_free(&s); _swr = null; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stop) return;
            _stop = true;
            _queue.Clear();
            Monitor.PulseAll(_gate);
        }
        if (!_thread.Join(3000)) Log.Warn(Tag, "Wątek dekodera audio nie zakończył się w 3 s");
    }
}
