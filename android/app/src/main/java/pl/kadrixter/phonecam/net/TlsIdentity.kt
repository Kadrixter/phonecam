package pl.kadrixter.phonecam.net

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import pl.kadrixter.phonecam.protocol.PairingCrypto
import pl.kadrixter.phonecam.util.AppLog
import java.io.File
import java.math.BigInteger
import java.net.InetAddress
import java.net.Socket
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.KeyStore
import java.security.Principal
import java.security.PrivateKey
import java.security.cert.CertificateFactory
import java.security.cert.X509Certificate
import java.security.spec.ECGenParameterSpec
import java.security.spec.PKCS8EncodedKeySpec
import java.util.Date
import java.util.concurrent.TimeUnit
import javax.net.ssl.SSLContext
import javax.net.ssl.SSLEngine
import javax.net.ssl.SSLServerSocket
import javax.net.ssl.SSLSocket
import javax.net.ssl.X509ExtendedKeyManager
import javax.net.ssl.X509ExtendedTrustManager
import javax.security.auth.x500.X500Principal
import kotlin.concurrent.thread

/**
 * Tożsamość TLS telefonu (PROTOCOL.md 2.6): para EC P-256 w Android Keystore z samopodpisanym
 * certyfikatem "CN=PhoneCam <id>". Po utworzeniu robimy próbny handshake TLS na pętli zwrotnej;
 * gdyby klucz z Keystore nie działał w TLS na danym urządzeniu, przechodzimy na klucz
 * programowy zapisany w prywatnym katalogu aplikacji (z tym samym formatem certyfikatu).
 */
