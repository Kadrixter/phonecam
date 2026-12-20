package pl.kadrixter.phonecam.net

import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

class TrustedStoreTest {
    @get:Rule val tmp = TemporaryFolder()

    @Test
    fun addRenameRemovePersist() {
        val f = File(tmp.root, "trusted.json")
        val s = TrustedStore(f)
        s.add("aa", "PC Biuro", "id-1", now = 10)
        s.add("bb", "Laptop", "id-2", now = 20)
        s.rename("aa", "Mój komputer")
        assertEquals("Mój komputer", s.find("aa")!!.displayName)

        val reloaded = TrustedStore(f)
        assertEquals(2, reloaded.items.value.size)
        assertEquals("Mój komputer", reloaded.find("aa")!!.displayName)

        var revoked: TrustedPc? = null
        reloaded.onRevoked = { revoked = it }
        reloaded.remove("bb")
        assertEquals("bb", revoked!!.fingerprint)
        assertNull(TrustedStore(f).find("bb"))
    }

    @Test
    fun samClientIdWithNewCertReplacesEntry() {
        val s = TrustedStore(File(tmp.root, "t.json"))
        s.add("aa", "PC", "id-1", now = 1)
        s.add("cc", "PC", "id-1", now = 2)
        assertNull(s.find("aa"))
        assertNotNull(s.find("cc"))
        assertEquals(1, s.items.value.size)
    }

    @Test
    fun corruptedFileGivesEmptyList() {
        val f = File(tmp.root, "bad.json").apply { writeText("{zepsute") }
        assertEquals(0, TrustedStore(f).items.value.size)
    }
}
