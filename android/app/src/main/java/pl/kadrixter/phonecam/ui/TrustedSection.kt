package pl.kadrixter.phonecam.ui

import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import pl.kadrixter.phonecam.net.TrustedPc
import java.text.DateFormat
import java.util.Date

/** Lista zaufanych komputerów: podgląd, zmiana nazwy, odwołanie zaufania. */
@Composable
fun TrustedSection(items: List<TrustedPc>, onRename: (TrustedPc, String) -> Unit, onRemove: (TrustedPc) -> Unit) {
    var renaming by remember { mutableStateOf<TrustedPc?>(null) }
    var removing by remember { mutableStateOf<TrustedPc?>(null) }
    Section("Zaufane komputery") {
        if (items.isEmpty()) {
            Text(
                "Brak. Komputer łączący się przez Wi-Fi zostanie dodany po wpisaniu PIN-u. Przez USB parowanie nie jest potrzebne.",
                style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant,
            )
        }
        val fmt = DateFormat.getDateTimeInstance(DateFormat.SHORT, DateFormat.SHORT)
        items.forEachIndexed { i, pc ->
            if (i > 0) HorizontalDivider()
            Row(Modifier.fillMaxWidth().padding(vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    Text(pc.displayName, style = MaterialTheme.typography.bodyLarge)
                    if (pc.customName != null) {
                        Text("Nazwa z PC: ${pc.clientName}", style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    }
                    Text(
                        "Odcisk ${pc.fingerprint.take(16).chunked(4).joinToString(":")}…",
                        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                    Text(
                        "Sparowano ${fmt.format(Date(pc.pairedAt))}, ostatnio ${fmt.format(Date(pc.lastSeen))}",
                        style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant,
                    )
                }
                Column(horizontalAlignment = Alignment.End) {
                    TextButton(onClick = { renaming = pc }) { Text("Zmień nazwę") }
                    TextButton(onClick = { removing = pc }) { Text("Usuń", color = MaterialTheme.colorScheme.error) }
                }
            }
        }
    }
    renaming?.let { pc ->
        TextInputDialog("Nazwa komputera", pc.displayName, onDismiss = { renaming = null }) {
            onRename(pc, it)
            renaming = null
        }
    }
    removing?.let { pc ->
        ConfirmDialog(
            "Odwołać zaufanie?",
            "Komputer „${pc.displayName}” zostanie rozłączony i przy następnym połączeniu przez Wi-Fi będzie musiał podać PIN.",
            "Usuń",
            onDismiss = { removing = null },
        ) {
            onRemove(pc)
            removing = null
        }
    }
}
