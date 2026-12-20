package pl.kadrixter.phonecam.service

import android.view.Surface
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import pl.kadrixter.phonecam.net.LocalAddress
import pl.kadrixter.phonecam.protocol.StreamParams

/** Stan usługi: zatrzymana / uruchamia się / działa. */
enum class ServiceStatus { STOPPED, STARTING, RUNNING }

/** Tryb ekranu telefonu podczas strumieniowania (PROTOCOL.md 2.11 `screen`). */
enum class ScreenMode { NORMAL, BLACKOUT, WOKEN, OFF }

data class ConnectionUi(val pcName: String, val transport: String, val auth: String, val since: Long)

data class StreamUi(val state: String = "stopped", val description: String? = null, val error: String? = null)

data class ThermalUi(
    val status: String = "none",
    val batteryTempC: Float? = null,
    val reduced: Boolean = false,
    val message: String? = null,
)

data class BatteryUi(val level: Int, val charging: Boolean, val tempC: Float?)

/**
 * Wspólny stan aplikacji (usługa <-> UI, ten sam proces). Usługa pisze, UI obserwuje;
 * UI zgłasza widoczność aktywności, powierzchnię podglądu i dotknięcia ekranu.
 */
object AppState {
    val status = MutableStateFlow(ServiceStatus.STOPPED)
    val connection = MutableStateFlow<ConnectionUi?>(null)
    val pin = MutableStateFlow("")
    val pinLocked = MutableStateFlow(false)
    /** Nazwa PC, który właśnie prosi o parowanie (null = brak prośby). */
    val pairingRequest = MutableStateFlow<String?>(null)
    val addresses = MutableStateFlow<List<LocalAddress>>(emptyList())
    val stream = MutableStateFlow(StreamUi())
    val thermal = MutableStateFlow(ThermalUi())
    val battery = MutableStateFlow<BatteryUi?>(null)
    val screenMode = MutableStateFlow(ScreenMode.NORMAL)
    /** Parametry efektywne (te, które faktycznie lecą). */
    val params = MutableStateFlow(StreamParams.DEFAULT)
    /** Parametry ustawione przez użytkownika (PC albo telefon). */
    val userParams = MutableStateFlow(StreamParams.DEFAULT)
    val fingerprint = MutableStateFlow<String?>(null)
    val startError = MutableStateFlow<String?>(null)

    // --- zgłaszane przez UI ---
    val activityVisible = MutableStateFlow(false)
    /** Usługa działa z typem FGS "microphone" – bez niego nagrywanie w tle daje ciszę (Android 11+). */
    val micForeground = MutableStateFlow(false)
    val previewSurface = MutableStateFlow<Surface?>(null)

    private val _messages = MutableSharedFlow<String>(extraBufferCapacity = 16)
    /** Krótkie komunikaty dla użytkownika (snackbar). */
    val messages: SharedFlow<String> = _messages

    fun message(text: String) {
        _messages.tryEmit(text)
    }

    /** Rdzeń działającej usługi (null, gdy usługa nie działa). */
    @Volatile var core: StreamCore? = null
}
