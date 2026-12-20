package pl.kadrixter.phonecam.ui

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.provider.Settings
import androidx.core.app.ActivityCompat
import androidx.core.content.ContextCompat
import pl.kadrixter.phonecam.util.Prefs

/** Stan jednego uprawnienia runtime. */
enum class PermState { GRANTED, CAN_ASK, PERMANENTLY_DENIED }

/** Uprawnienie z opisem po polsku. */
data class PermInfo(val permission: String, val title: String, val why: String, val required: Boolean)

object Permissions {
    /** Lista uprawnień potrzebnych na tym Androidzie. */
    fun all(): List<PermInfo> = buildList {
        add(PermInfo(Manifest.permission.CAMERA, "Kamera", "Bez niej nie da się nadawać obrazu.", true))
        add(PermInfo(Manifest.permission.RECORD_AUDIO, "Mikrofon", "Opcjonalnie – dźwięk do komputera. Bez zgody działa sam obraz.", false))
        if (Build.VERSION.SDK_INT >= 33) {
            add(PermInfo(Manifest.permission.POST_NOTIFICATIONS, "Powiadomienia", "Stałe powiadomienie z przyciskiem Zatrzymaj, gdy usługa działa.", false))
        }
        if (Build.VERSION.SDK_INT >= 37) {
            add(PermInfo(Manifest.permission.ACCESS_LOCAL_NETWORK, "Sieć lokalna", "Połączenie z komputerem przez Wi-Fi/LAN i wykrywanie. USB działa bez tego.", false))
        }
    }

    fun isGranted(c: Context, p: String) = ContextCompat.checkSelfPermission(c, p) == PackageManager.PERMISSION_GRANTED

    /**
     * Rozróżnia "można zapytać" od "odmówiono na stałe": system nie pokazuje już okna, gdy
     * użytkownik raz odmówił i nie należy pokazywać uzasadnienia, a pytaliśmy wcześniej.
     */
    fun state(a: Activity, prefs: Prefs, p: String): PermState = when {
        isGranted(a, p) -> PermState.GRANTED
        prefs.wasPermissionAsked(p) && !ActivityCompat.shouldShowRequestPermissionRationale(a, p) -> PermState.PERMANENTLY_DENIED
        else -> PermState.CAN_ASK
    }

    fun openAppSettings(c: Context) {
        c.startActivity(
            Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS, Uri.fromParts("package", c.packageName, null))
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK),
        )
    }
}
