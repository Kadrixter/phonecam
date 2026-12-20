package pl.kadrixter.phonecam.media

import android.media.MediaCodecInfo
import android.media.MediaCodecInfo.CodecProfileLevel
import android.media.MediaCodecList
import android.media.MediaFormat
import android.os.Build
import pl.kadrixter.phonecam.protocol.CodecCaps
import pl.kadrixter.phonecam.util.AppLog

/** Wybrany enkoder wideo. */
class EncoderChoice(
    val name: String,
    val mime: String,
    val hw: Boolean,
    val caps: MediaCodecInfo.CodecCapabilities,
    val main10: Boolean,
) {
    val video: MediaCodecInfo.VideoCapabilities get() = caps.videoCapabilities!!
    val supportsCbr: Boolean get() = try {
        caps.encoderCapabilities!!.isBitrateModeSupported(MediaCodecInfo.EncoderCapabilities.BITRATE_MODE_CBR)
    } catch (_: Exception) {
        false
    }
    val supportsLowLatency: Boolean get() =
        Build.VERSION.SDK_INT >= 30 && caps.isFeatureSupported(MediaCodecInfo.CodecCapabilities.FEATURE_LowLatency)

    fun supportsSize(w: Int, h: Int): Boolean = try {
        video.isSizeSupported(w, h)
    } catch (_: Exception) {
        false
    }

    fun supportsSizeAndRate(w: Int, h: Int, fps: Int): Boolean = try {
        video.areSizeAndRateSupported(w, h, fps.toDouble())
    } catch (_: Exception) {
        supportsSize(w, h)
    }
}

/** Katalog enkoderów H.264/H.265 – preferuje sprzętowe (PROTOCOL.md 2.10 `codecs`). */
object CodecCatalog {
    const val MIME_AVC = MediaFormat.MIMETYPE_VIDEO_AVC
    const val MIME_HEVC = MediaFormat.MIMETYPE_VIDEO_HEVC

    private val cache = HashMap<String, List<EncoderChoice>>()

    fun mimeFor(codec: String): String = if (codec == "h265") MIME_HEVC else MIME_AVC

    /**
     * Przy obrocie 90/270 (SDR) enkoder dostaje obraz pionowy (h x w) – capabilities listują
     * rozdzielczości poziome, więc pion sprawdzamy osobno. Zwraca komunikat błędu albo null.
     */
    fun portraitProblem(p: pl.kadrixter.phonecam.protocol.StreamParams): String? {
        val rot = p.rotation ?: 0
        if ((rot != 90 && rot != 270) || p.hdr == true) return null
        val w = p.width ?: return null
        val h = p.height ?: return null
        val codec = p.codec ?: "h264"
        val list = encoders(mimeFor(codec)).filter { codec != "h265" || it.hw }
        if (list.isEmpty() || list.any { it.supportsSize(h, w) }) return null
        return "Enkoder nie obsługuje obrazu pionowego ${h}x$w – wybierz niższą rozdzielczość albo obrót 0/180"
    }

    private fun isHardware(info: MediaCodecInfo): Boolean {
        if (Build.VERSION.SDK_INT >= 29) return info.isHardwareAccelerated && !info.isSoftwareOnly
        val n = info.name.lowercase()
        return !(n.startsWith("omx.google.") || n.startsWith("c2.android.") || n.contains(".sw.") || n.startsWith("c2.google."))
    }

    /** Wszystkie enkodery dla MIME, sprzętowe najpierw. */
    @Synchronized
    fun encoders(mime: String): List<EncoderChoice> = cache.getOrPut(mime) {
        try {
            MediaCodecList(MediaCodecList.REGULAR_CODECS).codecInfos
                .filter { it.isEncoder && it.supportedTypes.any { t -> t.equals(mime, ignoreCase = true) } }
                .mapNotNull { info ->
                    try {
                        val c = info.getCapabilitiesForType(mime)
                        val main10 = mime == MIME_HEVC && c.profileLevels.any {
                            it.profile == CodecProfileLevel.HEVCProfileMain10 || it.profile == CodecProfileLevel.HEVCProfileMain10HDR10
                        }
                        EncoderChoice(info.name, mime, isHardware(info), c, main10)
                    } catch (e: Exception) {
                        AppLog.w("Codec", "Pomijam ${info.name}: ${e.message}")
                        null
                    }
                }
                .sortedByDescending { it.hw }
        } catch (e: Exception) {
            AppLog.e("Codec", "Nie mogę wylistować enkoderów", e)
            emptyList()
        }
    }

    /**
     * Enkoder do użycia: sprzętowy obsługujący rozmiar (i Main10 przy HDR). Dla H.264
     * dopuszczamy programowy, gdy nie ma sprzętowego; H.265 tylko sprzętowy.
     */
    fun choose(codec: String, w: Int, h: Int, fps: Int, main10: Boolean): EncoderChoice? {
        val list = encoders(mimeFor(codec)).filter { !main10 || it.main10 }
        val allowed = if (codec == "h265") list.filter { it.hw } else list
        return allowed.firstOrNull { it.supportsSizeAndRate(w, h, fps) }
            ?: allowed.firstOrNull { it.supportsSize(w, h) }
            ?: allowed.firstOrNull()
    }

    fun hasMain10Hevc(): Boolean = encoders(MIME_HEVC).any { it.hw && it.main10 }

    /** Lista kodeków do capabilities. */
    fun codecCaps(): List<CodecCaps> {
        val out = ArrayList<CodecCaps>()
        val avc = encoders(MIME_AVC)
        (avc.firstOrNull { it.hw } ?: avc.firstOrNull())?.let { out += toCaps("h264", it) }
        encoders(MIME_HEVC).firstOrNull { it.hw }?.let { e ->
            out += toCaps("h265", e).copy(main10 = encoders(MIME_HEVC).any { it.hw && it.main10 })
        }
        return out
    }

    private fun toCaps(name: String, e: EncoderChoice): CodecCaps {
        val w = try { e.video.supportedWidths.upper } catch (_: Exception) { 1920 }
        val h = try { e.video.supportedHeights.upper } catch (_: Exception) { 1080 }
        return CodecCaps(name, w, h, e.hw, e.main10)
    }
}
