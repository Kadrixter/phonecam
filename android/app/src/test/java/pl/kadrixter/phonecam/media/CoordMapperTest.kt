package pl.kadrixter.phonecam.media

import org.junit.Assert.assertEquals
import org.junit.Test

class CoordMapperTest {
    private fun assertPoint(ex: Float, ey: Float, p: Pair<Float, Float>) {
        assertEquals(ex, p.first, 1e-5f)
        assertEquals(ey, p.second, 1e-5f)
    }

    @Test
    fun rotationMapsCornersClockwise() {
        // Obrót o 90 w prawo: lewy górny róg wyniku pochodzi z lewego dolnego rogu źródła.
        assertPoint(0f, 1f, CoordMapper.outputToSource(0f, 0f, 90, false))
        assertPoint(0f, 0f, CoordMapper.outputToSource(1f, 0f, 90, false))
        assertPoint(0f, 0f, CoordMapper.outputToSource(1f, 1f, 180, false))
        assertPoint(1f, 0f, CoordMapper.outputToSource(0f, 0f, 270, false))
        assertPoint(0.25f, 0.75f, CoordMapper.outputToSource(0.25f, 0.75f, 0, false))
    }

    @Test
    fun mirrorFlipsHorizontallyAfterRotation() {
        assertPoint(0.75f, 0.5f, CoordMapper.outputToSource(0.25f, 0.5f, 0, true))
        // 90 + lustro: lewy górny róg wyniku = prawy górny róg obrazu obróconego = lewy górny źródła.
        assertPoint(0f, 0f, CoordMapper.outputToSource(0f, 0f, 90, true))
    }

    @Test
    fun encodedSizeSwapsOnQuarterTurns() {
        assertEquals(1080 to 1920, CoordMapper.encodedSize(1920, 1080, 90))
        assertEquals(1920 to 1080, CoordMapper.encodedSize(1920, 1080, 180))
    }

    @Test
    fun zoomCropIsCentered() {
        assertEquals(IntRect(1000, 750, 3000, 2250), CoordMapper.cropForZoom(4000, 3000, 2f))
        assertEquals(IntRect(0, 0, 4000, 3000), CoordMapper.cropForZoom(4000, 3000, 0.5f))
    }

    @Test
    fun visibleRegionCropsToStreamAspect() {
        // Sensor 4:3, strumień 16:9 -> obcięta góra i dół.
        assertEquals(IntRect(0, 375, 4000, 2625), CoordMapper.visibleRegion(IntRect(0, 0, 4000, 3000), 1920, 1080))
    }

    @Test
    fun tapCenterMapsToSensorCenter() {
        val r = CoordMapper.tapToMeteringRect(0.5f, 0.5f, 90, true, IntRect(0, 0, 4000, 3000), 1920, 1080, 4000, 3000)
        assertEquals(2000, (r.left + r.right) / 2)
        assertEquals(1500, (r.top + r.bottom) / 2)
    }

    @Test
    fun tapTopLeftWithRotation() {
        // Bez lustra, obrót 90: lewy górny róg obrazu = lewy dolny róg widocznego obszaru sensora.
        val r = CoordMapper.tapToMeteringRect(0f, 0f, 90, false, IntRect(0, 0, 4000, 3000), 1920, 1080, 4000, 3000, 0.1f)
        // Punkt (0, 2625), połowa boku = 2250 * 0,1 / 2 = 112,5 px.
        assertEquals(0, r.left)
        assertEquals(2513, r.top)
        assertEquals(2738, r.bottom)
        assertEquals(113, r.right)
    }

    // ---- poziomowanie horyzontu ----

    private fun assertPt(eu: Float, ev: Float, p: Pair<Float, Float>) {
        assertEquals(eu, p.first, 1e-4f)
        assertEquals(ev, p.second, 1e-4f)
    }

    @Test
    fun levelScaleIsOneWhenStraight() {
        assertEquals(1f, CoordMapper.levelScale(0f, 1920, 1080), 1e-5f)
        assertEquals(1f, CoordMapper.levelScale(180f, 1920, 1080), 1e-5f)
    }

    @Test
    fun levelScaleQuarterTurnOfWideFrame() {
        // Obraz 16:9 obrócony o 90° musi zostać przybliżony 16/9 razy, żeby wypełnić kadr.
        assertEquals(1920f / 1080f, CoordMapper.levelScale(90f, 1920, 1080), 1e-4f)
        assertEquals(1f, CoordMapper.levelScale(90f, 1000, 1000), 1e-5f)
    }

