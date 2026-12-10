package com.vibecode.mobile.data

import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.nio.ByteBuffer
import java.security.KeyFactory
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.SecureRandom
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.X509EncodedKeySpec
import javax.crypto.Cipher
import javax.crypto.KeyAgreement
import javax.crypto.Mac
import javax.crypto.spec.GCMParameterSpec
import javax.crypto.spec.SecretKeySpec

/** Signs with a P-256 key the caller never sees. On a phone that key lives in the hardware keystore. */
interface EcSigner {
    val publicKey: ECPublicKey
    /** SHA256withECDSA over [data], DER encoded. */
    fun sign(data: ByteArray): ByteArray
}

/** The server presented an identity other than the one pinned at install time. Never retried automatically. */
class ServerKeyMismatchException : IOException(
    "This is not the server VibeCode was set up with: its identity key changed. If you reinstalled the server, set the phone up again."
)

/** The server refused this phone's key - it was removed, or the server was reinstalled from scratch. */
class DeviceRejectedException(message: String) : IOException(message)

/**
 * Client half of VIBECODE-VPS/1, the phone <-> server protocol. Byte-for-byte the protocol implemented by
 * vibecode-server.js (see its header for the security model); the JVM unit tests run this against that server.
 *
 * Handshake:
 *   C -> S  MAGIC | u16 | ephemeral P-256 SPKI | 32 random
 *   S -> C  MAGIC | u16 | ephemeral SPKI | 32 random | u16 | identity SPKI | u16 | ECDSA(identity, ctx || CH || SH0)
 * Both sides then derive independent AES-256-GCM keys per direction with HKDF-SHA256 (salt = SHA-256 of both
 * hellos). The first encrypted record is the phone's proof: its device key's signature over that same hash.
 */
object VpsProtocol {
    const val NAME = "VIBECODE-VPS/1"
    val MAGIC: ByteArray = "$NAME\n".toByteArray(Charsets.US_ASCII)
    val SERVER_SIG_CONTEXT: ByteArray = "$NAME server auth\u0000".toByteArray(Charsets.US_ASCII)
    val CLIENT_SIG_CONTEXT: ByteArray = "$NAME client auth\u0000".toByteArray(Charsets.US_ASCII)
    val KEY_C2S: ByteArray = "$NAME c2s".toByteArray(Charsets.US_ASCII)
    val KEY_S2C: ByteArray = "$NAME s2c".toByteArray(Charsets.US_ASCII)
    const val MAX_KEY_BYTES = 200
    const val MAX_RECORD = 48 * 1024 * 1024
    private val random = SecureRandom()

    class Session(val cipher: RecordCipher, val transcriptHash: ByteArray, val serverIdentity: ByteArray)

    /** Runs the handshake on a fresh stream. [pinnedServerKey] is the SPKI recorded at install time. */
    fun clientHandshake(input: InputStream, output: OutputStream, pinnedServerKey: ByteArray): Session {
        val eph = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1"), random) }.generateKeyPair()
        val ephSpki = eph.public.encoded
        val clientHello = MAGIC + u16(ephSpki.size) + ephSpki + ByteArray(32).also { random.nextBytes(it) }
        output.write(clientHello)
        output.flush()

        val data = DataInputStream(input)
        val magic = ByteArray(MAGIC.size)
        try { data.readFully(magic) } catch (e: EOFException) { throw IOException("The server closed the connection during the handshake.", e) }
        if (!magic.contentEquals(MAGIC)) throw IOException("That port is not a VibeCode server.")
        val serverEph = blob16(data)
        val serverRandom = ByteArray(32).also { data.readFully(it) }
        val identity = blob16(data)
        val sh0 = MAGIC + u16(serverEph.size) + serverEph + serverRandom + u16(identity.size) + identity
        val signature = blob16(data)

        // Identity first, then the proof: a different key is a different message to the user than a forged one.
        if (!identity.contentEquals(pinnedServerKey)) throw ServerKeyMismatchException()
        val identityKey = p256(identity)
        val verified = Signature.getInstance("SHA256withECDSA").run {
            initVerify(identityKey)
            update(SERVER_SIG_CONTEXT); update(clientHello); update(sh0)
            verify(signature)
        }
        if (!verified) throw IOException("The server's handshake signature is invalid.")

        val serverHello = sh0 + u16(signature.size) + signature
        val th = sha256(clientHello, serverHello)
        val shared = KeyAgreement.getInstance("ECDH").run {
            init(eph.private)
            doPhase(p256(serverEph), true)
            generateSecret()
        }
        try {
            return Session(RecordCipher(sendKeyBytes = hkdf(shared, th, KEY_C2S), receiveKeyBytes = hkdf(shared, th, KEY_S2C)), th, identity)
        } finally { shared.fill(0) }
    }

