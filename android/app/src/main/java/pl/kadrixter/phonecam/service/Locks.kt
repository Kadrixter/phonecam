package pl.kadrixter.phonecam.service

import android.content.Context
import android.net.wifi.WifiManager
import android.os.Build
import android.os.PowerManager
import pl.kadrixter.phonecam.util.AppLog

/**
 * Blokady na czas sesji: partial wake lock (CPU nie zasypia przy wygaszonym ekranie) i
 * WifiLock niskich opóźnień (Wi-Fi nie przechodzi w tryb oszczędzania).
 */
class Locks(context: Context) {
    private val app = context.applicationContext
    private var wake: PowerManager.WakeLock? = null
    private var wifi: WifiManager.WifiLock? = null

    @Synchronized
    fun acquire() {
        try {
            if (wake?.isHeld != true) {
                val pm = app.getSystemService(Context.POWER_SERVICE) as PowerManager
                wake = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "phonecam:stream").apply {
                    setReferenceCounted(false)
                    acquire(12 * 60 * 60 * 1000L)
                }
            }
            if (wifi == null) {
                val wm = app.getSystemService(Context.WIFI_SERVICE) as? WifiManager
                @Suppress("DEPRECATION")
                val mode = if (Build.VERSION.SDK_INT >= 29) WifiManager.WIFI_MODE_FULL_LOW_LATENCY else WifiManager.WIFI_MODE_FULL_HIGH_PERF
                wifi = wm?.createWifiLock(mode, "phonecam:stream")?.apply {
                    setReferenceCounted(false)
                    acquire()
                }
            }
            AppLog.d("Locks", "Wake lock i Wi-Fi lock założone")
        } catch (e: Exception) {
            AppLog.w("Locks", "Nie mogę założyć blokad: ${e.message}")
        }
    }

    @Synchronized
    fun release() {
        try { wake?.takeIf { it.isHeld }?.release() } catch (_: Exception) {}
        try { wifi?.takeIf { it.isHeld }?.release() } catch (_: Exception) {}
        wake = null
        wifi = null
    }
}
