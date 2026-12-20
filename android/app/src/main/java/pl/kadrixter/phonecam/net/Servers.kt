package pl.kadrixter.phonecam.net

import pl.kadrixter.phonecam.protocol.PairingCrypto
import pl.kadrixter.phonecam.protocol.Ports
import pl.kadrixter.phonecam.util.AppLog
import java.io.DataInputStream
import java.net.InetAddress
import java.net.InetSocketAddress
import java.net.ServerSocket
import java.net.Socket
import javax.net.ssl.SSLSocket
import kotlin.concurrent.thread

/**
 * Cztery gniazda nasłuchujące (PROTOCOL.md 1): TLS 47100/47101 na wszystkich interfejsach
 * i plain 47110/47111 tylko na 127.0.0.1 (dla `adb forward`). Gdy port jest zajęty,
 * pętla ponawia próbę co 3 s. Każde połączenie obsługuje osobny wątek.
 */
class Servers(private val deps: ControlDeps) {
    private val tag = "Servers"
    @Volatile private var running = false
    private val sockets = mutableListOf<ServerSocket>()
    private val threads = mutableListOf<Thread>()

    fun start() {
        if (running) return
        running = true
        listen("control-tls", true, true)
        listen("video-tls", false, true)
        listen("control-usb", true, false)
        listen("video-usb", false, false)
    }

    fun stop() {
        running = false
        synchronized(sockets) {
            sockets.forEach { try { it.close() } catch (_: Exception) {} }
            sockets.clear()
        }
        threads.forEach { it.interrupt() }
        threads.clear()
    }

    private fun open(control: Boolean, tls: Boolean): ServerSocket {
        val loopback = InetAddress.getByName("127.0.0.1")
        return when {
            tls -> deps.identity.createServerSocket(if (control) Ports.CONTROL_TLS else Ports.VIDEO_TLS, null)
            else -> ServerSocket().apply {
                reuseAddress = true
                bind(InetSocketAddress(loopback, if (control) Ports.CONTROL_LOCAL else Ports.VIDEO_LOCAL), 8)
            }
        }
    }

    private fun listen(name: String, control: Boolean, tls: Boolean) {
        threads += thread(name = "accept-$name", isDaemon = true) {
            while (running) {
                val ss = try {
                    open(control, tls)
                } catch (e: Exception) {
                    AppLog.w(tag, "Nie mogę otworzyć portu ($name): ${e.message} – ponowię za 3 s")
                    sleepQuietly(3000)
                    continue
                }
                synchronized(sockets) { sockets += ss }
                AppLog.i(tag, "Nasłuch $name na ${ss.localSocketAddress}")
                try {
                    while (running) {
                        val s = ss.accept()
                        thread(name = "conn-$name", isDaemon = true) {
                            try {
                                if (control) ControlConnection(s, tls, deps).run() else handleVideo(s, tls)
                            } catch (e: Throwable) {
                                AppLog.e(tag, "Nieobsłużony błąd połączenia $name", e)
                                try { s.close() } catch (_: Exception) {}
                            }
                        }
                    }
                } catch (e: Exception) {
                    if (running) AppLog.w(tag, "Nasłuch $name przerwany: ${e.message}")
                } finally {
                    try { ss.close() } catch (_: Exception) {}
                    synchronized(sockets) { sockets.remove(ss) }
                }
                if (running) sleepQuietly(1000)
            }
        }
    }

    /** Otwarcie kanału wideo: "PCV1" + token w ciągu 5 s (PROTOCOL.md 2.7). */
    private fun handleVideo(s: Socket, tls: Boolean) {
        try {
            s.soTimeout = 5000
            var fp: String? = null
            if (tls) {
                val ssl = s as SSLSocket
                ssl.startHandshake()
                fp = try {
                    PairingCrypto.hex(PairingCrypto.sha256(ssl.session.peerCertificates[0].encoded))
                } catch (_: Exception) {
                    null
                }
            }
            val buf = ByteArray(20)
            DataInputStream(s.getInputStream()).readFully(buf)
            val magic = String(buf, 0, 4, Charsets.US_ASCII)
            if (magic != "PCV1") {
                AppLog.w(tag, "Kanał wideo: zły nagłówek \"$magic\"")
                s.close()
                return
            }
            s.soTimeout = 0
            if (!deps.hub.attachVideo(buf.copyOfRange(4, 20), tls, fp, s)) {
                AppLog.w(tag, "Kanał wideo: zły token albo odcisk certyfikatu – zamykam")
                s.close()
            }
        } catch (e: Exception) {
            AppLog.w(tag, "Kanał wideo odrzucony: ${e.message}")
            try { s.close() } catch (_: Exception) {}
        }
    }

    private fun sleepQuietly(ms: Long) {
        try {
            Thread.sleep(ms)
        } catch (_: InterruptedException) {
        }
    }
}
