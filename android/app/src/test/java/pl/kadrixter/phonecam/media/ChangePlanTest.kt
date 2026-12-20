package pl.kadrixter.phonecam.media

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import pl.kadrixter.phonecam.protocol.StreamParams

class ChangePlanTest {
    private val base = StreamParams.DEFAULT

    @Test
    fun heavyFieldsReconfigure() {
        for (p in listOf(
            base.copy(cameraId = "1"), base.copy(width = 1280, height = 720), base.copy(fps = 60),
            base.copy(codec = "h265"), base.copy(hdr = true), base.copy(night = true), base.copy(keyframeInterval = 2f),
        )) {
            val plan = ChangePlan.between(base, p, hdr = false)
            assertTrue("$p", plan.reconfigure)
            assertFalse(plan.request)
        }
    }

    @Test
    fun lightFieldsOnlyRequest() {
        val plan = ChangePlan.between(base, base.copy(torch = true, zoom = 2f, ev = 1f), hdr = false)
        assertFalse(plan.reconfigure)
        assertTrue(plan.request)
        assertFalse(plan.bitrate)
    }

    @Test
    fun bitrateIsLive() {
        val plan = ChangePlan.between(base, base.copy(bitrate = 2_000_000), hdr = false)
        assertEquals(ChangePlan(reconfigure = false, request = false, bitrate = true, glTransform = false, preview = false, audio = false), plan)
    }

    @Test
    fun rotationInSdr() {
        // 0 -> 180: ten sam kształt, tylko transformacja GL.
        val half = ChangePlan.between(base, base.copy(rotation = 180), hdr = false)
        assertFalse(half.reconfigure)
        assertTrue(half.glTransform)
        // 0 -> 90: zamiana wymiarów enkodera.
        assertTrue(ChangePlan.between(base, base.copy(rotation = 90), hdr = false).reconfigure)
        // Lustro w SDR – tylko GL.
        assertFalse(ChangePlan.between(base, base.copy(mirror = true), hdr = false).reconfigure)
    }

    @Test
    fun rotationAndPreviewInHdrReconfigure() {
        val hdr = base.copy(hdr = true, codec = "h265")
        assertTrue(ChangePlan.between(hdr, hdr.copy(mirror = true), hdr = true).reconfigure)
        assertTrue(ChangePlan.between(hdr, hdr.copy(preview = false), hdr = true).reconfigure)
        assertFalse(ChangePlan.between(base, base.copy(preview = false), hdr = false).reconfigure)
    }

    @Test
    fun horizonLockIsLive() {
        val plan = ChangePlan.between(base, base.copy(horizonLock = true), hdr = false)
        assertFalse(plan.reconfigure)
        assertTrue(plan.leveling)
        assertFalse(ChangePlan.between(base, base.copy(bitrate = 4_000_000), hdr = false).leveling)
    }
}
