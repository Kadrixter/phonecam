package pl.kadrixter.phonecam.protocol

import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.EOFException

class FramesTest {
    private fun hex(s: String): ByteArray {
        val c = s.replace(" ", "")
        return ByteArray(c.length / 2) { c.substring(it * 2, it * 2 + 2).toInt(16).toByte() }
    }

    @Test
    fun controlFrameMatchesVector() {
        val json = Msg.ping(5, 1000)
        assertEquals("""{"v":1,"type":"ping","id":5,"t_pc":1000}""", json)
        val frame = ControlFrameCodec.encode(json)
        val expected = hex("00000028 7b2276223a312c2274797065223a2270696e67222c226964223a352c22745f7063223a313030307d")
        assertArrayEquals(expected, frame)
        assertEquals(40, frame.size - 4)
    }

    @Test
    fun controlFrameRoundTrip() {
        val a = ControlFrameCodec.encode("""{"v":1,"type":"ok","re":3}""")
        val b = ControlFrameCodec.encode("""{"v":1,"type":"bye","reason":"zażółć"}""")
        val input = ByteArrayInputStream(a + b)
        assertEquals("""{"v":1,"type":"ok","re":3}""", ControlFrameCodec.read(input))
        assertEquals("""{"v":1,"type":"bye","reason":"zażółć"}""", ControlFrameCodec.read(input))
        assertNull(ControlFrameCodec.read(input))
    }

    @Test(expected = ProtocolException::class)
    fun controlFrameZeroLengthIsError() {
        ControlFrameCodec.read(ByteArrayInputStream(byteArrayOf(0, 0, 0, 0)))
    }

    @Test(expected = ProtocolException::class)
    fun controlFrameTooLongIsError() {
        ControlFrameCodec.read(ByteArrayInputStream(hex("00100001") + ByteArray(10)))
    }

    @Test(expected = EOFException::class)
    fun controlFrameTruncatedBody() {
        ControlFrameCodec.read(ByteArrayInputStream(hex("00000005") + byteArrayOf(1, 2)))
    }

    @Test
    fun videoFrameMatchesVector() {
        val f = VideoFrameCodec.encode(VideoFrameType.VIDEO_FRAME, 1234567890123L, byteArrayOf(0, 0, 0, 1))
        assertArrayEquals(hex("03 0000011f71fb04cb 00000004 00000001"), f)
        val back = VideoFrameCodec.read(ByteArrayInputStream(f))!!
        assertEquals(VideoFrameType.VIDEO_FRAME, back.type)
        assertEquals(1234567890123L, back.timestampUs)
        assertArrayEquals(byteArrayOf(0, 0, 0, 1), back.payload)
    }

    @Test
    fun videoConfigPayloadRoundTrip() {
        val json = """{"config_id":1,"codec":"h264"}"""
        val csd = byteArrayOf(0, 0, 0, 1, 0x67, 1, 2, 0, 0, 0, 1, 0x68, 3)
        val payload = VideoFrameCodec.configPayload(json, csd)
        assertEquals(0, payload[0].toInt())
        assertEquals(json.length, payload[1].toInt())
        val (j, b) = VideoFrameCodec.parseConfigPayload(payload)
        assertEquals(json, j)
        assertArrayEquals(csd, b)
    }

    @Test
    fun heartbeatHasEmptyPayload() {
        val f = VideoFrameCodec.encode(VideoFrameType.HEARTBEAT, 5, ByteArray(0))
        assertEquals(13, f.size)
        assertEquals(0x20, f[0].toInt())
    }

    @Test
    fun annexBDetectsParameterSets() {
        val h264 = byteArrayOf(0, 0, 0, 1, 0x67, 1, 0, 0, 1, 0x68, 2, 0, 0, 0, 1, 0x65, 3)
        assertEquals(listOf(7, 8, 5), AnnexB.nalTypes(h264, false))
        assertTrue(AnnexB.containsParameterSets(h264, false))
        val idrOnly = byteArrayOf(0, 0, 0, 1, 0x65, 3, 4)
        assertFalse(AnnexB.containsParameterSets(idrOnly, false))
        // HEVC: VPS = typ 32 -> bajt 0x40, SPS = 33 -> 0x42
        val hevc = byteArrayOf(0, 0, 0, 1, 0x40, 1, 0, 0, 0, 1, 0x42, 1, 0, 0, 0, 1, 0x26, 1)
        assertEquals(listOf(32, 33, 19), AnnexB.nalTypes(hevc, true))
        assertTrue(AnnexB.containsParameterSets(hevc, true))
    }
}
