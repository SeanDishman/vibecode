package com.vibecode.mobile.data

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.IOException
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap

/** The PC still has this phone's pairing, but for a key this phone no longer holds: only pairing again can fix it. */
class DeviceKeyChangedException(message: String) : IOException(message)

/** What this phone keeps after setting up with its PC: the device token the PC issued, and who the PC is. */
data class DesktopPairing(val token: String, val deviceId: String, val fingerprint: String, val pcName: String) {
    fun toJson(): JSONObject = JSONObject().put("token", token).put("deviceId", deviceId)
        .put("fingerprint", fingerprint).put("pcName", pcName)

    companion object {
        fun from(o: JSONObject) = DesktopPairing(o.getString("token"), o.optString("deviceId"),
            o.getString("fingerprint"), o.optString("pcName"))
    }
}

/**
 * The chat API carried to the desktop's phone bridge - through the user's relay server when the PC has one, or
 * straight over the local network. Every request is pinned TLS to this PC's certificate, AES-256-GCM inside that,
 * and signed by this phone's keystore key with the device token, so neither the relay nor the network can read or
 * forge anything.
 */
class DesktopLink(private val config: EnrolmentConfig, private val pairing: DesktopPairing?) : ApiLink {
    private val relay: RelayTunnel? = config.relay?.let { RelayTunnel(it, config.relayKey) }
    private val pin = (pairing?.fingerprint ?: config.fingerprint).uppercase(Locale.ROOT)

    /** Which way this link reaches the PC, for the screens that explain the connection. */
    val viaRelay: Boolean get() = relay != null
    val relayHost: String get() = config.relay?.host.orEmpty()

    companion object {
        private val authEpochs = ConcurrentHashMap<String, String>()
    }

    override suspend fun request(method: String, path: String, body: JSONObject?, timeoutMs: Long): Reply =
        withContext(Dispatchers.IO) {
            val p = pairing ?: throw IOException("Set this phone up with its PC first.")
            val bytes = body?.toString()?.toByteArray(Charsets.UTF_8)
            val epoch = authEpochs[pin] ?: refreshEpoch()
            var reply = exchange(method, path, bytes, p.token, epoch)
            // Only the PC's "old process epoch" answer is safe to retry: anything else may already have run.
            if (reply.status == 401) {
                val fresh = refreshEpoch()
                if (fresh != epoch) reply = exchange(method, path, bytes, p.token, fresh)
            }
            if (pairingKeyLost(reply) { DeviceIdentity.keyFingerprint() })
                throw DeviceKeyChangedException(reply.body.optString("error").ifBlank { "This phone's device key changed since it was paired." })
            reply
        }

    /** Asks the PC to let this phone in with the app's baked secret: 202 while the PC's user decides, then 200 with a
     *  device token once they allow it. One phone per app. [replaces] is the token of this phone's old pairing whose
     *  key was lost, so the PC swaps that entry for the new one instead of keeping both. */
    suspend fun enroll(deviceName: String, replaces: String? = null): Reply = withContext(Dispatchers.IO) {
        val body = JSONObject().put("secret", config.secret).put("name", deviceName)
            .put("devicePublicKey", DeviceIdentity.publicKey())
        if (!replaces.isNullOrBlank()) body.put("replaces", replaces)
        exchange("POST", "/api/enroll", body.toString().toByteArray(Charsets.UTF_8), null, null).also {
            it.body.optString("authEpoch").takeIf { e -> e.isNotBlank() }?.let { e -> authEpochs[pin] = e }
        }
    }

    fun close() = relay?.close()

    private fun refreshEpoch(): String {
        val ping = exchange("GET", "/api/ping", null, null, null)
        val epoch = ping.body.optString("authEpoch")
        if (ping.status !in 200..299 || epoch.isBlank()) throw IOException("Update VibeCode on the PC to use this app.")
        authEpochs[pin] = epoch
        return epoch
    }

    private fun exchange(method: String, path: String, bytes: ByteArray?, token: String?, epoch: String?): Reply {
        val headers = mutableMapOf<String, String>()
        if (token != null && epoch != null) {
            headers["Authorization"] = "Bearer $token"
            headers.putAll(DeviceIdentity.headers(method, path, bytes ?: byteArrayOf(), token, epoch))
        }
        // Through the relay there is one way in. On the local network, try each address the PC baked in.
        val addresses = if (relay != null) listOf(BridgeAddress("127.0.0.1", config.port))
                        else config.hosts.map { BridgeAddress(it, config.port) }
        var last: IOException? = null
        for (address in addresses) {
            try {
                val reply = BridgeTransport.exchange(address, pin, null, method, path, bytes, headers, relay)
                val json = runCatching { if (reply.body.isBlank()) JSONObject() else JSONObject(reply.body) }
                    .getOrElse { JSONObject().put("error", "The PC sent a reply this app could not read.") }
                return Reply(reply.status, json)
            } catch (e: IOException) {
                last = e
            }
        }
        throw last ?: IOException("This phone has no way to reach its PC.")
    }
}

/**
 * True only when the PC says it knows this token but not the key signing it, AND the key it paired is provably not this
 * phone's own ([ownFingerprint], SHA-256 hex of its public key). Clock, replay or any other refusal - or a PC that names
 * this very key - stays an ordinary error, and the pairing is kept.
 */
internal fun pairingKeyLost(reply: Reply, ownFingerprint: () -> String): Boolean {
    if (reply.status != 403 || reply.body.optString("reason") != "device-key") return false
    val paired = reply.body.optString("deviceKey")
    return paired.isNotBlank() && !paired.equals(ownFingerprint(), ignoreCase = true)
}

/**
 * The six digits this phone shows while the PC asks "allow this phone?": an HMAC of this phone's public key under the
 * app's secret, worked out here on its own. The PC derives its code from the key that asked, so the two match only
 * when this phone is the one asking - a copy of the app on someone else's phone shows a different code.
 */
internal fun comparisonCode(secret: String, devicePublicKey: String): String {
    val mac = javax.crypto.Mac.getInstance("HmacSHA256")
    mac.init(javax.crypto.spec.SecretKeySpec(secret.toByteArray(Charsets.UTF_8), "HmacSHA256"))
    val h = mac.doFinal(devicePublicKey.toByteArray(Charsets.UTF_8))
    val value = ((h[0].toLong() and 0xFF) shl 24) or ((h[1].toLong() and 0xFF) shl 16) or
        ((h[2].toLong() and 0xFF) shl 8) or (h[3].toLong() and 0xFF)
    return String.format(Locale.ROOT, "%06d", value % 1_000_000)
}
