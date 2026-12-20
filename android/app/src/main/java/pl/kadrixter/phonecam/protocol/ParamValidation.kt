package pl.kadrixter.phonecam.protocol

import kotlin.math.abs
import kotlin.math.roundToInt

/** Wynik walidacji `set_params`. */
sealed class ValidationResult {
    data class Ok(val params: StreamParams, val warnings: List<String>) : ValidationResult()
    data class Error(val param: String, val message: String) : ValidationResult()
}

/** Pomocnicze wybory wartości z capabilities (używane w walidacji i w politykach). */
object CapsUtil {
    val ALLOWED_FPS = listOf(15, 24, 30, 60, 120)
    const val MIN_BITRATE = 100_000
    const val MAX_BITRATE = 100_000_000

    fun camera(caps: Capabilities, id: String?): CameraCaps? = caps.cameras.firstOrNull { it.id == id }

    fun sizeCaps(cam: CameraCaps, w: Int?, h: Int?): SizeCaps? = cam.sizes.firstOrNull { it.w == w && it.h == h }

    /** Najbliższy obsługiwany rozmiar: preferuje tę samą proporcję, potem najmniejszą różnicę pola. */
    fun closestSize(cam: CameraCaps, w: Int, h: Int): SizeCaps? {
        if (cam.sizes.isEmpty()) return null
        val ratio = w.toDouble() / h.coerceAtLeast(1)
        return cam.sizes.minByOrNull { s ->
            val r = s.w.toDouble() / s.h
            val ratioPenalty = if (abs(r - ratio) < 0.02) 0.0 else 1e12
            ratioPenalty + abs(s.w.toDouble() * s.h - w.toDouble() * h)
        }
    }

    /** Największy rozmiar mieszczący się w limicie (bok dłuższy/krótszy), albo najmniejszy dostępny. */
    fun largestSizeWithin(cam: CameraCaps, maxLong: Int, maxShort: Int, preferRatio: Double?): SizeCaps? {
        val fitting = cam.sizes.filter { maxOf(it.w, it.h) <= maxLong && minOf(it.w, it.h) <= maxShort }
        if (fitting.isEmpty()) return cam.sizes.minByOrNull { it.w * it.h }
        val sameRatio = preferRatio?.let { pr -> fitting.filter { abs(it.w.toDouble() / it.h - pr) < 0.02 } }
        val pool = if (!sameRatio.isNullOrEmpty()) sameRatio else fitting
        return pool.maxByOrNull { it.w * it.h }
    }

    /** Największe obsługiwane FPS nie większe niż [cap]; gdy brak – najmniejsze dostępne. */
    fun fpsAtMost(size: SizeCaps?, cap: Int): Int? {
        val list = size?.fps ?: return null
        return list.filter { it <= cap }.maxOrNull() ?: list.minOrNull()
    }

    fun roundEv(ev: Float, cam: CameraCaps): Float {
        if (cam.evStep <= 0f) return 0f
        val lo = cam.evRange.getOrElse(0) { 0f }
        val hi = cam.evRange.getOrElse(1) { 0f }
        val steps = (ev / cam.evStep).roundToInt()
        val r = steps * cam.evStep
        return (Math.round(r.coerceIn(lo, hi) * 10000f) / 10000f)
    }

    fun codecSupportsSize(c: CodecCaps, w: Int, h: Int): Boolean =
        maxOf(w, h) <= maxOf(c.maxW, c.maxH) && minOf(w, h) <= minOf(c.maxW, c.maxH)
}

/**
 * Walidacja `set_params` (PROTOCOL.md 2.9): atomowo – albo wszystko się zgadza, albo błąd
 * `unsupported_param` z nazwą pola i polskim komunikatem. Pola zależne od kamery, których
 * PC nie podał, są dopasowywane do wybranej kamery (z ostrzeżeniem).
 */
object ParamValidator {
    private const val EPS = 1e-3f

