package pl.kadrixter.phonecam.ui

import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.FilterChip
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableIntStateOf
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import pl.kadrixter.phonecam.protocol.StreamParams
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.rememberScrollState
import androidx.compose.ui.unit.dp

/** Stan ustawień niebędących parametrami strumienia. */
data class SettingsUi(
    val deviceName: String,
    val adminScreenOff: Boolean,
    val adminActive: Boolean,
    val lockNowBroken: Boolean,
)

/** Callbacki ustawień. */
class SettingsActions(
    val setParam: (StreamParams) -> Unit,
    val setDeviceName: (String) -> Unit,
    val setAdminScreenOff: (Boolean) -> Unit,
    val resetLockNowBroken: () -> Unit,
    val shareLog: () -> Unit,
)

@Composable
fun SettingsSection(params: StreamParams, s: SettingsUi, a: SettingsActions) {
    var editName by remember { mutableStateOf(false) }
    val screenOff = params.screenOffS ?: 0
    var lastNonZero by remember { mutableIntStateOf(if (screenOff > 0) screenOff else 5) }

    Section("Ustawienia") {
        Row(Modifier.fillMaxWidth(), verticalAlignment = Alignment.CenterVertically) {
            LabelValue("Nazwa telefonu", s.deviceName)
        }
        TextButton(onClick = { editName = true }) { Text("Zmień nazwę widoczną na PC") }

        SwitchRow(
            "Wygaszaj ekran po połączeniu",
            if (screenOff > 0) "Po $screenOff s od połączenia z PC ekran gaśnie, obraz leci dalej. Dotknięcie pokazuje status." else "Wyłączone",
            screenOff > 0,
        ) { on -> a.setParam(StreamParams(screenOffS = if (on) lastNonZero else 0)) }
        if (screenOff > 0) {
            Text("Czas do wygaszenia", style = MaterialTheme.typography.bodySmall)
            Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(6.dp)) {
                for (v in listOf(3, 5, 10, 15, 30, 60)) {
                    FilterChip(
                        selected = screenOff == v,
                        onClick = {
                            lastNonZero = v
                            a.setParam(StreamParams(screenOffS = v))
                        },
                        label = { Text("$v s") },
                    )
                }
            }
        }
        SwitchRow(
            "Prawdziwe wyłączanie ekranu",
            if (s.adminScreenOff && !s.adminActive) "Wymaga aktywacji administratora urządzenia (tylko blokada ekranu)."
            else "Zamiast czarnej nakładki wyłącza ekran (blokada telefonu). Jeśli kamera wtedy staje, aplikacja sama wróci do nakładki.",
            s.adminScreenOff && s.adminActive,
        ) { a.setAdminScreenOff(it) }
        if (s.lockNowBroken) {
            Text(
                "Na tym telefonie kamera zatrzymuje się przy wyłączonym ekranie – używana jest czarna nakładka.",
                style = MaterialTheme.typography.bodySmall, color = PcColors.Warn,
            )
            TextButton(onClick = a.resetLockNowBroken) { Text("Sprawdź ponownie przy następnym połączeniu") }
        }
        SwitchRow(
            "Tryb oszczędzania baterii",
            "Maks. 24 FPS (15 FPS poniżej 20% baterii), bez podglądu, wygaszanie po 5 s.",
            params.batterySaver == true,
        ) { a.setParam(StreamParams(batterySaver = it)) }
        OutlinedButton(onClick = a.shareLog) { Text("Udostępnij log aplikacji") }
    }
    if (editName) {
        TextInputDialog("Nazwa telefonu", s.deviceName, onDismiss = { editName = false }) {
            a.setDeviceName(it)
            editName = false
        }
    }
}
