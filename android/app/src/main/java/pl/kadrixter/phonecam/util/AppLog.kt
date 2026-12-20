package pl.kadrixter.phonecam.util

import android.content.Context
import android.util.Log
import java.io.File
import java.io.FileWriter
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.concurrent.Executors
import java.util.concurrent.TimeUnit

/**
 * Log do Logcata i do pliku `filesDir/logs/phonecam-RRRRMMDD.log`.
 * Zapis do pliku idzie na osobnym wątku, żeby nie blokować kamery ani sieci.
 * Pliki starsze niż [KEEP_DAYS] dni są usuwane przy starcie i przy zmianie dnia.
 */
object AppLog {
    private const val TAG = "PhoneCam"
    private const val KEEP_DAYS = 7
    private const val MAX_FILE_BYTES = 20L * 1024 * 1024

    @Volatile private var dir: File? = null
    private val writer = Executors.newSingleThreadExecutor { r -> Thread(r, "log-writer").apply { isDaemon = true } }
    private val dayFormat = SimpleDateFormat("yyyyMMdd", Locale.US)
    private val timeFormat = SimpleDateFormat("yyyy-MM-dd HH:mm:ss.SSS", Locale.US)
    private var currentDay: String? = null

    fun init(context: Context) {
        if (dir != null) return
        val d = File(context.filesDir, "logs")
        d.mkdirs()
        dir = d
        writer.execute { cleanup(d) }
        // Awaria aplikacji trafia do pliku logu (synchronicznie, zanim proces zginie).
        val previous = Thread.getDefaultUncaughtExceptionHandler()
        Thread.setDefaultUncaughtExceptionHandler { t, e ->
            try {
                val f = File(d, "phonecam-${dayFormat.format(Date())}.log")
                FileWriter(f, true).use { it.write("${timeFormat.format(Date())} E AWARIA na wątku ${t.name}\n${stackTrace(e)}\n") }
            } catch (_: Throwable) {
            }
            previous?.uncaughtException(t, e)
        }
    }

    fun logDir(context: Context): File = File(context.filesDir, "logs").apply { mkdirs() }

    /** Najnowszy plik logu (do udostępnienia z UI). */
    fun latestLogFile(context: Context): File? =
        logDir(context).listFiles { f -> f.name.startsWith("phonecam-") && f.name.endsWith(".log") }
            ?.maxByOrNull { it.name }

    fun d(tag: String, msg: String) = log(Log.DEBUG, tag, msg, null)
    fun i(tag: String, msg: String) = log(Log.INFO, tag, msg, null)
    fun w(tag: String, msg: String, t: Throwable? = null) = log(Log.WARN, tag, msg, t)
    fun e(tag: String, msg: String, t: Throwable? = null) = log(Log.ERROR, tag, msg, t)

    private fun log(level: Int, tag: String, msg: String, t: Throwable?) {
        val full = "$tag: $msg"
        try {
            when (level) {
                Log.DEBUG -> Log.d(TAG, full, t)
                Log.INFO -> Log.i(TAG, full, t)
                Log.WARN -> Log.w(TAG, full, t)
                else -> Log.e(TAG, full, t)
            }
        } catch (_: Throwable) {
            // Testy JVM: android.util.Log nie istnieje albo zwraca wartości domyślne.
        }
        val d = dir ?: return
        val now = System.currentTimeMillis()
        val levelChar = when (level) { Log.DEBUG -> 'D'; Log.INFO -> 'I'; Log.WARN -> 'W'; else -> 'E' }
        val trace = t?.let { "\n" + (stackTrace(it) ?: it.toString()) } ?: ""
        try {
            writer.execute { write(d, now, "$levelChar $full$trace") }
        } catch (_: Throwable) {
        }
    }

    private fun stackTrace(t: Throwable): String? = try {
        val sw = java.io.StringWriter()
        t.printStackTrace(java.io.PrintWriter(sw))
        sw.toString()
    } catch (_: Throwable) {
        null
    }

    private fun write(d: File, now: Long, line: String) {
        try {
            val date = Date(now)
            val day = dayFormat.format(date)
            if (day != currentDay) {
                currentDay = day
                cleanup(d)
            }
            val f = File(d, "phonecam-$day.log")
            if (f.length() > MAX_FILE_BYTES) return
            FileWriter(f, true).use { it.write("${timeFormat.format(date)} $line\n") }
        } catch (_: Throwable) {
        }
    }

    private fun cleanup(d: File) {
        val limit = System.currentTimeMillis() - TimeUnit.DAYS.toMillis(KEEP_DAYS.toLong())
        d.listFiles()?.forEach { f ->
            if (f.name.startsWith("phonecam-") && f.lastModified() < limit) f.delete()
        }
    }
}
