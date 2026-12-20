package pl.kadrixter.phonecam.net

import java.io.ByteArrayOutputStream
import java.math.BigInteger
import java.security.KeyPair
import java.security.SecureRandom
import java.security.Signature
import java.text.SimpleDateFormat
import java.util.Date
import java.util.Locale
import java.util.TimeZone

/**
 * Minimalny generator samopodpisanego certyfikatu X.509 v3 (ECDSA P-256 + SHA-256) w DER.
 * Używany tylko jako zapas, gdy klucz z Android Keystore nie działa w TLS.
 */
object SelfSignedCert {
    private val OID_ECDSA_SHA256 = byteArrayOf(0x2A, 0x86.toByte(), 0x48, 0xCE.toByte(), 0x3D, 0x04, 0x03, 0x02)
    private val OID_CN = byteArrayOf(0x55, 0x04, 0x03)

    fun build(kp: KeyPair, commonName: String, now: Long = System.currentTimeMillis(), validDays: Int = 365 * 20): ByteArray {
        val serial = BigInteger(63, SecureRandom()).add(BigInteger.ONE)
        val sigAlg = seq(tlv(0x06, OID_ECDSA_SHA256))
        val name = seq(set(seq(tlv(0x06, OID_CN) + tlv(0x0C, commonName.toByteArray(Charsets.UTF_8)))))
        val notBefore = Date(now - 24L * 3600 * 1000)
        val notAfter = Date(now + validDays.toLong() * 24 * 3600 * 1000)
        val validity = seq(time(notBefore) + time(notAfter))
        val tbs = seq(
            tlv(0xA0, tlv(0x02, byteArrayOf(2))) + // wersja v3
                tlv(0x02, serial.toByteArray()) +
                sigAlg + name + validity + name +
                kp.public.encoded, // SubjectPublicKeyInfo w DER
        )
        val sig = Signature.getInstance("SHA256withECDSA").run {
            initSign(kp.private)
            update(tbs)
            sign()
        }
        return seq(tbs + sigAlg + tlv(0x03, byteArrayOf(0) + sig))
    }

    /** UTCTime do 2049, potem GeneralizedTime (RFC 5280 4.1.2.5). */
    private fun time(d: Date): ByteArray {
        val utc = TimeZone.getTimeZone("UTC")
        val year = SimpleDateFormat("yyyy", Locale.US).apply { timeZone = utc }.format(d).toInt()
        return if (year < 2050) {
            tlv(0x17, SimpleDateFormat("yyMMddHHmmss'Z'", Locale.US).apply { timeZone = utc }.format(d).toByteArray(Charsets.US_ASCII))
        } else {
            tlv(0x18, SimpleDateFormat("yyyyMMddHHmmss'Z'", Locale.US).apply { timeZone = utc }.format(d).toByteArray(Charsets.US_ASCII))
        }
    }

    private fun seq(content: ByteArray) = tlv(0x30, content)
    private fun set(content: ByteArray) = tlv(0x31, content)

    private fun tlv(tag: Int, value: ByteArray): ByteArray {
        val out = ByteArrayOutputStream()
        out.write(tag)
        val len = value.size
        when {
            len < 0x80 -> out.write(len)
            len < 0x100 -> { out.write(0x81); out.write(len) }
            len < 0x10000 -> { out.write(0x82); out.write(len shr 8); out.write(len and 0xFF) }
            else -> { out.write(0x83); out.write(len shr 16); out.write((len shr 8) and 0xFF); out.write(len and 0xFF) }
        }
        out.write(value)
        return out.toByteArray()
    }
}
