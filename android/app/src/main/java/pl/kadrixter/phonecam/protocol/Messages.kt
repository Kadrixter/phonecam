package pl.kadrixter.phonecam.protocol

import kotlinx.serialization.json.Json
import kotlinx.serialization.json.JsonElement
import kotlinx.serialization.json.JsonNull
import kotlinx.serialization.json.JsonObject
import kotlinx.serialization.json.JsonObjectBuilder
import kotlinx.serialization.json.JsonPrimitive
import kotlinx.serialization.json.buildJsonArray
import kotlinx.serialization.json.buildJsonObject
import kotlinx.serialization.json.booleanOrNull
import kotlinx.serialization.json.contentOrNull
import kotlinx.serialization.json.doubleOrNull
import kotlinx.serialization.json.intOrNull
import kotlinx.serialization.json.jsonObject
import kotlinx.serialization.json.longOrNull
import kotlinx.serialization.json.put

/** Kody błędów (PROTOCOL.md 2.2). */
object ErrorCode {
    const val BAD_REQUEST = "bad_request"
    const val UNKNOWN_TYPE = "unknown_type"
    const val VERSION_UNSUPPORTED = "version_unsupported"
    const val PAIRING_REQUIRED = "pairing_required"
    const val PIN_INVALID = "pin_invalid"
    const val PIN_LOCKED = "pin_locked"
    const val NOT_AUTHENTICATED = "not_authenticated"
    const val BUSY = "busy"
    const val UNSUPPORTED_PARAM = "unsupported_param"
    const val CAMERA_IN_USE = "camera_in_use"
    const val CAMERA_DISABLED = "camera_disabled"
    const val CAMERA_ERROR = "camera_error"
    const val ENCODER_ERROR = "encoder_error"
    const val INTERNAL = "internal"
}

/** Wspólna konfiguracja kotlinx.serialization dla protokołu. */
val ProtocolJson: Json = Json {
    ignoreUnknownKeys = true
    encodeDefaults = true
    explicitNulls = true
}

/** Wiadomość przychodząca: obiekt JSON z wygodnymi akcesorami. */
class IncomingMessage(val obj: JsonObject) {
    val type: String? get() = str("type")
    val id: Int? get() = int("id")
    val version: Int? get() = int("v")

    fun str(key: String): String? = (obj[key] as? JsonPrimitive)?.takeIf { it.isString }?.contentOrNull
    fun int(key: String): Int? = (obj[key] as? JsonPrimitive)?.takeIf { !it.isString }?.intOrNull
    fun long(key: String): Long? = (obj[key] as? JsonPrimitive)?.takeIf { !it.isString }?.longOrNull
    fun double(key: String): Double? = (obj[key] as? JsonPrimitive)?.takeIf { !it.isString }?.doubleOrNull
    fun bool(key: String): Boolean? = (obj[key] as? JsonPrimitive)?.booleanOrNull
    fun obj(key: String): JsonObject? = obj[key] as? JsonObject

    companion object {
        /** Parsuje tekst ramki. Rzuca [ProtocolException], gdy to nie jest obiekt JSON. */
        fun parse(text: String): IncomingMessage {
            val el = try {
                Json.parseToJsonElement(text)
            } catch (e: Exception) {
                throw ProtocolException("Niepoprawny JSON: ${e.message}")
            }
            if (el !is JsonObject) throw ProtocolException("Wiadomość nie jest obiektem JSON")
            return IncomingMessage(el.jsonObject)
        }
    }
}

/** Budowanie wiadomości wychodzących. Kolejność pól: v, type, id/re, reszta. */
object Msg {
    fun build(type: String, re: Int? = null, id: Int? = null, body: JsonObjectBuilder.() -> Unit = {}): String =
        buildJsonObject {
            put("v", PROTOCOL_VERSION)
            put("type", type)
            if (id != null) put("id", id)
            if (re != null) put("re", re)
            body()
        }.toString()

    fun ok(re: Int?) = build("ok", re)

    fun error(re: Int?, code: String, message: String, param: String? = null) = build("error", re) {
        put("code", code)
        put("message", message)
        if (param != null) put("param", param)
    }

    fun ping(id: Int, tPc: Long) = build("ping", id = id) { put("t_pc", tPc) }

    fun pong(re: Int?, tPc: Long?, tPhone: Long) = build("pong", re) {
        if (tPc != null) put("t_pc", tPc) else put("t_pc", JsonNull)
        put("t_phone", tPhone)
    }

    fun bye(reason: String) = build("bye") { put("reason", reason) }

    fun event(name: String, body: JsonObjectBuilder.() -> Unit = {}) = build("event") {
        put("event", name)
        body()
    }

    fun params(p: StreamParams): JsonElement = ProtocolJson.encodeToJsonElement(StreamParams.serializer(), p)

    fun capabilities(re: Int?, caps: Capabilities) = build("capabilities", re) {
        val el = ProtocolJson.encodeToJsonElement(Capabilities.serializer(), caps).jsonObject
        for ((k, v) in el) put(k, v)
    }

    fun paramsOk(re: Int?, applied: StreamParams, reconfigured: Boolean, warnings: List<String>) =
        build("params_ok", re) {
            put("applied", params(applied))
            put("reconfigured", reconfigured)
            put("warnings", buildJsonArray { warnings.forEach { add(JsonPrimitive(it)) } })
        }

    fun paramsChanged(p: StreamParams, reason: String) = event("params_changed") {
        put("params", params(p))
        put("reason", reason)
    }

    /** Parsuje częściowe StreamParams z `set_params`. Rzuca [IllegalArgumentException] przy złych typach. */
    fun parseParams(obj: JsonObject): StreamParams = try {
        ProtocolJson.decodeFromJsonElement(StreamParams.serializer(), obj)
    } catch (e: Exception) {
        throw IllegalArgumentException("Nieprawidłowe parametry: ${e.message?.lineSequence()?.firstOrNull()}")
    }
}

/** Opis serwera (telefonu) w `hello_ok` i `pairing_required`. */
data class ServerInfo(
    val name: String,
    val model: String,
    val manufacturer: String,
    val android: String,
    val sdk: Int,
    val appVersion: String,
    val id: String,
) {
    fun toJson(): JsonObject = buildJsonObject {
        put("name", name)
        put("model", model)
        put("manufacturer", manufacturer)
        put("android", android)
        put("sdk", sdk)
        put("app_version", appVersion)
        put("id", id)
    }
}
