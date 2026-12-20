package pl.kadrixter.phonecam.media

import android.media.MediaCodec
import android.media.MediaCodecInfo
import android.media.MediaFormat
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.HandlerThread
import android.view.Surface
import pl.kadrixter.phonecam.net.Packet
import pl.kadrixter.phonecam.protocol.AnnexB
import pl.kadrixter.phonecam.protocol.ProtocolJson
import pl.kadrixter.phonecam.protocol.VideoConfigInfo
import pl.kadrixter.phonecam.protocol.VideoFrameCodec
import pl.kadrixter.phonecam.protocol.VideoFrameType
import pl.kadrixter.phonecam.util.AppLog
import pl.kadrixter.phonecam.util.SafeHandler
import java.util.concurrent.atomic.AtomicLong

/** Konfiguracja enkodera (wymiary już po obrocie). */
data class EncoderConfig(
    val codec: String,
    val width: Int,
    val height: Int,
    val fps: Int,
    val bitrate: Int,
    val keyframeInterval: Float,
    val hdr: Boolean,
    val configId: Int,
    /** Transformacja do zrobienia po stronie PC (tylko HDR, PROTOCOL.md 3.2). */
    val pcRotation: Int,
    val pcMirror: Boolean,
)

/**
 * Sprzętowy enkoder H.264/H.265 z wejściem Surface (MediaCodec, tryb asynchroniczny na
 * własnym wątku). Wyjście w Annex-B: najpierw VIDEO_CONFIG z CSD, potem VIDEO_KEY/VIDEO_FRAME.
 */
