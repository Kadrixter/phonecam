package pl.kadrixter.phonecam.media

import android.graphics.SurfaceTexture
import android.opengl.EGLSurface
import android.opengl.GLES20
import android.os.Handler
import android.os.HandlerThread
import android.os.SystemClock
import android.view.Surface
import pl.kadrixter.phonecam.util.AppLog
import pl.kadrixter.phonecam.util.SafeHandler
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit

/**
 * Potok GL dla SDR: Camera -> SurfaceTexture (OES) -> EGL (recordable) -> Surface enkodera,
 * z obrotem i lustrem; opcjonalnie ta sama tekstura na podgląd (SurfaceView) z wpasowaniem.
 * Znacznik czasu klatki = timestamp kamery (eglPresentationTimeANDROID).
 * W HDR [encoderSurface] = null – potok służy wtedy tylko do podglądu (dodatkowe wyjście kamery).
 */
class GlPipeline(
    private val camW: Int,
    private val camH: Int,
    encoderSurface: Surface?,
    private val encW: Int,
    private val encH: Int,
    rotation: Int,
    mirror: Boolean,
) {
    /** Dane do poziomowania horyzontu: bieżący przechył telefonu + geometria kamery. */
    class LevelSource(val roll: () -> Float?, val sensorOrientation: Int, val front: Boolean)

    private val tag = "GL"
    private val thread = HandlerThread("gl").apply { start() }
    private val handler = SafeHandler(thread.looper, "GL")
    private lateinit var egl: EglCore
    private lateinit var drawer: OesDrawer
    private lateinit var texture: SurfaceTexture
    private lateinit var encEgl: EGLSurface
    private var previewEgl: EGLSurface? = null
    private var previewSurface: Surface? = null
    private var lastPreviewMs = 0L
    @Volatile private var released = false
    private val hasEncoder = encoderSurface != null
    lateinit var cameraSurface: Surface
        private set
    @Volatile var framesRendered = 0L
        private set

    // Stan transformacji – tylko wątek GL.
    private var curRotation = rotation
    private var curMirror = mirror
    private var level: LevelSource? = null
    private var levelDeg = 0f
    private var levelInit = false
    private var lastLevelNs = 0L

    /** Aktualny kąt poziomowania (stopnie) – do przeliczania tap-to-focus. */
    @Volatile var appliedLevelDeg = 0f
        private set

    init {
        var error: Throwable? = null
        val latch = CountDownLatch(1)
        handler.post {
            try {
                egl = EglCore()
                encEgl = if (encoderSurface != null) egl.createWindowSurface(encoderSurface) else egl.createPbuffer()
                egl.makeCurrent(encEgl)
                drawer = OesDrawer()
                drawer.setTransform(rotation, mirror)
                texture = SurfaceTexture(drawer.textureId)
                texture.setDefaultBufferSize(camW, camH)
                texture.setOnFrameAvailableListener({ onFrame() }, handler)
                cameraSurface = Surface(texture)
            } catch (t: Throwable) {
                error = t
            } finally {
                latch.countDown()
            }
        }
        if (!latch.await(5, TimeUnit.SECONDS)) error = IllegalStateException("Inicjalizacja GL nie odpowiada")
        error?.let {
            thread.quitSafely()
            throw IllegalStateException("Nie udało się uruchomić potoku GL: ${it.message}", it)
        }
    }

    /** Ustawia (albo zdejmuje) powierzchnię podglądu. Synchroniczne – bezpieczne w surfaceDestroyed. */
    fun setPreview(surface: Surface?) {
        if (released) return
        runSync {
            if (surface === previewSurface) return@runSync
            previewEgl?.let {
                egl.makeCurrent(encEgl)
                egl.releaseSurface(it)
            }
            previewEgl = null
            previewSurface = null
            if (surface != null && surface.isValid) {
                try {
                    val s = egl.createWindowSurface(surface)
                    egl.makeCurrent(s)
                    egl.setSwapInterval(0) // podgląd nie może spowalniać enkodera
                    egl.makeCurrent(encEgl)
                    previewEgl = s
                    previewSurface = surface
                } catch (e: Exception) {
                    AppLog.w(tag, "Nie mogę podpiąć podglądu: ${e.message}")
                    egl.makeCurrent(encEgl)
                }
            }
        }
    }

    /** Zmiana obrotu/lustra bez zmiany wymiarów (0<->180, lustro). */
    fun setTransform(rotation: Int, mirror: Boolean) {
        if (released) return
        handler.post {
            if (released) return@post
            curRotation = rotation
            curMirror = mirror
            levelInit = false
            applyTransform()
        }
    }

    /** Włącza (źródło != null) albo wyłącza poziomowanie horyzontu. */
    fun setLeveling(source: LevelSource?) {
        if (released) return
        handler.post {
            if (released) return@post
            level = source
            levelInit = false
            levelDeg = 0f
            applyTransform()
        }
    }

    /** Wygładza kąt poziomowania (bez skoków przy drganiach ręki) i aktualizuje współrzędne tekstury. */
    private fun updateLevel() {
        val src = level ?: return
        val roll = src.roll() ?: return
        val target = CoordMapper.levelAngle(roll, src.sensorOrientation, src.front, curRotation)
        val now = SystemClock.elapsedRealtimeNanos()
        if (!levelInit) {
            levelDeg = target
            levelInit = true
        } else {
            val diff = CoordMapper.normalize180(target - levelDeg)
            if (kotlin.math.abs(diff) < LEVEL_DEADBAND_DEG) {
                lastLevelNs = now
                return
            }
            val dt = ((now - lastLevelNs) / 1e9f).coerceIn(0f, 0.25f)
            levelDeg = CoordMapper.normalize180(levelDeg + diff * (dt / LEVEL_TAU_S).coerceAtMost(1f))
        }
        lastLevelNs = now
        applyTransform()
    }

    private fun applyTransform() {
        val deg = if (level != null) levelDeg else 0f
        drawer.setTransform(curRotation, curMirror, deg, encW, encH)
        appliedLevelDeg = deg
    }

    private fun onFrame() {
        if (released) return
        try {
            texture.updateTexImage()
            val ts = texture.timestamp
            if (ts == 0L) return
            updateLevel()
            if (hasEncoder) {
                egl.makeCurrent(encEgl)
                drawer.draw(0, 0, encW, encH)
                egl.setPresentationTime(encEgl, ts)
                egl.swap(encEgl)
            }
            framesRendered++
            val p = previewEgl
            val now = SystemClock.uptimeMillis()
            if (p != null && now - lastPreviewMs >= PREVIEW_INTERVAL_MS) {
                lastPreviewMs = now
                drawPreview(p)
            }
        } catch (e: Exception) {
            AppLog.w(tag, "Błąd renderowania klatki: ${e.message}")
        }
    }

    private fun drawPreview(p: EGLSurface) {
        try {
            egl.makeCurrent(p)
            val (vw, vh) = egl.querySize(p)
            GLES20.glClearColor(0f, 0f, 0f, 1f)
            GLES20.glClear(GLES20.GL_COLOR_BUFFER_BIT)
            if (vw > 0 && vh > 0) {
                // Wpasowanie z zachowaniem proporcji (czarne pasy).
                val scale = minOf(vw.toFloat() / encW, vh.toFloat() / encH)
                val w = (encW * scale).toInt()
                val h = (encH * scale).toInt()
                drawer.draw((vw - w) / 2, (vh - h) / 2, w, h)
            }
            if (!egl.swap(p)) {
                AppLog.d(tag, "Podgląd: swap nieudany – odpinam")
                egl.makeCurrent(encEgl)
                egl.releaseSurface(p)
                previewEgl = null
                previewSurface = null
            }
        } catch (e: Exception) {
            AppLog.w(tag, "Podgląd: ${e.message}")
            previewEgl = null
            previewSurface = null
        } finally {
            try { egl.makeCurrent(encEgl) } catch (_: Exception) {}
        }
    }

    fun release() {
        if (released) return
        released = true
        runSync {
            try {
                texture.setOnFrameAvailableListener(null)
                previewEgl?.let { egl.releaseSurface(it) }
                previewEgl = null
                drawer.release()
                egl.releaseSurface(encEgl)
                cameraSurface.release()
                texture.release()
                egl.release()
            } catch (e: Exception) {
                AppLog.w(tag, "Zwalnianie GL: ${e.message}")
            }
        }
        thread.quitSafely()
    }

    private fun runSync(block: () -> Unit) {
        if (Thread.currentThread() === thread) {
            block()
            return
        }
        val latch = CountDownLatch(1)
        val posted = handler.post {
            try {
                block()
            } catch (e: Exception) {
                AppLog.w(tag, "GL: ${e.message}")
            } finally {
                latch.countDown()
            }
        }
        if (posted) latch.await(2, TimeUnit.SECONDS)
    }

    companion object {
        /** Podgląd maks. ~30 kl./s – oszczędza baterię przy 60 FPS strumienia. */
        const val PREVIEW_INTERVAL_MS = 30L
        /** Stała czasowa wygładzania kąta poziomowania. */
        const val LEVEL_TAU_S = 0.08f
        /** Zmiany kąta mniejsze niż to są ignorowane (mikrodrgania czujnika). */
        const val LEVEL_DEADBAND_DEG = 0.15f
    }
}
