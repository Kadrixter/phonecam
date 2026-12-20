package pl.kadrixter.phonecam.net

import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import pl.kadrixter.phonecam.protocol.Capabilities
import pl.kadrixter.phonecam.protocol.ControlFrameCodec
import pl.kadrixter.phonecam.protocol.ErrorCode
import pl.kadrixter.phonecam.protocol.IncomingMessage
import pl.kadrixter.phonecam.protocol.Msg
import pl.kadrixter.phonecam.protocol.PairingCrypto
import pl.kadrixter.phonecam.protocol.ParamValidator
import pl.kadrixter.phonecam.protocol.PinManager
import pl.kadrixter.phonecam.protocol.ServerInfo
import pl.kadrixter.phonecam.protocol.StreamParams
import pl.kadrixter.phonecam.protocol.TestCaps
import pl.kadrixter.phonecam.protocol.ValidationResult
import pl.kadrixter.phonecam.protocol.VideoFrameCodec
import pl.kadrixter.phonecam.protocol.VideoFrameType
import java.io.DataInputStream
import java.io.File
import java.io.InputStream
import java.io.OutputStream
import java.net.InetAddress
import java.net.ServerSocket
import java.net.Socket
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.security.spec.ECGenParameterSpec
import javax.net.ssl.KeyManagerFactory
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLSocket
import kotlin.concurrent.thread

/** Pełny przebieg sesji przez prawdziwe gniazda na 127.0.0.1 (plain i TLS z parowaniem PIN-em). */
class SessionFlowTest {
    @get:Rule val tmp = TemporaryFolder()

    private val closeables = ArrayList<AutoCloseable>()

    @After
    fun tearDown() {
        closeables.forEach { try { it.close() } catch (_: Exception) {} }
    }

    private class FakeHandler : SessionHandler {
        var params = StreamParams.DEFAULT
        var started = 0
        var ended = 0
        var keyframes = 0
        override fun serverInfo() = ServerInfo("Telefon", "Model", "Firma", "15", 35, "1.0.0", "phone-id")
        override fun currentParams() = params
        override fun capabilities(): Capabilities = TestCaps.caps
        override fun setParams(patch: StreamParams, source: String?): SetParamsResult =
            when (val v = ParamValidator.validate(params, patch, TestCaps.caps)) {
                is ValidationResult.Ok -> { params = v.params; SetParamsResult.Ok(params, true, v.warnings) }
                is ValidationResult.Error -> SetParamsResult.Error(ErrorCode.UNSUPPORTED_PARAM, v.message, v.param)
            }
        override fun requestKeyframe() { keyframes++ }
        override fun tapFocus(x: Float, y: Float): Pair<String, String>? = null
        override fun onSessionStarted(session: Session) { started++ }
        override fun onSessionEnded(session: Session) { ended++ }
        override fun onVideoAttached(session: Session) {}
        override fun onPairingRequest(clientName: String?) {}
        override fun onPairingFinished() {}
        override fun phoneTimeUs(): Long = 42L
    }

    private fun softwareIdentity(cn: String): Pair<TlsIdentity, java.security.KeyPair> {
        val kp = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        val cert = CertificateFactory.getInstance("X.509").generateCertificate(SelfSignedCert.build(kp, cn).inputStream()) as X509Certificate
        return TlsIdentity(cert, kp.private, false) to kp
    }

    private val handler = FakeHandler()
    private val hub = SessionHub().apply { handler = this@SessionFlowTest.handler }
    private val phone = softwareIdentity("PhoneCam test").first
    private val pins = PinManager()
    private val trusted by lazy { TrustedStore(File(tmp.root, "trusted.json")) }

    /** Serwer przyjmujący połączenia w pętli. */
    private fun serve(ss: ServerSocket, tls: Boolean) {
        closeables += ss
        thread(isDaemon = true) {
            try {
                while (true) {
                    val s = ss.accept()
                    thread(isDaemon = true) { ControlConnection(s, tls, ControlDeps(hub, phone, trusted, pins)).run() }
                }
            } catch (_: Exception) {
            }
        }
    }

