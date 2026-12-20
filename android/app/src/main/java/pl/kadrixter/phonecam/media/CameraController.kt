package pl.kadrixter.phonecam.media

import android.annotation.SuppressLint
import android.content.Context
import android.hardware.camera2.CameraAccessException
import android.hardware.camera2.CameraCaptureSession
import android.hardware.camera2.CameraDevice
import android.hardware.camera2.CameraExtensionSession
import android.hardware.camera2.CameraManager
import android.hardware.camera2.CaptureRequest
import android.hardware.camera2.params.ExtensionSessionConfiguration
import android.hardware.camera2.params.OutputConfiguration
import android.hardware.camera2.params.SessionConfiguration
import android.os.Build
import android.os.Handler
import android.os.HandlerThread
import androidx.annotation.RequiresApi
import pl.kadrixter.phonecam.protocol.ErrorCode
import pl.kadrixter.phonecam.util.AppLog
import pl.kadrixter.phonecam.util.SafeHandler
import java.util.concurrent.CountDownLatch
import java.util.concurrent.Executor
import java.util.concurrent.TimeUnit

/** Błąd kamery z kodem protokołu (PROTOCOL.md 2.11 `camera_error`). */
class CameraFailure(val code: String, message: String, val recoverable: Boolean, cause: Throwable? = null) :
    Exception(message, cause)

/** Sesja przechwytywania – zwykła albo rozszerzenia (tryb nocny). */
sealed class ActiveSession {
    abstract fun setRepeating(req: CaptureRequest)
    abstract fun capture(req: CaptureRequest)
    abstract fun close()

    /**
     * Zamknięcie sesji jest asynchroniczne – czekamy (krótko) na onClosed, zanim wywołujący zwolni
     * powierzchnie (SurfaceTexture, wejście enkodera); inaczej część HAL-i zgłasza błąd urządzenia.
     */
    class Regular(val session: CameraCaptureSession, private val handler: Handler, private val closed: CountDownLatch) : ActiveSession() {
        override fun setRepeating(req: CaptureRequest) {
            session.setRepeatingRequest(req, null, handler)
        }
        override fun capture(req: CaptureRequest) {
            session.capture(req, null, handler)
        }
        override fun close() {
            try { session.stopRepeating() } catch (_: Exception) {}
            try { session.abortCaptures() } catch (_: Exception) {}
            try { session.close() } catch (_: Exception) {}
            try { closed.await(1000, TimeUnit.MILLISECONDS) } catch (_: InterruptedException) {}
        }
    }

    @RequiresApi(31)
    class Extension(val session: CameraExtensionSession, private val executor: Executor, private val closed: CountDownLatch) : ActiveSession() {
        private val cb = object : CameraExtensionSession.ExtensionCaptureCallback() {}
        override fun setRepeating(req: CaptureRequest) {
            session.setRepeatingRequest(req, executor, cb)
        }
        override fun capture(req: CaptureRequest) {
            // Rozszerzenia nie pozwalają na pojedyncze żądania podglądu – powtarzamy z nowymi kluczami.
            session.setRepeatingRequest(req, executor, cb)
        }
        override fun close() {
            try { session.stopRepeating() } catch (_: Exception) {}
            try { session.close() } catch (_: Exception) {}
            try { closed.await(1000, TimeUnit.MILLISECONDS) } catch (_: InterruptedException) {}
        }
    }
}

/**
 * Otwieranie kamery i tworzenie sesji Camera2. Wywołania blokujące (z timeoutem) – wołane
 * z wątku potoku; callbacki Camera2 idą na własny HandlerThread "camera".
 */
class CameraController(context: Context, private val onAsyncError: (CameraFailure) -> Unit) {
    private val tag = "Camera"
    private val manager = context.getSystemService(Context.CAMERA_SERVICE) as CameraManager
    private val thread = HandlerThread("camera").apply { start() }
    val handler = SafeHandler(thread.looper, "Camera")
    private val executor = Executor { handler.post(it) }
    @Volatile var device: CameraDevice? = null
        private set
    @Volatile private var openingLatch: CountDownLatch? = null
    @Volatile private var openError: CameraFailure? = null

    private val stateCallback = object : CameraDevice.StateCallback() {
        override fun onOpened(camera: CameraDevice) {
            device = camera
            openingLatch?.countDown()
        }

        override fun onDisconnected(camera: CameraDevice) {
            AppLog.w(tag, "Kamera ${camera.id} rozłączona (przejęta przez inną aplikację?)")
            val f = CameraFailure(ErrorCode.CAMERA_IN_USE, "Kamera została przejęta przez inną aplikację", true)
            fail(camera, f)
        }

        override fun onError(camera: CameraDevice, error: Int) {
            val f = when (error) {
                ERROR_CAMERA_IN_USE, ERROR_MAX_CAMERAS_IN_USE ->
                    CameraFailure(ErrorCode.CAMERA_IN_USE, "Kamera jest używana przez inną aplikację", true)
                ERROR_CAMERA_DISABLED ->
                    CameraFailure(ErrorCode.CAMERA_DISABLED, "Kamera jest zablokowana przez politykę urządzenia", false)
                else -> CameraFailure(ErrorCode.CAMERA_ERROR, "Błąd kamery (kod $error)", true)
            }
            AppLog.e(tag, "Kamera ${camera.id}: ${f.message}")
            fail(camera, f)
        }
    }

    private fun fail(camera: CameraDevice, f: CameraFailure) {
        try { camera.close() } catch (_: Exception) {}
        val latch = openingLatch
        if (latch != null && latch.count > 0) {
            openError = f
            latch.countDown()
        } else if (device === camera) {
            device = null
            onAsyncError(f)
        }
    }

