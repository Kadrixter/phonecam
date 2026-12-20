package pl.kadrixter.phonecam.protocol

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.jsonArray
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.jsonPrimitive
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class MessagesTest {
    @Test
    fun parsesHello() {
        val m = IncomingMessage.parse(
            """{"v":1,"type":"hello","id":1,"min_v":1,"max_v":1,"extra":[1,2],
               "client":{"name":"Mój PC","app_version":"1.0.0","platform":"windows","id":"abc"}}""",
        )
        assertEquals("hello", m.type)
        assertEquals(1, m.id)
        assertEquals(1, m.int("max_v"))
        assertEquals("Mój PC", IncomingMessage(m.obj("client")!!).str("name"))
        assertNull(m.int("re"))
    }

    @Test
    fun typeConfusionGivesNull() {
        val m = IncomingMessage.parse("""{"v":1,"type":5,"id":"7"}""")
        assertNull(m.type)
        assertNull(m.id)
    }

    @Test(expected = ProtocolException::class)
    fun rejectsNonObject() {
        IncomingMessage.parse("[1,2,3]")
    }

    @Test(expected = ProtocolException::class)
    fun rejectsGarbage() {
        IncomingMessage.parse("{nie json")
    }

    @Test
    fun errorMessageShape() {
        val s = Msg.error(7, ErrorCode.UNSUPPORTED_PARAM, "Ta kamera nie obsługuje 120 FPS", "fps")
        assertEquals(
            """{"v":1,"type":"error","re":7,"code":"unsupported_param","message":"Ta kamera nie obsługuje 120 FPS","param":"fps"}""",
            s,
        )
    }

    @Test
    fun partialParamsParse() {
        val m = IncomingMessage.parse("""{"v":1,"type":"set_params","id":9,"params":{"fps":60,"camera_id":"0:2","foo":1},"source":"user"}""")
        val p = Msg.parseParams(m.obj("params")!!)
        assertEquals(60, p.fps)
        assertEquals("0:2", p.cameraId)
        assertNull(p.width)
    }

    @Test(expected = IllegalArgumentException::class)
    fun wrongTypeInParamsIsRejected() {
        val m = IncomingMessage.parse("""{"params":{"fps":"dużo"}}""")
        Msg.parseParams(m.obj("params")!!)
    }

    @Test
    fun paramsOkContainsFullParams() {
        val s = Msg.paramsOk(9, StreamParams.DEFAULT, true, listOf("uwaga"))
        val o = Json.parseToJsonElement(s).jsonObject
        assertEquals("params_ok", o["type"]!!.jsonPrimitive.content)
        val applied = o["applied"]!!.jsonObject
        assertEquals(25, applied.size)
        assertEquals("1920", applied["width"]!!.jsonPrimitive.content)
        assertEquals("continuous", applied["af_mode"]!!.jsonPrimitive.content)
        assertEquals("uwaga", o["warnings"]!!.jsonArray[0].jsonPrimitive.content)
    }

    @Test
    fun capabilitiesEncodePhysicalIdNull() {
        val caps = Capabilities(
            cameras = listOf(CameraCaps(id = "0", logicalId = "0", facing = "back", lens = "wide", label = "Tył – szeroki")),
            codecs = listOf(CodecCaps("h264", 3840, 2160, true)),
            audio = AudioCaps(true, listOf("aac")),
        )
        val o = Json.parseToJsonElement(Msg.capabilities(3, caps)).jsonObject
        assertEquals(3, o["re"]!!.jsonPrimitive.content.toInt())
        val cam = o["cameras"]!!.jsonArray[0].jsonObject
        assertEquals(JsonNull, cam["physical_id"])
        assertEquals("Tył – szeroki", cam["label"]!!.jsonPrimitive.content)
        assertTrue(o["features"]!!.jsonObject["tap_focus"]!!.jsonPrimitive.content.toBoolean())
        assertEquals("false", o["codecs"]!!.jsonArray[0].jsonObject["main10"]!!.jsonPrimitive.content)
    }

    @Test
    fun eventShape() {
        val s = Msg.event("screen") { put("state", kotlinx.serialization.json.JsonPrimitive("off")) }
        assertEquals("""{"v":1,"type":"event","event":"screen","state":"off"}""", s)
    }

    @Test
    fun mergeOnlyOverridesNonNull() {
        val base = StreamParams.DEFAULT
        val merged = base.merge(StreamParams(fps = 60, torch = true))
        assertEquals(60, merged.fps)
        assertEquals(true, merged.torch)
        assertEquals(base.width, merged.width)
        assertEquals(base.codec, merged.codec)
        assertEquals(base, base.merge(StreamParams()))
        assertTrue(StreamParams.needsReconfigure(base, merged))
        assertTrue(!StreamParams.needsReconfigure(base, base.merge(StreamParams(torch = true, bitrate = 1))))
    }
}
