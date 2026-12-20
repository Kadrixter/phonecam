package pl.kadrixter.phonecam.service

import android.Manifest
import android.content.Context
import android.content.pm.PackageManager
import android.net.ConnectivityManager
import android.net.LinkProperties
import android.net.Network
import android.net.NetworkRequest
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.view.Surface
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import kotlinx.serialization.json.put
import pl.kadrixter.phonecam.BuildConfig
import pl.kadrixter.phonecam.media.HorizonLeveler
import pl.kadrixter.phonecam.media.CameraCatalog
import pl.kadrixter.phonecam.media.ChangePlan
import pl.kadrixter.phonecam.media.CodecCatalog
import pl.kadrixter.phonecam.media.PhoneClock
import pl.kadrixter.phonecam.media.PipelineListener
import pl.kadrixter.phonecam.media.StreamPipeline
import pl.kadrixter.phonecam.net.AnnounceInfo
import pl.kadrixter.phonecam.net.ControlDeps
import pl.kadrixter.phonecam.net.Discovery
import pl.kadrixter.phonecam.net.NetUtil
import pl.kadrixter.phonecam.net.Servers
import pl.kadrixter.phonecam.net.Session
import pl.kadrixter.phonecam.net.SessionHandler
import pl.kadrixter.phonecam.net.SessionHub
import pl.kadrixter.phonecam.net.SetParamsResult
import pl.kadrixter.phonecam.net.TlsIdentity
import pl.kadrixter.phonecam.net.TrustedStore
import pl.kadrixter.phonecam.protocol.AudioCaps
import pl.kadrixter.phonecam.protocol.Capabilities
import pl.kadrixter.phonecam.protocol.ErrorCode
import pl.kadrixter.phonecam.protocol.FeatureCaps
import pl.kadrixter.phonecam.protocol.Msg
import pl.kadrixter.phonecam.protocol.ParamValidator
import pl.kadrixter.phonecam.protocol.PinManager
import pl.kadrixter.phonecam.protocol.ServerInfo
import pl.kadrixter.phonecam.protocol.StreamParams
import pl.kadrixter.phonecam.protocol.ValidationResult
import pl.kadrixter.phonecam.util.AppLog
import pl.kadrixter.phonecam.util.SafeHandler
import pl.kadrixter.phonecam.util.loggingExceptionHandler
import pl.kadrixter.phonecam.util.Prefs

/**
 * Logika usługi: sesje PC, parametry (użytkownika i efektywne), termika, oszczędzanie baterii,
 * wygaszanie ekranu, zdarzenia do PC. Stan zmieniany pod [lock] albo na wątku "core".
 */
