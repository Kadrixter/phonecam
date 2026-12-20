package pl.kadrixter.phonecam.net

import java.net.Inet4Address
import java.net.NetworkInterface

/** Adres IP telefonu z nazwą interfejsu (do pokazania w UI). */
data class LocalAddress(val iface: String, val address: String)

object NetUtil {
    /** Adresy IPv4 aktywnych interfejsów (bez pętli zwrotnej i interfejsów komórkowych). */
    fun localAddresses(): List<LocalAddress> = try {
        NetworkInterface.getNetworkInterfaces().toList()
            .filter { it.isUp && !it.isLoopback && !it.name.startsWith("rmnet") && !it.name.startsWith("dummy") }
            .flatMap { nif ->
                nif.inetAddresses.toList().filterIsInstance<Inet4Address>()
                    .filter { !it.isLoopbackAddress && !it.isLinkLocalAddress }
                    .map { LocalAddress(nif.name, it.hostAddress ?: "") }
            }
            .sortedBy { if (it.iface.startsWith("wlan")) 0 else 1 }
    } catch (_: Exception) {
        emptyList()
    }
}
