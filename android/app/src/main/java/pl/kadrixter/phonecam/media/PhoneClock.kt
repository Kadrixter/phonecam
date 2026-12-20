package pl.kadrixter.phonecam.media

import android.os.SystemClock
import pl.kadrixter.phonecam.util.AppLog
import kotlin.math.abs

/**
 * Zegar telefonu zgodny z timestampami klatek (PROTOCOL.md 3.3): elapsedRealtimeNanos albo
 * System.nanoTime. Wstępnie wg SENSOR_INFO_TIMESTAMP_SOURCE, ale framework potrafi przeliczać
 * znaczniki dla wyjść enkodera/SurfaceTexture na MONOTONIC – dlatego po pierwszej klatce
 * każdego enkodera [calibrate] wybiera zegar bliższy faktycznemu timestampowi.
 * Pong, HEARTBEAT i audio używają tego samego zegara.
 */
object PhoneClock {
    @Volatile var realtime: Boolean = true

    fun nowUs(): Long = if (realtime) SystemClock.elapsedRealtimeNanos() / 1000 else System.nanoTime() / 1000

    /** [frameUs] – timestamp świeżej klatki (µs). Zwraca true, jeśli zmieniono zegar. */
    fun calibrate(frameUs: Long): Boolean {
        val rt = SystemClock.elapsedRealtimeNanos() / 1000
        val mono = System.nanoTime() / 1000
        // Gdy telefon nie spał od uruchomienia, oba zegary są prawie równe – nic do rozstrzygania.
        if (abs(rt - mono) < 50_000) return false
        val useRt = abs(frameUs - rt) < abs(frameUs - mono)
        if (useRt == realtime) return false
        realtime = useRt
        AppLog.i("Clock", "Timestampy klatek w zegarze ${if (useRt) "elapsedRealtime" else "monotonicznym"} – przełączam")
        return true
    }
}