    fun validate(current: StreamParams, patch: StreamParams, caps: Capabilities): ValidationResult {
        // 1. Sprawdzenia niezależne od kamery.
        patch.codec?.let { c ->
            if (caps.codecs.none { it.name == c }) {
                return err("codec", if (c == "h265") "Ten telefon nie ma sprzętowego enkodera H.265" else "Nieznany kodek: $c")
            }
        }
        patch.bitrate?.let {
            if (it !in CapsUtil.MIN_BITRATE..CapsUtil.MAX_BITRATE) {
                return err("bitrate", "Bitrate musi być w zakresie 0,1–100 Mb/s")
            }
        }
        patch.keyframeInterval?.let {
            if (it.isNaN() || it < 0.1f || it > 10f) return err("keyframe_interval", "Odstęp klatek kluczowych musi być w zakresie 0,1–10 s")
        }
        patch.rotation?.let { if (it !in listOf(0, 90, 180, 270)) return err("rotation", "Obrót musi wynosić 0, 90, 180 albo 270 stopni") }
        patch.fps?.let { if (it !in CapsUtil.ALLOWED_FPS) return err("fps", "Dozwolone FPS to 15, 24, 30, 60 i 120") }
        patch.screenOffS?.let { if (it !in 0..3600) return err("screen_off_s", "Czas wygaszania musi być w zakresie 0–3600 s") }
        patch.audio?.let { if (it && !caps.audio.available) return err("audio", "Mikrofon jest niedostępny (brak zgody albo sprzętu)") }
        patch.afMode?.let { if (it !in listOf("auto", "continuous", "manual")) return err("af_mode", "Nieznany tryb ostrości: $it") }
        patch.awb?.let { if (it !in AWB_MODES) return err("awb", "Nieznany balans bieli: $it") }
        patch.horizonLock?.let { if (it && !caps.features.horizonLock) return err("horizon_lock", "Telefon nie ma czujnika grawitacji – poziomowanie niedostępne") }

        // 2. Kamera docelowa.
        val merged0 = StreamParams.DEFAULT.merge(current).merge(patch)
        var cam = CapsUtil.camera(caps, merged0.cameraId)
        if (cam == null) {
            if (patch.cameraId != null) return err("camera_id", "Nie ma kamery o id ${patch.cameraId}")
            // Zapisane id kamery nie istnieje (np. inne urządzenie) – bierzemy pierwszą.
            cam = caps.cameras.firstOrNull() ?: return err("camera_id", "Telefon nie zgłasza żadnej kamery")
        }
        val warnings = ArrayList<String>()
        var p = merged0.copy(cameraId = cam.id)

        // 3. Pola podane przez PC – sprawdzane ściśle względem kamery.
        if (patch.width != null || patch.height != null) {
            if (CapsUtil.sizeCaps(cam, p.width, p.height) == null) {
                return err(if (patch.width != null) "width" else "height", "Kamera ${cam.label} nie obsługuje rozdzielczości ${p.width}x${p.height}")
            }
        }
        if (patch.fps != null) {
            val sc = CapsUtil.sizeCaps(cam, p.width, p.height) ?: CapsUtil.closestSize(cam, p.width ?: 1920, p.height ?: 1080)
            if (sc == null || patch.fps !in sc.fps) {
                return err("fps", "Ta kamera nie obsługuje ${patch.fps} FPS w rozdzielczości ${sc?.w ?: p.width}x${sc?.h ?: p.height}")
            }
        }
        patch.afMode?.let { if (it !in cam.afModes) return err("af_mode", "Kamera ${cam.label} nie obsługuje trybu ostrości \"$it\"") }
        patch.focusDistance?.let {
            if (it < 0f || (cam.minFocusDistance > 0f && it > cam.minFocusDistance + EPS)) {
                return err("focus_distance", "Odległość ostrzenia musi być w zakresie 0–${cam.minFocusDistance} dioptrii")
            }
        }
        patch.ev?.let {
            val lo = cam.evRange.getOrElse(0) { 0f }
            val hi = cam.evRange.getOrElse(1) { 0f }
            if (it < lo - EPS || it > hi + EPS) return err("ev", "Kompensacja ekspozycji musi być w zakresie $lo..$hi EV")
        }
        if (patch.manualExposure == true && !cam.manualSensor) {
            return err("manual_exposure", "Kamera ${cam.label} nie obsługuje ręcznej ekspozycji")
        }
        if (cam.manualSensor) {
            patch.iso?.let { iso ->
                val r = cam.isoRange
                if (r != null && r.size == 2 && (iso < r[0] || iso > r[1])) return err("iso", "ISO musi być w zakresie ${r[0]}–${r[1]}")
            }
            patch.exposureNs?.let { e ->
                val r = cam.exposureNsRange
                if (r != null && r.size == 2 && (e < r[0] || e > r[1])) return err("exposure_ns", "Czas naświetlania poza zakresem kamery")
            }
        }
        patch.awb?.let { if (it != "auto" && it !in cam.awbModes) return err("awb", "Kamera ${cam.label} nie obsługuje balansu bieli \"$it\"") }
        patch.zoom?.let {
            if (it < cam.zoom.min - EPS || it > cam.zoom.max + EPS) return err("zoom", "Zoom musi być w zakresie ${cam.zoom.min}–${cam.zoom.max}")
        }
        if (patch.torch == true && !cam.flash) return err("torch", "Kamera ${cam.label} nie ma latarki")
        if (patch.hdr == true) {
            if (!cam.hdr) return err("hdr", "Kamera ${cam.label} nie obsługuje HDR (HLG10)")
            if (patch.codec == "h264") return err("hdr", "HDR wymaga kodeka H.265")
            if (p.night == true) return err("hdr", "HDR i tryb nocny nie mogą działać jednocześnie")
        }
        if (patch.night == true) {
            if (!cam.nightExtension && !cam.nightScene) return err("night", "Kamera ${cam.label} nie ma trybu nocnego")
            if (p.hdr == true && patch.hdr != false) return err("night", "Tryb nocny i HDR nie mogą działać jednocześnie")
        }
        if (patch.codec == "h264" && p.hdr == true && patch.hdr == null) return err("codec", "HDR wymaga kodeka H.265 – najpierw wyłącz HDR")

        // 4. HDR wymusza H.265.
        if (p.hdr == true && p.codec != "h265") {
            if (caps.codecs.none { it.name == "h265" && it.main10 }) return err("hdr", "Brak enkodera HEVC Main10")
            p = p.copy(codec = "h265")
            warnings += "HDR wymaga H.265 – przełączono kodek na H.265"
        }

        // 5. Dopasowanie pól, których PC nie podał, do kamery.
        val (norm, w2) = normalize(p, cam, caps)
        warnings += w2
        val codec = caps.codecs.firstOrNull { it.name == norm.codec }
        if (codec != null && !CapsUtil.codecSupportsSize(codec, norm.width!!, norm.height!!)) {
            return err(if (patch.codec != null) "codec" else "width", "Enkoder ${norm.codec} nie obsługuje ${norm.width}x${norm.height}")
        }
        return ValidationResult.Ok(norm, warnings)
    }

