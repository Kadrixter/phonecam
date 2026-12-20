package pl.kadrixter.phonecam.ui

import android.Manifest
import android.app.KeyguardManager
import android.content.Intent
import android.os.Build
import android.os.Bundle
import android.view.WindowManager
import androidx.activity.ComponentActivity
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.foundation.gestures.awaitEachGesture
import androidx.compose.foundation.gestures.awaitFirstDown
import androidx.core.content.FileProvider
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.launch
import pl.kadrixter.phonecam.net.TrustedStore
import pl.kadrixter.phonecam.protocol.StreamParams
import pl.kadrixter.phonecam.service.AdminReceiver
import pl.kadrixter.phonecam.service.AppState
import pl.kadrixter.phonecam.service.ScreenMode
import pl.kadrixter.phonecam.service.ServiceStatus
import pl.kadrixter.phonecam.service.StreamService
import pl.kadrixter.phonecam.util.AppLog
import pl.kadrixter.phonecam.util.Prefs

class MainActivity : ComponentActivity() {
    private lateinit var prefs: Prefs
    /** Wspólna lista zaufanych (ta sama instancja co w usłudze). */
    private lateinit var offlineTrusted: TrustedStore
    private var startAfterPermissions = false
    /** Uprawnienia, o które prosimy w bieżącym podejściu. */
    private var askList: List<String> = emptyList()
    /** Licznik wymuszający przeliczenie stanu uprawnień/ustawień po powrocie do aktywności. */
    private val refresh = mutableIntStateOf(0)
    private val rationale = mutableStateOf(false)

    private val permLauncher = registerForActivityResult(ActivityResultContracts.RequestMultiplePermissions()) { res ->
        res.keys.forEach { prefs.markPermissionAsked(it) }
        refresh.intValue++
        val cam = Permissions.isGranted(this, Manifest.permission.CAMERA)
        if (startAfterPermissions) {
            startAfterPermissions = false
            if (cam) {
                if (!Permissions.isGranted(this, Manifest.permission.RECORD_AUDIO)) {
                    AppState.message("Bez zgody na mikrofon PhoneCam nadaje sam obraz")
                }
                startService()
            } else {
                AppState.message("Bez zgody na kamerę nie można nadawać obrazu")
            }
        }
    }

