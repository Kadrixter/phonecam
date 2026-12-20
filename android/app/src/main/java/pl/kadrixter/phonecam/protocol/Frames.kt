package pl.kadrixter.phonecam.protocol

import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.nio.ByteBuffer
import java.nio.ByteOrder

/** Błąd formatu ramki – połączenie trzeba zerwać (PROTOCOL.md 2.1, 3.1). */
class ProtocolException(message: String) : IOException(message)

/** Ramki kanału kontrolnego: `[length u32 BE][JSON UTF-8]` (PROTOCOL.md 2.1). */
object ControlFrameCodec {
    const val MAX_LENGTH = 1_048_576

    fun encode(json: String): ByteArray {
        val body = json.toByteArray(Charsets.UTF_8)
        if (body.isEmpty() || body.size > MAX_LENGTH) {
            throw ProtocolException("Ramka kontrolna ma nieprawidłową długość: ${body.size}")
        }
        val out = ByteBuffer.allocate(4 + body.size).order(ByteOrder.BIG_ENDIAN)
        out.putInt(body.size)
        out.put(body)
        return out.array()
    }

    /**
     * Czyta jedną ramkę. Zwraca null przy czystym końcu strumienia (EOF przed nagłówkiem).
     * Rzuca [ProtocolException] przy złej długości i [EOFException] przy urwanej ramce.
     */
    fun read(input: InputStream): String? {
        val din = input as? DataInputStream ?: DataInputStream(input)
        val b0 = din.read()
        if (b0 < 0) return null
        val b1 = din.read()
        val b2 = din.read()
        val b3 = din.read()
        if ((b1 or b2 or b3) < 0) throw EOFException("Urwany nagłówek ramki")
        val len = (b0.toLong() shl 24) or (b1.toLong() shl 16) or (b2.toLong() shl 8) or b3.toLong()
        if (len <= 0 || len > MAX_LENGTH) throw ProtocolException("Nieprawidłowa długość ramki: $len")
        val body = ByteArray(len.toInt())
        din.readFully(body)
        return String(body, Charsets.UTF_8)
    }
}

/** Zdekodowana ramka wideo (używane w testach i do diagnostyki). */
class VideoFrame(val type: Int, val timestampUs: Long, val payload: ByteArray)

/** Ramki kanału wideo: `[type u8][timestamp i64 BE][size u32 BE][payload]` (PROTOCOL.md 3.1). */
object VideoFrameCodec {
    fun header(type: Int, timestampUs: Long, size: Int): ByteArray {
        require(size in 0..VideoFrameType.MAX_PAYLOAD) { "Za duży payload: $size" }
        val b = ByteBuffer.allocate(VideoFrameType.HEADER_SIZE).order(ByteOrder.BIG_ENDIAN)
        b.put(type.toByte())
        b.putLong(timestampUs)
        b.putInt(size)
        return b.array()
    }

    fun encode(type: Int, timestampUs: Long, payload: ByteArray): ByteArray =
        header(type, timestampUs, payload.size) + payload

    /**
     * Payload VIDEO_CONFIG / AUDIO_CONFIG: `[json_len u16][JSON][dane binarne]` (PROTOCOL.md 3.2, 3.4).
     */
    fun configPayload(json: String, binary: ByteArray): ByteArray {
        val j = json.toByteArray(Charsets.UTF_8)
        require(j.size <= 0xFFFF) { "JSON konfiguracji za długi" }
        val b = ByteBuffer.allocate(2 + j.size + binary.size).order(ByteOrder.BIG_ENDIAN)
        b.putShort(j.size.toShort())
        b.put(j)
        b.put(binary)
        return b.array()
    }

    /** Rozbija payload konfiguracji na JSON i część binarną. */
    fun parseConfigPayload(payload: ByteArray): Pair<String, ByteArray> {
        if (payload.size < 2) throw ProtocolException("Za krótki payload konfiguracji")
        val len = ((payload[0].toInt() and 0xFF) shl 8) or (payload[1].toInt() and 0xFF)
        if (2 + len > payload.size) throw ProtocolException("Zła długość JSON w konfiguracji")
        val json = String(payload, 2, len, Charsets.UTF_8)
        return json to payload.copyOfRange(2 + len, payload.size)
    }

    /** Czyta jedną ramkę (null przy czystym EOF). */
    fun read(input: InputStream): VideoFrame? {
        val din = input as? DataInputStream ?: DataInputStream(input)
        val first = din.read()
        if (first < 0) return null
        val ts = din.readLong()
        val size = din.readInt().toLong() and 0xFFFFFFFFL
        if (size > VideoFrameType.MAX_PAYLOAD) throw ProtocolException("Za duża ramka wideo: $size")
        val payload = ByteArray(size.toInt())
        din.readFully(payload)
        return VideoFrame(first, ts, payload)
    }
}

/** Pomocnicze funkcje na strumieniach Annex-B (H.264/H.265). */
object AnnexB {
    /** Typy jednostek NAL obecnych w buforze (dla H.264 – 5 bitów, dla H.265 – 6 bitów). */
    fun nalTypes(data: ByteArray, hevc: Boolean): List<Int> {
        val out = ArrayList<Int>()
        var i = 0
        while (i + 3 < data.size) {
            val sc3 = data[i].toInt() == 0 && data[i + 1].toInt() == 0 && data[i + 2].toInt() == 1
            val sc4 = i + 4 < data.size && data[i].toInt() == 0 && data[i + 1].toInt() == 0 &&
                data[i + 2].toInt() == 0 && data[i + 3].toInt() == 1
            if (sc3 || sc4) {
                val h = i + if (sc4) 4 else 3
                if (h < data.size) {
                    val b = data[h].toInt() and 0xFF
                    out += if (hevc) (b shr 1) and 0x3F else b and 0x1F
                }
                i = h
            } else {
                i++
            }
        }
        return out
    }

    /** Czy bufor zawiera już zestaw parametrów (SPS dla H.264, VPS/SPS dla H.265). */
    fun containsParameterSets(data: ByteArray, hevc: Boolean): Boolean {
        val types = nalTypes(data, hevc)
        return if (hevc) types.contains(33) else types.contains(7)
    }

    /** Czy dane zaczynają się od start code (00 00 01 albo 00 00 00 01). */
    fun startsWithStartCode(data: ByteArray): Boolean =
        (data.size >= 4 && data[0].toInt() == 0 && data[1].toInt() == 0 && data[2].toInt() == 0 && data[3].toInt() == 1) ||
            (data.size >= 3 && data[0].toInt() == 0 && data[1].toInt() == 0 && data[2].toInt() == 1)
}
