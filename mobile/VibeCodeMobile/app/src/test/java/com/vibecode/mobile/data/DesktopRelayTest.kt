package com.vibecode.mobile.data

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Assume.assumeNotNull
import org.junit.Test
import java.io.File
import java.net.URI
import java.security.KeyPairGenerator
import java.security.spec.ECGenParameterSpec
import java.util.zip.ZipFile
import javax.net.ssl.HttpsURLConnection

/** Set VIBECODE_RELAY_FIXTURE to the output folder of a running disposable PhoneAndroidFixture. */
class DesktopRelayTest {
    @Test fun pairAndSendThroughTheDesktopRelay() {
        val folder = System.getenv("VIBECODE_RELAY_FIXTURE")
        assumeNotNull(folder)
        val fixture = JSONObject(File(folder, "fixture.json").readText())

        fun control(action: String): JSONObject {
            val port = fixture.getInt("controlPort")
            val url = URI("https://127.0.0.1:$port/fixture/$action").toURL()
            val connection = url.openConnection() as HttpsURLConnection
            connection.sslSocketFactory = PinnedTls.socketFactory(fixture.getString("fingerprint"))
            connection.hostnameVerifier = PinnedTls.hostnameVerifier
            connection.instanceFollowRedirects = false
            connection.connectTimeout = 5_000
            connection.readTimeout = 60_000
            return try {
                connection.inputStream.bufferedReader().use { JSONObject(it.readText()) }
            } finally {
                connection.disconnect()
            }
        }

        assertTrue(control("relay-setup").getBoolean("connected"))
        control("build-coded")
        val config = ZipFile(File(folder, "personalized-coded.apk")).use { zip ->
            val slot = zip.getEntry("assets/vibecode-enroll.vcenroll")
            zip.getInputStream(slot).bufferedReader().use { requireNotNull(EnrolmentConfig.parse(it.readText())) }
        }
        val tunnel = RelayTunnel(requireNotNull(config.relay), config.relayKey)
        // A successful request must traverse SSH. The desktop's direct port is deliberately unusable here.
        val address = BridgeAddress("127.0.0.1", 1)
        fun exchange(method: String, path: String, body: ByteArray? = null, headers: Map<String, String> = emptyMap()) =
            BridgeTransport.exchange(address, config.fingerprint, null, method, path, body, headers, tunnel)

        try {
            val key = KeyPairGenerator.getInstance("EC").apply { initialize(ECGenParameterSpec("secp256r1")) }.generateKeyPair()
            val device = key.public.encoded.toBase64()
            val enrollment = JSONObject().put("name", "Local relay test").put("secret", config.secret)
                .put("devicePublicKey", device).toString().toByteArray()
            assertEquals(202, exchange("POST", "/api/enroll", enrollment).status)
            val approved = control("approve").getJSONArray("asked").getJSONObject(0)
            assertEquals(comparisonCode(config.secret, device), approved.getString("code"))
            assertTrue(approved.getBoolean("allowed"))
            val result = exchange("POST", "/api/enroll", enrollment)
            assertEquals(200, result.status)
            val paired = JSONObject(result.body)
            val token = paired.getString("token")
            val epoch = JSONObject(exchange("GET", "/api/ping").body).getString("authEpoch")
            val path = "/api/chats/${fixture.getString("chatId")}/send"
            val message = JSONObject().put("text", "Public relay test").toString().toByteArray()
            val headers = DeviceIdentity.signRequest("POST", path, message, token, epoch, key.private) +
                ("Authorization" to "Bearer $token")
            assertEquals(200, exchange("POST", path, message, headers).status)
            assertEquals(1, control("state").getInt("sends"))
            assertEquals(403, exchange("POST", "/api/enroll", enrollment).status)
        } finally {
            tunnel.close()
        }
    }
}
