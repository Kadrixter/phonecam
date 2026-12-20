package pl.kadrixter.phonecam.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import pl.kadrixter.phonecam.net.LocalAddress
import pl.kadrixter.phonecam.net.TrustedPc
import pl.kadrixter.phonecam.protocol.Ports
import pl.kadrixter.phonecam.protocol.StreamParams
import pl.kadrixter.phonecam.service.BatteryUi
import pl.kadrixter.phonecam.service.ConnectionUi
import pl.kadrixter.phonecam.service.ServiceStatus
import pl.kadrixter.phonecam.service.StreamUi
import pl.kadrixter.phonecam.service.ThermalUi

/** Wszystko, co pokazuje ekran główny. */
data class MainUi(
    val status: ServiceStatus,
    val startError: String?,
    val connection: ConnectionUi?,
    val stream: StreamUi,
    val pin: String,
    val pairingRequest: String?,
    val addresses: List<LocalAddress>,
    val fingerprint: String?,
    val thermal: ThermalUi,
    val battery: BatteryUi?,
    val effective: StreamParams,
    val userParams: StreamParams,
    val permissions: List<Pair<PermInfo, PermState>>,
    val trusted: List<TrustedPc>,
    val settings: SettingsUi,
    /** Aplikacja pokazana nad ekranem blokady – ukrywamy ustawienia i listę zaufanych. */
    val overKeyguard: Boolean,
)

class MainActions(
    val startStop: () -> Unit,
    val requestPermissions: () -> Unit,
    val openSettings: () -> Unit,
    val rename: (TrustedPc, String) -> Unit,
    val remove: (TrustedPc) -> Unit,
    val settings: SettingsActions,
)

