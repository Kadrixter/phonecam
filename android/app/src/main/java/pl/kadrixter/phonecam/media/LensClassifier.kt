package pl.kadrixter.phonecam.media

import kotlin.math.sqrt

/** Kandydat do klasyfikacji obiektywu (czyste dane – testowalne bez Androida). */
data class LensCandidate(
    val key: String,
    /** "back", "front", "external". */
    val facing: String,
    /** Ogniskowa w ekwiwalencie 35 mm (0 = nieznana). */
    val equivFocalMm: Float,
    val isPhysical: Boolean,
)

data class LensLabel(val lens: String, val label: String)

/**
 * Ustala typ obiektywu po ogniskowej względem głównej kamery danej strony (pierwszej
 * logicznej na liście): wyraźnie krótsza = ultrawide, wyraźnie dłuższa = tele.
 * Etykiety jak w PROTOCOL.md 2.10; duplikaty dostają numer (" 2", " 3").
 */
object LensClassifier {
    const val ULTRAWIDE_RATIO = 0.8f
    const val TELE_RATIO = 1.4f

    /** Ekwiwalent 35 mm z ogniskowej i fizycznego rozmiaru matrycy (przekątna 43,27 mm). */
    fun equivalentFocal(focalMm: Float, sensorWmm: Float, sensorHmm: Float): Float {
        val diag = sqrt(sensorWmm * sensorWmm + sensorHmm * sensorHmm)
        if (focalMm <= 0f || diag <= 0f) return 0f
        return focalMm * 43.27f / diag
    }

    fun classify(cands: List<LensCandidate>): Map<String, LensLabel> {
        val mainFocal = HashMap<String, Float>()
        for (c in cands) {
            if (!c.isPhysical && c.facing !in mainFocal) mainFocal[c.facing] = c.equivFocalMm
        }
        val result = LinkedHashMap<String, LensLabel>()
        val used = HashMap<String, Int>()
        for (c in cands) {
            val main = mainFocal[c.facing] ?: c.equivFocalMm
            val ratio = if (main > 0f && c.equivFocalMm > 0f) c.equivFocalMm / main else 1f
            val lens = when {
                c.facing == "external" -> "wide"
                ratio < ULTRAWIDE_RATIO -> "ultrawide"
                ratio > TELE_RATIO -> "tele"
                else -> "wide"
            }
            val base = when (c.facing) {
                "back" -> when (lens) {
                    "ultrawide" -> "Tył – ultrawide"
                    "tele" -> "Tył – tele"
                    else -> "Tył – szeroki"
                }
                "front" -> when (lens) {
                    "ultrawide" -> "Przód – szeroki"
                    "tele" -> "Przód – tele"
                    else -> "Przód"
                }
                else -> "Zewnętrzna"
            }
            val n = (used[base] ?: 0) + 1
            used[base] = n
            result[c.key] = LensLabel(lens, if (n == 1) base else "$base $n")
        }
        return result
    }
}