    /** The device proof sent as the first record: this phone's signature over the transcript. */
    fun clientProof(transcriptHash: ByteArray, signer: EcSigner): ByteArray = signer.sign(CLIENT_SIG_CONTEXT + transcriptHash)

    fun p256(spki: ByteArray): ECPublicKey {
        require(spki.isNotEmpty() && spki.size <= MAX_KEY_BYTES) { "bad key length" }
        val key = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(spki)) as ECPublicKey
        require(key.params.curve.field.fieldSize == 256 && key.params.order.bitLength() == 256) { "P-256 required" }
        return key
    }

    /** RFC 5869 extract + one expand block: exactly 32 bytes. */
    fun hkdf(secret: ByteArray, salt: ByteArray, info: ByteArray): ByteArray {
        val mac = Mac.getInstance("HmacSHA256")
        mac.init(SecretKeySpec(salt, "HmacSHA256"))
        val prk = mac.doFinal(secret)
        try {
            mac.init(SecretKeySpec(prk, "HmacSHA256"))
            return mac.doFinal(info + byteArrayOf(1))
        } finally { prk.fill(0) }
    }

    fun sha256(vararg parts: ByteArray): ByteArray = MessageDigest.getInstance("SHA-256").run {
        parts.forEach { update(it) }
        digest()
    }

    fun fingerprint(spki: ByteArray): String = sha256(spki).joinToString("") { "%02x".format(it) }

    /** Groups of four, the way the server screen and the desktop's safety codes show a key. */
    fun shortFingerprint(spki: ByteArray): String = fingerprint(spki).take(24).chunked(4).joinToString(" ")

    private fun u16(n: Int): ByteArray = byteArrayOf((n ushr 8).toByte(), n.toByte())

    private fun blob16(data: DataInputStream): ByteArray {
        val len = data.readUnsignedShort()
        if (len == 0 || len > MAX_KEY_BYTES) throw IOException("Malformed server handshake.")
        return ByteArray(len).also { data.readFully(it) }
    }
}

/**
 * AES-256-GCM records: u32 length | ciphertext | tag. The nonce is 4 zero bytes and a 64-bit counter, one counter per
 * direction, and the keys are unique to this connection and direction - so a nonce can never repeat under a key, and
 * a replayed, dropped or reordered record fails authentication.
 */
class RecordCipher(sendKeyBytes: ByteArray, receiveKeyBytes: ByteArray) {
    // SecretKeySpec copies the bytes, so the caller's arrays are wiped as soon as they are wrapped.
    private val sendKey = SecretKeySpec(sendKeyBytes, "AES").also { sendKeyBytes.fill(0) }
    private val receiveKey = SecretKeySpec(receiveKeyBytes, "AES").also { receiveKeyBytes.fill(0) }
    private var sendSeq = 0L
    private var receiveSeq = 0L

    @Synchronized
    fun seal(plain: ByteArray): ByteArray {
        val header = ByteBuffer.allocate(4).putInt(plain.size + 16).array()
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, sendKey, GCMParameterSpec(128, nonce(sendSeq++)))
        cipher.updateAAD(header)
        return header + cipher.doFinal(plain)
    }

    @Synchronized
    fun open(header: ByteArray, body: ByteArray): ByteArray {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, receiveKey, GCMParameterSpec(128, nonce(receiveSeq++)))
        cipher.updateAAD(header)
        return cipher.doFinal(body)
    }

    /** Reads one record from [input] and decrypts it. */
    fun read(input: DataInputStream): ByteArray {
        val len = input.readInt()
        if (len < 17 || len > VpsProtocol.MAX_RECORD) throw IOException("Invalid encrypted record.")
        val body = ByteArray(len).also { input.readFully(it) }
        return open(ByteBuffer.allocate(4).putInt(len).array(), body)
    }

    private fun nonce(seq: Long): ByteArray = ByteBuffer.allocate(12).putInt(0).putLong(seq).array()
}