class TlsIdentity internal constructor(
    val certificate: X509Certificate,
    private val privateKey: PrivateKey,
    val usesKeystore: Boolean,
) {
    val fingerprint: ByteArray = PairingCrypto.sha256(certificate.encoded)
    val fingerprintHex: String = PairingCrypto.hex(fingerprint)

    val sslContext: SSLContext = SSLContext.getInstance("TLS").apply {
        init(arrayOf(KeyManager(certificate, privateKey)), arrayOf(AcceptAllTrustManager), null)
    }

    /** Gniazdo serwera TLS z prośbą (nie wymogiem) o certyfikat klienta. */
    fun createServerSocket(port: Int, bindAddr: InetAddress?): SSLServerSocket {
        val ss = sslContext.serverSocketFactory.createServerSocket() as SSLServerSocket
        ss.reuseAddress = true
        ss.bind(java.net.InetSocketAddress(bindAddr, port), 16)
        configure(ss)
        return ss
    }

    private fun configure(ss: SSLServerSocket) {
        val wanted = listOf("TLSv1.3", "TLSv1.2")
        val protos = ss.supportedProtocols.filter { it in wanted }
        if (protos.isNotEmpty()) ss.enabledProtocols = protos.toTypedArray()
        ss.wantClientAuth = true
    }

    /** Próbny handshake na 127.0.0.1 – sprawdza, czy klucz nadaje się do TLS. */
    fun selfTest(): Boolean {
        return try {
            val ss = createServerSocket(0, InetAddress.getLoopbackAddress())
            ss.soTimeout = 5000
            var serverOk = false
            val t = thread(name = "tls-selftest") {
                try {
                    ss.accept().use { s ->
                        s.soTimeout = 5000
                        (s as SSLSocket).startHandshake()
                        s.getOutputStream().write(1)
                        serverOk = true
                    }
                } catch (e: Exception) {
                    AppLog.w(TAG, "Test TLS (serwer) nieudany: ${e.message}")
                }
            }
            val client = SSLContext.getInstance("TLS").apply { init(null, arrayOf(AcceptAllTrustManager), null) }
            val ok = client.socketFactory.createSocket(InetAddress.getLoopbackAddress(), ss.localPort).use { s ->
                s.soTimeout = 5000
                (s as SSLSocket).startHandshake()
                val peer = s.session.peerCertificates[0] as X509Certificate
                s.getInputStream().read() == 1 && peer.encoded.contentEquals(certificate.encoded)
            }
            t.join(5000)
            ss.close()
            ok && serverOk
        } catch (e: Exception) {
            AppLog.w(TAG, "Test TLS nieudany: ${e.message}", e)
            false
        }
    }

    private class KeyManager(val cert: X509Certificate, val key: PrivateKey) : X509ExtendedKeyManager() {
        private fun matches(keyType: String?) = keyType == null || keyType.startsWith("EC")
        override fun chooseServerAlias(keyType: String?, issuers: Array<out Principal>?, socket: Socket?) =
            if (matches(keyType)) ALIAS else null
        override fun chooseEngineServerAlias(keyType: String?, issuers: Array<out Principal>?, engine: SSLEngine?) =
            if (matches(keyType)) ALIAS else null
        override fun getServerAliases(keyType: String?, issuers: Array<out Principal>?) =
            if (matches(keyType)) arrayOf(ALIAS) else null
        override fun getCertificateChain(alias: String?): Array<X509Certificate> = arrayOf(cert)
        override fun getPrivateKey(alias: String?): PrivateKey = key
        override fun chooseClientAlias(keyType: Array<out String>?, issuers: Array<out Principal>?, socket: Socket?): String? = null
        override fun getClientAliases(keyType: String?, issuers: Array<out Principal>?): Array<String>? = null
    }

    /** Akceptuje każdy certyfikat – weryfikację robi aplikacja (odcisk + PIN, PROTOCOL.md 2.6). */
    object AcceptAllTrustManager : X509ExtendedTrustManager() {
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?) {}
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?, socket: Socket?) {}
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?, socket: Socket?) {}
        override fun checkClientTrusted(chain: Array<out X509Certificate>?, authType: String?, engine: SSLEngine?) {}
        override fun checkServerTrusted(chain: Array<out X509Certificate>?, authType: String?, engine: SSLEngine?) {}
        override fun getAcceptedIssuers(): Array<X509Certificate> = emptyArray()
    }

    companion object {
        private const val TAG = "TLS"
        private const val ALIAS = "phonecam_identity"
        private const val SW_FILE = "identity_sw.bin"

        @Volatile private var instance: TlsIdentity? = null

        /** Ładuje albo tworzy tożsamość. Wolne (Keystore + test TLS) – wołać poza wątkiem UI. */
        @Synchronized
        fun get(context: Context, installId: String): TlsIdentity {
            instance?.let { return it }
            val ks = try {
                loadOrCreateKeystore(installId)
            } catch (e: Exception) {
                AppLog.e(TAG, "Nie udało się utworzyć klucza w Android Keystore", e)
                null
            }
            if (ks != null && ks.selfTest()) {
                AppLog.i(TAG, "Tożsamość TLS z Android Keystore, odcisk ${ks.fingerprintHex}")
                instance = ks
                return ks
            }
            val sw = loadOrCreateSoftware(File(context.filesDir, SW_FILE), installId)
            AppLog.w(TAG, "Używam programowego klucza TLS (Keystore nie działa w TLS), odcisk ${sw.fingerprintHex}")
            instance = sw
            return sw
        }

        /** Peek bez tworzenia (dla UI). */
        fun current(): TlsIdentity? = instance

        private fun loadOrCreateKeystore(installId: String): TlsIdentity {
            val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
            if (!store.containsAlias(ALIAS)) {
                val now = System.currentTimeMillis()
                val spec = KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_SIGN or KeyProperties.PURPOSE_VERIFY)
                    .setAlgorithmParameterSpec(ECGenParameterSpec("secp256r1"))
                    .setDigests(
                        KeyProperties.DIGEST_NONE, KeyProperties.DIGEST_SHA256,
                        KeyProperties.DIGEST_SHA384, KeyProperties.DIGEST_SHA512,
                    )
                    .setCertificateSubject(X500Principal("CN=PhoneCam $installId"))
                    .setCertificateSerialNumber(BigInteger(63, java.security.SecureRandom()).add(BigInteger.ONE))
                    .setCertificateNotBefore(Date(now - TimeUnit.DAYS.toMillis(1)))
                    .setCertificateNotAfter(Date(now + TimeUnit.DAYS.toMillis(365L * 20)))
                    .build()
                KeyPairGenerator.getInstance(KeyProperties.KEY_ALGORITHM_EC, "AndroidKeyStore").apply {
                    initialize(spec)
                    generateKeyPair()
                }
                AppLog.i(TAG, "Wygenerowano nową parę kluczy w Android Keystore")
            }
            val entry = store.getEntry(ALIAS, null) as KeyStore.PrivateKeyEntry
            return TlsIdentity(entry.certificate as X509Certificate, entry.privateKey, true)
        }

        private fun loadOrCreateSoftware(file: File, installId: String): TlsIdentity {
            try {
                if (file.exists()) {
                    val data = file.readBytes()
                    val keyLen = ((data[0].toInt() and 0xFF) shl 8) or (data[1].toInt() and 0xFF)
                    val key = KeyFactory.getInstance("EC").generatePrivate(PKCS8EncodedKeySpec(data.copyOfRange(2, 2 + keyLen)))
                    val cert = CertificateFactory.getInstance("X.509")
                        .generateCertificate(data.copyOfRange(2 + keyLen, data.size).inputStream()) as X509Certificate
                    return TlsIdentity(cert, key, false)
                }
            } catch (e: Exception) {
                AppLog.w(TAG, "Uszkodzony plik klucza programowego – tworzę nowy", e)
            }
            val kp = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
            val certDer = SelfSignedCert.build(kp, "PhoneCam $installId")
            val cert = CertificateFactory.getInstance("X.509").generateCertificate(certDer.inputStream()) as X509Certificate
            val keyBytes = kp.private.encoded
            file.writeBytes(byteArrayOf((keyBytes.size shr 8).toByte(), keyBytes.size.toByte()) + keyBytes + certDer)
            return TlsIdentity(cert, kp.private, false)
        }
    }
}
