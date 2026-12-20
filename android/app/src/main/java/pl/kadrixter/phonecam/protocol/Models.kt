package pl.kadrixter.phonecam.protocol

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable

/** Wersja protokołu, patrz protocol/PROTOCOL.md. */
const val PROTOCOL_VERSION = 1

object Ports {
    const val CONTROL_TLS = 47100
    const val VIDEO_TLS = 47101
    const val DISCOVERY_UDP = 47102
    const val CONTROL_LOCAL = 47110
    const val VIDEO_LOCAL = 47111
}

/**
 * Parametry strumienia (PROTOCOL.md 2.9). W `set_params` przychodzi obiekt częściowy
 * (null = bez zmian), w `hello_ok`/`params_ok`/`params_changed` zawsze pełny.
 */
@Serializable
data class StreamParams(
    @SerialName("camera_id") val cameraId: String? = null,
    val width: Int? = null,
    val height: Int? = null,
    val fps: Int? = null,
    val codec: String? = null,
    val bitrate: Int? = null,
    @SerialName("keyframe_interval") val keyframeInterval: Float? = null,
    @SerialName("af_mode") val afMode: String? = null,
    @SerialName("focus_distance") val focusDistance: Float? = null,
    val ev: Float? = null,
    @SerialName("manual_exposure") val manualExposure: Boolean? = null,
    val iso: Int? = null,
    @SerialName("exposure_ns") val exposureNs: Long? = null,
    val awb: String? = null,
    val zoom: Float? = null,
    val torch: Boolean? = null,
    val stabilization: Boolean? = null,
    /** Poziomowanie horyzontu czujnikiem grawitacji (tylko SDR – potok GL). */
    @SerialName("horizon_lock") val horizonLock: Boolean? = null,
    val rotation: Int? = null,
    val mirror: Boolean? = null,
    val audio: Boolean? = null,
    val hdr: Boolean? = null,
    val night: Boolean? = null,
    @SerialName("battery_saver") val batterySaver: Boolean? = null,
    @SerialName("screen_off_s") val screenOffS: Int? = null,
    val preview: Boolean? = null,
) {
    /** Nakłada niepuste pola z [patch] na ten obiekt. */
    fun merge(patch: StreamParams): StreamParams = StreamParams(
        cameraId = patch.cameraId ?: cameraId,
        width = patch.width ?: width,
        height = patch.height ?: height,
        fps = patch.fps ?: fps,
        codec = patch.codec ?: codec,
        bitrate = patch.bitrate ?: bitrate,
        keyframeInterval = patch.keyframeInterval ?: keyframeInterval,
        afMode = patch.afMode ?: afMode,
        focusDistance = patch.focusDistance ?: focusDistance,
        ev = patch.ev ?: ev,
        manualExposure = patch.manualExposure ?: manualExposure,
        iso = patch.iso ?: iso,
        exposureNs = patch.exposureNs ?: exposureNs,
        awb = patch.awb ?: awb,
        zoom = patch.zoom ?: zoom,
        torch = patch.torch ?: torch,
        stabilization = patch.stabilization ?: stabilization,
        horizonLock = patch.horizonLock ?: horizonLock,
        rotation = patch.rotation ?: rotation,
        mirror = patch.mirror ?: mirror,
        audio = patch.audio ?: audio,
        hdr = patch.hdr ?: hdr,
        night = patch.night ?: night,
        batterySaver = patch.batterySaver ?: batterySaver,
        screenOffS = patch.screenOffS ?: screenOffS,
        preview = patch.preview ?: preview,
    )

    companion object {
        /** Domyślne parametry, gdy nic nie jest zapisane. camera_id uzupełnia katalog kamer. */
        val DEFAULT = StreamParams(
            cameraId = "0", width = 1920, height = 1080, fps = 30, codec = "h264",
            bitrate = 8_000_000, keyframeInterval = 1.0f, afMode = "continuous", focusDistance = 0f,
            ev = 0f, manualExposure = false, iso = 400, exposureNs = 16_666_666L, awb = "auto",
            zoom = 1.0f, torch = false, stabilization = true, horizonLock = false, rotation = 0, mirror = false,
            audio = false, hdr = false, night = false, batterySaver = false, screenOffS = 5,
            preview = true,
        )

        /** Pola, których zmiana wymaga rekonfiguracji kamery i enkodera. */
        fun needsReconfigure(old: StreamParams, new: StreamParams): Boolean =
            old.cameraId != new.cameraId || old.width != new.width || old.height != new.height ||
                old.fps != new.fps || old.codec != new.codec || old.hdr != new.hdr ||
                old.night != new.night
    }
}

