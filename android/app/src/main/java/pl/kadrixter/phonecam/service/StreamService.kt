package pl.kadrixter.phonecam.service

import android.Manifest
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.app.PendingIntent
import android.app.Service
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.content.pm.ServiceInfo
import android.os.Build
import android.os.IBinder
import androidx.core.app.NotificationCompat
import androidx.core.app.ServiceCompat
import androidx.core.content.ContextCompat
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import pl.kadrixter.phonecam.R
import pl.kadrixter.phonecam.ui.MainActivity
import pl.kadrixter.phonecam.util.AppLog
import pl.kadrixter.phonecam.util.loggingExceptionHandler
import kotlin.concurrent.thread

/**
 * Foreground Service (typ camera + microphone, gdy jest zgoda) – trzyma serwery, discovery i
 * potok kamery przy życiu po wygaszeniu ekranu. Startowany wyłącznie przyciskiem w UI
 * (Android 14+ wymaga, by usługę z typem camera uruchamiać z pierwszego planu).
 */
class StreamService : Service() {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main + loggingExceptionHandler("Service"))
    @Volatile private var core: StreamCore? = null

    override fun onBind(intent: Intent?): IBinder? = null

    override fun onCreate() {
        super.onCreate()
        AppLog.init(this)
        createChannel()
    }

    override fun onStartCommand(intent: Intent?, flags: Int, startId: Int): Int {
        if (intent?.action == ACTION_STOP) {
            AppLog.i(TAG, "Zatrzymanie z powiadomienia/UI")
            shutdown("user_stop")
            return START_NOT_STICKY
        }
        if (core != null) return START_NOT_STICKY
        if (!goForeground()) {
            stopSelf()
            return START_NOT_STICKY
        }
        AppState.status.value = ServiceStatus.STARTING
        AppState.startError.value = null
        val c = StreamCore(this)
        core = c
        thread(name = "service-start") {
            try {
                c.start()
                // Stop w trakcie startu: core już wyzerowany – nie publikujemy martwej instancji.
                if (core === c) {
                    AppState.core = c
                    AppState.status.value = ServiceStatus.RUNNING
                    AppLog.i(TAG, "Usługa uruchomiona")
                }
            } catch (e: Throwable) {
                AppLog.e(TAG, "Start usługi nieudany", e)
                AppState.startError.value = "Nie udało się uruchomić usługi: ${e.message ?: e.javaClass.simpleName}"
                scope.launch { if (core === c) shutdown("shutdown") }
            }
        }
        // Zgoda na mikrofon udzielona po starcie usługi: typ FGS "microphone" można dodać tylko,
        // gdy aplikacja jest na pierwszym planie – robimy to przy najbliższym pokazaniu UI.
        scope.launch {
            AppState.activityVisible.collect { visible -> if (visible) upgradeMicrophone() }
        }
        scope.launch {
            combine(AppState.connection, AppState.stream, AppState.thermal) { conn, st, th -> Triple(conn, st, th) }
                .collect { (conn, st, th) -> updateNotification(conn, st, th) }
        }
        return START_NOT_STICKY
    }

    private fun goForeground(): Boolean {
        val camOk = ContextCompat.checkSelfPermission(this, Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED
        if (!camOk) {
            AppState.startError.value = "Brak zgody na kamerę"
            return false
        }
        val micOk = ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED
        val type = if (Build.VERSION.SDK_INT >= 30) {
            ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA or (if (micOk) ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE else 0)
        } else {
            0
        }
        return try {
            ServiceCompat.startForeground(this, NOTIFICATION_ID, buildNotification("Czekam na połączenie z PC", null), type)
            AppState.micForeground.value = micOk
            true
        } catch (e: Exception) {
            AppLog.e(TAG, "startForeground nieudane", e)
            AppState.startError.value = "System nie pozwolił uruchomić usługi kamery: ${e.message}"
            false
        }
    }

    private fun upgradeMicrophone() {
        if (core == null || AppState.micForeground.value || Build.VERSION.SDK_INT < 30) return
        if (ContextCompat.checkSelfPermission(this, Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) return
        try {
            ServiceCompat.startForeground(
                this, NOTIFICATION_ID, buildNotification("Czekam na połączenie z PC", null),
                ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA or ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE,
            )
            AppState.micForeground.value = true
            AppLog.i(TAG, "Usługa ma teraz dostęp do mikrofonu")
            AppState.core?.onCapabilitiesChanged()
        } catch (e: Exception) {
            AppLog.w(TAG, "Nie udało się dodać mikrofonu do usługi: ${e.message}")
        }
    }

    private fun shutdown(reason: String) {
        val c = core
        core = null
        AppState.core = null
        if (c != null) {
            // Zatrzymanie może chwilę trwać (kamera, gniazda) – poza wątkiem głównym.
            thread(name = "service-stop") {
                try {
                    c.stop(reason)
                } catch (e: Throwable) {
                    AppLog.e(TAG, "Błąd przy zatrzymywaniu", e)
                }
            }
        }
        AppState.status.value = ServiceStatus.STOPPED
        AppState.micForeground.value = false
        ServiceCompat.stopForeground(this, ServiceCompat.STOP_FOREGROUND_REMOVE)
        stopSelf()
    }

    override fun onDestroy() {
        if (core != null) shutdown("shutdown")
        scope.cancel()
        super.onDestroy()
    }

    override fun onTimeout(startId: Int, fgsType: Int) {
        // Android 15+: limit czasu dla niektórych typów FGS – kamera go nie ma, ale zabezpieczamy się.
        AppLog.w(TAG, "System zgłosił limit czasu usługi ($fgsType)")
        shutdown("shutdown")
    }

    private fun createChannel() {
        val nm = getSystemService(NotificationManager::class.java)
        val ch = NotificationChannel(CHANNEL_ID, "Strumieniowanie", NotificationManager.IMPORTANCE_LOW).apply {
            description = "Stan połączenia PhoneCam z komputerem"
            setShowBadge(false)
        }
        nm.createNotificationChannel(ch)
    }

    private fun buildNotification(text: String, sub: String?): Notification {
        val open = PendingIntent.getActivity(
            this, 0, Intent(this, MainActivity::class.java).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        val stop = PendingIntent.getService(
            this, 1, Intent(this, StreamService::class.java).setAction(ACTION_STOP),
            PendingIntent.FLAG_IMMUTABLE or PendingIntent.FLAG_UPDATE_CURRENT,
        )
        return NotificationCompat.Builder(this, CHANNEL_ID)
            .setSmallIcon(R.drawable.ic_stat_cam)
            .setContentTitle("PhoneCam")
            .setContentText(text)
            .setSubText(sub)
            .setOngoing(true)
            .setOnlyAlertOnce(true)
            .setContentIntent(open)
            .setCategory(NotificationCompat.CATEGORY_SERVICE)
            .setForegroundServiceBehavior(NotificationCompat.FOREGROUND_SERVICE_IMMEDIATE)
            .addAction(0, "Zatrzymaj", stop)
            .build()
    }

    private fun updateNotification(conn: ConnectionUi?, st: StreamUi, th: ThermalUi) {
        if (core == null) return
        val text = when {
            conn == null -> "Czekam na połączenie z PC"
            st.state == "streaming" -> "Nadaję do ${conn.pcName} (${conn.transport})"
            else -> "Połączono z ${conn.pcName} (${conn.transport})"
        }
        val sub = if (th.reduced) "Ograniczenia termiczne" else st.description
        try {
            getSystemService(NotificationManager::class.java).notify(NOTIFICATION_ID, buildNotification(text, sub))
        } catch (e: SecurityException) {
            AppLog.d(TAG, "Brak zgody na powiadomienia: ${e.message}")
        }
    }

    companion object {
        private const val TAG = "Service"
        const val CHANNEL_ID = "stream"
        const val NOTIFICATION_ID = 1
        const val ACTION_STOP = "pl.kadrixter.phonecam.STOP"

        fun start(context: Context) {
            // Bez zgody na kamerę usługa nie mogłaby wejść na pierwszy plan (a wtedy system
            // zabija aplikację za brak startForeground) – więc w ogóle jej nie startujemy.
            if (ContextCompat.checkSelfPermission(context, Manifest.permission.CAMERA) != PackageManager.PERMISSION_GRANTED) {
                AppState.startError.value = "Brak zgody na kamerę"
                return
            }
            ContextCompat.startForegroundService(context, Intent(context, StreamService::class.java))
        }

        fun stop(context: Context) {
            context.startService(Intent(context, StreamService::class.java).setAction(ACTION_STOP))
        }
    }
}
