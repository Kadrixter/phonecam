package pl.kadrixter.phonecam.media

import android.content.Context
import android.hardware.camera2.CameraExtensionCharacteristics
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CameraMetadata
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.params.DynamicRangeProfiles
import android.hardware.camera2.params.OutputConfiguration
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import android.view.Surface
import pl.kadrixter.phonecam.net.Packet
import pl.kadrixter.phonecam.protocol.CapsUtil
import pl.kadrixter.phonecam.protocol.ErrorCode
import pl.kadrixter.phonecam.protocol.StreamParams
import pl.kadrixter.phonecam.util.AppLog
import pl.kadrixter.phonecam.util.SafeHandler
import java.util.ArrayDeque
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/** Zdarzenia potoku dla usługi. */
interface PipelineListener {
    fun onStreamState(state: String)
    fun onCameraError(code: String, message: String, recoverable: Boolean)
    /** Telefon musiał sam zmienić parametry (fallback) – [patch] do nałożenia na parametry użytkownika. */
    fun onFallback(patch: StreamParams, message: String)
    fun onWarning(message: String)
    fun onAudioState(on: Boolean, error: String?)
}

/** Aktualny stan strumienia (dla UI). */
data class StreamInfo(val label: String, val width: Int, val height: Int, val fps: Int, val codec: String, val encoder: String, val hdr: Boolean)

/**
 * Orkiestracja: kamera -> (GL) -> enkoder -> pakiety, plus mikrofon. Wszystkie zmiany stanu na
 * jednym wątku "pipeline" (kolejność gwarantowana); operacje Camera2 blokujące z timeoutem.
 */
