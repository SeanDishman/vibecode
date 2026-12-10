package com.vibecode.mobile.data

import com.jcraft.jsch.Identity
import java.io.IOException
import java.math.BigInteger
import java.nio.ByteBuffer
import java.security.MessageDigest
import java.security.interfaces.ECPublicKey
import java.util.Base64

/** SSH wire encodings (RFC 4251 / RFC 5656) for an ECDSA P-256 key whose private half we never hold. */
object SshWire {
    const val ECDSA_P256 = "ecdsa-sha2-nistp256"

    fun string(bytes: ByteArray): ByteArray = ByteBuffer.allocate(4).putInt(bytes.size).array() + bytes
    fun string(text: String): ByteArray = string(text.toByteArray(Charsets.US_ASCII))
    fun mpint(value: BigInteger): ByteArray = string(value.toByteArray())

    /** The public key blob: string(type) | string("nistp256") | string(0x04 | X | Y). */
    fun publicKeyBlob(key: ECPublicKey): ByteArray {
        val point = byteArrayOf(4) + fixed32(key.w.affineX) + fixed32(key.w.affineY)
        return string(ECDSA_P256) + string("nistp256") + string(point)
    }

    /** The authorized_keys form, minus options and comment: "ecdsa-sha2-nistp256 AAAA...". */
    fun authorizedKey(key: ECPublicKey): String = "$ECDSA_P256 " + Base64.getEncoder().encodeToString(publicKeyBlob(key))

    /** Converts a DER ECDSA signature into the SSH signature blob: string(type) | string(mpint r | mpint s). */
    fun signatureBlob(der: ByteArray): ByteArray {
        val (r, s) = parseDer(der)
        return string(ECDSA_P256) + string(mpint(r) + mpint(s))
    }

    /** OpenSSH's own format, so it can be compared with `ssh-keygen -lf /etc/ssh/ssh_host_*_key.pub`. */
    fun fingerprint(blob: ByteArray): String =
        "SHA256:" + Base64.getEncoder().withoutPadding().encodeToString(MessageDigest.getInstance("SHA-256").digest(blob))

    /** The algorithm name every public key blob starts with. */
    fun keyType(blob: ByteArray): String {
        if (blob.size < 4) return "unknown"
        val len = ByteBuffer.wrap(blob, 0, 4).int
        if (len <= 0 || len > 64 || blob.size < 4 + len) return "unknown"
        return String(blob, 4, len, Charsets.US_ASCII)
    }

    private fun fixed32(v: BigInteger): ByteArray {
        val raw = v.toByteArray()
        return when {
            raw.size == 32 -> raw
            raw.size == 33 && raw[0] == 0.toByte() -> raw.copyOfRange(1, 33)
            raw.size < 32 -> ByteArray(32 - raw.size) + raw
            else -> throw IllegalArgumentException("coordinate out of range")
        }
    }

    internal fun parseDer(der: ByteArray): Pair<BigInteger, BigInteger> {
        var i = 0
        fun length(): Int {
            val first = der[i++].toInt() and 0xff
            if (first < 0x80) return first
            var n = 0
            repeat(first and 0x7f) { n = (n shl 8) or (der[i++].toInt() and 0xff) }
            return n
        }
        fun integer(): BigInteger {
            if (der[i++] != 0x02.toByte()) throw IOException("bad DER signature")
            val len = length()
            val value = BigInteger(1, der.copyOfRange(i, i + len))
            i += len
            return value
        }
        if (der[i++] != 0x30.toByte()) throw IOException("bad DER signature")
        length()
        return integer() to integer()
    }
}

/**
 * Lets JSch authenticate with a key whose private half stays in Android Keystore: JSch asks for a signature over the
 * session data and the keystore produces it. Nothing here ever sees private key material.
 */
class EcSshIdentity(private val signer: EcSigner, private val label: String = "vibecode-phone") : Identity {
    /** Why the last signature failed, if it did - lets the caller tell "unlock the phone" apart from "key refused". */
    @Volatile var lastError: Throwable? = null
        private set

    override fun setPassphrase(passphrase: ByteArray?): Boolean = true
    override fun getPublicKeyBlob(): ByteArray = SshWire.publicKeyBlob(signer.publicKey)
    override fun getSignature(data: ByteArray): ByteArray? = getSignature(data, SshWire.ECDSA_P256)
    override fun getSignature(data: ByteArray, alg: String?): ByteArray? = try {
        lastError = null
        SshWire.signatureBlob(signer.sign(data))
    } catch (e: Exception) {
        lastError = e
        null
    }
    @Deprecated("JSch legacy API") override fun decrypt(): Boolean = true
    override fun getAlgName(): String = SshWire.ECDSA_P256
    override fun getName(): String = label
    override fun isEncrypted(): Boolean = false
    override fun clear() {}
}

internal fun ByteArray.toBase64(): String = Base64.getEncoder().encodeToString(this)
internal fun String.fromBase64(): ByteArray = Base64.getDecoder().decode(this)
