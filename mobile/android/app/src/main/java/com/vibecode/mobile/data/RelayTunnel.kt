package com.vibecode.mobile.data

import com.jcraft.jsch.JSchException
import com.jcraft.jsch.Session
import org.bouncycastle.jce.ECNamedCurveTable
import java.io.IOException
import java.security.KeyFactory
import java.security.spec.ECPoint
import java.security.Signature
import java.security.interfaces.ECPrivateKey
import java.security.interfaces.ECPublicKey
import java.security.spec.ECPublicKeySpec
import java.security.spec.PKCS8EncodedKeySpec

/** The user's relay server, as the desktop baked it into this app. */
data class RelayConfig(
    val host: String,
    val port: Int,
    val user: String,
    val hostKeyName: String,
    val hostKey: String,
    val remotePort: Int,
)

/** Signs with the app's baked relay key. That key opens one SSH channel to one loopback port and nothing else. */
private class SoftEcSigner(pkcs8: ByteArray) : EcSigner {
    private val key = KeyFactory.getInstance("EC").generatePrivate(PKCS8EncodedKeySpec(pkcs8)) as ECPrivateKey
    override val publicKey: ECPublicKey = run {
        // Q = d·G, so the public half never has to be shipped separately.
        val q = ECNamedCurveTable.getParameterSpec("secp256r1").g.multiply(key.s).normalize()
        val point = ECPoint(q.affineXCoord.toBigInteger(), q.affineYCoord.toBigInteger())
        KeyFactory.getInstance("EC").generatePublic(ECPublicKeySpec(point, key.params)) as ECPublicKey
    }

    override fun sign(data: ByteArray): ByteArray = Signature.getInstance("SHA256withECDSA").run {
        initSign(key)
        update(data)
        sign()
    }
}

/**
 * The SSH leg through the relay server. The desktop keeps the server's loopback [RelayConfig.remotePort] forwarded
 * to its phone bridge, so a channel opened here lands on the PC - inside which the app still speaks pinned TLS and
 * the AES-256-GCM request layer, so the server carries nothing it can read.
 *
 * One session is shared by every request, and JSch's local forward gives the TLS code an ordinary socket on the
 * phone's own loopback to connect to.
 */
class RelayTunnel(private val config: RelayConfig, relayKey: ByteArray) {
    private val identity = EcSshIdentity(SoftEcSigner(relayKey), "vibecode-relay")
    private var session: Session? = null
    private var localPort = 0

    /** A local port that reaches the PC, (re)connecting the SSH session if it dropped. */
    @Synchronized
    fun localPort(): Int {
        session?.let { if (it.isConnected && localPort > 0) return localPort }
        close()
        val opened = SshClient.connect(config.host, config.port, config.user, SshAuth.Key(identity),
            HostKeyPin(config.hostKeyName, config.hostKey))
        try {
            localPort = opened.setPortForwardingL("127.0.0.1", 0, "127.0.0.1", config.remotePort)
        } catch (failure: JSchException) {
            opened.disconnect()
            throw IOException("Could not open the phone's local relay port.", failure)
        }
        session = opened
        return localPort
    }

    @Synchronized
    fun close() {
        runCatching { session?.disconnect() }
        session = null
        localPort = 0
    }
}
