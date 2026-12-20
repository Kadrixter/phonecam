package pl.kadrixter.phonecam.media

import android.content.Context
import android.graphics.Rect
import android.graphics.SurfaceTexture
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraExtensionCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.hardware.camera2.params.DynamicRangeProfiles
import android.os.Build
import android.util.Range
import android.util.Size
import pl.kadrixter.phonecam.protocol.CameraCaps
import pl.kadrixter.phonecam.protocol.CapsUtil
import pl.kadrixter.phonecam.protocol.SizeCaps
import pl.kadrixter.phonecam.protocol.ZoomRange
import pl.kadrixter.phonecam.util.AppLog

/** Kamera z katalogu: capabilities dla PC + dane potrzebne do sterowania Camera2. */
class CameraInfo(
    val caps: CameraCaps,
    val logicalId: String,
    val physicalId: String?,
    /** Charakterystyka kamery fizycznej (gdy [physicalId]) albo logicznej. */
    val chars: CameraCharacteristics,
    val logicalChars: CameraCharacteristics,
    val realtimeTimestamps: Boolean,
    val activeArray: Rect,
    val sensorOrientation: Int,
    val front: Boolean,
    /** Zakresy FPS w klatkach/s (znormalizowane). */
    val fpsRanges: List<Range<Int>>,
    /** Zakresy dokładnie tak, jak zgłasza HAL (urządzenia LEGACY potrafią podawać x1000) – do żądań. */
    val rawFpsRanges: List<Range<Int>>,
    /** CONTROL_ZOOM_RATIO (API 30+, kamera logiczna); inaczej SCALER_CROP_REGION. */
    val useZoomRatio: Boolean,
    val maxAfRegions: Int,
    val maxAeRegions: Int,
    val eisAvailable: Boolean,
    val oisAvailable: Boolean,
    val nightExtensionSizes: List<Size>,
) {
    val id: String get() = caps.id
}

/**
 * Lista WSZYSTKICH kamer: logiczne z cameraIdList oraz fizyczne obiektywy z logicznych
 * multi-kamer (getPhysicalCameraIds, API 28+), z rozdzielczościami, FPS, zoomem, AF, OIS/EIS,
 * lampą, HDR i trybem nocnym (PROTOCOL.md 2.10).
 */
class CameraCatalog(context: Context) {
    private val manager = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
    @Volatile private var cached: List<CameraInfo>? = null

    fun cameras(): List<CameraInfo> = cached ?: synchronized(this) { cached ?: load().also { cached = it } }

    fun find(id: String?): CameraInfo? = cameras().firstOrNull { it.id == id }

    /** Wymusza ponowne wczytanie (np. po podłączeniu kamery zewnętrznej). */
    fun invalidate() {
        cached = null
    }

    private class Raw(
        val key: String,
        val logicalId: String,
        val physicalId: String?,
        val chars: CameraCharacteristics,
        val logicalChars: CameraCharacteristics,
        val facing: String,
        val equivFocal: Float,
    )

    private fun facingOf(c: CameraCharacteristics): String = when (c.get(CameraCharacteristics.LENS_FACING)) {
        CameraMetadata.LENS_FACING_FRONT -> "front"
        CameraMetadata.LENS_FACING_BACK -> "back"
        else -> "external"
    }

    private fun focalOf(c: CameraCharacteristics): Float =
        c.get(CameraCharacteristics.LENS_INFO_AVAILABLE_FOCAL_LENGTHS)?.firstOrNull() ?: 0f

    private fun equivFocal(c: CameraCharacteristics): Float {
        val s = c.get(CameraCharacteristics.SENSOR_INFO_PHYSICAL_SIZE) ?: return 0f
        return LensClassifier.equivalentFocal(focalOf(c), s.width, s.height)
    }

    private fun capsOf(c: CameraCharacteristics): IntArray =
        c.get(CameraCharacteristics.REQUEST_AVAILABLE_CAPABILITIES) ?: IntArray(0)