class StreamCore(context: Context) : SessionHandler, PipelineListener {
    private val tag = "Core"
    private val app = context.applicationContext
    val prefs = Prefs(app)
    private val coreThread = HandlerThread("core").apply { start() }
    private val handler = SafeHandler(coreThread.looper, "Core")
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default + loggingExceptionHandler("Core"))
    val trusted = TrustedStore.get(app)
    val hub = SessionHub()
    private val pins = PinManager(onPinChanged = { pin ->
        AppState.pin.value = pin
        hub.sendEvent(Msg.event("pairing_pin_changed"))
    })
    private val catalog = CameraCatalog(app)
    private val pipeline = StreamPipeline(app, catalog, hub::sendPacket, this)
    private val thermal = ThermalMonitor(app, { handler.post(it) }) { handler.post { onThermalTick() } }
    private val governor = ThermalGovernor()
    private val screen = ScreenOffController(app, handler, prefs, pipeline::framesOut) { st ->
        hub.sendEvent(Msg.event("screen") { put("state", st) })
    }
    private val locks = Locks(app)
    private val lock = Any()
    private var userParams: StreamParams = StreamParams.DEFAULT
    @Volatile private var effective: StreamParams = StreamParams.DEFAULT
    @Volatile private var pipelineRunning = false
    @Volatile private var identity: TlsIdentity? = null
    private var servers: Servers? = null
    private var discovery: Discovery? = null
    private var lastThermalSent: ThermalStatus? = null
    private var lastBatteryLevel: Int? = null
    private var netCallback: ConnectivityManager.NetworkCallback? = null
    @Volatile private var stopped = false
    private val lifecycle = Any()

    private val ticker = object : Runnable {
        var n = 0
        override fun run() {
            if (stopped) return
            onThermalTick()
            if (++n % 3 == 0 && hub.active != null) {
                sendBattery()
                locks.acquire()
            }
            AppState.addresses.value = NetUtil.localAddresses()
            handler.postDelayed(this, 10_000)
        }
    }

    /** Start (wolny: Keystore, katalog kamer) – na wątku tła. Rzuca wyjątek przy błędzie krytycznym. */
    fun start(): Unit = synchronized(lifecycle) {
        // Stop mógł przyjść, zanim wątek startu ruszył – wtedy nic nie uruchamiamy.
        if (stopped) return
        AppState.pin.value = pins.pin
        trusted.onRevoked = { pc -> hub.disconnectFingerprint(pc.fingerprint, "unpaired") }
        hub.handler = this
        val id = TlsIdentity.get(app, prefs.installId)
        identity = id
        AppState.fingerprint.value = id.fingerprintHex
        catalog.cameras()
        val caps = capabilities()
        synchronized(lock) {
            userParams = when (val v = ParamValidator.validate(prefs.lastParams, StreamParams(), caps)) {
                is ValidationResult.Ok -> v.params
                is ValidationResult.Error -> ParamValidator.normalize(StreamParams.DEFAULT, caps.cameras.first(), caps).first
            }
        }
        applyEffective(null)
        servers = Servers(ControlDeps(hub, id, trusted, pins)).also { it.start() }
        discovery = Discovery(app, ::announceInfo) { hub.active != null }.also { it.start() }
        thermal.start()
        registerNetwork()
        observeUi()
        handler.post(ticker)
        AppLog.i(tag, "Usługa gotowa: ${caps.cameras.size} kamer, kodeki ${caps.codecs.joinToString { it.name }}")
    }

    /** Zatrzymanie usługi; [byeReason] wysyłane do PC. */
    fun stop(byeReason: String) {
        if (stopped) return
        stopped = true
        // Czeka, aż ewentualny start() się skończy – potem sprząta wszystko, co uruchomił.
        synchronized(lifecycle) { stopLocked(byeReason) }
    }

    private fun stopLocked(byeReason: String) {
        hub.disconnect(byeReason)
        try {
            Thread.sleep(150) // czas na wysłanie bye
        } catch (_: InterruptedException) {
        }
        handler.removeCallbacksAndMessages(null)
        servers?.stop()
        discovery?.stop()
        thermal.stop()
        unregisterNetwork()
        pipeline.release()
        screen.release()
        locks.release()
        scope.cancel()
        hub.handler = null
        trusted.onRevoked = null
        coreThread.quitSafely()
        AppState.connection.value = null
        AppState.pairingRequest.value = null
        AppState.stream.value = StreamUi()
        AppState.screenMode.value = ScreenMode.NORMAL
    }

    private fun announceInfo() = AnnounceInfo(prefs.deviceName, Build.MODEL ?: "Android", prefs.installId, identity?.fingerprintHex ?: "")

    // ---------------- SessionHandler ----------------

    override fun serverInfo() = ServerInfo(
        name = prefs.deviceName, model = Build.MODEL ?: "", manufacturer = Build.MANUFACTURER ?: "",
        android = Build.VERSION.RELEASE ?: "", sdk = Build.VERSION.SDK_INT,
        appVersion = BuildConfig.VERSION_NAME, id = prefs.installId,
    )

    override fun currentParams(): StreamParams = effective

    override fun capabilities(): Capabilities {
        val mic = ContextCompat.checkSelfPermission(app, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED &&
            app.packageManager.hasSystemFeature(PackageManager.FEATURE_MICROPHONE) && AppState.micForeground.value
        return Capabilities(
            cameras = catalog.cameras().map { it.caps },
            codecs = CodecCatalog.codecCaps(),
            audio = AudioCaps(mic, if (mic) listOf("aac") else emptyList()),
            features = FeatureCaps(
                screenOff = true, thermal = true, batterySaver = true, tapFocus = true,
                horizonLock = HorizonLeveler.isAvailable(app),
            ),
        )
    }

    override fun setParams(patch: StreamParams, source: String?): SetParamsResult {
        val caps = capabilities()
        val warnings = ArrayList<String>()
        val reconfigured: Boolean
        synchronized(lock) {
            when (val v = ParamValidator.validate(userParams, patch, caps)) {
                is ValidationResult.Error -> {
                    AppLog.i(tag, "set_params odrzucone (${v.param}): ${v.message}")
                    return SetParamsResult.Error(ErrorCode.UNSUPPORTED_PARAM, v.message, v.param)
                }
                is ValidationResult.Ok -> {
                    CodecCatalog.portraitProblem(v.params)?.let {
                        return SetParamsResult.Error(ErrorCode.UNSUPPORTED_PARAM, it, if (patch.rotation != null) "rotation" else "width")
                    }
                    userParams = v.params
                    prefs.lastParams = v.params
                    warnings += v.warnings
                }
            }
            val r = applyEffective(null)
            reconfigured = r.first
            warnings += r.second
        }
        AppLog.i(tag, "set_params (${source ?: "-"}) przyjęte, rekonfiguracja=$reconfigured")
        return SetParamsResult.Ok(effective, reconfigured, warnings)
    }

    override fun requestKeyframe() = pipeline.requestKeyframe()

    override fun tapFocus(x: Float, y: Float): Pair<String, String>? = pipeline.tapFocus(x, y)

    override fun phoneTimeUs(): Long = PhoneClock.nowUs()

    override fun onSessionStarted(session: Session) {
        AppState.connection.value = ConnectionUi(session.clientName, session.transportLabel, session.auth, session.startedAt)
        AppState.pairingRequest.value = null
        locks.acquire()
        handler.post {
            sendBattery()
            val t = AppState.thermal.value
            if (governor.reduction != ThermalReduction.NONE || governor.lastStatus > ThermalStatus.LIGHT) {
                sendThermal(t.message ?: "Telefon jest nagrzany", "none")
            }
        }
    }

    override fun onVideoAttached(session: Session) {
        handler.post {
            if (!pipelineRunning) {
                pipelineRunning = true
                pipeline.start(effective)
                updatePreviewWanted()
            }
            screen.onStreamingStarted(effective.screenOffS ?: 0)
        }
    }

    override fun onSessionEnded(session: Session) {
        handler.post {
            if (hub.active != null) return@post
            if (pipelineRunning) {
                pipelineRunning = false
                pipeline.stop()
            }
            hub.clearConfigs(video = true, audio = true)
            screen.stop()
            locks.release()
            AppState.connection.value = null
            AppState.stream.value = StreamUi()
        }
    }

    override fun onPairingRequest(clientName: String?) {
        AppState.pairingRequest.value = clientName ?: "PC"
    }

    override fun onPairingFinished() {
        AppState.pairingRequest.value = null
    }

    // ---------------- PipelineListener ----------------

    override fun onStreamState(state: String) {
        AppState.stream.value = AppState.stream.value.copy(
            state = state,
            description = pipeline.info?.let { "${it.label}, ${it.width}x${it.height} @${it.fps} ${it.codec.uppercase()}${if (it.hdr) " HDR" else ""}" },
            error = if (state == "streaming") null else AppState.stream.value.error,
        )
        hub.sendEvent(Msg.event("stream_state") { put("state", state) })
    }

    override fun onCameraError(code: String, message: String, recoverable: Boolean) {
        AppLog.w(tag, "camera_error $code: $message (recoverable=$recoverable)")
        AppState.stream.value = AppState.stream.value.copy(error = message)
        hub.sendEvent(
            Msg.event("camera_error") {
                put("code", code)
                put("message", message)
                put("recoverable", recoverable)
            },
        )
    }

    override fun onFallback(patch: StreamParams, message: String) {
        handler.post {
            AppLog.w(tag, "Fallback: $message")
            synchronized(lock) {
                val caps = capabilities()
                userParams = when (val v = ParamValidator.validate(userParams, patch, caps)) {
                    is ValidationResult.Ok -> v.params
                    is ValidationResult.Error -> userParams.merge(patch)
                }
                prefs.lastParams = userParams
                applyEffective("camera_fallback", message)
            }
            AppState.message(message)
        }
    }

    override fun onWarning(message: String) {
        AppLog.w(tag, message)
        AppState.message(message)
        hub.sendEvent(Msg.event("warning") { put("message", message) })
    }

    /** Mikrofon stał się dostępny po starcie usługi (PC pobierze capabilities przy następnym get_capabilities). */
    fun onCapabilitiesChanged() = onWarning("Mikrofon jest teraz dostępny")

    override fun onAudioState(on: Boolean, error: String?) {
        if (!on) hub.clearConfigs(video = false, audio = true)
        if (error != null) onFallback(StreamParams(audio = false), "Mikrofon wyłączony: $error")
    }

    // ---------------- parametry ----------------

    /**
     * Przelicza parametry efektywne i wypycha zmiany do potoku. Zwraca (czy rekonfiguracja, notatki).
     * [reason] != null -> zdarzenie params_changed do PC.
     */
    private fun applyEffective(reason: String?, message: String? = null): Pair<Boolean, List<String>> = synchronized(lock) {
        val cam = catalog.find(userParams.cameraId)?.caps
        val r = StreamPolicy.effective(userParams, cam, governor.reduction, thermal.battery?.level)
        AppState.userParams.value = userParams
        val old = effective
        val eff = r.params
        effective = eff
        AppState.params.value = eff
        val plan = ChangePlan.between(old, eff, old.hdr == true)
        if (eff != old) {
            if (pipelineRunning) pipeline.update(eff)
            handler.post {
                updatePreviewWanted()
                screen.onSecondsChanged(eff.screenOffS ?: 0)
            }
            if (reason != null) {
                hub.sendEvent(
                    Msg.event("params_changed") {
                        put("params", Msg.params(eff))
                        put("reason", reason)
                        if (message != null) put("message", message)
                    },
                )
            }
        }
        (plan.reconfigure && pipelineRunning) to r.notes
    }

    /** Zmiana z ekranu telefonu (podgląd, wygaszanie, oszczędzanie baterii...). */
    fun setPhoneParams(patch: StreamParams): String? {
        synchronized(lock) {
            when (val v = ParamValidator.validate(userParams, patch, capabilities())) {
                is ValidationResult.Error -> return v.message
                is ValidationResult.Ok -> {
                    CodecCatalog.portraitProblem(v.params)?.let { return it }
                    userParams = v.params
                    prefs.lastParams = v.params
                }
            }
            applyEffective("user_phone")
        }
        return null
    }

    // ---------------- termika / bateria ----------------

    private fun onThermalTick() {
        if (stopped) return
        val bat = thermal.battery
        AppState.battery.value = bat
        val action = governor.update(thermal.status, bat?.tempC, System.currentTimeMillis())
        val status = governor.lastStatus
        val msg = when (action) {
            "reduced" -> if (governor.reduction == ThermalReduction.SEVERE) {
                "Telefon jest przegrzany – ograniczam strumień do 1280x720, 24 FPS i 3 Mb/s"
            } else {
                "Telefon się nagrzewa – obniżam bitrate o 30% i FPS do 30"
            }
            "restored" -> "Temperatura wróciła do normy – przywracam parametry"
            else -> statusMessage(status)
        }
        AppState.thermal.value = ThermalUi(status.wire, bat?.tempC, governor.reduction != ThermalReduction.NONE, msg)
        if (action != null || status != lastThermalSent) {
            lastThermalSent = status
            sendThermal(msg, action ?: "none")
            if (action != null) {
                AppLog.w(tag, msg)
                AppState.message(msg)
                applyEffective("thermal")
            }
        }
        // Oszczędzanie baterii: próg 20% zmienia limit FPS.
        val level = bat?.level
        val wasLow = (lastBatteryLevel ?: 100) < StreamPolicy.SAVER_LOW_BATTERY_LEVEL
        val isLow = (level ?: 100) < StreamPolicy.SAVER_LOW_BATTERY_LEVEL
        lastBatteryLevel = level
        if (wasLow != isLow && userParams.batterySaver == true) applyEffective("battery_saver")
    }

    private fun statusMessage(s: ThermalStatus) = when (s) {
        ThermalStatus.NONE -> "Temperatura w normie"
        ThermalStatus.LIGHT -> "Telefon lekko ciepły"
        ThermalStatus.MODERATE -> "Telefon się nagrzewa"
        ThermalStatus.SEVERE -> "Telefon jest mocno nagrzany"
        else -> "Telefon jest krytycznie przegrzany"
    }

    private fun sendThermal(message: String, action: String) {
        hub.sendEvent(
            Msg.event("thermal") {
                put("status", governor.lastStatus.wire)
                thermal.battery?.tempC?.let { put("battery_temp_c", it) }
                put("action", action)
                put("message", message)
            },
        )
    }

    private fun sendBattery() {
        val b = thermal.battery ?: return
        hub.sendEvent(
            Msg.event("battery") {
                put("level", b.level)
                put("charging", b.charging)
                b.tempC?.let { put("temp_c", it) }
            },
        )
    }

    // ---------------- UI ----------------

    fun setPreviewSurface(s: Surface?) = pipeline.setPreviewSurface(s)

    fun onUserInteraction() {
        handler.post { screen.onUserInteraction() }
    }

    private fun updatePreviewWanted() {
        val mode = AppState.screenMode.value
        val wanted = effective.preview == true && AppState.activityVisible.value &&
            (mode == ScreenMode.NORMAL || mode == ScreenMode.WOKEN)
        pipeline.setPreviewWanted(wanted)
    }

    private fun observeUi() {
        pipeline.setPreviewSurface(AppState.previewSurface.value)
        scope.launch {
            combine(AppState.activityVisible, AppState.screenMode, AppState.params) { v, m, p -> Triple(v, m, p.preview) }
                .collect { handler.post { updatePreviewWanted() } }
        }
        scope.launch {
            var first = true
            AppState.activityVisible.collect { v ->
                if (!first) handler.post { screen.onActivityVisible(v) }
                first = false
            }
        }
    }

    private fun registerNetwork() {
        val cm = app.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager
        AppState.addresses.value = NetUtil.localAddresses()
        val cb = object : ConnectivityManager.NetworkCallback() {
            private fun changed() {
                handler.removeCallbacks(netRefresh)
                handler.postDelayed(netRefresh, 1000)
            }
            override fun onAvailable(network: Network) = changed()
            override fun onLost(network: Network) = changed()
            override fun onLinkPropertiesChanged(network: Network, lp: LinkProperties) = changed()
        }
        try {
            cm.registerNetworkCallback(NetworkRequest.Builder().build(), cb)
            netCallback = cb
        } catch (e: Exception) {
            AppLog.w(tag, "Brak nasłuchu zmian sieci: ${e.message}")
        }
    }

    private val netRefresh = Runnable {
        val addrs = NetUtil.localAddresses()
        if (addrs != AppState.addresses.value) {
            AppLog.i(tag, "Zmiana sieci: ${addrs.joinToString { "${it.iface}=${it.address}" }}")
            AppState.addresses.value = addrs
            discovery?.onNetworkChanged()
        }
    }

    private fun unregisterNetwork() {
        val cb = netCallback ?: return
        try {
            (app.getSystemService(Context.CONNECTIVITY_SERVICE) as ConnectivityManager).unregisterNetworkCallback(cb)
        } catch (_: Exception) {
        }
        netCallback = null
    }

    /** Odwołanie zaufania z UI telefonu. */
    fun revokeTrusted(fingerprint: String) = trusted.remove(fingerprint)

    fun renameTrusted(fingerprint: String, name: String) = trusted.rename(fingerprint, name)
}
