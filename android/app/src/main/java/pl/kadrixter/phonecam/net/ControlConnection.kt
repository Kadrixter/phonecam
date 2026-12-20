package pl.kadrixter.phonecam.net

import kotlinx.serialization.json.put
import pl.kadrixter.phonecam.protocol.ControlFrameCodec
import pl.kadrixter.phonecam.protocol.ErrorCode
import pl.kadrixter.phonecam.protocol.IncomingMessage
import pl.kadrixter.phonecam.protocol.Msg
import pl.kadrixter.phonecam.protocol.PROTOCOL_VERSION
import pl.kadrixter.phonecam.protocol.PairingCrypto
import pl.kadrixter.phonecam.protocol.PinManager
import pl.kadrixter.phonecam.protocol.ProtocolException
import pl.kadrixter.phonecam.util.AppLog
import java.io.BufferedInputStream
import java.io.BufferedOutputStream
import java.io.DataInputStream
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.concurrent.ExecutorService
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLSocket

/** Zależności połączenia kontrolnego. */
class ControlDeps(
    val hub: SessionHub,
    val identity: TlsIdentity,
    val trusted: TrustedStore,
    val pins: PinManager,
)

/**
 * Jedno połączenie kontrolne (PROTOCOL.md 2): handshake `hello`, parowanie PIN-em,
 * obsługa poleceń po uwierzytelnieniu. Czyta na własnym wątku, pisze przez jednowątkowy
 * executor (żeby wolny PC nie blokował wątków kamery i termiki).
 */
