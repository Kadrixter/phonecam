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
}
