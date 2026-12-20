package pl.kadrixter.phonecam.service

import android.app.admin.DeviceAdminReceiver
import android.app.admin.DevicePolicyManager
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import pl.kadrixter.phonecam.util.AppLog

/**
 * Administrator urządzenia z jedną polityką: force-lock. Pozwala aplikacji naprawdę wyłączyć
 * ekran (DevicePolicyManager.lockNow) po połączeniu z PC. Włączany ręcznie w ustawieniach.
 */
class AdminReceiver : DeviceAdminReceiver() {
    override fun onEnabled(context: Context, intent: Intent) {
        AppLog.i("Admin", "Administrator urządzenia włączony")
    }

    override fun onDisabled(context: Context, intent: Intent) {
        AppLog.i("Admin", "Administrator urządzenia wyłączony")
    }

    companion object {
        fun component(context: Context) = ComponentName(context, AdminReceiver::class.java)

        fun isActive(context: Context): Boolean {
            val dpm = context.getSystemService(Context.DEVICE_POLICY_SERVICE) as DevicePolicyManager
            return dpm.isAdminActive(component(context))
        }

        /** Intencja systemowego ekranu aktywacji administratora. */
        fun activationIntent(context: Context): Intent =
            Intent(DevicePolicyManager.ACTION_ADD_DEVICE_ADMIN).apply {
                putExtra(DevicePolicyManager.EXTRA_DEVICE_ADMIN, component(context))
                putExtra(
                    DevicePolicyManager.EXTRA_ADD_EXPLANATION,
                    "PhoneCam użyje tego uprawnienia wyłącznie do wyłączenia ekranu po połączeniu z komputerem, żeby oszczędzać baterię.",
                )
            }

        fun deactivate(context: Context) {
            val dpm = context.getSystemService(Context.DEVICE_POLICY_SERVICE) as DevicePolicyManager
            try {
                dpm.removeActiveAdmin(component(context))
            } catch (e: Exception) {
                AppLog.w("Admin", "Nie mogę wyłączyć administratora: ${e.message}")
            }
        }
    }
}
