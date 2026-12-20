package pl.kadrixter.phonecam.net

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import pl.kadrixter.phonecam.protocol.VideoFrameType

class SendQueueTest {
    private fun frame(type: Int, ts: Long, size: Int = 10) = Packet(type, ts, ByteArray(size))

    @Test
    fun dropsUntilFirstKeyframe() {
        var requests = 0
        val q = SendQueue(requestKeyframe = { requests++ })
        assertFalse(q.offer(frame(VideoFrameType.VIDEO_FRAME, 0)))
        assertTrue(q.offer(frame(VideoFrameType.VIDEO_KEY, 1)))
        assertTrue(q.offer(frame(VideoFrameType.VIDEO_FRAME, 2)))
        assertEquals(1, q.dropped)
        assertEquals(0, requests)
    }

    @Test
    fun overflowDropsAndRequestsKeyframe() {
        var requests = 0
        val q = SendQueue(maxPackets = 3, requestKeyframe = { requests++ })
        q.offer(frame(VideoFrameType.VIDEO_KEY, 0))
        q.offer(frame(VideoFrameType.VIDEO_FRAME, 1))
        q.offer(frame(VideoFrameType.VIDEO_FRAME, 2))
        assertFalse(q.offer(frame(VideoFrameType.VIDEO_FRAME, 3)))
        assertEquals(1, requests)
        assertTrue(q.waitingForKey)
        // Kolejne niekluczowe gubione bez nowych próśb.
        assertFalse(q.offer(frame(VideoFrameType.VIDEO_FRAME, 4)))
        assertEquals(1, requests)
        // Klatka kluczowa czyści zaległe klatki i wchodzi.
        assertTrue(q.offer(frame(VideoFrameType.VIDEO_KEY, 5)))
        assertEquals(1, q.size)
        assertEquals(5L, q.poll()!!.timestampUs)
        assertEquals(5L, q.dropped) // 3 z kolejki (z pierwszą kluczową) + 2 odrzucone
    }

    @Test
    fun lagLimitCountsAsFull() {
        val q = SendQueue(maxLagUs = 1_000_000, requestKeyframe = {})
        q.offer(frame(VideoFrameType.VIDEO_KEY, 0))
        assertTrue(q.offer(frame(VideoFrameType.VIDEO_FRAME, 900_000)))
        assertFalse(q.offer(frame(VideoFrameType.VIDEO_FRAME, 1_100_000)))
    }

    @Test
    fun configKeepsOrderAndResetsKeyWait() {
        val q = SendQueue(requestKeyframe = {})
        q.offer(frame(VideoFrameType.VIDEO_KEY, 0))
        q.offer(frame(VideoFrameType.VIDEO_CONFIG, 1))
        assertTrue(q.waitingForKey)
        assertFalse(q.offer(frame(VideoFrameType.VIDEO_FRAME, 2)))
        assertEquals(VideoFrameType.VIDEO_KEY, q.poll()!!.type)
        assertEquals(VideoFrameType.VIDEO_CONFIG, q.poll()!!.type)
    }
}
