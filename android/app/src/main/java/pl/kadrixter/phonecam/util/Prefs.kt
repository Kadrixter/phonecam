package pl.kadrixter.phonecam.util

import android.content.Context
import android.content.SharedPreferences
import android.os.Build
import android.provider.Settings
import kotlinx.serialization.json.Json
import pl.kadrixter.phonecam.protocol.StreamParams
import java.util.UUID

/** Trwałe ustawienia aplikacji (SharedPreferences). */
class Prefs(context: Context) {
    private val app = context.applicationContext
    private val sp: SharedPreferences = app.getSharedPreferences("phonecam", Context.MODE_PRIVATE)
    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }

    /** UUID instalacji, losowany raz. */
    val installId: String
        get() {
            sp.getString(KEY_ID, null)?.let { return it }
            val id = UUID.randomUUID().toString()
            sp.edit().putString(KEY_ID, id).apply()
            return id
        }

    /** Nazwa urządzenia widoczna na PC (domyślnie nazwa z ustawień systemu albo model). */
    var deviceName: String
        get() = sp.getString(KEY_NAME, null)?.takeIf { it.isNotBlank() } ?: systemDeviceName()
        set(v) = sp.edit().putString(KEY_NAME, v.trim().take(64)).apply()

    /** Ostatnie parametry ustawione przez użytkownika (pełne). */
    var lastParams: StreamParams
        get() {
            val s = sp.getString(KEY_PARAMS, null) ?: return StreamParams.DEFAULT
            return try {
                StreamParams.DEFAULT.merge(json.decodeFromString(StreamParams.serializer(), s))
            } catch (_: Exception) {
                StreamParams.DEFAULT
            }
        }
        set(v) = sp.edit().putString(KEY_PARAMS, json.encodeToString(StreamParams.serializer(), v)).apply()

    /** Użytkownik włączył "prawdziwe wygaszanie" przez administratora urządzenia. */
    var adminScreenOff: Boolean
        get() = sp.getBoolean(KEY_ADMIN, false)
        set(v) = sp.edit().putBoolean(KEY_ADMIN, v).apply()

    /** Zapamiętane: na tym urządzeniu lockNow() zatrzymuje kamerę, więc używamy nakładki. */
    var lockNowBreaksCamera: Boolean
        get() = sp.getBoolean(KEY_LOCK_BROKEN, false)
        set(v) = sp.edit().putBoolean(KEY_LOCK_BROKEN, v).apply()

    /** Użytkownik już raz widział prośbę o uprawnienia (do rozróżnienia "nie pytaj ponownie"). */
    fun wasPermissionAsked(perm: String): Boolean = sp.getBoolean("asked_$perm", false)
    fun markPermissionAsked(perm: String) = sp.edit().putBoolean("asked_$perm", true).apply()

    private fun systemDeviceName(): String {
        val fromSettings = try {
            Settings.Global.getString(app.contentResolver, Settings.Global.DEVICE_NAME)
        } catch (_: Exception) {
            null
        }
        return fromSettings?.takeIf { it.isNotBlank() } ?: Build.MODEL ?: "Android"
    }

    companion object {
        private const val KEY_ID = "install_id"
        private const val KEY_NAME = "device_name"
        private const val KEY_PARAMS = "last_params"
        private const val KEY_ADMIN = "admin_screen_off"
        private const val KEY_LOCK_BROKEN = "lock_now_breaks_camera"
    }
}
