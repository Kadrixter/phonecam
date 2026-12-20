package pl.kadrixter.phonecam.net

import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.builtins.ListSerializer
import kotlinx.serialization.json.Json
import pl.kadrixter.phonecam.util.AppLog
import java.io.File

/** Zaufany komputer (sparowany PIN-em). */
@Serializable
data class TrustedPc(
    /** SHA-256 certyfikatu PC, hex małymi literami. */
    val fingerprint: String,
    /** Nazwa podana przez PC przy parowaniu. */
    @SerialName("client_name") val clientName: String,
    /** Nazwa nadana przez użytkownika na telefonie (null = użyj clientName). */
    @SerialName("custom_name") val customName: String? = null,
    @SerialName("client_id") val clientId: String? = null,
    @SerialName("paired_at") val pairedAt: Long,
    @SerialName("last_seen") val lastSeen: Long = pairedAt,
) {
    val displayName: String get() = customName?.takeIf { it.isNotBlank() } ?: clientName
}

/**
 * Lista zaufanych PC zapisana w `filesDir/trusted_pcs.json`. Zapis atomowy (plik tymczasowy
 * + rename). [onRevoked] jest wołane po usunięciu wpisu, żeby zerwać ewentualną sesję.
 */
class TrustedStore(private val file: File) {
    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true; prettyPrint = true }
    private val serializer = ListSerializer(TrustedPc.serializer())
    private val _items = MutableStateFlow(load())
    val items: StateFlow<List<TrustedPc>> = _items

    @Volatile var onRevoked: ((TrustedPc) -> Unit)? = null

    fun find(fingerprint: String): TrustedPc? = _items.value.firstOrNull { it.fingerprint == fingerprint }

    /** Dodaje albo odświeża PC. Wpis z tym samym client_id i innym odciskiem jest zastępowany. */
    @Synchronized
    fun add(fingerprint: String, clientName: String, clientId: String?, now: Long = System.currentTimeMillis()) {
        val old = _items.value.firstOrNull { it.fingerprint == fingerprint }
        val rest = _items.value.filter { it.fingerprint != fingerprint && (clientId == null || it.clientId != clientId) }
        val entry = TrustedPc(fingerprint, clientName.take(64), old?.customName, clientId, old?.pairedAt ?: now, now)
        save(rest + entry)
    }

    @Synchronized
    fun touch(fingerprint: String, clientName: String?, now: Long = System.currentTimeMillis()) {
        val list = _items.value.map {
            if (it.fingerprint == fingerprint) it.copy(lastSeen = now, clientName = clientName?.take(64) ?: it.clientName) else it
        }
        save(list)
    }

    @Synchronized
    fun rename(fingerprint: String, newName: String) {
        save(_items.value.map { if (it.fingerprint == fingerprint) it.copy(customName = newName.trim().take(64).ifEmpty { null }) else it })
    }

    @Synchronized
    fun remove(fingerprint: String) {
        val removed = _items.value.firstOrNull { it.fingerprint == fingerprint } ?: return
        save(_items.value.filter { it.fingerprint != fingerprint })
        AppLog.i("Trusted", "Odwołano zaufanie dla ${removed.displayName}")
        try {
            onRevoked?.invoke(removed)
        } catch (e: Exception) {
            AppLog.w("Trusted", "Błąd przy zrywaniu sesji odwołanego PC", e)
        }
    }

    private fun load(): List<TrustedPc> = try {
        if (file.exists()) json.decodeFromString(serializer, file.readText()) else emptyList()
    } catch (e: Exception) {
        AppLog.e("Trusted", "Nie mogę wczytać listy zaufanych PC – zaczynam od pustej", e)
        emptyList()
    }

    private fun save(list: List<TrustedPc>) {
        _items.value = list
        try {
            file.parentFile?.mkdirs()
            val tmp = File(file.parentFile, file.name + ".tmp")
            tmp.writeText(json.encodeToString(serializer, list))
            if (!tmp.renameTo(file)) {
                file.delete()
                tmp.renameTo(file)
            }
        } catch (e: Exception) {
            AppLog.e("Trusted", "Nie mogę zapisać listy zaufanych PC", e)
        }
    }

    companion object {
        @Volatile private var instance: TrustedStore? = null

        /** Jedna instancja na proces (wspólna dla usługi i UI). */
        fun get(context: android.content.Context): TrustedStore = instance ?: synchronized(this) {
            instance ?: TrustedStore(File(context.applicationContext.filesDir, "trusted_pcs.json")).also { instance = it }
        }
    }
}