    @Test
    fun levelScaleSmallTilt() {
        // 10° w 16:9: max((w cos + h sin)/w, (w sin + h cos)/h)
        val a = Math.toRadians(10.0)
        val expected = maxOf((1920 * Math.cos(a) + 1080 * Math.sin(a)) / 1920, (1920 * Math.sin(a) + 1080 * Math.cos(a)) / 1080).toFloat()
        assertEquals(expected, CoordMapper.levelScale(10f, 1920, 1080), 1e-4f)
        assertEquals(expected, CoordMapper.levelScale(-10f, 1920, 1080), 1e-4f)
    }

    @Test
    fun leveledWithZeroAngleEqualsPlain() {
        for (rot in listOf(0, 90, 180, 270)) for (m in listOf(false, true)) {
            val a = CoordMapper.outputToSource(0.2f, 0.7f, rot, m)
            val b = CoordMapper.outputToSourceLeveled(0.2f, 0.7f, rot, m, 0f, 1920, 1080)
            assertPt(a.first, a.second, b)
        }
    }

    @Test
    fun leveledQuarterTurnRotatesContentLeft() {
        // Treść obrócona w lewo o 90°: góra kadru pokazuje to, co było po prawej.
        assertPt(1f, 0.5f, CoordMapper.outputToSourceLeveled(0.5f, 0f, 0, false, 90f, 1000, 1000))
        assertPt(0f, 0.5f, CoordMapper.outputToSourceLeveled(0.5f, 1f, 0, false, 90f, 1000, 1000))
        assertPt(0.5f, 0f, CoordMapper.outputToSourceLeveled(0f, 0.5f, 0, false, 90f, 1000, 1000))
        // Środek zawsze zostaje na środku.
        assertPt(0.5f, 0.5f, CoordMapper.outputToSourceLeveled(0.5f, 0.5f, 90, true, 37f, 1920, 1080))
    }

    @Test
    fun leveledCornersStayInsideSource() {
        for (deg in -180..180 step 5) for ((u, v) in listOf(0f to 0f, 1f to 0f, 0f to 1f, 1f to 1f)) {
            val (s, t) = CoordMapper.outputToSourceLeveled(u, v, 90, false, deg.toFloat(), 1080, 1920)
            assert(s in -1e-3f..1.001f && t in -1e-3f..1.001f) { "kąt $deg róg ($u,$v) -> ($s,$t)" }
        }
    }

    @Test
    fun deviceRollFromGravity() {
        assertEquals(0f, CoordMapper.deviceRoll(0f, 9.81f)!!, 1e-4f)
        assertEquals(90f, CoordMapper.deviceRoll(9.81f, 0f)!!, 1e-4f)
        assertEquals(-90f, CoordMapper.deviceRoll(-9.81f, 0f)!!, 1e-4f)
        assertEquals(180f, kotlin.math.abs(CoordMapper.deviceRoll(0f, -9.81f)!!), 1e-4f)
        assertEquals(null, CoordMapper.deviceRoll(0.5f, 0.5f))
    }

    @Test
    fun levelAngleBackAndFront() {
        // Tył, sensor 90, obrót 90 (pion): telefon prosto -> 0, przechylony w lewo o 90° -> treść w lewo o 90°.
        assertEquals(0f, CoordMapper.levelAngle(0f, 90, false, 90), 1e-4f)
        assertEquals(90f, CoordMapper.levelAngle(90f, 90, false, 90), 1e-4f)
        // Obrót 0 (kadr poziomy) przy pionowym telefonie: treść trzeba obrócić o 90° w prawo.
        assertEquals(-90f, CoordMapper.levelAngle(0f, 90, false, 0), 1e-4f)
        // Przód: odwrotny kierunek przechyłu.
        assertEquals(-90f, CoordMapper.levelAngle(90f, 270, true, 270), 1e-4f)
        assertEquals(180f, kotlin.math.abs(CoordMapper.levelAngle(180f, 90, false, 90)), 1e-4f)
    }

    @Test
    fun normalize180Wraps() {
        assertEquals(-170f, CoordMapper.normalize180(190f), 1e-4f)
        assertEquals(170f, CoordMapper.normalize180(-190f), 1e-4f)
        assertEquals(0f, CoordMapper.normalize180(720f), 1e-4f)
    }
}
