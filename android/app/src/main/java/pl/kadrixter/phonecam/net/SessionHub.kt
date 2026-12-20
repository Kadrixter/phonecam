package pl.kadrixter.phonecam.net

import pl.kadrixter.phonecam.protocol.Capabilities
import pl.kadrixter.phonecam.protocol.Msg
import pl.kadrixter.phonecam.protocol.PairingCrypto
import pl.kadrixter.phonecam.protocol.ServerInfo
import pl.kadrixter.phonecam.protocol.StreamParams
import pl.kadrixter.phonecam.protocol.VideoFrameType
import pl.kadrixter.phonecam.util.AppLog
import java.net.Socket
import java.util.concurrent.atomic.AtomicInteger

/** Wynik `set_params` z logiki usługi. */
sealed class SetParamsResult {
    data class Ok(val applied: StreamParams, val reconfigured: Boolean, val warnings: List<String>) : SetParamsResult()
    data class Error(val code: String, val message: String, val param: String? = null) : SetParamsResult()
}

/** To, czego warstwa sieciowa potrzebuje od usługi strumieniowania. */
interface SessionHandler {
    fun serverInfo(): ServerInfo
    fun currentParams(): StreamParams
    fun capabilities(): Capabilities
    fun setParams(patch: StreamParams, source: String?): SetParamsResult
    fun requestKeyframe()
    /** null = OK, w przeciwnym razie (kod błędu, komunikat). */
    fun tapFocus(x: Float, y: Float): Pair<String, String>?
    fun onSessionStarted(session: Session)
    fun onSessionEnded(session: Session)
    fun onVideoAttached(session: Session)
    fun onPairingRequest(clientName: String?)
    fun onPairingFinished()
    /** Zegar telefonu w µs – ten sam co timestampy klatek (PROTOCOL.md 3.3). */
    fun phoneTimeUs(): Long
}

/** Aktywna sesja jednego PC (kanał kontrolny + opcjonalnie wideo). */
class Session(
    val encrypted: Boolean,
    val viaUsb: Boolean,
    val clientName: String,
    val clientId: String?,
    /** SHA-256 certyfikatu PC (hex) – tylko w TLS. */
    val fingerprint: String?,
    val token: ByteArray,
    val auth: String,
    private val conn: ControlConnection,
) {
    val id: Int = counter.incrementAndGet()
    val startedAt: Long = System.currentTimeMillis()
    @Volatile var video: VideoSender? = null
    /** Po wysłaniu hello_ok – dopiero wtedy wolno słać zdarzenia. */
    @Volatile var ready = false

    val transportLabel: String get() = when {
        viaUsb && encrypted -> "USB (szyfrowane)"
        viaUsb -> "USB"
        else -> "LAN"
    }

    fun send(json: String) {
        if (ready) conn.send(json)
    }

    /** Wysyła `bye` i zamyka połączenie. */
    fun close(byeReason: String?) {
        if (byeReason != null) conn.send(Msg.bye(byeReason))
        conn.closeAfterPendingWrites()
    }

    override fun toString() = "Session#$id($clientName, $transportLabel)"

    companion object {
        private val counter = AtomicInteger()
    }
}

/**
 * Zarządza jedną sesją naraz (PROTOCOL.md 1): przejmowanie przez ten sam PC / nowe USB,
 * `busy` dla pozostałych, dołączanie kanału wideo po tokenie, dystrybucja pakietów.
 */
class SessionHub {
    @Volatile var handler: SessionHandler? = null
    @Volatile var active: Session? = null
        private set

    /** Ostatnie konfiguracje – wysyłane od razu nowemu kanałowi wideo. */
    @Volatile var lastVideoConfig: Packet? = null
        private set
    @Volatile var lastAudioConfig: Packet? = null
        private set

    private fun canReplace(old: Session, encrypted: Boolean, viaUsb: Boolean, fingerprint: String?): Boolean {
        if (!encrypted && !old.encrypted && viaUsb && old.viaUsb) return true
        return fingerprint != null && fingerprint == old.fingerprint
    }

    /** Czy klient może zacząć sesję (sprawdzane przy `hello`). */
    @Synchronized
    fun canAccept(encrypted: Boolean, viaUsb: Boolean, fingerprint: String?): Boolean {
        val old = active ?: return true
        return canReplace(old, encrypted, viaUsb, fingerprint)
    }

    /** Aktywuje sesję. Zwraca false, gdy telefon jest zajęty przez inny PC. */
    fun activate(s: Session): Boolean {
        val replaced: Session?
        synchronized(this) {
            val old = active
            if (old != null && !canReplace(old, s.encrypted, s.viaUsb, s.fingerprint)) return false
            replaced = old
            active = s
        }
        if (replaced != null) {
            AppLog.i("Hub", "Sesja $replaced przejęta przez $s")
            replaced.video?.finish()
            replaced.video = null
            replaced.close("replaced")
            handler?.onSessionEnded(replaced)
        }
        AppLog.i("Hub", "Aktywna sesja: $s")
        return true
    }

    /** Wywoływane przy zamknięciu połączenia kontrolnego. */
    fun end(s: Session) {
        synchronized(this) {
            if (active !== s) return
            active = null
        }
        AppLog.i("Hub", "Koniec sesji $s")
        s.video?.finish()
        s.video = null
        handler?.onSessionEnded(s)
    }

    /** Dołącza kanał wideo (PROTOCOL.md 2.7). Zwraca false przy złym tokenie/odcisku. */
    fun attachVideo(token: ByteArray, encrypted: Boolean, fingerprint: String?, socket: Socket): Boolean {
        val s = active ?: return false
        if (!PairingCrypto.constantTimeEquals(s.token, token)) return false
        if (s.encrypted != encrypted) return false
        if (encrypted && (fingerprint == null || fingerprint != s.fingerprint)) return false
        val h = handler ?: return false
        val sender = VideoSender(socket, h::phoneTimeUs, { h.requestKeyframe() }) { closed ->
            if (s.video === closed) s.video = null
        }
        val old = s.video
        s.video = sender
        old?.close()
        sender.start(listOfNotNull(lastVideoConfig, lastAudioConfig))
        AppLog.i("Hub", "Kanał wideo dołączony (${sender.remote}) do $s")
        h.onVideoAttached(s)
        if (lastVideoConfig != null) h.requestKeyframe()
        return true
    }

    /** Pakiet z enkodera do aktywnego kanału wideo. */
    fun sendPacket(p: Packet) {
        when (p.type) {
            VideoFrameType.VIDEO_CONFIG -> lastVideoConfig = p
            VideoFrameType.AUDIO_CONFIG -> lastAudioConfig = p
        }
        active?.video?.offer(p)
    }

    /** Czyści zapamiętane konfiguracje (koniec strumienia / wyłączenie dźwięku). */
    fun clearConfigs(video: Boolean, audio: Boolean) {
        if (video) lastVideoConfig = null
        if (audio) lastAudioConfig = null
    }

    fun sendEvent(json: String) {
        active?.send(json)
    }

    fun hasVideo(): Boolean = active?.video?.isClosed == false

    /** Zamyka aktywną sesję z podanym powodem `bye`. */
    fun disconnect(reason: String) {
        val s = active ?: return
        s.close(reason)
    }

    /** Zrywa sesję PC o podanym odcisku (odwołanie zaufania). */
    fun disconnectFingerprint(fp: String, reason: String) {
        val s = active ?: return
        if (s.fingerprint == fp) s.close(reason)
    }
}
