package pl.kadrixter.phonecam.service

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.IntentFilter
import android.os.BatteryManager
import android.os.Build
import android.os.PowerManager
import androidx.core.content.ContextCompat
import pl.kadrixter.phonecam.util.AppLog
import java.util.concurrent.Executor

/**
 * Źródło danych o temperaturze i baterii: PowerManager.getCurrentThermalStatus() +
 * addThermalStatusListener (API 29+) oraz ACTION_BATTERY_CHANGED (poziom, ładowanie, temperatura).
 */
class ThermalMonitor(
    context: Context,
    private val executor: Executor,
    private val onUpdate: () -> Unit,
) {
    private val app = context.applicationContext
    private val pm = app.getSystemService(Context.POWER_SERVICE) as PowerManager
    @Volatile var status: ThermalStatus = ThermalStatus.NONE
        private set
    @Volatile var battery: BatteryUi? = null
        private set
    private var thermalListener: PowerManager.OnThermalStatusChangedListener? = null

    private val batteryReceiver = object : BroadcastReceiver() {
        override fun onReceive(c: Context, intent: Intent) {
            parseBattery(intent)
            executor.execute(onUpdate)
        }
    }

    fun start() {
        if (Build.VERSION.SDK_INT >= 29) {
            try {
                status = ThermalStatus.fromPowerManager(pm.currentThermalStatus)
                val l = PowerManager.OnThermalStatusChangedListener { s ->
                    status = ThermalStatus.fromPowerManager(s)
                    AppLog.i("Thermal", "Status termiczny: ${status.wire}")
                    onUpdate()
                }
                pm.addThermalStatusListener(executor, l)
                thermalListener = l
            } catch (e: Exception) {
                AppLog.w("Thermal", "Brak statusu termicznego: ${e.message}")
            }
        }
        val sticky = ContextCompat.registerReceiver(
            app, batteryReceiver, IntentFilter(Intent.ACTION_BATTERY_CHANGED), ContextCompat.RECEIVER_NOT_EXPORTED,
        )
        sticky?.let { parseBattery(it) }
    }

    fun stop() {
        if (Build.VERSION.SDK_INT >= 29) {
            thermalListener?.let { try { pm.removeThermalStatusListener(it) } catch (_: Exception) {} }
        }
        thermalListener = null
        try { app.unregisterReceiver(batteryReceiver) } catch (_: Exception) {}
    }

    private fun parseBattery(i: Intent) {
        val level = i.getIntExtra(BatteryManager.EXTRA_LEVEL, -1)
        val scale = i.getIntExtra(BatteryManager.EXTRA_SCALE, 100).coerceAtLeast(1)
        val plugged = i.getIntExtra(BatteryManager.EXTRA_PLUGGED, 0) != 0
        val st = i.getIntExtra(BatteryManager.EXTRA_STATUS, -1)
        val charging = plugged || st == BatteryManager.BATTERY_STATUS_CHARGING || st == BatteryManager.BATTERY_STATUS_FULL
        val t = i.getIntExtra(BatteryManager.EXTRA_TEMPERATURE, Int.MIN_VALUE)
        val temp = if (t == Int.MIN_VALUE) null else t / 10f
        if (level >= 0) battery = BatteryUi(level * 100 / scale, charging, temp)
    }
}