    private fun load(): List<CameraInfo> {
        val raws = ArrayList<Raw>()
        val ids = try {
            manager.cameraIdList.toList()
        } catch (e: Exception) {
            AppLog.e(TAG, "Nie mogę pobrać listy kamer", e)
            return emptyList()
        }
        for (id in ids) {
            try {
                val c = manager.getCameraCharacteristics(id)
                if (CameraMetadata.REQUEST_AVAILABLE_CAPABILITIES_BACKWARD_COMPATIBLE !in capsOf(c)) continue
                raws += Raw(id, id, null, c, c, facingOf(c), equivFocal(c))
                if (Build.VERSION.SDK_INT >= 28 &&
                    CameraMetadata.REQUEST_AVAILABLE_CAPABILITIES_LOGICAL_MULTI_CAMERA in capsOf(c)
                ) {
                    for (pid in c.physicalCameraIds) {
                        if (pid in ids) continue // dostępna bezpośrednio jako osobna kamera
                        try {
                            val pc = manager.getCameraCharacteristics(pid)
                            raws += Raw("$id:$pid", id, pid, pc, c, facingOf(c), equivFocal(pc))
                        } catch (e: Exception) {
                            AppLog.w(TAG, "Kamera fizyczna $pid niedostępna: ${e.message}")
                        }
                    }
                }
            } catch (e: Exception) {
                AppLog.w(TAG, "Pomijam kamerę $id: ${e.message}")
            }
        }
        val labels = LensClassifier.classify(raws.map { LensCandidate(it.key, it.facing, it.equivFocal, it.physicalId != null) })
        val out = ArrayList<CameraInfo>()
        for (r in raws) {
            val label = labels[r.key] ?: continue
            // Fizyczny obiektyw szeroki dubluje kamerę logiczną – pomijamy.
            if (r.physicalId != null && label.lens == "wide") continue
            try {
                build(r, label)?.let { out += it }
            } catch (e: Exception) {
                AppLog.w(TAG, "Nie mogę opisać kamery ${r.key}: ${e.message}")
            }
        }
        out.forEach { AppLog.i(TAG, "Kamera ${it.id}: ${it.caps.label}, ${it.caps.sizes.size} rozdzielczości, zoom ${it.caps.zoom.min}-${it.caps.zoom.max}") }
        return out
    }

    private fun build(r: Raw, label: LensLabel): CameraInfo? {
        val c = r.chars
        val lc = r.logicalChars
        val map = c.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP)
            ?: lc.get(CameraCharacteristics.SCALER_STREAM_CONFIGURATION_MAP) ?: return null
        val rawFps = (lc.get(CameraCharacteristics.CONTROL_AE_AVAILABLE_TARGET_FPS_RANGES) ?: emptyArray()).toList()
        val fpsRanges = rawFps.map { normalizeFps(it) }.distinct()
        val allowedFps = CapsUtil.ALLOWED_FPS.filter { f -> fpsRanges.any { f in it.lower..it.upper } }

        val sizes = (map.getOutputSizes(SurfaceTexture::class.java) ?: emptyArray())
            .filter { it.width in 320..4096 && it.height in 240..2304 && it.width >= it.height }
            .filter { s -> CodecCatalog.encoders(CodecCatalog.MIME_AVC).any { it.supportsSize(s.width, s.height) } ||
                CodecCatalog.encoders(CodecCatalog.MIME_HEVC).any { it.hw && it.supportsSize(s.width, s.height) } }
            .distinctBy { it.width to it.height }
            .sortedByDescending { it.width * it.height }
            .mapNotNull { s ->
                val minDur = try { map.getOutputMinFrameDuration(SurfaceTexture::class.java, s) } catch (_: Exception) { 0L }
                val maxFps = if (minDur > 0) 1e9 / minDur else 30.0
                val fps = allowedFps.filter { it <= maxFps + 0.5 }
                if (fps.isEmpty()) null else SizeCaps(s.width, s.height, fps)
            }
        if (sizes.isEmpty()) return null