    private fun send(out: OutputStream, json: String) {
        out.write(ControlFrameCodec.encode(json))
        out.flush()
    }

    private fun read(input: InputStream): IncomingMessage = IncomingMessage.parse(ControlFrameCodec.read(input)!!)

    private fun hello(id: Int = 1) =
        """{"v":1,"type":"hello","id":$id,"min_v":1,"max_v":1,"client":{"name":"Test PC","app_version":"1.0.0","platform":"windows","id":"pc-1"}}"""

    @Test
    fun plainUsbSessionAndVideo() {
        val ss = ServerSocket(0, 8, InetAddress.getLoopbackAddress())
        serve(ss, false)
        val s = Socket(InetAddress.getLoopbackAddress(), ss.localPort).also { closeables += it }
        s.soTimeout = 5000
        val inp = DataInputStream(s.getInputStream())
        val out = s.getOutputStream()

        // Przed hello – tylko hello/pair/ping/bye.
        send(out, """{"v":1,"type":"get_capabilities","id":7}""")
        assertEquals(ErrorCode.NOT_AUTHENTICATED, read(inp).str("code"))

        send(out, hello())
        val ok = read(inp)
        assertEquals("hello_ok", ok.type)
        assertEquals(1, ok.int("re"))
        assertEquals("local", ok.str("auth"))
        val token = PairingCrypto.unb64(ok.str("session_token")!!)!!
        assertEquals(16, token.size)
        assertEquals(1920, IncomingMessage(ok.obj("params")!!).int("width"))

        send(out, """{"v":1,"type":"get_capabilities","id":2}""")
        val caps = read(inp)
        assertEquals("capabilities", caps.type)
        assertEquals(2, caps.int("re"))

        send(out, """{"v":1,"type":"set_params","id":3,"params":{"fps":60},"source":"user"}""")
        val pok = read(inp)
        assertEquals("params_ok", pok.type)
        assertEquals(60, IncomingMessage(pok.obj("applied")!!).int("fps"))

        send(out, """{"v":1,"type":"set_params","id":4,"params":{"fps":120}}""")
        val err = read(inp)
        assertEquals("error", err.type)
        assertEquals(ErrorCode.UNSUPPORTED_PARAM, err.str("code"))
        assertEquals("fps", err.str("param"))
        assertEquals(60, handler.params.fps) // atomowo – nic się nie zmieniło

        send(out, """{"v":1,"type":"zrob_kawe","id":5}""")
        assertEquals(ErrorCode.UNKNOWN_TYPE, read(inp).str("code"))
        send(out, """{"v":1,"type":"zrob_kawe"}""") // bez id – ignorowane
        send(out, Msg.ping(6, 1000))
        val pong = read(inp)
        assertEquals("pong", pong.type)
        assertEquals(1000L, pong.long("t_pc"))
        assertEquals(42L, pong.long("t_phone"))

        send(out, """{"v":1,"type":"tap_focus","id":8,"x":2.0,"y":0.5}""")
        assertEquals(ErrorCode.BAD_REQUEST, read(inp).str("code"))
        send(out, """{"v":1,"type":"tap_focus","id":9,"x":0.2,"y":0.5}""")
        assertEquals("ok", read(inp).type)

        // Kanał wideo: zły token odrzucony, dobry przyjęty.
        val vss = ServerSocket(0, 4, InetAddress.getLoopbackAddress()).also { closeables += it }
        val vc = Socket(InetAddress.getLoopbackAddress(), vss.localPort).also { closeables += it }
        val vs = vss.accept()
        assertFalse(hub.attachVideo(ByteArray(16), false, null, vs))
        assertTrue(hub.attachVideo(token, false, null, vs))
        val cfg = VideoFrameCodec.configPayload("""{"config_id":1}""", byteArrayOf(0, 0, 0, 1, 0x67))
        hub.sendPacket(Packet(VideoFrameType.VIDEO_CONFIG, 1, cfg))
        hub.sendPacket(Packet(VideoFrameType.VIDEO_FRAME, 2, byteArrayOf(9))) // przed kluczową – gubiona
        hub.sendPacket(Packet(VideoFrameType.VIDEO_KEY, 3, byteArrayOf(0, 0, 0, 1, 0x65)))
        hub.sendPacket(Packet(VideoFrameType.VIDEO_FRAME, 4, byteArrayOf(0, 0, 0, 1, 0x41)))
        vc.soTimeout = 5000
        val vin = DataInputStream(vc.getInputStream())
        val f1 = VideoFrameCodec.read(vin)!!
        assertEquals(VideoFrameType.VIDEO_CONFIG, f1.type)
        assertArrayEquals(cfg, f1.payload)
        assertEquals(VideoFrameType.VIDEO_KEY, VideoFrameCodec.read(vin)!!.type)
        val f3 = VideoFrameCodec.read(vin)!!
        assertEquals(VideoFrameType.VIDEO_FRAME, f3.type)
        assertEquals(4L, f3.timestampUs)
        // Bez klatek przychodzi HEARTBEAT.
        var hb = VideoFrameCodec.read(vin)!!
        while (hb.type != VideoFrameType.HEARTBEAT) hb = VideoFrameCodec.read(vin)!!
        assertEquals(42L, hb.timestampUs)

        // Drugi klient USB przejmuje sesję, pierwszy dostaje bye replaced.
        val s2 = Socket(InetAddress.getLoopbackAddress(), ss.localPort).also { closeables += it }
        s2.soTimeout = 5000
        send(s2.getOutputStream(), hello(1))
        assertEquals("hello_ok", read(DataInputStream(s2.getInputStream())).type)
        val bye = read(inp)
        assertEquals("bye", bye.type)
        assertEquals("replaced", bye.str("reason"))
        // Stary kanał wideo dostaje END_OF_STREAM.
        var last = VideoFrameCodec.read(vin)
        while (last != null && last.type != VideoFrameType.END_OF_STREAM) last = VideoFrameCodec.read(vin)
        assertNotNull(last)
        assertTrue(handler.started >= 2)
    }

