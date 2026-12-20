package pl.kadrixter.phonecam.service

import android.app.admin.DevicePolicyManager
import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.Handler
import android.os.PowerManager
import androidx.core.content.ContextCompat
import pl.kadrixter.phonecam.util.AppLog
import pl.kadrixter.phonecam.util.Prefs

/**
 * Wygaszanie ekranu po połączeniu z PC (N s, konfigurowalne; 0 = wyłączone).
 * 1) "Prawdziwe" wyłączenie: DevicePolicyManager.lockNow() (gdy użytkownik włączył
 *    administratora); przez 3 s sprawdzamy, czy enkoder dalej daje klatki – jeśli nie,
 *    budzimy ekran, zapamiętujemy, że to urządzenie tego nie znosi, i przechodzimy na fallback.
 * 2) Fallback: czarna nakładka w aktywności + minimalna jasność (rysuje UI według [AppState.screenMode]).
 * Dotknięcie ekranu w trybie nakładki pokazuje status na N s. Wszystko na wątku [handler].
 */
class ScreenOffController(
    context: Context,
    private val handler: Handler,
    private val prefs: Prefs,
    private val framesOut: () -> Long,
    private val onScreenEvent: (String) -> Unit,
) {
    private val tag = "Screen"
    private val app = context.applicationContext
    private val dpm = app.getSystemService(Context.DEVICE_POLICY_SERVICE) as DevicePolicyManager
    private val pm = app.getSystemService(Context.POWER_SERVICE) as PowerManager
    private var active = false
    private var seconds = 5
    private val darkTask = Runnable { goDark() }
    private var verifyTask: Runnable? = null

    private val screenReceiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, intent: Intent) {
            handler.post {
                when (intent.action) {
                    Intent.ACTION_SCREEN_ON -> if (AppState.screenMode.value == ScreenMode.OFF) {
                        setMode(ScreenMode.NORMAL, "on")
                    }
                    Intent.ACTION_SCREEN_OFF -> if (active && AppState.screenMode.value != ScreenMode.OFF) {
                        // Użytkownik sam wyłączył ekran przyciskiem.
                        handler.removeCallbacks(darkTask)
                        setMode(ScreenMode.OFF, "off")
                    }
                }
            }
        }
    }

    init {
        val f = IntentFilter().apply {
            addAction(Intent.ACTION_SCREEN_ON)
            addAction(Intent.ACTION_SCREEN_OFF)
        }
        ContextCompat.registerReceiver(app, screenReceiver, f, ContextCompat.RECEIVER_NOT_EXPORTED)
    }

    fun release() {
        stop()
        try { app.unregisterReceiver(screenReceiver) } catch (_: Exception) {}
    }

    /** Strumień ruszył po połączeniu – odliczamy do wygaszenia. */
    fun onStreamingStarted(screenOffS: Int) {
        active = true
        seconds = screenOffS
        arm()
    }

    fun onSecondsChanged(screenOffS: Int) {
        seconds = screenOffS
        if (!active) return
        if (seconds <= 0) {
            handler.removeCallbacks(darkTask)
            if (AppState.screenMode.value == ScreenMode.BLACKOUT || AppState.screenMode.value == ScreenMode.WOKEN) {
                setMode(ScreenMode.NORMAL, "on")
            }
        } else if (AppState.screenMode.value == ScreenMode.NORMAL) {
            arm()
        }
    }

    /** Koniec sesji – ekran wraca do normy. */
    fun stop() {
        active = false
        handler.removeCallbacks(darkTask)
        verifyTask?.let { handler.removeCallbacks(it) }
        verifyTask = null
        if (AppState.screenMode.value != ScreenMode.NORMAL) setMode(ScreenMode.NORMAL, null)
    }

    /** Dotknięcie ekranu przez użytkownika (z aktywności). */
    fun onUserInteraction() {
        if (!active) return
        when (AppState.screenMode.value) {
            ScreenMode.BLACKOUT -> {
                setMode(ScreenMode.WOKEN, "on")
                arm()
            }
            ScreenMode.WOKEN, ScreenMode.NORMAL -> arm()
            ScreenMode.OFF -> {}
        }
    }

    /** Aktywność wróciła na pierwszy plan – ponownie odliczamy. */
    fun onActivityVisible(visible: Boolean) {
        if (!active) return
        if (visible) {
            val m = AppState.screenMode.value
            if (m == ScreenMode.OFF || m == ScreenMode.BLACKOUT) setMode(ScreenMode.WOKEN, "on")
            arm()
        } else if (AppState.screenMode.value == ScreenMode.BLACKOUT || AppState.screenMode.value == ScreenMode.WOKEN) {
            AppState.screenMode.value = ScreenMode.NORMAL
        }
    }

    private fun arm() {
        handler.removeCallbacks(darkTask)
        if (active && seconds > 0) handler.postDelayed(darkTask, seconds * 1000L)
    }

    private fun goDark() {
        if (!active || seconds <= 0) return
        val adminOk = prefs.adminScreenOff && AdminReceiver.isActive(app) && !prefs.lockNowBreaksCamera
        if (adminOk && pm.isInteractive) {
            trueOff()
            return
        }
        if (!AppState.activityVisible.value) {
            // Nie uruchamiamy aktywności z tła – wygaszenie pominięte do jej powrotu.
            AppLog.d(tag, "Aktywność w tle – pomijam wygaszanie")
            return
        }
        setMode(ScreenMode.BLACKOUT, "blackout")
    }

    private fun trueOff() {
        val before = framesOut()
        try {
            dpm.lockNow()
        } catch (e: SecurityException) {
            AppLog.w(tag, "lockNow odrzucone: ${e.message} – używam nakładki")
            if (AppState.activityVisible.value) setMode(ScreenMode.BLACKOUT, "blackout")
            return
        }
        AppLog.i(tag, "Ekran wyłączony (lockNow) – sprawdzam, czy kamera dalej działa")
        setMode(ScreenMode.OFF, "off")
        val r = Runnable {
            verifyTask = null
            val produced = framesOut() - before
            if (produced >= MIN_FRAMES_AFTER_LOCK) {
                AppLog.i(tag, "Po wyłączeniu ekranu strumień działa ($produced klatek w 3 s)")
                return@Runnable
            }
            AppLog.w(tag, "Po wyłączeniu ekranu kamera przestała działać ($produced klatek) – przechodzę na czarną nakładkę")
            prefs.lockNowBreaksCamera = true
            wakeScreen()
            AppState.message("Ten telefon zatrzymuje kamerę przy wyłączonym ekranie – używam czarnej nakładki")
            handler.postDelayed({ if (active && AppState.activityVisible.value) setMode(ScreenMode.BLACKOUT, "blackout") }, 1500)
        }
        verifyTask = r
        handler.postDelayed(r, 3000)
    }

    @Suppress("DEPRECATION")
    private fun wakeScreen() {
        try {
            val wl = pm.newWakeLock(
                PowerManager.SCREEN_BRIGHT_WAKE_LOCK or PowerManager.ACQUIRE_CAUSES_WAKEUP or PowerManager.ON_AFTER_RELEASE,
                "phonecam:wake",
            )
            wl.acquire(3000)
        } catch (e: Exception) {
            AppLog.w(tag, "Nie mogę wybudzić ekranu: ${e.message}")
        }
    }

    private fun setMode(m: ScreenMode, event: String?) {
        if (AppState.screenMode.value == m) return
        AppState.screenMode.value = m
        if (event != null) onScreenEvent(event)
    }

    companion object {
        const val MIN_FRAMES_AFTER_LOCK = 5L
    }
}
