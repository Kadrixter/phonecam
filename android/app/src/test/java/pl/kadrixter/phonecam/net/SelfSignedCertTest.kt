package pl.kadrixter.phonecam.net

import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.security.KeyPairGenerator
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.security.spec.ECGenParameterSpec

class SelfSignedCertTest {
    @Test
    fun buildsValidSelfSignedCertificate() {
        val kp = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
        val der = SelfSignedCert.build(kp, "PhoneCam 1234")
        val cert = CertificateFactory.getInstance("X.509").generateCertificate(der.inputStream()) as X509Certificate
        assertEquals(3, cert.version)
        assertTrue(cert.subjectX500Principal.name.contains("CN=PhoneCam 1234"))
        assertEquals(cert.subjectX500Principal, cert.issuerX500Principal)
        cert.verify(kp.public)
        cert.checkValidity()
        assertEquals("SHA256withECDSA", cert.sigAlgName)
    }
}
