package com.vibecode.mobile.data

import org.junit.Assert.*
import org.junit.Test
import java.io.ByteArrayInputStream
import java.io.DataInputStream
import java.nio.ByteBuffer
import java.security.KeyPairGenerator
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec

/** A software P-256 key standing in for the phone's keystore in JVM tests. */
class SoftwareSigner : EcSigner {
    private val pair = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
    override val publicKey: ECPublicKey = pair.public as ECPublicKey
    override fun sign(data: ByteArray): ByteArray = Signature.getInstance("SHA256withECDSA").run {
        initSign(pair.private); update(data); sign()
    }
}

class VpsProtocolTest {
    private fun hex(value: String) = value.chunked(2).map { it.toInt(16).toByte() }.toByteArray()

    @Test fun hkdfMatchesRfc5869CaseOne() {
        val result = VpsProtocol.hkdf(ByteArray(22) { 0x0b }, hex("000102030405060708090a0b0c"), hex("f0f1f2f3f4f5f6f7f8f9"))
        assertArrayEquals(hex("3cb25f25faacd57a90434f64d0362f2a2d2d0a90cf1a5a4c5db02d56ecc4c5bf"), result)
    }

    @Test fun constantsMatchTheServer() {
        // These strings are the protocol. A typo on either side is a handshake that always fails.
        assertEquals("VIBECODE-VPS/1\n", String(VpsProtocol.MAGIC, Charsets.US_ASCII))
        assertEquals("VIBECODE-VPS/1 client auth\u0000", String(VpsProtocol.CLIENT_SIG_CONTEXT, Charsets.US_ASCII))
        assertEquals("VIBECODE-VPS/1 server auth\u0000", String(VpsProtocol.SERVER_SIG_CONTEXT, Charsets.US_ASCII))
        assertEquals("VIBECODE-VPS/1 c2s", String(VpsProtocol.KEY_C2S, Charsets.US_ASCII))
        assertEquals("VIBECODE-VPS/1 s2c", String(VpsProtocol.KEY_S2C, Charsets.US_ASCII))
    }

    private fun pair(): Pair<RecordCipher, RecordCipher> {
        val a = ByteArray(32) { it.toByte() }
        val b = ByteArray(32) { (it + 100).toByte() }
        return RecordCipher(a.copyOf(), b.copyOf()) to RecordCipher(b.copyOf(), a.copyOf())
    }

    private fun RecordCipher.readFrom(bytes: ByteArray) = read(DataInputStream(ByteArrayInputStream(bytes)))

    @Test fun recordsRoundTripAndHideTheirContents() {
        val (phone, server) = pair()
        val secret = "{\"t\":\"req\",\"p\":\"/api/chats/abc/send\",\"b\":{\"text\":\"deploy with key sk-ant-123\"}}".toByteArray()
        val sealed = phone.seal(secret)
        assertFalse(String(sealed, Charsets.ISO_8859_1).contains("sk-ant"))
        assertEquals(secret.size + 16, ByteBuffer.wrap(sealed, 0, 4).int)
        assertArrayEquals(secret, server.readFrom(sealed))
    }

    @Test fun tamperedRecordsFail() {
        for (index in listOf(4, 20, -1)) {
            val (phone, server) = pair()
            val sealed = phone.seal("hello".toByteArray())
            val at = if (index < 0) sealed.size - 1 else index
            sealed[at] = (sealed[at].toInt() xor 1).toByte()
            assertThrows(javax.crypto.AEADBadTagException::class.java) { server.readFrom(sealed) }
        }
    }

    @Test fun replayedReorderedAndReflectedRecordsFail() {
        val (phone, server) = pair()
        val first = phone.seal("one".toByteArray())
        val second = phone.seal("two".toByteArray())
        // Out of order: the receiver expects counter 0 and gets 1.
        assertThrows(javax.crypto.AEADBadTagException::class.java) { server.readFrom(second) }
        val (phone2, server2) = pair()
        val r1 = phone2.seal("one".toByteArray())
        assertArrayEquals("one".toByteArray(), server2.readFrom(r1))
        // Replay of the same record at counter 1.
        assertThrows(javax.crypto.AEADBadTagException::class.java) { server2.readFrom(r1) }
        // A record sent back at its sender is under the wrong key.
        assertThrows(javax.crypto.AEADBadTagException::class.java) { phone.readFrom(first) }
    }

    @Test fun oversizedOrEmptyRecordHeadersAreRejectedBeforeAllocation() {
        val (_, server) = pair()
        for (len in listOf(0, 16, -1, Int.MAX_VALUE)) {
            val bytes = ByteBuffer.allocate(4).putInt(len).array()
            assertThrows(java.io.IOException::class.java) { server.readFrom(bytes) }
        }
    }

    @Test fun sshSignatureBlobCarriesTheSameSignature() {
        val signer = SoftwareSigner()
        val data = "session-data".toByteArray()
        val der = signer.sign(data)
        val blob = SshWire.signatureBlob(der)
        val buf = ByteBuffer.wrap(blob)
        val type = ByteArray(buf.int).also { buf.get(it) }
        assertEquals("ecdsa-sha2-nistp256", String(type))
        val inner = ByteArray(buf.int).also { buf.get(it) }
        val ib = ByteBuffer.wrap(inner)
        val r = java.math.BigInteger(ByteArray(ib.int).also { ib.get(it) })
        val s = java.math.BigInteger(ByteArray(ib.int).also { ib.get(it) })
        assertEquals(SshWire.parseDer(der), r to s)
        assertTrue(r.signum() > 0 && s.signum() > 0)
        // And the public key blob names the curve and carries an uncompressed point.
        val pub = ByteBuffer.wrap(SshWire.publicKeyBlob(signer.publicKey))
        assertEquals("ecdsa-sha2-nistp256", String(ByteArray(pub.int).also { pub.get(it) }))
        assertEquals("nistp256", String(ByteArray(pub.int).also { pub.get(it) }))
        val point = ByteArray(pub.int).also { pub.get(it) }
        assertEquals(65, point.size)
        assertEquals(4.toByte(), point[0])
        assertTrue(SshWire.authorizedKey(signer.publicKey).matches(Regex("ecdsa-sha2-nistp256 [A-Za-z0-9+/=]{100,200}")))
    }

    @Test fun serverAddressesParseTheWayPeopleTypeThem() {
        assertEquals(ServerAddress("203.0.113.10", 22), ServerAddress.parse(" 203.0.113.10 "))
        assertEquals(ServerAddress("203.0.113.10", 2222), ServerAddress.parse("203.0.113.10:2222"))
        assertEquals(ServerAddress("vps.example.com", 22), ServerAddress.parse("root@vps.example.com"))
        assertEquals(ServerAddress("2001:db8::1", 22), ServerAddress.parse("2001:db8::1"))
        assertEquals(ServerAddress("2001:db8::1", 2200), ServerAddress.parse("[2001:db8::1]:2200"))
        assertEquals(ServerAddress("box", 22), ServerAddress.parse("ssh://box"))
        for (bad in listOf("", "  ", "host:0", "host:70000", "host:abc", "a b", "host/path", "[::1")) {
            assertThrows("must reject '$bad'", IllegalArgumentException::class.java) { ServerAddress.parse(bad) }
        }
    }

    @Test fun profileSurvivesSerialisation() {
        val p = ServerProfile("203.0.113.10", 2222, "root", HostKeyPin("ssh-ed25519", "AAAA"), "MFkw", 47820, "box", "vibecode", "1.0.0", 42)
        assertEquals(p, ServerProfile.from(org.json.JSONObject(p.toJson().toString())))
    }
}