class VideoEncoder(
    private val cfg: EncoderConfig,
    private val sink: (Packet) -> Unit,
    private val onError: (Exception) -> Unit,
) {
    private val tag = "Encoder"
    private val thread = HandlerThread("encoder").apply { start() }
    private val handler = SafeHandler(thread.looper, "Encoder")
    private val codec: MediaCodec
    val inputSurface: Surface
    val encoderName: String
    private val hevc = cfg.codec == "h265"
    @Volatile private var csd: ByteArray? = null
    @Volatile private var configSent = false
    @Volatile private var released = false
    @Volatile var currentBitrate: Int = cfg.bitrate
        private set
    /** Licznik klatek wyjściowych – do sprawdzania, czy strumień żyje (np. po wygaszeniu ekranu). */
    val framesOut = AtomicLong()

    // Musi być zainicjalizowane przed blokiem init (setCallback).
    private val callback = object : MediaCodec.Callback() {
        override fun onInputBufferAvailable(codec: MediaCodec, index: Int) {
            // Wejście przez Surface – bufory wejściowe nie są używane.
        }

        override fun onOutputBufferAvailable(codec: MediaCodec, index: Int, info: MediaCodec.BufferInfo) {
            if (released) return
            try {
                val buf = codec.getOutputBuffer(index)
                if (buf != null && info.size > 0) {
                    buf.position(info.offset)
                    buf.limit(info.offset + info.size)
                    val data = ByteArray(info.size)
                    buf.get(data)
                    if (info.flags and MediaCodec.BUFFER_FLAG_CODEC_CONFIG != 0) {
                        csd = data
                    } else {
                        handleFrame(data, info)
                    }
                }
                codec.releaseOutputBuffer(index, false)
            } catch (e: Exception) {
                if (!released) AppLog.w(tag, "Bufor wyjściowy: ${e.message}")
            }
        }

        override fun onError(codec: MediaCodec, e: MediaCodec.CodecException) {
            if (released) return
            AppLog.e(tag, "Błąd enkodera (transient=${e.isTransient}, recoverable=${e.isRecoverable})", e)
            if (!e.isTransient) onError(e)
        }

        override fun onOutputFormatChanged(codec: MediaCodec, format: MediaFormat) {
            if (csd == null) {
                val parts = listOfNotNull(format.getByteBuffer("csd-0"), format.getByteBuffer("csd-1"), format.getByteBuffer("csd-2"))
                if (parts.isNotEmpty()) {
                    csd = parts.fold(ByteArray(0)) { acc, b ->
                        val a = ByteArray(b.remaining())
                        b.duplicate().get(a)
                        acc + a
                    }
                }
            }
        }
    }

    init {
        val choice = CodecCatalog.choose(cfg.codec, cfg.width, cfg.height, cfg.fps, cfg.hdr)
            ?: throw IllegalStateException("Brak enkodera ${cfg.codec} dla ${cfg.width}x${cfg.height}")
        encoderName = choice.name
        val c = MediaCodec.createByCodecName(choice.name)
        try {
            c.setCallback(callback, handler)
            try {
                c.configure(buildFormat(choice, full = true), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            } catch (e: Exception) {
                // Część enkoderów odrzuca opcje niskiego opóźnienia – próbujemy wersji minimalnej.
                AppLog.w(tag, "Konfiguracja pełna odrzucona (${e.message}) – próbuję minimalnej")
                c.reset()
                c.setCallback(callback, handler)
                c.configure(buildFormat(choice, full = false), null, null, MediaCodec.CONFIGURE_FLAG_ENCODE)
            }
            inputSurface = c.createInputSurface()
            codec = c
        } catch (e: Exception) {
            c.release()
            thread.quitSafely()
            throw e
        }
        AppLog.i(tag, "Enkoder ${choice.name} (hw=${choice.hw}) ${cfg.codec} ${cfg.width}x${cfg.height}@${cfg.fps} ${cfg.bitrate / 1000} kb/s hdr=${cfg.hdr}")
    }

    private fun buildFormat(choice: EncoderChoice, full: Boolean): MediaFormat {
        val f = MediaFormat.createVideoFormat(choice.mime, cfg.width, cfg.height)
        f.setInteger(MediaFormat.KEY_COLOR_FORMAT, MediaCodecInfo.CodecCapabilities.COLOR_FormatSurface)
        f.setInteger(MediaFormat.KEY_BIT_RATE, cfg.bitrate)
        f.setInteger(MediaFormat.KEY_FRAME_RATE, cfg.fps)
        f.setFloat(MediaFormat.KEY_I_FRAME_INTERVAL, cfg.keyframeInterval)
        f.setInteger(
            MediaFormat.KEY_BITRATE_MODE,
            if (choice.supportsCbr) MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR else MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_VBR,
        )
        if (cfg.hdr) {
            f.setInteger(MediaFormat.KEY_PROFILE, MediaCodecInfo.CodecProfileLevel.HEVCProfileMain10)
            f.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT2020)
            f.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_HLG)
            f.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
        } else if (full) {
            f.setInteger(MediaFormat.KEY_COLOR_STANDARD, MediaFormat.COLOR_STANDARD_BT709)
            f.setInteger(MediaFormat.KEY_COLOR_TRANSFER, MediaFormat.COLOR_TRANSFER_SDR_VIDEO)
            f.setInteger(MediaFormat.KEY_COLOR_RANGE, MediaFormat.COLOR_RANGE_LIMITED)
        }
        if (full) {
            f.setInteger(MediaFormat.KEY_PRIORITY, 0) // czas rzeczywisty
            f.setInteger(MediaFormat.KEY_OPERATING_RATE, cfg.fps)
            if (Build.VERSION.SDK_INT >= 29) {
                f.setInteger(MediaFormat.KEY_MAX_B_FRAMES, 0)
                f.setInteger(MediaFormat.KEY_PREPEND_HEADER_TO_SYNC_FRAMES, 1)
            }
            if (Build.VERSION.SDK_INT >= 30 && choice.supportsLowLatency) {
                f.setInteger(MediaFormat.KEY_LOW_LATENCY, 1)
            }
        }
        return f
    }

    fun start() {
        codec.start()
    }

    fun requestKeyframe() {
        if (released) return
        try {
            codec.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_REQUEST_SYNC_FRAME, 0) })
        } catch (e: Exception) {
            AppLog.w(tag, "Prośba o klatkę kluczową nieudana: ${e.message}")
        }
    }

    fun setBitrate(bps: Int) {
        if (released || bps == currentBitrate) return
        try {
            codec.setParameters(Bundle().apply { putInt(MediaCodec.PARAMETER_KEY_VIDEO_BITRATE, bps) })
            currentBitrate = bps
            AppLog.i(tag, "Bitrate na żywo: ${bps / 1000} kb/s")
        } catch (e: Exception) {
            AppLog.w(tag, "Zmiana bitrate nieudana: ${e.message}")
        }
    }

    fun release() {
        if (released) return
        released = true
        try { codec.stop() } catch (_: Exception) {}
        try { codec.release() } catch (_: Exception) {}
        try { inputSurface.release() } catch (_: Exception) {}
        thread.quitSafely()
    }

    private fun sendConfig() {
        val info = VideoConfigInfo(
            configId = cfg.configId, codec = cfg.codec, width = cfg.width, height = cfg.height,
            fps = cfg.fps, bitrate = currentBitrate, hdr = cfg.hdr,
            transfer = if (cfg.hdr) "hlg" else "sdr", primaries = if (cfg.hdr) "bt2020" else "bt709",
            range = "limited", rotation = cfg.pcRotation, mirror = cfg.pcMirror,
        )
        val json = ProtocolJson.encodeToString(VideoConfigInfo.serializer(), info)
        val payload = VideoFrameCodec.configPayload(json, csd ?: ByteArray(0))
        sink(Packet(VideoFrameType.VIDEO_CONFIG, PhoneClock.nowUs(), payload))
        configSent = true
        AppLog.i(tag, "VIDEO_CONFIG #${cfg.configId}: $json, CSD ${csd?.size ?: 0} B")
    }

    private fun handleFrame(data: ByteArray, info: MediaCodec.BufferInfo) {
        val key = info.flags and MediaCodec.BUFFER_FLAG_KEY_FRAME != 0
        if (!configSent) {
            // CSD bywa sklejone z pierwszą klatką kluczową – wtedy wyciągamy je z niej.
            if (csd == null && key && AnnexB.containsParameterSets(data, hevc)) csd = extractParameterSets(data)
            sendConfig()
        }
        if (framesOut.get() == 0L) PhoneClock.calibrate(info.presentationTimeUs)
        var payload = data
        val c = csd
        if (key && c != null && !AnnexB.containsParameterSets(data, hevc)) payload = c + data
        framesOut.incrementAndGet()
        sink(Packet(if (key) VideoFrameType.VIDEO_KEY else VideoFrameType.VIDEO_FRAME, info.presentationTimeUs, payload))
    }

    /** Wycina z access unit same zestawy parametrów (VPS/SPS/PPS). */
    private fun extractParameterSets(au: ByteArray): ByteArray {
        val starts = ArrayList<Int>()
        var i = 0
        while (i + 3 < au.size) {
            if (au[i].toInt() == 0 && au[i + 1].toInt() == 0 && au[i + 2].toInt() == 1) {
                starts += if (i > 0 && au[i - 1].toInt() == 0) i - 1 else i
                i += 3
            } else {
                i++
            }
        }
        val out = java.io.ByteArrayOutputStream()
        for ((n, s) in starts.withIndex()) {
            val end = if (n + 1 < starts.size) starts[n + 1] else au.size
            val hdr = s + if (au[s + 2].toInt() == 1) 3 else 4
            if (hdr >= au.size) continue
            val b = au[hdr].toInt() and 0xFF
            val t = if (hevc) (b shr 1) and 0x3F else b and 0x1F
            val isPs = if (hevc) t in 32..34 else t == 7 || t == 8
            if (isPs) out.write(au, s, end - s)
        }
        return out.toByteArray()
    }
}
