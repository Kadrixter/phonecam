package pl.kadrixter.phonecam.media

import android.content.Context
import android.hardware.Sensor
import android.hardware.SensorEvent
import android.hardware.SensorEventListener
import android.hardware.SensorManager
import android.os.Handler
import android.os.HandlerThread
import pl.kadrixter.phonecam.util.AppLog

/**
 * Źródło przechyłu telefonu do poziomowania horyzontu. Czyta TYPE_GRAVITY (fuzja akcelerometru
 * z żyroskopem – stabilna i bez opóźnienia filtra), a gdy go nie ma, akcelerometr z filtrem
 * dolnoprzepustowym. Zdarzenia idą na własny wątek, wynik jest czytany z wątku GL.
 */
class HorizonLeveler(context: Context) : SensorEventListener {
    private val tag = "Horizon"
    private val sm = context.getSystemService(SensorManager::class.java)
    private val sensor: Sensor? = pickSensor(sm)
    private val lowPass = sensor?.type == Sensor.TYPE_ACCELEROMETER
    private val g = FloatArray(3)
    private var hasSample = false
    private var thread: HandlerThread? = null

    /** Ostatni wiarygodny przechył (stopnie), null = jeszcze brak odczytu. */
    @Volatile var rollDeg: Float? = null
        private set

    val available get() = sensor != null

    @Synchronized
    fun start(): Boolean {
        val s = sensor ?: return false
        if (thread != null) return true
        hasSample = false
        rollDeg = null
        val t = HandlerThread("horizon").apply { start() }
        thread = t
        val ok = sm?.registerListener(this, s, SensorManager.SENSOR_DELAY_GAME, Handler(t.looper)) == true
        if (!ok) {
            AppLog.w(tag, "Nie udało się włączyć czujnika ${s.name}")
            t.quitSafely()
            thread = null
            return false
        }
        AppLog.i(tag, "Poziomowanie: czujnik ${s.name} (${if (lowPass) "akcelerometr" else "grawitacja"})")
        return true
    }

    @Synchronized
    fun stop() {
        val t = thread ?: return
        sm?.unregisterListener(this)
        t.quitSafely()
        thread = null
        rollDeg = null
    }

    override fun onSensorChanged(e: SensorEvent) {
        if (lowPass && hasSample) {
            for (i in 0..2) g[i] += ACCEL_ALPHA * (e.values[i] - g[i])
        } else {
            for (i in 0..2) g[i] = e.values[i]
            hasSample = true
        }
        // Gdy telefon leży płasko, zostaje ostatni kąt (nie skacze przypadkowo).
        CoordMapper.deviceRoll(g[0], g[1])?.let { rollDeg = it }
    }

    override fun onAccuracyChanged(sensor: Sensor?, accuracy: Int) = Unit

    companion object {
        private const val ACCEL_ALPHA = 0.15f

        private fun pickSensor(sm: SensorManager?): Sensor? =
            sm?.getDefaultSensor(Sensor.TYPE_GRAVITY) ?: sm?.getDefaultSensor(Sensor.TYPE_ACCELEROMETER)

        fun isAvailable(context: Context): Boolean = pickSensor(context.getSystemService(SensorManager::class.java)) != null
    }
}