@Serializable
data class SizeCaps(val w: Int, val h: Int, val fps: List<Int>)

@Serializable
data class ZoomRange(val min: Float, val max: Float)

@Serializable
data class CameraCaps(
    val id: String,
    @SerialName("logical_id") val logicalId: String,
    @SerialName("physical_id") val physicalId: String? = null,
    val facing: String,
    val lens: String,
    val label: String,
    @SerialName("focal_length_mm") val focalLengthMm: Float = 0f,
    @SerialName("sensor_orientation") val sensorOrientation: Int = 0,
    val sizes: List<SizeCaps> = emptyList(),
    @SerialName("fps_ranges") val fpsRanges: List<List<Int>> = emptyList(),
    val zoom: ZoomRange = ZoomRange(1f, 1f),
    @SerialName("af_modes") val afModes: List<String> = emptyList(),
    @SerialName("min_focus_distance") val minFocusDistance: Float = 0f,
    @SerialName("manual_sensor") val manualSensor: Boolean = false,
    @SerialName("iso_range") val isoRange: List<Int>? = null,
    @SerialName("exposure_ns_range") val exposureNsRange: List<Long>? = null,
    @SerialName("ev_range") val evRange: List<Float> = listOf(0f, 0f),
    @SerialName("ev_step") val evStep: Float = 0f,
    @SerialName("awb_modes") val awbModes: List<String> = emptyList(),
    val ois: Boolean = false,
    val eis: Boolean = false,
    val flash: Boolean = false,
    val hdr: Boolean = false,
    @SerialName("night_extension") val nightExtension: Boolean = false,
    @SerialName("night_scene") val nightScene: Boolean = false,
)

@Serializable
data class CodecCaps(
    val name: String,
    @SerialName("max_w") val maxW: Int,
    @SerialName("max_h") val maxH: Int,
    val hw: Boolean,
    val main10: Boolean = false,
)

@Serializable
data class AudioCaps(val available: Boolean, val codecs: List<String>)

@Serializable
data class FeatureCaps(
    @SerialName("screen_off") val screenOff: Boolean = true,
    val thermal: Boolean = true,
    @SerialName("battery_saver") val batterySaver: Boolean = true,
    @SerialName("tap_focus") val tapFocus: Boolean = true,
    @SerialName("horizon_lock") val horizonLock: Boolean = false,
)

@Serializable
data class Capabilities(
    val cameras: List<CameraCaps>,
    val codecs: List<CodecCaps>,
    val audio: AudioCaps,
    val features: FeatureCaps = FeatureCaps(),
)

/** Typy ramek kanału wideo (PROTOCOL.md 3.1). */
object VideoFrameType {
    const val VIDEO_CONFIG: Int = 0x01
    const val VIDEO_KEY: Int = 0x02
    const val VIDEO_FRAME: Int = 0x03
    const val AUDIO_CONFIG: Int = 0x10
    const val AUDIO_FRAME: Int = 0x11
    const val HEARTBEAT: Int = 0x20
    const val END_OF_STREAM: Int = 0x7F
    const val HEADER_SIZE = 13
    const val MAX_PAYLOAD = 16 * 1024 * 1024
}

/** JSON z VIDEO_CONFIG (PROTOCOL.md 3.2). */
@Serializable
data class VideoConfigInfo(
    @SerialName("config_id") val configId: Int,
    val codec: String,
    val width: Int,
    val height: Int,
    val fps: Int,
    val bitrate: Int,
    val hdr: Boolean = false,
    val transfer: String = "sdr",
    val primaries: String = "bt709",
    val range: String = "limited",
    val rotation: Int = 0,
    val mirror: Boolean = false,
)

/** JSON z AUDIO_CONFIG (PROTOCOL.md 3.4). */
@Serializable
data class AudioConfigInfo(
    val codec: String,
    @SerialName("sample_rate") val sampleRate: Int,
    val channels: Int,
    val bitrate: Int,
)
