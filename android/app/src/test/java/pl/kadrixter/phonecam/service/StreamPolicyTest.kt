package pl.kadrixter.phonecam.service

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Test
import pl.kadrixter.phonecam.protocol.StreamParams
import pl.kadrixter.phonecam.protocol.TestCaps

class StreamPolicyTest {
    private val user = StreamParams.DEFAULT.copy(width = 1920, height = 1080, fps = 60, bitrate = 10_000_000)

    @Test
    fun noConstraintsKeepsParams() {
        val r = StreamPolicy.effective(user, TestCaps.back, ThermalReduction.NONE, 80)
        assertEquals(user, r.params)
        assertEquals(0, r.notes.size)
    }

    @Test
    fun moderateCutsBitrateAndFps() {
        val r = StreamPolicy.effective(user, TestCaps.back, ThermalReduction.MODERATE, 80).params
        assertEquals(7_000_000, r.bitrate)
        assertEquals(30, r.fps)
        assertEquals(1920, r.width)
    }

    @Test
    fun severeLimitsTo720p24And3Mbps() {
        val r = StreamPolicy.effective(user.copy(width = 3840, height = 2160, fps = 30), TestCaps.back, ThermalReduction.SEVERE, 80).params
        assertEquals(1280, r.width)
        assertEquals(720, r.height)
        assertEquals(24, r.fps)
        assertEquals(3_000_000, r.bitrate)
    }

    @Test
    fun batterySaver() {
        val r = StreamPolicy.effective(user.copy(batterySaver = true, screenOffS = 0, preview = true), TestCaps.back, ThermalReduction.NONE, 80).params
        assertEquals(24, r.fps)
        assertEquals(false, r.preview)
        assertEquals(5, r.screenOffS)
        val low = StreamPolicy.effective(user.copy(batterySaver = true), TestCaps.back, ThermalReduction.NONE, 15).params
        assertEquals(15, low.fps)
    }

    @Test
    fun nightSceneDropsFps() {
        val r = StreamPolicy.effective(user.copy(fps = 30, night = true), TestCaps.back, ThermalReduction.NONE, 80)
        assertEquals(15, r.params.fps)
        assertEquals(1, r.notes.size)
    }

    @Test
    fun governorEscalatesImmediatelyAndRestoresAfterCalm() {
        val g = ThermalGovernor(calmMs = 60_000)
        assertNull(g.update(ThermalStatus.NONE, 30f, 0))
        assertEquals("reduced", g.update(ThermalStatus.MODERATE, 30f, 1_000))
        assertEquals(ThermalReduction.MODERATE, g.reduction)
        assertEquals("reduced", g.update(ThermalStatus.SEVERE, 30f, 2_000))
        // Spadek do moderate nie zdejmuje ograniczeń.
        assertNull(g.update(ThermalStatus.MODERATE, 30f, 3_000))
        assertEquals(ThermalReduction.SEVERE, g.reduction)
        assertNull(g.update(ThermalStatus.LIGHT, 30f, 10_000))
        assertNull(g.update(ThermalStatus.NONE, 30f, 69_999))
        // Krótki skok resetuje odliczanie.
        assertNull(g.update(ThermalStatus.MODERATE, 30f, 50_000))
        assertNull(g.update(ThermalStatus.NONE, 30f, 60_000))
        assertNull(g.update(ThermalStatus.NONE, 30f, 119_999))
        assertEquals("restored", g.update(ThermalStatus.NONE, 30f, 120_000))
        assertEquals(ThermalReduction.NONE, g.reduction)
    }

    @Test
    fun batteryTemperatureAlsoCounts() {
        val g = ThermalGovernor()
        assertEquals("reduced", g.update(ThermalStatus.NONE, 46f, 0))
        assertEquals(ThermalReduction.MODERATE, g.reduction)
        assertEquals("reduced", g.update(ThermalStatus.NONE, 51f, 1))
        assertEquals(ThermalReduction.SEVERE, g.reduction)
    }

    @Test
    fun statusMapping() {
        assertEquals(ThermalStatus.SEVERE, ThermalStatus.fromPowerManager(3))
        assertEquals("shutdown", ThermalStatus.fromPowerManager(6).wire)
        assertEquals(ThermalStatus.NONE, ThermalStatus.fromPowerManager(-1))
    }
}