    private val adminLauncher = registerForActivityResult(ActivityResultContracts.StartActivityForResult()) {
        val active = AdminReceiver.isActive(this)
        prefs.adminScreenOff = active
        if (!active) AppState.message("Administrator nie został włączony – używana będzie czarna nakładka")
        refresh.intValue++
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        AppLog.init(this)
        prefs = Prefs(this)
        offlineTrusted = TrustedStore.get(this)
        enableEdgeToEdge()
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.STARTED) {
                combine(AppState.connection, AppState.screenMode) { c, m -> c to m }.collect { (c, m) -> applyWindowState(c != null, m) }
            }
        }
        setContent { PhoneCamTheme { Root() } }
    }

    override fun onStart() {
        super.onStart()
        AppState.activityVisible.value = true
        refresh.intValue++
    }

    override fun onStop() {
        AppState.activityVisible.value = false
        super.onStop()
    }

    override fun onUserInteraction() {
        super.onUserInteraction()
        AppState.core?.onUserInteraction()
    }

    @androidx.compose.runtime.Composable
    private fun Root() {
        val status by AppState.status.collectAsState()
        val connection by AppState.connection.collectAsState()
        val stream by AppState.stream.collectAsState()
        val pin by AppState.pin.collectAsState()
        val pairing by AppState.pairingRequest.collectAsState()
        val addresses by AppState.addresses.collectAsState()
        val fingerprint by AppState.fingerprint.collectAsState()
        val thermal by AppState.thermal.collectAsState()
        val battery by AppState.battery.collectAsState()
        val effective by AppState.params.collectAsState()
        val userParamsRunning by AppState.userParams.collectAsState()
        val screenMode by AppState.screenMode.collectAsState()
        val startError by AppState.startError.collectAsState()
        val tick by refresh
        val core = AppState.core
        val trusted by (core?.trusted ?: offlineTrusted).items.collectAsState()
        var showRationale by rationale
        val snackbar = remember { SnackbarHostState() }
        LaunchedEffect(Unit) { AppState.messages.collect { snackbar.showSnackbar(it) } }

        val running = status == ServiceStatus.RUNNING
        val userParams = if (running) userParamsRunning else remember(tick, userParamsRunning) { prefs.lastParams }
        val perms = remember(tick) { Permissions.all().map { it to Permissions.state(this, prefs, it.permission) } }
        val settings = remember(tick, running) {
            SettingsUi(prefs.deviceName, prefs.adminScreenOff, AdminReceiver.isActive(this), prefs.lockNowBreaksCamera)
        }
        val km = getSystemService(KeyguardManager::class.java)
        val ui = MainUi(
            status = status, startError = startError, connection = connection, stream = stream, pin = pin,
            pairingRequest = pairing, addresses = addresses, fingerprint = fingerprint, thermal = thermal,
            battery = battery, effective = if (running) effective else userParams, userParams = userParams,
            permissions = perms, trusted = trusted, settings = settings, overKeyguard = km?.isKeyguardLocked == true,
        )
        val actions = remember {
            MainActions(
                startStop = ::onStartStop,
                requestPermissions = { askPermissions(start = false) },
                openSettings = { Permissions.openAppSettings(this) },
                rename = { pc, name -> (AppState.core?.trusted ?: offlineTrusted).rename(pc.fingerprint, name) },
                remove = { pc ->
                    val c = AppState.core
                    if (c != null) c.revokeTrusted(pc.fingerprint) else offlineTrusted.remove(pc.fingerprint)
                },
                settings = SettingsActions(
                    setParam = ::setParam,
                    setDeviceName = { prefs.deviceName = it; refresh.intValue++ },
                    setAdminScreenOff = ::setAdminScreenOff,
                    resetLockNowBroken = { prefs.lockNowBreaksCamera = false; refresh.intValue++ },
                    shareLog = ::shareLog,
                ),
            )
        }

        Box(Modifier.fillMaxSize()) {
            MainScreen(ui, actions)
            SnackbarHost(snackbar, Modifier.align(Alignment.BottomCenter))
            if (screenMode == ScreenMode.BLACKOUT) {
                // Czarna nakładka: na OLED praktycznie jak wyłączony ekran. Dotyk budzi (onUserInteraction).
                Box(
                    Modifier
                        .fillMaxSize()
                        .background(Color.Black)
                        // Pochłania dotyk, żeby nie kliknąć niczego pod spodem (np. Zatrzymaj).
                        .pointerInput(Unit) { awaitEachGesture { awaitFirstDown().consume(); do { val e = awaitPointerEvent(); e.changes.forEach { it.consume() } } while (e.changes.any { it.pressed }) } },
                )
            }
        }
        if (showRationale) {
            AlertDialog(
                onDismissRequest = { showRationale = false },
                title = { Text("Potrzebne uprawnienia") },
                text = {
                    Text(
                        "PhoneCam potrzebuje kamery, żeby nadawać obraz do komputera. Mikrofon jest opcjonalny (dźwięk), " +
                            "a powiadomienia pokazują stan usługi z przyciskiem Zatrzymaj.",
                    )
                },
                confirmButton = {
                    TextButton(onClick = {
                        showRationale = false
                        launchPermissionRequest()
                    }) { Text("Dalej") }
                },
                dismissButton = { TextButton(onClick = { showRationale = false; startAfterPermissions = false }) { Text("Nie teraz") } },
            )
        }
    }

    private fun onStartStop() {
        if (AppState.status.value != ServiceStatus.STOPPED) {
            StreamService.stop(this)
            return
        }
        askPermissions(start = true)
    }

    private fun askPermissions(start: Boolean) {
        val camState = Permissions.state(this, prefs, Manifest.permission.CAMERA)
        // Przy starcie: kamera zawsze, opcjonalne tylko jeśli jeszcze nigdy nie pytaliśmy
        // (żeby nie męczyć użytkownika przy każdym uruchomieniu). Karta uprawnień pozwala poprosić ponownie.
        val missing = Permissions.all().filter {
            Permissions.state(this, prefs, it.permission) == PermState.CAN_ASK &&
                (!start || it.required || !prefs.wasPermissionAsked(it.permission))
        }
        askList = missing.map { it.permission }
        if (camState == PermState.PERMANENTLY_DENIED && start) {
            AppState.message("Zgoda na kamerę jest zablokowana – włącz ją w ustawieniach aplikacji")
            Permissions.openAppSettings(this)
            return
        }
        if (missing.isEmpty()) {
            if (start) startService()
            return
        }
        startAfterPermissions = start
        // Uzasadnienie przed prośbą, gdy system o to prosi albo pytamy pierwszy raz.
        if (missing.any { shouldShowRequestPermissionRationale(it.permission) } || missing.none { prefs.wasPermissionAsked(it.permission) }) {
            rationale.value = true
        } else {
            launchPermissionRequest()
        }
    }

    private fun launchPermissionRequest() {
        val missing = askList.filter { !Permissions.isGranted(this, it) }
        if (missing.isEmpty()) {
            if (startAfterPermissions) {
                startAfterPermissions = false
                startService()
            }
            return
        }
        permLauncher.launch(missing.toTypedArray())
    }

    private fun startService() {
        AppState.startError.value = null
        try {
            StreamService.start(this)
        } catch (e: Exception) {
            AppLog.e("UI", "Nie mogę uruchomić usługi", e)
            AppState.startError.value = "Nie mogę uruchomić usługi: ${e.message}"
        }
    }

    private fun setParam(patch: StreamParams) {
        val core = AppState.core
        if (core != null) {
            core.setPhoneParams(patch)?.let { AppState.message(it) }
        } else {
            prefs.lastParams = prefs.lastParams.merge(patch)
            refresh.intValue++
        }
    }

    private fun setAdminScreenOff(on: Boolean) {
        if (on) {
            if (AdminReceiver.isActive(this)) {
                prefs.adminScreenOff = true
                prefs.lockNowBreaksCamera = false
            } else {
                try {
                    adminLauncher.launch(AdminReceiver.activationIntent(this))
                } catch (e: Exception) {
                    AppState.message("Ten telefon nie pozwala włączyć administratora urządzenia")
                }
            }
        } else {
            prefs.adminScreenOff = false
            AdminReceiver.deactivate(this)
        }
        refresh.intValue++
    }

    private fun shareLog() {
        val f = AppLog.latestLogFile(this)
        if (f == null || !f.exists()) {
            AppState.message("Brak pliku logu")
            return
        }
        try {
            val uri = FileProvider.getUriForFile(this, "$packageName.files", f)
            val send = Intent(Intent.ACTION_SEND).apply {
                type = "text/plain"
                putExtra(Intent.EXTRA_STREAM, uri)
                putExtra(Intent.EXTRA_SUBJECT, "Log PhoneCam ${f.name}")
                addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
            }
            startActivity(Intent.createChooser(send, "Udostępnij log"))
        } catch (e: Exception) {
            AppLog.e("UI", "Udostępnianie logu nieudane", e)
            AppState.message("Nie udało się udostępnić logu: ${e.message}")
        }
    }

    /** Okno: ekran nie gaśnie w trakcie sesji, pokazuje się nad blokadą, nakładka = min. jasność + tryb pełnoekranowy. */
    private fun applyWindowState(sessionActive: Boolean, mode: ScreenMode) {
        if (sessionActive) window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        else window.clearFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        if (Build.VERSION.SDK_INT >= 27) {
            setShowWhenLocked(sessionActive)
            // Pozwala wybudzeniu (ACQUIRE_CAUSES_WAKEUP) faktycznie włączyć ekran z naszym oknem.
            setTurnScreenOn(sessionActive)
        } else {
            @Suppress("DEPRECATION")
            if (sessionActive) window.addFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED)
            else window.clearFlags(WindowManager.LayoutParams.FLAG_SHOW_WHEN_LOCKED)
        }
        val lp = window.attributes
        lp.screenBrightness = if (mode == ScreenMode.BLACKOUT) 0.01f else WindowManager.LayoutParams.BRIGHTNESS_OVERRIDE_NONE
        window.attributes = lp
        val ctl = WindowCompat.getInsetsController(window, window.decorView)
        if (mode == ScreenMode.BLACKOUT) {
            ctl.systemBarsBehavior = WindowInsetsControllerCompat.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            ctl.hide(WindowInsetsCompat.Type.systemBars())
        } else {
            ctl.show(WindowInsetsCompat.Type.systemBars())
        }
    }
}