    private fun clientContext(withCert: Boolean): Pair<SSLContext, X509Certificate?> {
        if (!withCert) {
            return SSLContext.getInstance("TLS").apply { init(null, arrayOf(TlsIdentity.AcceptAllTrustManager), null) } to null
        }
        val (id, kp) = softwareIdentity("PhoneCam PC")
        val ks = KeyStore.getInstance("PKCS12").apply {
            load(null)
            setKeyEntry("pc", kp.private, "x".toCharArray(), arrayOf(id.certificate))
        }
        val kmf = KeyManagerFactory.getInstance(KeyManagerFactory.getDefaultAlgorithm()).apply { init(ks, "x".toCharArray()) }
        return SSLContext.getInstance("TLS").apply { init(kmf.keyManagers, arrayOf(TlsIdentity.AcceptAllTrustManager), null) } to id.certificate
    }

    @Test
    fun tlsPairingWithPinThenTrusted() {
        val ss = phone.createServerSocket(0, InetAddress.getLoopbackAddress())
        serve(ss, true)
        val (ctx, pcCert) = clientContext(true)

        fun connect(): SSLSocket = (ctx.socketFactory.createSocket(InetAddress.getLoopbackAddress(), ss.localPort) as SSLSocket).also {
            closeables += it
            it.soTimeout = 5000
            it.startHandshake()
        }

        val s = connect()
        val fpPhone = PairingCrypto.sha256(s.session.peerCertificates[0].encoded)
        assertArrayEquals(phone.fingerprint, fpPhone)
        val fpPc = PairingCrypto.sha256(pcCert!!.encoded)
        val inp = DataInputStream(s.getInputStream())
        val out = s.getOutputStream()
        send(out, hello())
        val pr = read(inp)
        assertEquals("pairing_required", pr.type)
        val nonce = PairingCrypto.unb64(pr.str("nonce")!!)!!
        assertEquals(32, nonce.size)
        assertEquals("phone-id", IncomingMessage(pr.obj("server")!!).str("id"))

        // Zły PIN.
        val wrongPin = if (pins.pin == "000000") "111111" else "000000"
        send(out, """{"v":1,"type":"pair","id":2,"proof":"${PairingCrypto.b64(PairingCrypto.clientProof(wrongPin, nonce, fpPhone, fpPc))}"}""")
        assertEquals(ErrorCode.PIN_INVALID, read(inp).str("code"))

        // Dobry PIN.
        val pin = pins.pin
        send(out, """{"v":1,"type":"pair","id":3,"proof":"${PairingCrypto.b64(PairingCrypto.clientProof(pin, nonce, fpPhone, fpPc))}"}""")
        val ok = read(inp)
        assertEquals("hello_ok", ok.type)
        assertEquals("paired", ok.str("auth"))
        assertEquals(3, ok.int("re"))
        assertArrayEquals(PairingCrypto.serverProof(pin, nonce, fpPhone, fpPc), PairingCrypto.unb64(ok.str("server_proof")!!))
        assertNotNull(trusted.find(PairingCrypto.hex(fpPc)))
        assertEquals("Test PC", trusted.find(PairingCrypto.hex(fpPc))!!.clientName)

        // Inny PC (inny certyfikat) w trakcie sesji -> busy.
        val (ctx2, _) = clientContext(true)
        val other = (ctx2.socketFactory.createSocket(InetAddress.getLoopbackAddress(), ss.localPort) as SSLSocket).also { closeables += it }
        other.soTimeout = 5000
        send(other.getOutputStream(), hello())
        assertEquals(ErrorCode.BUSY, read(DataInputStream(other.getInputStream())).str("code"))

        // Ten sam PC łączy się ponownie -> trusted, przejmuje sesję.
        val s2 = connect()
        send(s2.getOutputStream(), hello())
        val ok2 = read(DataInputStream(s2.getInputStream()))
        assertEquals("hello_ok", ok2.type)
        assertEquals("trusted", ok2.str("auth"))
        assertNull(ok2.str("server_proof"))
        assertEquals("replaced", read(inp).str("reason"))

        // unpair -> ok, bye unpaired, usunięcie z zaufanych.
        val in2 = DataInputStream(s2.getInputStream())
        send(s2.getOutputStream(), """{"v":1,"type":"unpair","id":9}""")
        assertEquals("ok", read(in2).type)
        assertEquals("unpaired", read(in2).str("reason"))
        Thread.sleep(100)
        assertNull(trusted.find(PairingCrypto.hex(fpPc)))
    }

    @Test
    fun tlsWithoutClientCertCannotPair() {
        val ss = phone.createServerSocket(0, InetAddress.getLoopbackAddress())
        serve(ss, true)
        val (ctx, _) = clientContext(false)
        val s = (ctx.socketFactory.createSocket(InetAddress.getLoopbackAddress(), ss.localPort) as SSLSocket).also { closeables += it }
        s.soTimeout = 5000
        send(s.getOutputStream(), hello())
        assertEquals(ErrorCode.NOT_AUTHENTICATED, read(DataInputStream(s.getInputStream())).str("code"))
    }

    @Test
    fun versionMismatch() {
        val ss = ServerSocket(0, 8, InetAddress.getLoopbackAddress())
        serve(ss, false)
        val s = Socket(InetAddress.getLoopbackAddress(), ss.localPort).also { closeables += it }
        s.soTimeout = 5000
        send(s.getOutputStream(), """{"v":2,"type":"hello","id":1,"min_v":2,"max_v":3,"client":{"name":"Nowy"}}""")
        assertEquals(ErrorCode.VERSION_UNSUPPORTED, read(DataInputStream(s.getInputStream())).str("code"))
    }
}
