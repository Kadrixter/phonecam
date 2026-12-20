package pl.kadrixter.phonecam.media

import android.graphics.Rect
import android.hardware.camera2.CameraCharacteristics
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraMetadata
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.params.MeteringRectangle
import android.os.Build
import android.util.Range
import android.view.Surface
import pl.kadrixter.phonecam.protocol.StreamParams
import kotlin.math.roundToInt

/** Regiony z tap-to-focus (w tablicy aktywnej kamery). */
data class FocusRegions(val rect: IntRect, val withAf: Boolean, val withAe: Boolean)

/** Wybór zakresu FPS AE dla docelowej liczby klatek (czysta funkcja). */
object FpsRangePicker {
    /**
     * Preferuje stały zakres [F, F]; w trybie nocnym – zakres z górą F i najniższym dołem
     * (dłuższe naświetlanie). Gdy nie ma zakresu z górą F – najwęższy zawierający F.
     */
    fun pick(ranges: List<Pair<Int, Int>>, fps: Int, night: Boolean): Pair<Int, Int>? {
        val withUpper = ranges.filter { it.second == fps }
        if (withUpper.isNotEmpty()) {
            return if (night) withUpper.minByOrNull { it.first } else withUpper.maxByOrNull { it.first }
        }
        return ranges.filter { fps in it.first..it.second }.minByOrNull { it.second - it.first }
            ?: ranges.minByOrNull { kotlin.math.abs(it.second - fps) }
    }
}

/**
 * Buduje CaptureRequest z parametrów strumienia (PROTOCOL.md 2.9): AF, ekspozycja, AWB,
 * zoom, latarka, stabilizacja, tryb nocny (scene mode), regiony tap-to-focus. Dla kamery
 * fizycznej klucze geometryczne (crop, regiony) idą przez setPhysicalCameraKey.
 * [allowedKeys] – dla sesji rozszerzeń tylko klucze, które rozszerzenie akceptuje.
 */
class RequestBuilder(private val info: CameraInfo) {
    private val physicalKeys: Set<CaptureRequest.Key<*>> =
        if (Build.VERSION.SDK_INT >= 28 && info.physicalId != null) {
            info.logicalChars.availablePhysicalCameraRequestKeys?.toSet() ?: emptySet()
        } else {
            emptySet()
        }

    private fun afAvailable(): IntArray = info.logicalChars.get(CameraCharacteristics.CONTROL_AF_AVAILABLE_MODES) ?: IntArray(0)

    /** Czy klucz da się faktycznie ustawić dla tej kamery (fizyczny obiektyw: tylko klucze fizyczne). */
    fun canSetGeo(key: CaptureRequest.Key<*>): Boolean = info.physicalId == null || key in physicalKeys