@Composable
fun MainScreen(ui: MainUi, a: MainActions) {
    Column(
        Modifier
            .fillMaxSize()
            .background(MaterialTheme.colorScheme.background)
            .safeDrawingPadding()
            .verticalScroll(rememberScrollState())
            .padding(16.dp),
        verticalArrangement = Arrangement.spacedBy(12.dp),
    ) {
        Header(ui)
        // PIN nie jest pokazywany nad ekranem blokady (ktoś z telefonem w ręku mógłby sparować swój PC).
        if (!ui.overKeyguard && (ui.pairingRequest != null || (ui.status == ServiceStatus.RUNNING && ui.connection == null))) PinCard(ui)
        StatusCard(ui)
        Section("Podgląd") {
            SwitchRow(
                "Podgląd na telefonie",
                if (ui.effective.preview != ui.userParams.preview) "Wyłączony przez tryb oszczędzania baterii" else "Wyłącz, żeby oszczędzać baterię",
                ui.userParams.preview == true,
                enabled = ui.userParams.batterySaver != true,
            ) { a.settings.setParam(StreamParams(preview = it)) }
            val rot = ui.effective.rotation ?: 0
            val w = (ui.effective.width ?: 16).toFloat()
            val h = (ui.effective.height ?: 9).toFloat()
            PreviewPane(
                enabled = ui.effective.preview == true,
                streaming = ui.stream.state == "streaming",
                aspect = if (rot == 90 || rot == 270) h / w else w / h,
            )
        }
        StartStopButton(ui, a)
        if (ui.permissions.any { it.second != PermState.GRANTED }) PermissionsCard(ui, a)
        if (!ui.overKeyguard) {
            SettingsSection(ui.userParams, ui.settings, a.settings)
            TrustedSection(ui.trusted, a.rename, a.remove)
        } else {
            Text(
                "Odblokuj telefon, żeby zmienić ustawienia i listę zaufanych komputerów.",
                style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        Spacer(Modifier.height(24.dp))
    }
}

@Composable
private fun Header(ui: MainUi) {
    val (label, color) = when {
        ui.status == ServiceStatus.STOPPED -> "Zatrzymana" to PcColors.Muted
        ui.status == ServiceStatus.STARTING -> "Uruchamianie…" to PcColors.Warn
        ui.connection == null -> "Czeka na PC" to PcColors.Warn
        ui.stream.state == "streaming" -> "Nadaje" to PcColors.Ok
        else -> "Połączono" to PcColors.Ok
    }
    Row(verticalAlignment = Alignment.CenterVertically) {
        Text("PhoneCam", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.Bold, modifier = Modifier.weight(1f))
        Box(Modifier.size(10.dp).background(color, CircleShape))
        Text("  $label", color = color, style = MaterialTheme.typography.labelLarge)
    }
}

@Composable
private fun PinCard(ui: MainUi) {
    val request = ui.pairingRequest
    val border = if (request != null) PcColors.Accent else Color.Transparent
    Section(
        if (request != null) "Komputer „$request” chce się połączyć" else "PIN parowania",
        modifier = Modifier.border(2.dp, border, RoundedCornerShape(12.dp)),
        accent = if (request != null) PcColors.Accent else null,
    ) {
        Text(
            if (request != null) "Wpisz ten PIN na komputerze, żeby go sparować:" else "Przy pierwszym połączeniu przez Wi-Fi komputer poprosi o ten PIN.",
            style = MaterialTheme.typography.bodyMedium,
        )
        Text(
            ui.pin.chunked(3).joinToString(" "),
            fontSize = if (request != null) 52.sp else 40.sp,
            fontFamily = FontFamily.Monospace,
            fontWeight = FontWeight.Bold,
            letterSpacing = 4.sp,
            textAlign = TextAlign.Center,
            modifier = Modifier.fillMaxWidth(),
            color = if (request != null) Color.White else MaterialTheme.colorScheme.onSurface,
        )
    }
}

@Composable
private fun StatusCard(ui: MainUi) {
    Section("Status") {
        val conn = ui.connection
        LabelValue(
            "Połączenie",
            when {
                ui.status != ServiceStatus.RUNNING -> "Usługa zatrzymana"
                conn == null -> "Czeka na połączenie"
                else -> "Połączono z ${conn.pcName} przez ${conn.transport}"
            },
            if (conn != null) PcColors.Ok else null,
        )
        if (conn != null) {
            LabelValue(
                "Strumień",
                when (ui.stream.state) {
                    "streaming" -> ui.stream.description ?: "Nadaje"
                    "starting" -> "Uruchamianie kamery…"
                    "paused" -> "Wstrzymany"
                    else -> "Czeka na kanał wideo"
                },
            )
        }
        ui.stream.error?.let { LabelValue("Problem", it, PcColors.Error) }
        ui.startError?.let { LabelValue("Błąd", it, PcColors.Error) }
        if (ui.addresses.isEmpty()) {
            LabelValue("Adres IP", "brak sieci – użyj USB")
        } else {
            ui.addresses.forEach { LabelValue("IP (${it.iface})", "${it.address}:${Ports.CONTROL_TLS}") }
        }
        ui.fingerprint?.let {
            LabelValue("Odcisk", it.take(16).chunked(4).joinToString(":") + "…")
        }
        ui.battery?.let { b ->
            LabelValue("Bateria", "${b.level}%${if (b.charging) ", ładuje" else ""}${b.tempC?.let { t -> ", %.1f °C".format(t) } ?: ""}")
        }
        if (ui.thermal.status != "none" || ui.thermal.reduced) {
            val c = if (ui.thermal.reduced || ui.thermal.status in listOf("severe", "critical", "emergency", "shutdown")) PcColors.Error else PcColors.Warn
            Box(
                Modifier.fillMaxWidth().background(c.copy(alpha = 0.15f), RoundedCornerShape(8.dp)).padding(10.dp),
            ) {
                Text("Temperatura: ${ui.thermal.message ?: ui.thermal.status}", color = c, style = MaterialTheme.typography.bodyMedium)
            }
        }
        if (ui.effective != ui.userParams && conn != null) {
            Text(
                "Parametry obniżone automatycznie: ${ui.effective.width}x${ui.effective.height} @${ui.effective.fps} FPS, ${"%.1f".format((ui.effective.bitrate ?: 0) / 1e6)} Mb/s",
                style = MaterialTheme.typography.bodySmall, color = PcColors.Warn,
            )
        }
    }
}

@Composable
private fun StartStopButton(ui: MainUi, a: MainActions) {
    val running = ui.status != ServiceStatus.STOPPED
    Button(
        onClick = a.startStop,
        modifier = Modifier.fillMaxWidth().height(56.dp),
        colors = ButtonDefaults.buttonColors(containerColor = if (running) PcColors.Error else PcColors.Accent),
    ) {
        Text(if (running) "Zatrzymaj" else "Uruchom PhoneCam", style = MaterialTheme.typography.titleMedium)
    }
}

@Composable
private fun PermissionsCard(ui: MainUi, a: MainActions) {
    Section("Uprawnienia", accent = PcColors.Warn) {
        ui.permissions.forEach { (info, state) ->
            Column {
                Text(
                    "${info.title}: " + when (state) {
                        PermState.GRANTED -> "przyznane"
                        PermState.CAN_ASK -> "brak zgody"
                        PermState.PERMANENTLY_DENIED -> "odmówiono na stałe"
                    } + if (info.required) " (wymagane)" else "",
                    style = MaterialTheme.typography.bodyLarge,
                    color = if (state == PermState.GRANTED) PcColors.Ok else if (info.required) PcColors.Error else PcColors.Warn,
                )
                if (state != PermState.GRANTED) {
                    Text(info.why, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
            }
        }
        val anyPermanent = ui.permissions.any { it.second == PermState.PERMANENTLY_DENIED }
        val anyAsk = ui.permissions.any { it.second == PermState.CAN_ASK }
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            if (anyAsk) Button(onClick = a.requestPermissions) { Text("Nadaj uprawnienia") }
            if (anyPermanent) OutlinedButton(onClick = a.openSettings) { Text("Otwórz ustawienia aplikacji") }
        }
    }
}
