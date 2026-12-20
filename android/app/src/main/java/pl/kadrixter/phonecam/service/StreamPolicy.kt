package pl.kadrixter.phonecam.service

import pl.kadrixter.phonecam.protocol.CameraCaps
import pl.kadrixter.phonecam.protocol.CapsUtil
import pl.kadrixter.phonecam.protocol.StreamParams

/** Stan termiczny w nazwach z protokołu (PROTOCOL.md 2.11), kolejność = waga. */
enum class ThermalStatus(val wire: String) {
    NONE("none"), LIGHT("light"), MODERATE("moderate"), SEVERE("severe"),
    CRITICAL("critical"), EMERGENCY("emergency"), SHUTDOWN("shutdown");

    companion object {
        /** Mapowanie z PowerManager.THERMAL_STATUS_* (0..6 – te same wartości i kolejność). */
        fun fromPowerManager(v: Int): ThermalStatus = entries.getOrElse(v.coerceIn(0, 6)) { NONE }

        /**
         * Status wyliczony z temperatury baterii – zabezpieczenie na Androidzie < 10 i na
         * urządzeniach, które słabo raportują getCurrentThermalStatus().
         */
        fun fromBatteryTemp(tempC: Float?): ThermalStatus = when {
            tempC == null -> NONE
            tempC >= 50f -> SEVERE
            tempC >= 45f -> MODERATE
            tempC >= 42f -> LIGHT
            else -> NONE
        }
    }
}

/** Poziom ograniczeń narzucanych przez termikę (PROTOCOL.md 5). */
enum class ThermalReduction { NONE, MODERATE, SEVERE }

/**
 * Maszyna stanów termiki: natychmiast zaostrza ograniczenia, a znosi je dopiero po
 * [calmMs] nieprzerwanego spokoju (none/light). Czysta logika – czas podawany z zewnątrz.
 */
class ThermalGovernor(private val calmMs: Long = 60_000L) {
    var reduction: ThermalReduction = ThermalReduction.NONE
        private set
    var lastStatus: ThermalStatus = ThermalStatus.NONE
        private set
    private var calmSince: Long? = null

    /** Zwraca "reduced", "restored" albo null, gdy poziom ograniczeń się nie zmienił. */
    fun update(status: ThermalStatus, batteryTempC: Float?, nowMs: Long): String? {
        val eff = maxOf(status, ThermalStatus.fromBatteryTemp(batteryTempC))
        lastStatus = eff
        val target = when {
            eff >= ThermalStatus.SEVERE -> ThermalReduction.SEVERE
            eff == ThermalStatus.MODERATE -> ThermalReduction.MODERATE
            else -> ThermalReduction.NONE
        }
        if (target > reduction) {
            reduction = target
            calmSince = null
            return "reduced"
        }
        if (eff <= ThermalStatus.LIGHT) {
            val since = calmSince ?: nowMs.also { calmSince = it }
            if (reduction != ThermalReduction.NONE && nowMs - since >= calmMs) {
                reduction = ThermalReduction.NONE
                calmSince = null
                return "restored"
            }
        } else {
            calmSince = null
        }
        return null
    }
}

/**
 * Wylicza parametry faktycznie używane ("efektywne") z parametrów użytkownika, termiki,
 * trybu oszczędzania baterii i trybu nocnego (PROTOCOL.md 5). Czyste funkcje.
 */
object StreamPolicy {
    const val SEVERE_MAX_LONG = 1280
    const val SEVERE_MAX_SHORT = 720
    const val SEVERE_MAX_FPS = 24
    const val SEVERE_MAX_BITRATE = 3_000_000
    const val MODERATE_MAX_FPS = 30
    const val MODERATE_BITRATE_FACTOR = 0.7
    const val SAVER_MAX_FPS = 24
    const val SAVER_LOW_BATTERY_FPS = 15
    const val SAVER_LOW_BATTERY_LEVEL = 20
    const val SAVER_SCREEN_OFF_S = 5
    const val NIGHT_SCENE_FPS = 15

    data class Result(val params: StreamParams, val notes: List<String>)

    /** Tryb nocny realizowany przez scene mode (a nie rozszerzenie) – zbijamy FPS. */
    fun usesNightScene(p: StreamParams, cam: CameraCaps?): Boolean =
        p.night == true && cam != null && !cam.nightExtension && cam.nightScene

    fun effective(
        user: StreamParams,
        cam: CameraCaps?,
        reduction: ThermalReduction,
        batteryLevel: Int?,
    ): Result {
        var p = user
        val notes = ArrayList<String>()
        fun capFps(cap: Int, why: String) {
            val cur = p.fps ?: return
            if (cur <= cap) return
            val size = cam?.let { CapsUtil.sizeCaps(it, p.width, p.height) }
            val f = if (size != null) CapsUtil.fpsAtMost(size, cap) ?: cap else cap
            if (f < cur) {
                p = p.copy(fps = f)
                notes += "$why: $f FPS"
            }
        }

        if (usesNightScene(p, cam)) {
            capFps(NIGHT_SCENE_FPS, "Tryb nocny: rozszerzenie niedostępne, używam CONTROL_SCENE_MODE_NIGHT i dłuższego naświetlania")
        }

        if (p.batterySaver == true) {
            val low = batteryLevel != null && batteryLevel < SAVER_LOW_BATTERY_LEVEL
            capFps(if (low) SAVER_LOW_BATTERY_FPS else SAVER_MAX_FPS, if (low) "Oszczędzanie baterii (poniżej 20%)" else "Oszczędzanie baterii")
            if (p.preview != false) p = p.copy(preview = false)
            val so = p.screenOffS ?: 0
            if (so == 0 || so > SAVER_SCREEN_OFF_S) p = p.copy(screenOffS = SAVER_SCREEN_OFF_S)
        }

        if (reduction >= ThermalReduction.SEVERE && cam != null) {
            val w = p.width ?: 0
            val h = p.height ?: 0
            if (maxOf(w, h) > SEVERE_MAX_LONG || minOf(w, h) > SEVERE_MAX_SHORT) {
                val s = CapsUtil.largestSizeWithin(cam, SEVERE_MAX_LONG, SEVERE_MAX_SHORT, if (h > 0) w.toDouble() / h else null)
                if (s != null && (s.w != w || s.h != h)) {
                    p = p.copy(width = s.w, height = s.h)
                    notes += "Przegrzanie: rozdzielczość obniżona do ${s.w}x${s.h}"
                }
            }
            // Po zmianie rozmiaru FPS musi być dostępne dla nowego rozmiaru.
            val size = CapsUtil.sizeCaps(cam, p.width, p.height)
            if (size != null && p.fps !in size.fps) {
                CapsUtil.fpsAtMost(size, p.fps ?: SEVERE_MAX_FPS)?.let { p = p.copy(fps = it) }
            }
        }
        if (reduction >= ThermalReduction.MODERATE) {
            val b = p.bitrate ?: 0
            var nb = (b * MODERATE_BITRATE_FACTOR).toInt()
            if (reduction >= ThermalReduction.SEVERE) nb = minOf(nb, SEVERE_MAX_BITRATE)
            nb = nb.coerceAtLeast(CapsUtil.MIN_BITRATE)
            if (nb < b) {
                p = p.copy(bitrate = nb)
                notes += "Przegrzanie: bitrate obniżony do ${"%.1f".format(nb / 1_000_000.0)} Mb/s"
            }
            capFps(if (reduction >= ThermalReduction.SEVERE) SEVERE_MAX_FPS else MODERATE_MAX_FPS, "Przegrzanie: FPS ograniczone")
        }
        return Result(p, notes)
    }
}