    fun build(
        device: CameraDevice,
        targets: List<Surface>,
        p: StreamParams,
        nightScene: Boolean,
        regions: FocusRegions?,
        afTrigger: Int?,
        extension: Boolean,
        allowedKeys: Set<CaptureRequest.Key<*>>?,
        /** Tap-to-focus w trybie ciągłym: chwilowo AF_MODE_AUTO, żeby wyzwalacz wymusił skan. */
        forceAfAuto: Boolean = false,
    ): CaptureRequest {
        val template = if (extension) CameraDevice.TEMPLATE_PREVIEW else CameraDevice.TEMPLATE_RECORD
        val b = if (Build.VERSION.SDK_INT >= 28 && info.physicalId != null && !extension) {
            device.createCaptureRequest(template, setOf(info.physicalId))
        } else {
            device.createCaptureRequest(template)
        }
        targets.forEach { b.addTarget(it) }

        fun <T> set(key: CaptureRequest.Key<T>, value: T) {
            if (allowedKeys != null && key !in allowedKeys) return
            b.set(key, value)
        }
        // Klucze zależne od geometrii/sensora konkretnego obiektywu.
        fun <T> setGeo(key: CaptureRequest.Key<T>, value: T, alsoLogical: Boolean) {
            if (info.physicalId != null && Build.VERSION.SDK_INT >= 28) {
                if (key in physicalKeys) b.setPhysicalCameraKey(key, value, info.physicalId)
                if (alsoLogical) set(key, value)
            } else {
                set(key, value)
            }
        }

        val caps = info.caps
        val fps = p.fps ?: 30
        val manualExp = p.manualExposure == true && caps.manualSensor && !extension

        // Tryb ogólny / scena nocna.
        if (nightScene && !extension) {
            set(CaptureRequest.CONTROL_MODE, CameraMetadata.CONTROL_MODE_USE_SCENE_MODE)
            set(CaptureRequest.CONTROL_SCENE_MODE, CameraMetadata.CONTROL_SCENE_MODE_NIGHT)
        } else {
            set(CaptureRequest.CONTROL_MODE, CameraMetadata.CONTROL_MODE_AUTO)
        }

        // FPS – wybór na zakresach znormalizowanych, do żądania idzie zakres w postaci z HAL-a.
        if (!extension) {
            FpsRangePicker.pick(info.fpsRanges.map { it.lower to it.upper }, fps, nightScene)?.let { (lo, hi) ->
                val raw = info.rawFpsRanges.firstOrNull { CameraCatalog.normalizeFps(it).let { n -> n.lower == lo && n.upper == hi } }
                set(CaptureRequest.CONTROL_AE_TARGET_FPS_RANGE, raw ?: Range(lo, hi))
            }
        }

        // Ekspozycja.
        if (manualExp) {
            set(CaptureRequest.CONTROL_AE_MODE, CameraMetadata.CONTROL_AE_MODE_OFF)
            val frameNs = 1_000_000_000L / fps
            setGeo(CaptureRequest.SENSOR_SENSITIVITY, p.iso ?: 400, true)
            setGeo(CaptureRequest.SENSOR_EXPOSURE_TIME, p.exposureNs ?: 16_666_666L, true)
            setGeo(CaptureRequest.SENSOR_FRAME_DURATION, maxOf(frameNs, p.exposureNs ?: 0L), true)
        } else {
            set(CaptureRequest.CONTROL_AE_MODE, CameraMetadata.CONTROL_AE_MODE_ON)
            if (caps.evStep > 0f) set(CaptureRequest.CONTROL_AE_EXPOSURE_COMPENSATION, ((p.ev ?: 0f) / caps.evStep).roundToInt())
        }

        // Ostrość.
        when (if (forceAfAuto && CameraMetadata.CONTROL_AF_MODE_AUTO in afAvailable()) "auto" else p.afMode) {
            "manual" -> if ("manual" in caps.afModes) {
                set(CaptureRequest.CONTROL_AF_MODE, CameraMetadata.CONTROL_AF_MODE_OFF)
                setGeo(CaptureRequest.LENS_FOCUS_DISTANCE, (p.focusDistance ?: 0f).coerceIn(0f, caps.minFocusDistance), true)
            }
            "auto" -> if ("auto" in caps.afModes || forceAfAuto) set(CaptureRequest.CONTROL_AF_MODE, CameraMetadata.CONTROL_AF_MODE_AUTO)
            else -> if ("continuous" in caps.afModes) {
                val avail = afAvailable()
                set(
                    CaptureRequest.CONTROL_AF_MODE,
                    if (CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO in avail) CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_VIDEO
                    else CameraMetadata.CONTROL_AF_MODE_CONTINUOUS_PICTURE,
                )
            }
        }
        if (afTrigger != null) set(CaptureRequest.CONTROL_AF_TRIGGER, afTrigger)

        // Obraz nieobracany przez framework (tryb zgodności dużych ekranów, API 33+).
        if (Build.VERSION.SDK_INT >= 33 && !extension) {
            val rc = info.logicalChars.get(CameraCharacteristics.SCALER_AVAILABLE_ROTATE_AND_CROP_MODES) ?: IntArray(0)
            if (CameraMetadata.SCALER_ROTATE_AND_CROP_NONE in rc) set(CaptureRequest.SCALER_ROTATE_AND_CROP, CameraMetadata.SCALER_ROTATE_AND_CROP_NONE)
        }

        // Balans bieli.
        CameraCatalog.AWB_VALUES[p.awb ?: "auto"]?.let { set(CaptureRequest.CONTROL_AWB_MODE, it) }

        // Zoom.
        val zoom = (p.zoom ?: 1f).coerceIn(caps.zoom.min, caps.zoom.max)
        if (info.useZoomRatio && Build.VERSION.SDK_INT >= 30) {
            set(CaptureRequest.CONTROL_ZOOM_RATIO, zoom)
        } else if (zoom > 1.001f) {
            val c = CoordMapper.cropForZoom(info.activeArray.width(), info.activeArray.height(), zoom)
            setGeo(CaptureRequest.SCALER_CROP_REGION, Rect(c.left, c.top, c.right, c.bottom), false)
        }

        // Latarka.
        if (caps.flash) {
            set(CaptureRequest.FLASH_MODE, if (p.torch == true) CameraMetadata.FLASH_MODE_TORCH else CameraMetadata.FLASH_MODE_OFF)
        }

        // Stabilizacja: OIS + EIS (co jest dostępne).
        if (!extension) {
            val stab = p.stabilization == true
            if (info.eisAvailable) {
                set(
                    CaptureRequest.CONTROL_VIDEO_STABILIZATION_MODE,
                    if (stab) CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_ON else CameraMetadata.CONTROL_VIDEO_STABILIZATION_MODE_OFF,
                )
            }
            if (info.oisAvailable) {
                setGeo(
                    CaptureRequest.LENS_OPTICAL_STABILIZATION_MODE,
                    if (stab) CameraMetadata.LENS_OPTICAL_STABILIZATION_MODE_ON else CameraMetadata.LENS_OPTICAL_STABILIZATION_MODE_OFF,
                    true,
                )
            }
        }

        // Regiony tap-to-focus.
        if (regions != null) {
            val r = regions.rect
            val m = arrayOf(MeteringRectangle(Rect(r.left, r.top, r.right, r.bottom), MeteringRectangle.METERING_WEIGHT_MAX - 1))
            if (regions.withAf && info.maxAfRegions > 0) setGeo(CaptureRequest.CONTROL_AF_REGIONS, m, info.physicalId == null)
            if (regions.withAe && info.maxAeRegions > 0) setGeo(CaptureRequest.CONTROL_AE_REGIONS, m, info.physicalId == null)
        }
        return b.build()
    }
}
