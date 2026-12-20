package pl.kadrixter.phonecam.protocol

import java.security.MessageDigest
import java.security.SecureRandom
import java.util.Base64
import javax.crypto.Mac
import javax.crypto.spec.SecretKeySpec

/** Kryptografia parowania PIN-em (PROTOCOL.md 2.6). */
object PairingCrypto {
    private const val CLIENT_LABEL = "PHONECAM-PAIR-v1-CLIENT"
    private const val SERVER_LABEL = "PHONECAM-PAIR-v1-SERVER"

    fun clientProof(pin: String, nonce: ByteArray, fpPhone: ByteArray, fpPc: ByteArray): ByteArray =
        hmac(pin, CLIENT_LABEL, nonce, fpPhone, fpPc)

    fun serverProof(pin: String, nonce: ByteArray, fpPhone: ByteArray, fpPc: ByteArray): ByteArray =
        hmac(pin, SERVER_LABEL, nonce, fpPhone, fpPc)

    private fun hmac(pin: String, label: String, nonce: ByteArray, fpPhone: ByteArray, fpPc: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(pin.toByteArray(Charsets.UTF_8), "HmacSHA256"))
        mac.update(label.toByteArray(Charsets.US_ASCII))
        mac.update(nonce)
        mac.update(fpPhone)
        mac.update(fpPc)
        return mac.doFinal()
    }

    /** Porównanie w stałym czasie. */
    fun constantTimeEquals(a: ByteArray, b: ByteArray): Boolean = MessageDigest.isEqual(a, b)

    fun sha256(data: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").digest(data)

    fun hex(data: ByteArray): String = data.joinToString("") { "%02x".format(it.toInt() and 0xFF) }

    fun b64(data: ByteArray): String = Base64.getEncoder().encodeToString(data)

    fun unb64(s: String): ByteArray? = try {
        Base64.getDecoder().decode(s)
    } catch (_: IllegalArgumentException) {
        null
    }

    fun randomBytes(n: Int): ByteArray = ByteArray(n).also { SecureRandom().nextBytes(it) }
}

/**
 * PIN parowania: 6 cyfr, liczenie błędnych prób (globalnie, nie per połączenie, żeby
 * nie dało się zgadywać przez ponowne łączenie), blokada po 5 błędach (PROTOCOL.md 2.6).
 * Czas wstrzykiwany, żeby dało się to testować.
 */
class PinManager(
    private val clock: () -> Long = { System.currentTimeMillis() },
    private val random: SecureRandom = SecureRandom(),
    private val onPinChanged: (String) -> Unit = {},
) {
    enum class Result { OK, INVALID, LOCKED_NOW, LOCKED }

    @Volatile var pin: String = newPin()
        private set
    private var failures = 0
    private var lockedUntil = 0L

    @Synchronized
    fun isLocked(): Boolean = clock() < lockedUntil

    @Synchronized
    fun lockRemainingMs(): Long = (lockedUntil - clock()).coerceAtLeast(0)

    /** Losuje nowy PIN (start usługi). */
    @Synchronized
    fun regenerate() {
        pin = newPin()
        failures = 0
        onPinChanged(pin)
    }

    /**
     * Sprawdza dowód od PC. [verify] dostaje aktualny PIN i zwraca, czy dowód się zgadza.
     * Wynik: OK, INVALID (zła próba), LOCKED_NOW (właśnie przekroczono limit – nowy PIN,
     * blokada 30 s, trzeba zerwać połączenie), LOCKED (blokada trwa).
     */
    @Synchronized
    fun check(verify: (String) -> Boolean): Result {
        if (clock() < lockedUntil) return Result.LOCKED
        if (verify(pin)) {
            failures = 0
            return Result.OK
        }
        failures++
        if (failures >= MAX_FAILURES) {
            failures = 0
            lockedUntil = clock() + LOCK_MS
            pin = newPin()
            onPinChanged(pin)
            return Result.LOCKED_NOW
        }
        return Result.INVALID
    }

    @Synchronized
    fun failuresSoFar(): Int = failures

    private fun newPin(): String = "%06d".format(random.nextInt(1_000_000))

    companion object {
        const val MAX_FAILURES = 5
        const val LOCK_MS = 30_000L
    }
}
