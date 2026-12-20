package pl.kadrixter.phonecam.net

import android.content.Context
import android.net.nsd.NsdManager
import android.net.nsd.NsdServiceInfo
import android.net.wifi.WifiManager
import kotlinx.serialization.json.put
import pl.kadrixter.phonecam.BuildConfig
import pl.kadrixter.phonecam.protocol.IncomingMessage
import pl.kadrixter.phonecam.protocol.Msg
import pl.kadrixter.phonecam.protocol.PROTOCOL_VERSION
import pl.kadrixter.phonecam.protocol.Ports
import pl.kadrixter.phonecam.protocol.ProtocolException
import pl.kadrixter.phonecam.util.AppLog
import java.net.DatagramPacket
import java.net.DatagramSocket
import java.net.InetSocketAddress
import kotlin.concurrent.thread

/** Dane do ogłoszenia (PROTOCOL.md 4). */
data class AnnounceInfo(val name: String, val model: String, val id: String, val fingerprint: String)

/** Treść odpowiedzi `announce` – osobno, żeby dało się ją przetestować. */
object Announce {
    fun build(info: AnnounceInfo, busy: Boolean): String = Msg.build("announce") {
        put("name", info.name)
        put("model", info.model)
        put("id", info.id)
        put("control_port", Ports.CONTROL_TLS)
        put("video_port", Ports.VIDEO_TLS)
        put("tls", true)
        put("fingerprint", info.fingerprint)
        put("app_version", BuildConfig.VERSION_NAME)
        put("busy", busy)
    }

    /** Czy pakiet to poprawne zapytanie `discover`. */
    fun isDiscover(text: String): Boolean = try {
        IncomingMessage.parse(text).type == "discover"
    } catch (_: ProtocolException) {
        false
    }
}

/**
 * Wykrywanie w LAN: odpowiedź na broadcast UDP 47102 + rejestracja NSD `_phonecam._tcp`.
 * Trzyma MulticastLock, bo część telefonów filtruje broadcasty przy wygaszonym ekranie.
 */
class Discovery(
    context: Context,
    private val info: () -> AnnounceInfo,
    private val isBusy: () -> Boolean,
) {
    private val tag = "Discovery"
    private val app = context.applicationContext
    @Volatile private var running = false
    @Volatile private var socket: DatagramSocket? = null
    private var multicastLock: WifiManager.MulticastLock? = null
    private var nsd: NsdManager? = null
    private var nsdListener: NsdManager.RegistrationListener? = null

    fun start() {
        if (running) return
        running = true
        try {
            val wifi = app.getSystemService(Context.WIFI_SERVICE) as? WifiManager
            multicastLock = wifi?.createMulticastLock("phonecam-discovery")?.apply {
                setReferenceCounted(false)
                acquire()
            }
        } catch (e: Exception) {
            AppLog.w(tag, "Brak MulticastLock: ${e.message}")
        }
        thread(name = "discovery-udp", isDaemon = true) { udpLoop() }
        registerNsd()
    }

    fun stop() {
        running = false
        try { socket?.close() } catch (_: Exception) {}
        socket = null
        unregisterNsd()
        try { multicastLock?.release() } catch (_: Exception) {}
        multicastLock = null
    }

    /** Po zmianie sieci – NSD rejestruje się od nowa z aktualnym adresem. */
    fun onNetworkChanged() {
        if (!running) return
        unregisterNsd()
        registerNsd()
    }

    private fun udpLoop() {
        val buf = ByteArray(2048)
        while (running) {
            try {
                val s = DatagramSocket(null).apply {
                    reuseAddress = true
                    broadcast = true
                    bind(InetSocketAddress(Ports.DISCOVERY_UDP))
                }
                socket = s
                AppLog.i(tag, "Discovery UDP na porcie ${Ports.DISCOVERY_UDP}")
                while (running) {
                    val p = DatagramPacket(buf, buf.size)
                    s.receive(p)
                    val text = String(p.data, p.offset, p.length, Charsets.UTF_8)
                    if (!Announce.isDiscover(text)) continue
                    val reply = Announce.build(info(), isBusy()).toByteArray(Charsets.UTF_8)
                    s.send(DatagramPacket(reply, reply.size, p.socketAddress))
                    AppLog.d(tag, "announce -> ${p.socketAddress}")
                }
                s.close()
            } catch (e: Exception) {
                if (running) {
                    AppLog.w(tag, "Discovery UDP: ${e.message} – ponowię za 3 s")
                    try { Thread.sleep(3000) } catch (_: InterruptedException) {}
                }
            }
        }
    }

    private fun registerNsd() {
        try {
            val i = info()
            val manager = app.getSystemService(Context.NSD_SERVICE) as NsdManager
            val svc = NsdServiceInfo().apply {
                serviceName = "PhoneCam ${i.name}".take(63)
                serviceType = "_phonecam._tcp"
                port = Ports.CONTROL_TLS
                setAttribute("id", i.id)
                setAttribute("v", PROTOCOL_VERSION.toString())
                setAttribute("fp", i.fingerprint)
            }
            val l = object : NsdManager.RegistrationListener {
                override fun onServiceRegistered(info: NsdServiceInfo) = AppLog.i(tag, "NSD zarejestrowane: ${info.serviceName}")
                override fun onRegistrationFailed(info: NsdServiceInfo, errorCode: Int) = AppLog.w(tag, "NSD: rejestracja nieudana ($errorCode)")
                override fun onServiceUnregistered(info: NsdServiceInfo) = AppLog.d(tag, "NSD wyrejestrowane")
                override fun onUnregistrationFailed(info: NsdServiceInfo, errorCode: Int) = AppLog.w(tag, "NSD: wyrejestrowanie nieudane ($errorCode)")
            }
            manager.registerService(svc, NsdManager.PROTOCOL_DNS_SD, l)
            nsd = manager
            nsdListener = l
        } catch (e: Exception) {
            AppLog.w(tag, "NSD niedostępne: ${e.message}")
        }
    }

    private fun unregisterNsd() {
        val l = nsdListener ?: return
        try {
            nsd?.unregisterService(l)
        } catch (e: Exception) {
            AppLog.d(tag, "NSD unregister: ${e.message}")
        }
        nsdListener = null
    }
}
