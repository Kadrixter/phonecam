package pl.kadrixter.phonecam.net

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class AnnounceTest {
    @Test
    fun announceHasAllFields() {
        val s = Announce.build(AnnounceInfo("Pixel 8", "Pixel 8", "uuid-1", "ab".repeat(32)), busy = true)
        val o = Json.parseToJsonElement(s).jsonObject
        assertEquals("announce", o["type"]!!.jsonPrimitive.content)
        assertEquals(1, o["v"]!!.jsonPrimitive.content.toInt())
        assertEquals(47100, o["control_port"]!!.jsonPrimitive.content.toInt())
        assertEquals(47101, o["video_port"]!!.jsonPrimitive.content.toInt())
        assertEquals("true", o["tls"]!!.jsonPrimitive.content)
        assertEquals("true", o["busy"]!!.jsonPrimitive.content)
        assertEquals("uuid-1", o["id"]!!.jsonPrimitive.content)
        assertEquals(64, o["fingerprint"]!!.jsonPrimitive.content.length)
    }

    @Test
    fun recognizesDiscover() {
        assertTrue(Announce.isDiscover("""{"v":1,"type":"discover","client":"PhoneCam-PC"}"""))
        assertFalse(Announce.isDiscover("""{"v":1,"type":"announce"}"""))
        assertFalse(Announce.isDiscover("śmieci"))
    }
}
