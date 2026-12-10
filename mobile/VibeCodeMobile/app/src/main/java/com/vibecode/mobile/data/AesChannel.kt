package com.vibecode.mobile.data

import java.io.DataInputStream
import java.io.DataOutputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.security.KeyFactory
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec
import org.bouncycastle.crypto.generators.MLKEMKeyPairGenerator
import org.bouncycastle.crypto.kems.MLKEMExtractor
import org.bouncycastle.crypto.params.MLKEMKeyGenerationParameters
import org.bouncycastle.crypto.params.MLKEMParameters
import org.bouncycastle.crypto.params.MLKEMPrivateKeyParameters
import org.bouncycastle.crypto.params.MLKEMPublicKeyParameters

/** One complete request/reply per fresh ECDH exchange, with independent AES-256-GCM keys per direction. With the
 *  ML-KEM layer on ([PostQuantumSetting]), each exchange also carries an ML-KEM-768 key and both secrets make the keys. */
internal class AesChannel private constructor(
    private val sendKey: ByteArray,
    private val receiveKey: ByteArray,
    private val sendAad: ByteArray,
    private val receiveAad: ByteArray,
) : AutoCloseable {
    private var sent = false
    private var received = false

    fun seal(plain: ByteArray): ByteArray {
        check(!sent) { "A connection carries only one outgoing message." }
        sent = true
        val nonce = ByteArray(12).also { SecureRandom().nextBytes(it) }
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, SecretKeySpec(sendKey, "AES"), GCMParameterSpec(128, nonce))
        cipher.updateAAD(sendAad)
        return nonce + cipher.doFinal(plain)
    }

    fun open(frame: ByteArray): ByteArray {
        check(!received && frame.size >= 28) { "Invalid or repeated encrypted message." }
        received = true
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, SecretKeySpec(receiveKey, "AES"), GCMParameterSpec(128, frame, 0, 12))
        cipher.updateAAD(receiveAad)
        return cipher.doFinal(frame, 12, frame.size - 12)
    }

    fun send(output: OutputStream, plain: ByteArray) = writeBlob(output, seal(plain))
    fun receive(input: InputStream, maxPlainBytes: Int): ByteArray = open(readBlob(input, maxPlainBytes + 28))

    override fun close() {
        sent = true
        received = true
        sendKey.fill(0)
        receiveKey.fill(0)
    }

    companion object {
        val MAGIC = "VIBECODE-AES256-GCM-1\r\n\r\n".toByteArray(Charsets.US_ASCII)
        /** Same length as [MAGIC]: the PC tells the two handshakes apart with one read. */
        val HYBRID_MAGIC = "VIBECODE-AES256-MLKEM-1\r\n".toByteArray(Charsets.US_ASCII)
        const val MLKEM_PUBLIC_KEY_BYTES = 1184
        const val MLKEM_CIPHERTEXT_BYTES = 1088
        val DISCOVERY_MAGIC = "VIBECODE-DISCOVER-2\n".toByteArray(Charsets.US_ASCII)
        const val MAX_PUBLIC_KEY_BYTES = 128
        const val MAX_REQUEST_BYTES = 1024 * 1024 + 16 * 1024 + 4
        const val MAX_RESPONSE_BYTES = 64 * 1024 * 1024
        const val DISCOVERY_BYTES = 1024

        fun newKey(): KeyPair = KeyPairGenerator.getInstance("EC").apply {
            initialize(ECGenParameterSpec("secp256r1"), SecureRandom())
        }.generateKeyPair()

        fun connect(input: InputStream, output: OutputStream, postQuantum: Boolean = PostQuantumSetting.enabled): AesChannel {
            val key = newKey()
            val clientPublic = key.public.encoded
            val kem = if (postQuantum) MLKEMKeyPairGenerator().run {
                init(MLKEMKeyGenerationParameters(SecureRandom(), MLKEMParameters.ml_kem_768))
                generateKeyPair()
            } else null
            val kemPublic = (kem?.public as MLKEMPublicKeyParameters?)?.encoded
            val expected = if (postQuantum) HYBRID_MAGIC else MAGIC
            output.write(expected)
            writeBlob(output, clientPublic)
            if (kemPublic != null) writeBlob(output, kemPublic)
            val magic = ByteArray(MAGIC.size)
            try { DataInputStream(input).readFully(magic) }
            catch (e: EOFException) {
                throw IOException(if (postQuantum) "The PC turned down the ML-KEM layer. Update VibeCode on the PC, or turn the ML-KEM layer off in ⋮."
                    else "The PC closed the encryption handshake. Update VibeCode on the PC.", e)
            }
            if (!magic.contentEquals(expected)) throw IOException("Update VibeCode on the PC: AES-256 encryption is required.")
            val serverPublic = readBlob(input, MAX_PUBLIC_KEY_BYTES)
            if (kem == null) return create(key, clientPublic, serverPublic, server = false, purpose = "bridge")
            val ciphertext = readBlob(input, MLKEM_CIPHERTEXT_BYTES)
            if (ciphertext.size != MLKEM_CIPHERTEXT_BYTES) throw IOException("Invalid ML-KEM reply from the PC.")
            val kemSecret = MLKEMExtractor(kem.private as MLKEMPrivateKeyParameters).extractSecret(ciphertext)
            try {
                return create(key, clientPublic, serverPublic, server = false, purpose = "bridge",
                    kemSecret = kemSecret, kemPublic = kemPublic, kemCiphertext = ciphertext)
            } finally { kemSecret.fill(0) }
        }

        fun create(local: KeyPair, clientPublic: ByteArray, serverPublic: ByteArray, server: Boolean, purpose: String,
                   kemSecret: ByteArray? = null, kemPublic: ByteArray? = null, kemCiphertext: ByteArray? = null): AesChannel {
            require(clientPublic.size <= MAX_PUBLIC_KEY_BYTES && serverPublic.size <= MAX_PUBLIC_KEY_BYTES)
            require(kemSecret == null || (kemPublic?.size == MLKEM_PUBLIC_KEY_BYTES && kemCiphertext?.size == MLKEM_CIPHERTEXT_BYTES))
            val peer = KeyFactory.getInstance("EC").generatePublic(
                X509EncodedKeySpec(if (server) clientPublic else serverPublic)
            ) as ECPublicKey
            val expected = (local.public as ECPublicKey).params
            require(peer.params.curve == expected.curve && peer.params.generator == expected.generator &&
                peer.params.order == expected.order && peer.params.cofactor == expected.cofactor) { "P-256 is required." }
            val ecdh = KeyAgreement.getInstance("ECDH").run {
                init(local.private)
                doPhase(peer, true)
                generateSecret()
            }
            // Hybrid, as on the PC: both secrets feed HKDF, and the salt binds the ML-KEM key and ciphertext too.
            val secret = if (kemSecret == null) ecdh else (ecdh + kemSecret).also { ecdh.fill(0) }
            try {
                val context = (if (kemSecret == null) "vibecode-aes256-gcm-v1/$purpose" else "vibecode-aes256-mlkem768-v1/$purpose")
                    .toByteArray(Charsets.US_ASCII)
                val transcript = if (kemSecret == null) context + clientPublic + serverPublic
                    else context + clientPublic + serverPublic + kemPublic!! + kemCiphertext!!
                val salt = MessageDigest.getInstance("SHA-256").digest(transcript)
                val toPc = "phone-to-pc".toByteArray(Charsets.US_ASCII)
                val toPhone = "pc-to-phone".toByteArray(Charsets.US_ASCII)
                val requestKey = hkdf(secret, salt, toPc)
                val responseKey = hkdf(secret, salt, toPhone)
                return if (server) AesChannel(responseKey, requestKey, salt + toPhone, salt + toPc)
                else AesChannel(requestKey, responseKey, salt + toPc, salt + toPhone)
            } finally { secret.fill(0) }
        }

        /** RFC 5869 extract + one expand block: exactly 32 bytes, never password-derived or a global app key. */
        internal fun hkdf(secret: ByteArray, salt: ByteArray, info: ByteArray): ByteArray {
            val mac = Mac.getInstance("HmacSHA256")
            mac.init(SecretKeySpec(salt, "HmacSHA256"))
            val prk = mac.doFinal(secret)
            try {
                mac.init(SecretKeySpec(prk, "HmacSHA256"))
                return mac.doFinal(info + byteArrayOf(1))
            } finally { prk.fill(0) }
        }

        fun readBlob(input: InputStream, maxBytes: Int): ByteArray {
            val data = DataInputStream(input)
            val size = data.readInt()
            if (size !in 1..maxBytes) throw IOException("Invalid encrypted frame length.")
            return ByteArray(size).also { data.readFully(it) }
        }

        fun writeBlob(output: OutputStream, bytes: ByteArray) {
            val data = DataOutputStream(output)
            data.writeInt(bytes.size)
            data.write(bytes)
            data.flush()
        }
    }
}
