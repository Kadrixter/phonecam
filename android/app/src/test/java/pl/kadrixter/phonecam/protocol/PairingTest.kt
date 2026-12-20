package pl.kadrixter.phonecam.protocol

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Test

class PairingTest {
    private fun seq(start: Int) = ByteArray(32) { (start + it).toByte() }

    @Test
    fun proofsMatchProtocolVectors() {
        val nonce = seq(0x00)
        val fpPhone = seq(0xa0)
        val fpPc = seq(0x40)
        val proof = PairingCrypto.clientProof("123456", nonce, fpPhone, fpPc)
        val server = PairingCrypto.serverProof("123456", nonce, fpPhone, fpPc)
        assertEquals("G+EoWGK+tJX6Eooemlpjg4Aon9PmOFPOZQx1DhdzXZ4=", PairingCrypto.b64(proof))
        assertEquals("KSrUeW2U04YT6vil2vM65vl9iHqfIqfIyl8nRzNcFsI=", PairingCrypto.b64(server))
    }

    @Test
    fun wrongPinGivesDifferentProof() {
        val a = PairingCrypto.clientProof("123456", seq(0), seq(0xa0), seq(0x40))
        val b = PairingCrypto.clientProof("123457", seq(0), seq(0xa0), seq(0x40))
        assertFalse(PairingCrypto.constantTimeEquals(a, b))
    }

    @Test
    fun pinIsSixDigits() {
        repeat(50) {
            val m = PinManager()
            assertTrue(m.pin.matches(Regex("\\d{6}")))
        }
    }

    @Test
    fun fiveFailuresLockAndChangePin() {
        var now = 1_000_000L
        var changes = 0
        val m = PinManager(clock = { now }, onPinChanged = { changes++ })
        val first = m.pin
        repeat(4) { assertEquals(PinManager.Result.INVALID, m.check { false }) }
        assertEquals(PinManager.Result.LOCKED_NOW, m.check { false })
        assertEquals(1, changes)
        assertNotEquals(first, m.pin) // praktycznie zawsze; szansa kolizji 1e-6
        assertTrue(m.isLocked())
        // W trakcie blokady nawet poprawny PIN jest odrzucany.
        assertEquals(PinManager.Result.LOCKED, m.check { true })
        now += PinManager.LOCK_MS + 1
        assertFalse(m.isLocked())
        assertEquals(PinManager.Result.OK, m.check { it == m.pin })
    }

    @Test
    fun successResetsFailureCounter() {
        val m = PinManager()
        repeat(3) { m.check { false } }
        assertEquals(3, m.failuresSoFar())
        assertEquals(PinManager.Result.OK, m.check { true })
        assertEquals(0, m.failuresSoFar())
    }
}