    /** Otwiera kamerę logiczną (blokująco, max 5 s). */
    @SuppressLint("MissingPermission")
    fun open(id: String): CameraDevice {
        device?.let { if (it.id == id) return it else closeDevice() }
        val latch = CountDownLatch(1)
        openingLatch = latch
        openError = null
        try {
            manager.openCamera(id, stateCallback, handler)
        } catch (e: CameraAccessException) {
            openingLatch = null
            throw mapAccess(e)
        } catch (e: SecurityException) {
            openingLatch = null
            throw CameraFailure(ErrorCode.CAMERA_ERROR, "Brak uprawnienia do kamery", false, e)
        } catch (e: IllegalArgumentException) {
            openingLatch = null
            throw CameraFailure(ErrorCode.CAMERA_ERROR, "Nieznana kamera $id", false, e)
        }
        val ok = latch.await(5, TimeUnit.SECONDS)
        openingLatch = null
        openError?.let { throw it }
        if (!ok) throw CameraFailure(ErrorCode.CAMERA_ERROR, "Kamera nie odpowiada", true)
        return device ?: throw CameraFailure(ErrorCode.CAMERA_ERROR, "Kamera nie została otwarta", true)
    }

    private fun mapAccess(e: CameraAccessException): CameraFailure = when (e.reason) {
        CameraAccessException.CAMERA_DISABLED ->
            CameraFailure(ErrorCode.CAMERA_DISABLED, "Kamera jest zablokowana przez politykę urządzenia", false, e)
        CameraAccessException.CAMERA_IN_USE, CameraAccessException.MAX_CAMERAS_IN_USE ->
            CameraFailure(ErrorCode.CAMERA_IN_USE, "Kamera jest używana przez inną aplikację", true, e)
        CameraAccessException.CAMERA_DISCONNECTED ->
            CameraFailure(ErrorCode.CAMERA_IN_USE, "Kamera chwilowo niedostępna", true, e)
        else -> CameraFailure(ErrorCode.CAMERA_ERROR, "Błąd dostępu do kamery: ${e.message}", true, e)
    }

    /** Tworzy zwykłą sesję (blokująco). */
    fun createSession(outputs: List<OutputConfiguration>): ActiveSession {
        val dev = device ?: throw CameraFailure(ErrorCode.CAMERA_ERROR, "Kamera nie jest otwarta", true)
        val latch = CountDownLatch(1)
        val closed = CountDownLatch(1)
        var result: CameraCaptureSession? = null
        val cb = object : CameraCaptureSession.StateCallback() {
            override fun onConfigured(session: CameraCaptureSession) {
                result = session
                latch.countDown()
            }
            override fun onConfigureFailed(session: CameraCaptureSession) {
                AppLog.e(tag, "Konfiguracja sesji nieudana")
                latch.countDown()
            }
            override fun onClosed(session: CameraCaptureSession) {
                closed.countDown()
            }
        }
        try {
            if (Build.VERSION.SDK_INT >= 28) {
                dev.createCaptureSession(SessionConfiguration(SessionConfiguration.SESSION_REGULAR, outputs, executor, cb))
            } else {
                @Suppress("DEPRECATION")
                dev.createCaptureSessionByOutputConfigurations(outputs, cb, handler)
            }
        } catch (e: CameraAccessException) {
            throw mapAccess(e)
        } catch (e: Exception) {
            throw CameraFailure(ErrorCode.CAMERA_ERROR, "Nie można utworzyć sesji: ${e.message}", true, e)
        }
        if (!latch.await(5, TimeUnit.SECONDS)) throw CameraFailure(ErrorCode.CAMERA_ERROR, "Sesja kamery nie odpowiada", true)
        val s = result ?: throw CameraFailure(ErrorCode.CAMERA_ERROR, "Kamera odrzuciła konfigurację strumienia", true)
        return ActiveSession.Regular(s, handler, closed)
    }

    /** Sesja rozszerzenia (np. EXTENSION_NIGHT) z jednym wyjściem podglądu. */
    @RequiresApi(31)
    fun createExtensionSession(extension: Int, output: OutputConfiguration): ActiveSession {
        val dev = device ?: throw CameraFailure(ErrorCode.CAMERA_ERROR, "Kamera nie jest otwarta", true)
        val latch = CountDownLatch(1)
        val closed = CountDownLatch(1)
        var result: CameraExtensionSession? = null
        val cb = object : CameraExtensionSession.StateCallback() {
            override fun onConfigured(session: CameraExtensionSession) {
                result = session
                latch.countDown()
            }
            override fun onConfigureFailed(session: CameraExtensionSession) {
                AppLog.e(tag, "Konfiguracja sesji rozszerzenia nieudana")
                latch.countDown()
            }
            override fun onClosed(session: CameraExtensionSession) {
                closed.countDown()
            }
        }
        try {
            dev.createExtensionSession(ExtensionSessionConfiguration(extension, listOf(output), executor, cb))
        } catch (e: CameraAccessException) {
            throw mapAccess(e)
        } catch (e: Exception) {
            throw CameraFailure(ErrorCode.CAMERA_ERROR, "Rozszerzenie kamery niedostępne: ${e.message}", true, e)
        }
        if (!latch.await(8, TimeUnit.SECONDS)) throw CameraFailure(ErrorCode.CAMERA_ERROR, "Sesja rozszerzenia nie odpowiada", true)
        val s = result ?: throw CameraFailure(ErrorCode.CAMERA_ERROR, "Kamera odrzuciła sesję rozszerzenia", true)
        return ActiveSession.Extension(s, executor, closed)
    }

    fun closeDevice() {
        val d = device ?: return
        device = null
        try { d.close() } catch (_: Exception) {}
    }

    fun release() {
        closeDevice()
        thread.quitSafely()
    }
}