    /** Dopasowuje pełne parametry do kamery (bez błędów – tylko poprawki z ostrzeżeniami). */
    fun normalize(params: StreamParams, cam: CameraCaps, caps: Capabilities): Pair<StreamParams, List<String>> {
        val w = ArrayList<String>()
        var p = StreamParams.DEFAULT.merge(params).copy(cameraId = cam.id)
        var size = CapsUtil.sizeCaps(cam, p.width, p.height)
        if (size == null) {
            size = CapsUtil.closestSize(cam, p.width!!, p.height!!)
            if (size != null) {
                w += "Rozdzielczość ${p.width}x${p.height} niedostępna – używam ${size.w}x${size.h}"
                p = p.copy(width = size.w, height = size.h)
            }
        }
        if (size != null && p.fps !in size.fps) {
            val f = CapsUtil.fpsAtMost(size, p.fps!!)
            if (f != null) {
                w += "${p.fps} FPS niedostępne – używam $f FPS"
                p = p.copy(fps = f)
            }
        }
        if (caps.codecs.none { it.name == p.codec }) p = p.copy(codec = "h264")
        if (p.afMode !in cam.afModes) {
            val af = listOf("continuous", "auto", "manual").firstOrNull { it in cam.afModes }
            if (af != null) p = p.copy(afMode = af)
        }
        if (cam.minFocusDistance > 0f) p = p.copy(focusDistance = p.focusDistance!!.coerceIn(0f, cam.minFocusDistance))
        if (cam.evStep > 0f) p = p.copy(ev = CapsUtil.roundEv(p.ev!!, cam)) else if (p.ev != 0f) p = p.copy(ev = 0f)
        if (!cam.manualSensor && p.manualExposure == true) {
            w += "Ręczna ekspozycja niedostępna w tej kamerze – wyłączono"
            p = p.copy(manualExposure = false)
        }
        if (cam.manualSensor) {
            cam.isoRange?.takeIf { it.size == 2 }?.let { p = p.copy(iso = p.iso!!.coerceIn(it[0], it[1])) }
            cam.exposureNsRange?.takeIf { it.size == 2 }?.let { p = p.copy(exposureNs = p.exposureNs!!.coerceIn(it[0], it[1])) }
        }
        if (p.awb != "auto" && p.awb !in cam.awbModes) p = p.copy(awb = "auto")
        val z = p.zoom!!.coerceIn(cam.zoom.min, cam.zoom.max)
        if (z != p.zoom) p = p.copy(zoom = z)
        if (p.torch == true && !cam.flash) {
            w += "Ta kamera nie ma latarki – wyłączono"
            p = p.copy(torch = false)
        }
        if (p.stabilization == true && !cam.ois && !cam.eis) {
            w += "Ta kamera nie ma stabilizacji obrazu"
        }
        if (p.hdr == true && !cam.hdr) {
            w += "Ta kamera nie obsługuje HDR – wyłączono"
            p = p.copy(hdr = false)
        }
        if (p.night == true && !cam.nightExtension && !cam.nightScene) {
            w += "Ta kamera nie ma trybu nocnego – wyłączono"
            p = p.copy(night = false)
        }
        if (p.audio == true && !caps.audio.available) p = p.copy(audio = false)
        if (p.horizonLock == true && p.hdr == true) w += "Poziomowanie horyzontu nie działa w trybie HDR"
        return p to w
    }

    val AWB_MODES = listOf("auto", "incandescent", "fluorescent", "warm_fluorescent", "daylight", "cloudy", "twilight", "shade")

    private fun err(param: String, msg: String) = ValidationResult.Error(param, msg)
}