class ControlConnection(
    private val socket: Socket,
    private val encrypted: Boolean,
    private val deps: ControlDeps,
) {
    private val tag = "Control"
    private val writer: ExecutorService = Executors.newSingleThreadExecutor { r -> Thread(r, "control-writer").apply { isDaemon = true } }
    private val viaUsb = socket.inetAddress?.isLoopbackAddress == true
    private var peerFp: ByteArray? = null
    private var peerFpHex: String? = null
    private var nonce: ByteArray? = null
    private var clientName: String = "PC"
    private var clientId: String? = null
    private var session: Session? = null
    @Volatile private var closed = false
    private var pairingShown = false

    fun run() {
        val remote = socket.remoteSocketAddress?.toString() ?: "?"
        try {
            socket.soTimeout = HANDSHAKE_TIMEOUT_MS
            socket.tcpNoDelay = true
            if (encrypted) {
                val ssl = socket as SSLSocket
                ssl.startHandshake()
                peerFp = try {
                    PairingCrypto.sha256(ssl.session.peerCertificates[0].encoded)
                } catch (_: Exception) {
                    null
                }
                peerFpHex = peerFp?.let { PairingCrypto.hex(it) }
                AppLog.i(tag, "TLS z $remote: ${ssl.session.protocol}, ${ssl.session.cipherSuite}, odcisk PC ${peerFpHex ?: "brak"}")
            } else {
                AppLog.i(tag, "Połączenie lokalne (USB) z $remote")
            }
            socket.soTimeout = IDLE_TIMEOUT_MS
            val input = DataInputStream(BufferedInputStream(socket.getInputStream()))
            while (!closed) {
                val text = ControlFrameCodec.read(input) ?: break
                val msg = try {
                    IncomingMessage.parse(text)
                } catch (e: ProtocolException) {
                    send(Msg.error(null, ErrorCode.BAD_REQUEST, "Niepoprawny JSON"))
                    continue
                }
                try {
                    handle(msg)
                } catch (e: Exception) {
                    AppLog.e(tag, "Błąd obsługi ${msg.type}", e)
                    send(Msg.error(msg.id, ErrorCode.INTERNAL, "Błąd wewnętrzny telefonu: ${e.message ?: e.javaClass.simpleName}"))
                }
            }
        } catch (e: SocketTimeoutException) {
            AppLog.w(tag, "Brak wiadomości od $remote przez ${IDLE_TIMEOUT_MS / 1000} s – zamykam")
        } catch (e: ProtocolException) {
            AppLog.w(tag, "Błąd protokołu od $remote: ${e.message}")
        } catch (e: Exception) {
            if (!closed) AppLog.i(tag, "Połączenie z $remote zakończone: ${e.message}")
        } finally {
            closeNow()
            session?.let { deps.hub.end(it) }
            if (pairingShown) deps.hub.handler?.onPairingFinished()
        }
    }

    fun send(json: String) {
        if (closed) return
        try {
            writer.execute {
                try {
                    val out = outStream
                    out.write(ControlFrameCodec.encode(json))
                    out.flush()
                } catch (e: Exception) {
                    if (!closed) AppLog.i(tag, "Zapis do PC nieudany: ${e.message}")
                    closeNow()
                }
            }
        } catch (_: Exception) {
        }
    }

    private val outStream by lazy { BufferedOutputStream(socket.getOutputStream(), 16 * 1024) }

    /** Zamyka po wysłaniu wszystkiego, co jest w kolejce (np. `bye`). */
    fun closeAfterPendingWrites() {
        try {
            writer.execute { closeNow() }
        } catch (_: Exception) {
            closeNow()
        }
    }

    private fun closeNow() {
        if (closed) return
        closed = true
        try {
            socket.close()
        } catch (_: Exception) {
        }
        writer.shutdown()
        try {
            writer.awaitTermination(0, TimeUnit.MILLISECONDS)
        } catch (_: InterruptedException) {
        }
    }

    private fun handle(m: IncomingMessage) {
        val type = m.type
        if (type == null) {
            if (m.id != null) send(Msg.error(m.id, ErrorCode.BAD_REQUEST, "Brak pola type"))
            return
        }
        when (type) {
            "hello" -> onHello(m)
            "pair" -> onPair(m)
            "ping" -> send(Msg.pong(m.id, m.long("t_pc"), deps.hub.handler?.phoneTimeUs() ?: 0L))
            "bye" -> {
                AppLog.i(tag, "PC kończy sesję: ${m.str("reason") ?: "-"}")
                closeNow()
            }
            else -> {
                val s = session
                if (s == null) {
                    send(Msg.error(m.id, ErrorCode.NOT_AUTHENTICATED, "Najpierw hello (i parowanie)"))
                    return
                }
                onCommand(s, type, m)
            }
        }
    }

    private fun onHello(m: IncomingMessage) {
        if (session != null) {
            send(Msg.error(m.id, ErrorCode.BAD_REQUEST, "Sesja jest już nawiązana"))
            return
        }
        val minV = m.int("min_v") ?: PROTOCOL_VERSION
        val maxV = m.int("max_v") ?: PROTOCOL_VERSION
        if (maxV < PROTOCOL_VERSION || minV > PROTOCOL_VERSION) {
            send(Msg.error(m.id, ErrorCode.VERSION_UNSUPPORTED, "Telefon obsługuje tylko wersję protokołu $PROTOCOL_VERSION"))
            closeAfterPendingWrites()
            return
        }
        val client = m.obj("client")?.let { IncomingMessage(it) }
        clientName = client?.str("name")?.take(64)?.ifBlank { null } ?: "PC"
        clientId = client?.str("id")?.take(64)
        val h = deps.hub.handler ?: run {
            send(Msg.error(m.id, ErrorCode.INTERNAL, "Usługa nie jest gotowa"))
            closeAfterPendingWrites()
            return
        }
        if (!deps.hub.canAccept(encrypted, viaUsb, peerFpHex)) {
            send(Msg.error(m.id, ErrorCode.BUSY, "Telefon jest już połączony z innym komputerem"))
            closeAfterPendingWrites()
            return
        }
        if (!encrypted) {
            authenticate(m.id, "local", null)
            return
        }
        val fp = peerFpHex
        if (fp == null) {
            send(Msg.error(m.id, ErrorCode.NOT_AUTHENTICATED, "PC nie przesłał certyfikatu TLS – parowanie niemożliwe"))
            closeAfterPendingWrites()
            return
        }
        if (deps.trusted.find(fp) != null) {
            deps.trusted.touch(fp, clientName)
            authenticate(m.id, "trusted", null)
            return
        }
        val n = PairingCrypto.randomBytes(32)
        nonce = n
        AppLog.i(tag, "Nieznany PC \"$clientName\" ($fp) – wymagane parowanie PIN-em")
        pairingShown = true
        h.onPairingRequest(clientName)
        send(
            Msg.build("pairing_required", m.id) {
                put("nonce", PairingCrypto.b64(n))
                put("server", h.serverInfo().toJson())
            },
        )
    }

    private fun onPair(m: IncomingMessage) {
        if (session != null) {
            send(Msg.error(m.id, ErrorCode.BAD_REQUEST, "Już sparowano"))
            return
        }
        val n = nonce
        val fpPc = peerFp
        if (n == null || fpPc == null) {
            send(Msg.error(m.id, ErrorCode.BAD_REQUEST, "Parowanie bez wcześniejszego hello przez TLS"))
            return
        }
        val proof = m.str("proof")?.let { PairingCrypto.unb64(it) }
        if (proof == null) {
            send(Msg.error(m.id, ErrorCode.BAD_REQUEST, "Brak albo zły format pola proof"))
            return
        }
        val fpPhone = deps.identity.fingerprint
        var usedPin: String? = null
        val result = deps.pins.check { pin ->
            val ok = PairingCrypto.constantTimeEquals(PairingCrypto.clientProof(pin, n, fpPhone, fpPc), proof)
            if (ok) usedPin = pin
            ok
        }
        when (result) {
            PinManager.Result.OK -> {
                val fpHex = PairingCrypto.hex(fpPc)
                deps.trusted.add(fpHex, clientName, clientId)
                AppLog.i(tag, "Sparowano PC \"$clientName\" ($fpHex)")
                val sp = PairingCrypto.serverProof(usedPin!!, n, fpPhone, fpPc)
                authenticate(m.id, "paired", PairingCrypto.b64(sp))
            }
            PinManager.Result.INVALID -> {
                val left = PinManager.MAX_FAILURES - deps.pins.failuresSoFar()
                AppLog.w(tag, "Zły PIN od \"$clientName\" (zostało prób: $left)")
                send(Msg.error(m.id, ErrorCode.PIN_INVALID, "Nieprawidłowy PIN. Pozostało prób: $left"))
            }
            PinManager.Result.LOCKED_NOW -> {
                AppLog.w(tag, "5 błędnych PIN-ów – nowy PIN i blokada 30 s")
                send(Msg.error(m.id, ErrorCode.PIN_LOCKED, "Za dużo błędnych prób. Telefon wylosował nowy PIN – spróbuj ponownie za 30 s"))
                closeAfterPendingWrites()
            }
            PinManager.Result.LOCKED -> {
                val s = (deps.pins.lockRemainingMs() + 999) / 1000
                send(Msg.error(m.id, ErrorCode.PIN_LOCKED, "Parowanie zablokowane, spróbuj za $s s"))
                closeAfterPendingWrites()
            }
        }
    }

    private fun authenticate(re: Int?, auth: String, serverProof: String?) {
        val h = deps.hub.handler ?: return
        val token = PairingCrypto.randomBytes(16)
        val s = Session(encrypted, viaUsb, clientName, clientId, peerFpHex, token, auth, this)
        if (!deps.hub.activate(s)) {
            send(Msg.error(re, ErrorCode.BUSY, "Telefon jest już połączony z innym komputerem"))
            closeAfterPendingWrites()
            return
        }
        session = s
        nonce = null
        send(
            Msg.build("hello_ok", re) {
                put("server", h.serverInfo().toJson())
                put("auth", auth)
                put("session_token", PairingCrypto.b64(token))
                put("params", Msg.params(h.currentParams()))
                if (serverProof != null) put("server_proof", serverProof)
            },
        )
        s.ready = true
        if (pairingShown) {
            pairingShown = false
            h.onPairingFinished()
        }
        h.onSessionStarted(s)
    }

    private fun onCommand(s: Session, type: String, m: IncomingMessage) {
        val h = deps.hub.handler ?: return
        when (type) {
            "get_capabilities" -> send(Msg.capabilities(m.id, h.capabilities()))
            "set_params" -> {
                val obj = m.obj("params")
                if (obj == null) {
                    send(Msg.error(m.id, ErrorCode.BAD_REQUEST, "Brak pola params"))
                    return
                }
                val patch = try {
                    Msg.parseParams(obj)
                } catch (e: IllegalArgumentException) {
                    send(Msg.error(m.id, ErrorCode.BAD_REQUEST, e.message ?: "Nieprawidłowe parametry"))
                    return
                }
                when (val r = h.setParams(patch, m.str("source"))) {
                    is SetParamsResult.Ok -> send(Msg.paramsOk(m.id, r.applied, r.reconfigured, r.warnings))
                    is SetParamsResult.Error -> send(Msg.error(m.id, r.code, r.message, r.param))
                }
            }
            "request_keyframe" -> {
                h.requestKeyframe()
                send(Msg.ok(m.id))
            }
            "tap_focus" -> {
                val x = m.double("x")
                val y = m.double("y")
                if (x == null || y == null || x !in 0.0..1.0 || y !in 0.0..1.0) {
                    send(Msg.error(m.id, ErrorCode.BAD_REQUEST, "x i y muszą być w zakresie 0..1"))
                    return
                }
                val err = h.tapFocus(x.toFloat(), y.toFloat())
                if (err == null) send(Msg.ok(m.id)) else send(Msg.error(m.id, err.first, err.second))
            }
            "unpair" -> {
                send(Msg.ok(m.id))
                AppLog.i(tag, "PC \"${s.clientName}\" prosi o usunięcie z zaufanych")
                val fp = s.fingerprint
                send(Msg.bye("unpaired"))
                closeAfterPendingWrites()
                if (fp != null) deps.trusted.remove(fp)
            }
            else -> if (m.id != null) {
                send(Msg.error(m.id, ErrorCode.UNKNOWN_TYPE, "Nieznany typ wiadomości: $type"))
            }
        }
    }

    companion object {
        const val HANDSHAKE_TIMEOUT_MS = 10_000
        /** PROTOCOL.md 2.12: sesja zamykana po 10 s bez wiadomości kontrolnej. */
        const val IDLE_TIMEOUT_MS = 10_000
    }
}

