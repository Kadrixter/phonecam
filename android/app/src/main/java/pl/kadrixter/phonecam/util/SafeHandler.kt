package pl.kadrixter.phonecam.util

import android.os.Handler
import android.os.Looper
import android.os.Message
import kotlinx.coroutines.CoroutineExceptionHandler

/**
 * Handler, który łapie wyjątki z obsługiwanych wiadomości i zadań – błąd w jednym callbacku
 * (kamera, enkoder, GL, logika usługi) nie może wywalić całej aplikacji.
 */
class SafeHandler(looper: Looper, private val tag: String) : Handler(looper) {
    override fun dispatchMessage(msg: Message) {
        try {
            super.dispatchMessage(msg)
        } catch (t: Throwable) {
            AppLog.e(tag, "Nieobsłużony wyjątek na wątku ${Thread.currentThread().name}", t)
        }
    }
}

/** Obsługa wyjątków w korutynach (log zamiast awarii). */
fun loggingExceptionHandler(tag: String) = CoroutineExceptionHandler { _, t ->
    AppLog.e(tag, "Nieobsłużony wyjątek w korutynie", t)
}