class StreamPipeline(
    context: Context,
    private val catalog: CameraCatalog,
    private val sink: (Packet) -> Unit,
    private val listener: PipelineListener,
) {
    private val tag = "Pipeline"
    private val app = context.applicationContext
    private val thread = HandlerThread("pipeline").apply { start() }
    private val handler = SafeHandler(thread.looper, "Pipeline")
    private val controller = CameraController(app) { f -> handler.post { onAsyncCameraFailure(f) } }
    private val audio = AudioEncoder(app, sink) { msg -> listener.onAudioState(false, msg) }

    private var wanted = false
    private var params: StreamParams = StreamParams.DEFAULT
    private var cam: CameraInfo? = null
    @Volatile private var encoder: VideoEncoder? = null
    @Volatile private var gl: GlPipeline? = null
    private val leveler = HorizonLeveler(app)
    private var session: ActiveSession? = null
    private var builder: RequestBuilder? = null
    private var targets: List<Surface> = emptyList()
    private var extensionKeys: Set<CaptureRequest.Key<*>>? = null
    private var hdrMode = false
    private var nightExtMode = false
    private var nightSceneMode = false
    private var camW = 0
    private var camH = 0
    private var configId = 0
    private var regions: FocusRegions? = null
    private var retry: Runnable? = null
    private var afCancel: Runnable? = null
    private val encoderErrors = ArrayDeque<Long>()
    private val brokenNightExt = HashSet<String>()
    private var hdrPreviewBroken = false
    private var audioOn = false
    /** Suma klatek z poprzednich enkoderów – [framesOut] rośnie monotonicznie mimo rekonfiguracji. */
    private val framesBase = java.util.concurrent.atomic.AtomicLong()
    /** Trwa tap-to-focus w trybie ciągłym (chwilowo AF_MODE_AUTO). */
    private var tapAfAuto = false
    @Volatile private var previewSurface: Surface? = null
    @Volatile private var previewWanted = false
    @Volatile var info: StreamInfo? = null
        private set

    // ---- API publiczne (dowolny wątek) ----

    fun start(p: StreamParams) = post {
        wanted = true
        params = p
        configure()
    }

    fun update(p: StreamParams) = post { apply(p) }

    fun stop() = post {
        wanted = false
        cancelTimers()
        teardown(keepDevice = false)
        setAudio(false)
        info = null
        listener.onStreamState("stopped")
    }

    fun release() {
        val latch = CountDownLatch(1)
        post {
            wanted = false
            cancelTimers()
            teardown(keepDevice = false)
            setAudio(false)
            controller.release()
            latch.countDown()
        }
        latch.await(5, TimeUnit.SECONDS)
        thread.quitSafely()
    }

    fun requestKeyframe() {
        encoder?.requestKeyframe()
    }

    /** Liczba klatek z enkodera – do sprawdzania, czy strumień żyje. */
    fun framesOut(): Long = framesBase.get() + (encoder?.framesOut?.get() ?: 0L)

    /** Powierzchnia podglądu z UI (null = zniszczona). Synchroniczne względem GL. */
    fun setPreviewSurface(s: Surface?) {
        previewSurface = s
        updatePreview()
    }

    /** Czy podgląd ma być rysowany (parametr preview && UI widoczne && brak wygaszenia). */
    fun setPreviewWanted(b: Boolean) {
        if (previewWanted == b) return
        previewWanted = b
        updatePreview()
    }

    /** Tap-to-focus (PROTOCOL.md 2.8). Zwraca null albo (kod, komunikat). */
    fun tapFocus(x: Float, y: Float): Pair<String, String>? {
        var result: Pair<String, String>? = ErrorCode.CAMERA_ERROR to "Kamera nie odpowiada"
        val latch = CountDownLatch(1)
        post {
            result = try {
                doTapFocus(x, y)
            } catch (e: Exception) {
                AppLog.w(tag, "tap_focus: ${e.message}")
                ErrorCode.CAMERA_ERROR to "Nie udało się ustawić ostrości: ${e.message}"
            }
            latch.countDown()
        }
        latch.await(3, TimeUnit.SECONDS)
        return result
    }

    private fun post(block: () -> Unit) {
        handler.post {
            try {
                block()
            } catch (e: Throwable) {
                AppLog.e(tag, "Nieobsłużony błąd potoku", e)
            }
        }
    }

    // ---- logika (wątek pipeline) ----

    private fun apply(newP: StreamParams) {
        val old = params
        params = newP
        if (!wanted) return
        val plan = ChangePlan.between(old, newP, hdrMode)
        if (plan.reconfigure || session == null) {
            configure()
            return
        }
        if (plan.bitrate) encoder?.setBitrate(newP.bitrate ?: 0)
        if (plan.glTransform) gl?.setTransform(newP.rotation ?: 0, newP.mirror == true)
        if (plan.leveling) updateLeveling()
        if (plan.request) {
            if (old.zoom != newP.zoom || old.afMode != newP.afMode) {
                regions = null
                tapAfAuto = false
                afCancel?.let { handler.removeCallbacks(it) }
                afCancel = null
            }
            repeat()
            if (old.afMode != newP.afMode) triggerAutoFocus()
        }
        if (plan.preview) updatePreview()
        if (plan.audio) setAudio(newP.audio == true)
    }

    private fun configure() {
        cancelTimers()
        teardown(keepDevice = true)
        regions = null
        val p = params
        val inf = catalog.find(p.cameraId) ?: catalog.cameras().firstOrNull()
        if (inf == null) {
            listener.onCameraError(ErrorCode.CAMERA_ERROR, "Telefon nie udostępnia żadnej kamery", false)
            return
        }
        listener.onStreamState("starting")
        PhoneClock.realtime = inf.realtimeTimestamps
        val hdr = p.hdr == true && inf.caps.hdr && Build.VERSION.SDK_INT >= 33
        val nightExt = p.night == true && !hdr && inf.caps.nightExtension && Build.VERSION.SDK_INT >= 31 && inf.id !in brokenNightExt
        val nightScene = p.night == true && !nightExt && inf.caps.nightScene
        var w = p.width ?: 1920
        var h = p.height ?: 1080
        if (nightExt && inf.nightExtensionSizes.none { it.width == w && it.height == h }) {
            val best = inf.nightExtensionSizes.minByOrNull { kotlin.math.abs(it.width * it.height - w * h) }
            if (best != null) {
                listener.onWarning("Tryb nocny (rozszerzenie) wymaga rozdzielczości ${best.width}x${best.height}")
                w = best.width
                h = best.height
            }
        }
        val rotation = p.rotation ?: 0
        val mirror = p.mirror == true
        val (encW, encH) = if (hdr) w to h else CoordMapper.encodedSize(w, h, rotation)
        configId++
        val enc = try {
            VideoEncoder(
                EncoderConfig(
                    codec = p.codec ?: "h264", width = encW, height = encH, fps = p.fps ?: 30,
                    bitrate = p.bitrate ?: 8_000_000, keyframeInterval = p.keyframeInterval ?: 1f, hdr = hdr,
                    configId = configId, pcRotation = if (hdr) rotation else 0, pcMirror = hdr && mirror,
                ),
                sink = sink,
                onError = { e -> handler.post { onEncoderFailure(e) } },
            )
        } catch (e: Exception) {
            AppLog.e(tag, "Nie można utworzyć enkodera", e)
            onEncoderUnusable(e.message ?: e.javaClass.simpleName, hdr)
            return
        }
        encoder = enc
        val withHdrPreview = hdr && p.preview == true && !hdrPreviewBroken
        try {
            if (!hdr || withHdrPreview) {
                // W HDR GL rysuje tylko podgląd – dopasowanie do obróconego obrazu.
                val (fitW, fitH) = if (hdr) CoordMapper.encodedSize(w, h, rotation) else encW to encH
                gl = GlPipeline(w, h, if (hdr) null else enc.inputSurface, fitW, fitH, rotation, mirror)
            }
            enc.start()
        } catch (e: Exception) {
            // Enkoder przyjął format, ale nie wystartował (zasoby sprzętowe) albo GL nie ruszył.
            AppLog.e(tag, "Start enkodera/GL nieudany", e)
            if (withHdrPreview && gl == null) {
                hdrPreviewBroken = true
                listener.onWarning("Podgląd na telefonie niedostępny w trybie HDR")
                teardown(keepDevice = true)
                configure()
            } else {
                onEncoderUnusable(e.message ?: e.javaClass.simpleName, hdr)
            }
            return
        }
        try {
            updatePreview()
            controller.open(inf.logicalId)
            val camTargets = buildList {
                if (hdr) add(enc.inputSurface)
                gl?.let { add(it.cameraSurface) }
            }
            session = try {
                createSession(inf, camTargets, hdr, nightExt)
            } catch (f: CameraFailure) {
                when {
                    nightExt -> {
                        brokenNightExt += inf.id
                        listener.onWarning("Rozszerzenie trybu nocnego nie działa – używam sceny nocnej")
                        configure()
                        return
                    }
                    withHdrPreview -> {
                        hdrPreviewBroken = true
                        listener.onWarning("Podgląd na telefonie niedostępny w trybie HDR")
                        configure()
                        return
                    }
                    inf.physicalId != null -> {
                        teardown(keepDevice = false)
                        listener.onFallback(StreamParams(cameraId = inf.logicalId), "Obiektyw \"${inf.caps.label}\" nie działa osobno na tym telefonie – używam kamery głównej")
                        return
                    }
                    else -> throw f
                }
            }
            cam = inf
            builder = RequestBuilder(inf)
            targets = camTargets
            hdrMode = hdr
            nightExtMode = nightExt
            nightSceneMode = nightScene
            camW = w
            camH = h
            extensionKeys = if (nightExt) extensionRequestKeys(inf.logicalId) else null
            repeat()
            triggerAutoFocus()
            updateLeveling()
            setAudio(p.audio == true)
            info = StreamInfo(inf.caps.label, encW, encH, p.fps ?: 30, p.codec ?: "h264", enc.encoderName, hdr)
            listener.onStreamState("streaming")
            AppLog.i(tag, "Strumień: ${inf.caps.label} ${w}x$h -> ${encW}x$encH @${p.fps} ${p.codec} hdr=$hdr nocny=${if (nightExt) "rozszerzenie" else if (nightScene) "scena" else "nie"}")
        } catch (f: CameraFailure) {
            failAndMaybeRetry(f.code, f.message ?: "Błąd kamery", f.recoverable)
        } catch (e: Exception) {
            AppLog.e(tag, "Błąd uruchamiania strumienia", e)
            failAndMaybeRetry(ErrorCode.CAMERA_ERROR, "Błąd uruchamiania kamery: ${e.message}", true)
        }
    }

    private fun createSession(inf: CameraInfo, camTargets: List<Surface>, hdr: Boolean, nightExt: Boolean): ActiveSession {
        if (nightExt && Build.VERSION.SDK_INT >= 31) {
            return controller.createExtensionSession(CameraExtensionCharacteristics.EXTENSION_NIGHT, OutputConfiguration(camTargets.first()))
        }
        val outputs = camTargets.map { s ->
            OutputConfiguration(s).apply {
                if (inf.physicalId != null && Build.VERSION.SDK_INT >= 28) setPhysicalCameraId(inf.physicalId)
                if (hdr && Build.VERSION.SDK_INT >= 33) setDynamicRangeProfile(DynamicRangeProfiles.HLG10)
            }
        }
        return controller.createSession(outputs)
    }

    private fun extensionRequestKeys(id: String): Set<CaptureRequest.Key<*>> {
        if (Build.VERSION.SDK_INT < 33) return emptySet()
        return try {
            val m = app.getSystemService(Context.CAMERA_SERVICE) as CameraManager
            m.getCameraExtensionCharacteristics(id).getAvailableCaptureRequestKeys(CameraExtensionCharacteristics.EXTENSION_NIGHT)
        } catch (_: Exception) {
            emptySet()
        }
    }

    private fun buildRequest(trigger: Int?): android.hardware.camera2.CaptureRequest? {
        val dev = controller.device ?: return null
        val b = builder ?: return null
        return b.build(dev, targets, params, nightSceneMode, regions, trigger, nightExtMode, extensionKeys, tapAfAuto)
    }

    private fun repeat() {
        val s = session ?: return
        try {
            buildRequest(null)?.let { s.setRepeating(it) }
        } catch (e: Exception) {
            AppLog.w(tag, "Nie można ustawić żądania kamery: ${e.message}")
        }
    }

    private fun doTapFocus(x: Float, y: Float): Pair<String, String>? {
        val inf = cam ?: return ErrorCode.CAMERA_ERROR to "Strumień nie jest aktywny"
        val s = session ?: return ErrorCode.CAMERA_ERROR to "Strumień nie jest aktywny"
        val b = builder ?: return ErrorCode.CAMERA_ERROR to "Strumień nie jest aktywny"
        val afMode = params.afMode
        val withAf = afMode != "manual" && inf.maxAfRegions > 0 && inf.caps.afModes.any { it == "auto" || it == "continuous" } &&
            b.canSetGeo(CaptureRequest.CONTROL_AF_REGIONS)
        val withAe = inf.maxAeRegions > 0 && params.manualExposure != true && b.canSetGeo(CaptureRequest.CONTROL_AE_REGIONS)
        if (!withAf && !withAe) {
            return ErrorCode.UNSUPPORTED_PARAM to
                if (inf.physicalId != null) "Ten obiektyw nie pozwala wskazać punktu ostrości (wybierz kamerę główną)"
                else "Ta kamera nie obsługuje wskazywania punktu ostrości ani pomiaru"
        }
        val aw = inf.activeArray.width()
        val ah = inf.activeArray.height()
        val crop = if (inf.useZoomRatio) IntRect(0, 0, aw, ah) else CoordMapper.cropForZoom(aw, ah, params.zoom ?: 1f)
        val g = gl
        val levelDeg = if (!hdrMode && g != null) g.appliedLevelDeg else 0f
        val (outW, outH) = CoordMapper.encodedSize(camW, camH, params.rotation ?: 0)
        val rect = CoordMapper.tapToMeteringRect(
            x, y, params.rotation ?: 0, params.mirror == true, crop, camW, camH, aw, ah,
            levelDeg = levelDeg, outW = outW, outH = outH,
        )
        regions = FocusRegions(rect, withAf, withAe)
        afCancel?.let { handler.removeCallbacks(it) }
        afCancel = null
        val continuous = withAf && afMode != "auto" && !nightExtMode
        // Ciągły AF po wyzwalaczu blokuje się od razu bez skanu – dlatego na czas tapnięcia
        // przechodzimy w AF_MODE_AUTO (wyzwalacz = pełny skan w regionie), potem wracamy.
        tapAfAuto = continuous
        if (withAf && !nightExtMode) {
            // Najpierw anulujemy poprzedni cykl, potem start w nowym regionie.
            buildRequest(CameraMetadata.CONTROL_AF_TRIGGER_CANCEL)?.let { s.capture(it) }
            buildRequest(CameraMetadata.CONTROL_AF_TRIGGER_START)?.let { s.capture(it) }
        }
        repeat()
        if (continuous) {
            val r = Runnable {
                afCancel = null
                try {
                    if (session === s) {
                        tapAfAuto = false
                        buildRequest(CameraMetadata.CONTROL_AF_TRIGGER_CANCEL)?.let { s.capture(it) }
                        repeat()
                    }
                } catch (e: Exception) {
                    AppLog.d(tag, "AF powrót do ciągłego: ${e.message}")
                }
            }
            afCancel = r
            handler.postDelayed(r, 3000)
        }
        AppLog.d(tag, "tap_focus ($x, $y) -> $rect")
        return null
    }

    /** Tryb "auto" ostrzy tylko na wyzwalacz – jednorazowy skan po (re)konfiguracji i zmianie trybu. */
    private fun triggerAutoFocus() {
        if (params.afMode != "auto" || nightExtMode) return
        val s = session ?: return
        try {
            buildRequest(CameraMetadata.CONTROL_AF_TRIGGER_START)?.let { s.capture(it) }
        } catch (e: Exception) {
            AppLog.d(tag, "Wyzwalacz AF: ${e.message}")
        }
    }

    private fun updatePreview() {
        val g = gl ?: return
        val s = previewSurface
        g.setPreview(if (previewWanted && s != null && s.isValid) s else null)
    }

    private fun setAudio(on: Boolean) {
        if (on && !audioOn) {
            audio.start()
            audioOn = true
            listener.onAudioState(true, null)
        } else if (!on && audioOn) {
            audio.stop()
            audioOn = false
            listener.onAudioState(false, null)
        }
    }

    private fun onEncoderFailure(e: Exception) {
        if (!wanted) return
        val now = System.currentTimeMillis()
        encoderErrors.addLast(now)
        while (encoderErrors.isNotEmpty() && now - encoderErrors.first() > 30_000) encoderErrors.removeFirst()
        if (encoderErrors.size >= 3) {
            encoderErrors.clear()
            teardown(keepDevice = true)
            onEncoderUnusable(e.message ?: "błąd enkodera", hdrMode)
            return
        }
        listener.onCameraError(ErrorCode.ENCODER_ERROR, "Błąd enkodera – restartuję strumień", true)
        teardown(keepDevice = true)
        scheduleRetry(500)
    }

    /** Enkoder nie działa w tej konfiguracji – próbujemy łagodniejszej. */
    private fun onEncoderUnusable(reason: String, hdr: Boolean) {
        teardown(keepDevice = true)
        val p = params
        val inf = catalog.find(p.cameraId)
        when {
            hdr -> listener.onFallback(StreamParams(hdr = false), "HDR nie działa na tym telefonie ($reason) – wyłączam HDR")
            p.codec == "h265" -> listener.onFallback(StreamParams(codec = "h264"), "Enkoder H.265 nie działa ($reason) – przełączam na H.264")
            inf != null && (p.width ?: 0) * (p.height ?: 0) > 1280 * 720 -> {
                val s = CapsUtil.largestSizeWithin(inf.caps, 1280, 720, (p.width ?: 16).toDouble() / (p.height ?: 9))
                if (s != null) {
                    val f = CapsUtil.fpsAtMost(s, p.fps ?: 30)
                    listener.onFallback(StreamParams(width = s.w, height = s.h, fps = f), "Enkoder nie obsługuje ${p.width}x${p.height} – obniżam do ${s.w}x${s.h}")
                } else {
                    failAndMaybeRetry(ErrorCode.ENCODER_ERROR, "Enkoder wideo nie działa: $reason", false)
                }
            }
            else -> failAndMaybeRetry(ErrorCode.ENCODER_ERROR, "Enkoder wideo nie działa: $reason", false)
        }
    }

    private fun onAsyncCameraFailure(f: CameraFailure) {
        if (!wanted) return
        teardown(keepDevice = false)
        failAndMaybeRetry(f.code, f.message ?: "Błąd kamery", f.recoverable)
    }

    private fun failAndMaybeRetry(code: String, message: String, recoverable: Boolean) {
        teardown(keepDevice = code != ErrorCode.CAMERA_IN_USE && code != ErrorCode.CAMERA_DISABLED)
        if (code == ErrorCode.CAMERA_IN_USE || code == ErrorCode.CAMERA_DISABLED) controller.closeDevice()
        info = null
        listener.onCameraError(code, message, recoverable)
        listener.onStreamState("paused")
        if (recoverable && wanted) scheduleRetry(3000)
    }

    private fun scheduleRetry(ms: Long) {
        retry?.let { handler.removeCallbacks(it) }
        val r = Runnable {
            retry = null
            if (wanted) configure()
        }
        retry = r
        handler.postDelayed(r, ms)
    }

    private fun cancelTimers() {
        retry?.let { handler.removeCallbacks(it) }
        retry = null
        afCancel?.let { handler.removeCallbacks(it) }
        afCancel = null
    }

    /** Poziomowanie horyzontu działa tylko w SDR (obraz przechodzi przez GL). */
    private fun updateLeveling() {
        val g = gl
        val inf = cam
        val on = params.horizonLock == true && !hdrMode && g != null && inf != null
        if (on && leveler.start()) {
            g!!.setLeveling(GlPipeline.LevelSource({ leveler.rollDeg }, inf!!.sensorOrientation, inf.front))
        } else {
            g?.setLeveling(null)
            leveler.stop()
        }
    }

    private fun teardown(keepDevice: Boolean) {
        session?.close()
        session = null
        builder = null
        targets = emptyList()
        gl?.release()
        gl = null
        leveler.stop()
        encoder?.let { framesBase.addAndGet(it.framesOut.get()) }
        encoder?.release()
        encoder = null
        tapAfAuto = false
        cam = null
        if (!keepDevice) controller.closeDevice()
    }
}