        val active = c.get(CameraCharacteristics.SENSOR_INFO_ACTIVE_ARRAY_SIZE) ?: Rect(0, 0, sizes[0].w, sizes[0].h)
        val useZoomRatio = Build.VERSION.SDK_INT >= 30 && r.physicalId == null &&
            lc.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE) != null
        val zoom = if (useZoomRatio && Build.VERSION.SDK_INT >= 30) {
            val zr = lc.get(CameraCharacteristics.CONTROL_ZOOM_RATIO_RANGE)!!
            ZoomRange(zr.lower, zr.upper)
        } else {
            ZoomRange(1f, (c.get(CameraCharacteristics.SCALER_AVAILABLE_MAX_DIGITAL_ZOOM) ?: 1f).coerceAtLeast(1f))
        }

        val afAvail = lc.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES) ?: IntArray(0)
        val minFocus = c.get(CameraCharacteristics.LENS_INFO_MINIMUM_FOCUS_DISTANCE) ?: 0f
        val afModes = buildList {
            if (CameraMetadata.CONTROL_AF_MODE_AUTO in afAvail) add("auto")
            if (CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO in afAvail || CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_PICTURE in afAvail) add("continuous")
            if (minFocus > 0f) add("manual")
        }
        val manualSensor = CameraMetadata.REQUEST_AVAILABLE_CAPABILITIES_MANUAL_SENSOR in capsOf(lc)
        val iso = c.get(CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE) ?: lc.get(CameraCharacteristics.SENSOR_INFO_SENSITIVITY_RANGE)
        val exp = c.get(CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE) ?: lc.get(CameraCharacteristics.SENSOR_INFO_EXPOSURE_TIME_RANGE)
        val evRange = lc.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_RANGE)
        val evStep = lc.get(CameraCharacteristics.CONTROL_AE_COMPENSATION_STEP)?.toFloat() ?: 0f
        val awb = (lc.get(CameraCharacteristics.CONTROL_AWB_AVAILABLE_MODES) ?: IntArray(0)).toList().mapNotNull { AWB_NAMES[it] }
        val ois = (c.get(CameraCharacteristics.LENS_INFO_AVAILABLE_OPTICAL_STABILIZATION) ?: IntArray(0))
            .contains(CameraMetadata.LENS_OPTICAL_STABILIZATION_MODE_ON)
        val eis = (lc.get(CameraCharacteristics.CONTROL_AVAILABLE_VIDEO_STABILIZATION_MODES) ?: IntArray(0))
            .contains(CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON)
        val flash = lc.get(CameraCharacteristics.FLASH_INFO_AVAILABLE) == true
        val hdr = r.physicalId == null && Build.VERSION.SDK_INT >= 33 && supportsHlg10(lc) && CodecCatalog.hasMain10Hevc()
        val nightSizes = if (r.physicalId == null) nightExtensionSizes(r.logicalId) else emptyList()
        val scenes = lc.get(CameraCharacteristics.CONTROL_AVAILABLE_SCENE_MODES) ?: IntArray(0)
        val realtime = lc.get(CameraCharacteristics.SENSOR_INFO_TIMESTAMP_SOURCE) ==
            CameraMetadata.SENSOR_INFO_TIMESTAMP_SOURCE_REALTIME

        val caps = CameraCaps(
            id = r.key, logicalId = r.logicalId, physicalId = r.physicalId,
            facing = r.facing, lens = label.lens, label = label.label,
            focalLengthMm = focalOf(c), sensorOrientation = c.get(CameraCharacteristics.SENSOR_ORIENTATION) ?: 0,
            sizes = sizes,
            fpsRanges = fpsRanges.map { listOf(it.lower, it.upper) },
            zoom = zoom,
            afModes = afModes, minFocusDistance = minFocus,
            manualSensor = manualSensor && iso != null && exp != null,
            isoRange = iso?.let { listOf(it.lower, it.upper) },
            exposureNsRange = exp?.let { listOf(it.lower, it.upper) },
            evRange = listOf((evRange?.lower ?: 0) * evStep, (evRange?.upper ?: 0) * evStep),
            evStep = evStep,
            awbModes = awb,
            ois = ois, eis = eis, flash = flash,
            hdr = hdr,
            nightExtension = nightSizes.isNotEmpty(),
            nightScene = CameraMetadata.CONTROL_SCENE_MODE_NIGHT in scenes,
        )
        return CameraInfo(
            caps = caps, logicalId = r.logicalId, physicalId = r.physicalId, chars = c, logicalChars = lc,
            realtimeTimestamps = realtime, activeArray = active,
            sensorOrientation = caps.sensorOrientation, front = r.facing == "front",
            fpsRanges = fpsRanges, rawFpsRanges = rawFps, useZoomRatio = useZoomRatio,
            maxAfRegions = lc.get(CameraCharacteristics.CONTROL_MAX_REGIONS_AF) ?: 0,
            maxAeRegions = lc.get(CameraCharacteristics.CONTROL_MAX_REGIONS_AE) ?: 0,
            eisAvailable = eis, oisAvailable = ois,
            nightExtensionSizes = nightSizes,
        )
    }

    private fun supportsHlg10(c: CameraCharacteristics): Boolean {
        if (Build.VERSION.SDK_INT < 33) return false
        if (CameraMetadata.REQUEST_AVAILABLE_CAPABILITIES_DYNAMIC_RANGE_TEN_BIT !in capsOf(c)) return false
        val profiles = c.get(CameraCharacteristics.REQUEST_AVAILABLE_DYNAMIC_RANGE_PROFILES) ?: return false
        return DynamicRangeProfiles.HLG10 in profiles.supportedProfiles
    }

    private fun nightExtensionSizes(id: String): List<Size> {
        if (Build.VERSION.SDK_INT < 31) return emptyList()
        return try {
            val ext = manager.getCameraExtensionCharacteristics(id)
            if (CameraExtensionCharacteristics.EXTENSION_NIGHT !in ext.supportedExtensions) return emptyList()
            ext.getExtensionSupportedSizes(CameraExtensionCharacteristics.EXTENSION_NIGHT, SurfaceTexture::class.java)
        } catch (e: Exception) {
            AppLog.d(TAG, "Rozszerzenia kamery $id niedostępne: ${e.message}")
            emptyList()
        }
    }

    companion object {
        private const val TAG = "Cameras"

        val AWB_NAMES = mapOf(
            CameraMetadata.CONTROL_AWB_MODE_AUTO to "auto",
            CameraMetadata.CONTROL_AWB_MODE_INCANDESCENT to "incandescent",
            CameraMetadata.CONTROL_AWB_MODE_FLUORESCENT to "fluorescent",
            CameraMetadata.CONTROL_AWB_MODE_WARM_FLUORESCENT to "warm_fluorescent",
            CameraMetadata.CONTROL_AWB_MODE_DAYLIGHT to "daylight",
            CameraMetadata.CONTROL_AWB_MODE_CLOUDY_DAYLIGHT to "cloudy",
            CameraMetadata.CONTROL_AWB_MODE_TWILIGHT to "twilight",
            CameraMetadata.CONTROL_AWB_MODE_SHADE to "shade",
        )
        val AWB_VALUES: Map<String, Int> = AWB_NAMES.entries.associate { it.value to it.key }

        /** LEGACY HAL-e potrafią zgłaszać zakresy w klatkach/1000 s. */
        fun normalizeFps(r: Range<Int>): Range<Int> = if (r.upper > 1000) Range(r.lower / 1000, r.upper / 1000) else r
    }
}
