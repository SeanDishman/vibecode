package com.vibecode.mobile.data

import org.bouncycastle.crypto.kems.MLKEMExtractor
import org.bouncycastle.crypto.params.MLKEMParameters
import org.bouncycastle.crypto.params.MLKEMPrivateKeyParameters
import org.json.JSONObject
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Test
import java.security.KeyFactory
import java.security.KeyPair
import java.security.MessageDigest
import java.security.spec.PKCS8EncodedKeySpec
import java.security.spec.X509EncodedKeySpec

/**
 * The ML-KEM layer must derive exactly the keys the PC does. The vector was written by the PC's own test
 * (VibeCode.BridgeTerminalTests --phone-mlkem-only --vector): fixed P-256 keys, an ML-KEM-768 key pair, the PC's
 * encapsulation and one reply it sealed. Here the phone's Bouncy Castle decapsulates and its AesChannel opens the reply.
 */
class AesChannelMlKemTest {
    private val vector = JSONObject(javaClass.classLoader!!.getResource("mlkem-hybrid-vector.json")!!.readText())
    private fun hex(name: String) = vector.getString(name).chunked(2).map { it.toInt(16).toByte() }.toByteArray()

    private fun decapsulate(): ByteArray {
        val key = MLKEMPrivateKeyParameters(MLKEMParameters.ml_kem_768, hex("kemPrivate"))
        return MLKEMExtractor(key).extractSecret(hex("kemCiphertext"))
    }

    @Test
    fun phoneDecapsulatesThePcsMlKemCiphertext() {
        assertArrayEquals(hex("decapsulationSha256"), MessageDigest.getInstance("SHA-256").digest(decapsulate()))
    }

    @Test
    fun phoneOpensAReplyThePcSealedUnderTheHybridKeys() {
        val ec = KeyFactory.getInstance("EC")
        val phone = KeyPair(ec.generatePublic(X509EncodedKeySpec(hex("phoneSpki"))), ec.generatePrivate(PKCS8EncodedKeySpec(hex("phonePkcs8"))))
        val channel = AesChannel.create(phone, hex("phoneSpki"), hex("pcSpki"), server = false, purpose = "bridge",
            kemSecret = decapsulate(), kemPublic = hex("kemPublic"), kemCiphertext = hex("kemCiphertext"))
        assertEquals(vector.getString("text"), String(channel.open(hex("frame")), Charsets.UTF_8))
    }

    @Test
    fun theSameReplyCannotBeOpenedWithoutTheMlKemSecret() {
        val ec = KeyFactory.getInstance("EC")
        val phone = KeyPair(ec.generatePublic(X509EncodedKeySpec(hex("phoneSpki"))), ec.generatePrivate(PKCS8EncodedKeySpec(hex("phonePkcs8"))))
        val plain = AesChannel.create(phone, hex("phoneSpki"), hex("pcSpki"), server = false, purpose = "bridge")
        assertTrue(runCatching { plain.open(hex("frame")) }.isFailure)
    }
}
