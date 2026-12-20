package pl.kadrixter.phonecam.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class ParamValidationTest {
    private val base = StreamParams.DEFAULT
    private val caps = TestCaps.caps

    private fun ok(r: ValidationResult): ValidationResult.Ok {
        assertTrue("oczekiwano Ok, jest $r", r is ValidationResult.Ok)
        return r as ValidationResult.Ok
    }

    private fun error(r: ValidationResult, param: String) {
        assertTrue("oczekiwano błędu, jest $r", r is ValidationResult.Error)
        assertEquals(param, (r as ValidationResult.Error).param)
        assertTrue(r.message.isNotBlank())
    }

    @Test
    fun acceptsSupportedChange() {
        val r = ok(ParamValidator.validate(base, StreamParams(fps = 60, bitrate = 12_000_000), caps))
        assertEquals(60, r.params.fps)
        assertEquals(12_000_000, r.params.bitrate)
    }

    @Test
    fun rejectsFpsNotSupportedForSize() {
        error(ParamValidator.validate(base, StreamParams(width = 3840, height = 2160, fps = 60), caps), "fps")
        error(ParamValidator.validate(base, StreamParams(fps = 120), caps), "fps")
        error(ParamValidator.validate(base, StreamParams(fps = 25), caps), "fps")
    }

    @Test
    fun rejectsUnknownSizeAndCamera() {
        error(ParamValidator.validate(base, StreamParams(width = 1000, height = 1000), caps), "width")
        error(ParamValidator.validate(base, StreamParams(cameraId = "9"), caps), "camera_id")
    }

    @Test
    fun switchingCameraNormalizesDependentFields() {
        val cur = base.copy(fps = 60, torch = true, afMode = "manual", zoom = 5f)
        val r = ok(ParamValidator.validate(cur, StreamParams(cameraId = "1"), caps))
        assertEquals("1", r.params.cameraId)
        assertEquals(30, r.params.fps)
        assertEquals(false, r.params.torch)
        assertEquals("continuous", r.params.afMode)
        assertEquals(1f, r.params.zoom!!, 0.001f)
        assertTrue(r.warnings.isNotEmpty())
    }

    @Test
    fun torchOnFrontIsError() {
        error(ParamValidator.validate(base, StreamParams(cameraId = "1", torch = true), caps), "torch")
    }

    @Test
    fun manualExposureRanges() {
        ok(ParamValidator.validate(base, StreamParams(manualExposure = true, iso = 800, exposureNs = 10_000_000), caps))
        error(ParamValidator.validate(base, StreamParams(manualExposure = true, iso = 6400), caps), "iso")
        error(ParamValidator.validate(base.copy(cameraId = "1"), StreamParams(manualExposure = true), caps), "manual_exposure")
    }

    @Test
    fun evIsRoundedToStep() {
        val r = ok(ParamValidator.validate(base, StreamParams(ev = 0.4f), caps))
        assertEquals(1f / 3f, r.params.ev!!, 0.001f)
        error(ParamValidator.validate(base, StreamParams(ev = 3f), caps), "ev")
    }

    @Test
    fun hdrForcesHevcAndExcludesNight() {
        val r = ok(ParamValidator.validate(base, StreamParams(hdr = true), caps))
        assertEquals("h265", r.params.codec)
        error(ParamValidator.validate(base, StreamParams(hdr = true, codec = "h264"), caps), "hdr")
        error(ParamValidator.validate(base.copy(night = true), StreamParams(hdr = true), caps), "hdr")
        error(ParamValidator.validate(base.copy(hdr = true, codec = "h265"), StreamParams(codec = "h264"), caps), "codec")
        error(ParamValidator.validate(base, StreamParams(cameraId = "1", hdr = true), caps), "hdr")
    }

    @Test
    fun nightRequiresSupport() {
        ok(ParamValidator.validate(base, StreamParams(night = true), caps))
        error(ParamValidator.validate(base, StreamParams(cameraId = "1", night = true), caps), "night")
    }

    @Test
    fun audioRequiresPermission() {
        error(ParamValidator.validate(base, StreamParams(audio = true), TestCaps.noAudio), "audio")
        ok(ParamValidator.validate(base, StreamParams(audio = true), caps))
    }

    @Test
    fun simpleRanges() {
        error(ParamValidator.validate(base, StreamParams(rotation = 45), caps), "rotation")
        error(ParamValidator.validate(base, StreamParams(bitrate = 10), caps), "bitrate")
        error(ParamValidator.validate(base, StreamParams(zoom = 11f), caps), "zoom")
        error(ParamValidator.validate(base, StreamParams(awb = "fioletowy"), caps), "awb")
        error(ParamValidator.validate(base, StreamParams(screenOffS = -1), caps), "screen_off_s")
        error(ParamValidator.validate(base, StreamParams(afMode = "manual", cameraId = "1"), caps), "af_mode")
        error(ParamValidator.validate(base, StreamParams(keyframeInterval = 0f), caps), "keyframe_interval")
    }

    @Test
    fun unknownSavedCameraFallsBackToFirst() {
        val r = ok(ParamValidator.validate(base.copy(cameraId = "77"), StreamParams(), caps))
        assertEquals("0", r.params.cameraId)
    }

    @Test
    fun codecUnsupportedOnPhone() {
        val only264 = caps.copy(codecs = listOf(CodecCaps("h264", 1920, 1080, true)))
        error(ParamValidator.validate(base, StreamParams(codec = "h265"), only264), "codec")
        error(ParamValidator.validate(base, StreamParams(width = 3840, height = 2160, fps = 30), only264), "width")
    }
}
