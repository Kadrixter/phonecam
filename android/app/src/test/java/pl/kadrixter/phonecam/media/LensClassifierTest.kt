package pl.kadrixter.phonecam.media

import org.junit.Assert.assertEquals
import org.junit.Test

class LensClassifierTest {
    @Test
    fun classifiesByFocalRelativeToMain() {
        val r = LensClassifier.classify(
            listOf(
                LensCandidate("0", "back", 25f, false),
                LensCandidate("1", "front", 24f, false),
                LensCandidate("0:2", "back", 14f, true),
                LensCandidate("0:3", "back", 120f, true),
                LensCandidate("4", "front", 17f, false),
                LensCandidate("5", "external", 30f, false),
            ),
        )
        assertEquals(LensLabel("wide", "Tył – szeroki"), r["0"])
        assertEquals(LensLabel("wide", "Przód"), r["1"])
        assertEquals(LensLabel("ultrawide", "Tył – ultrawide"), r["0:2"])
        assertEquals(LensLabel("tele", "Tył – tele"), r["0:3"])
        assertEquals(LensLabel("ultrawide", "Przód – szeroki"), r["4"])
        assertEquals("Zewnętrzna", r["5"]!!.label)
    }

    @Test
    fun duplicatesAreNumbered() {
        val r = LensClassifier.classify(
            listOf(LensCandidate("0", "back", 25f, false), LensCandidate("2", "back", 26f, false)),
        )
        assertEquals("Tył – szeroki", r["0"]!!.label)
        assertEquals("Tył – szeroki 2", r["2"]!!.label)
    }

    @Test
    fun equivalentFocal() {
        // Matryca 36x24 (pełna klatka) -> ekwiwalent równy ogniskowej.
        assertEquals(50f, LensClassifier.equivalentFocal(50f, 36f, 24f), 0.1f)
        assertEquals(0f, LensClassifier.equivalentFocal(0f, 6f, 4f), 0f)
    }
}
