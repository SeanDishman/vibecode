package com.vibecode.mobile.data

import org.json.JSONObject
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.File

/**
 * A phone was locked out with "Device signature rejected": the app deleted its own signing key on every start, so the
 * saved token was then signed by a key the PC had never seen. These pin the fix and the way back for phones it hit.
 */
class PairingRecoveryTest {
    private val own = "a".repeat(64)
    private val other = "b".repeat(64)

    private fun reply(status: Int, vararg fields: Pair<String, String>) =
        Reply(status, JSONObject().apply { fields.forEach { (k, v) -> put(k, v) } })

    @Test
    fun aKeyThePcPairedThatIsNotThisPhonesMeansPairAgain() {
        assertTrue(pairingKeyLost(reply(403, "reason" to "device-key", "deviceKey" to other)) { own })
        assertFalse("the same key in upper-case hex is still this phone's key",
            pairingKeyLost(reply(403, "reason" to "device-key", "deviceKey" to own.uppercase())) { own })
    }

    @Test
    fun everythingElseKeepsThePairing() {
        // The PC names this very key: something else is wrong, and starting over would not fix it.
        assertFalse(pairingKeyLost(reply(403, "reason" to "device-key", "deviceKey" to own)) { own })
        // A PC that does not say which key it holds proves nothing.
        assertFalse(pairingKeyLost(reply(403, "reason" to "device-key")) { own })
        // Clock skew, replay, an older PC's wording, or any other status: an ordinary error.
        assertFalse(pairingKeyLost(reply(403, "reason" to "clock", "deviceKey" to other)) { own })
        assertFalse(pairingKeyLost(reply(403, "reason" to "proof")) { own })
        assertFalse(pairingKeyLost(reply(403, "error" to "Device signature rejected. Check automatic date and time on both devices.")) { own })
        assertFalse(pairingKeyLost(reply(401, "reason" to "device-key", "deviceKey" to other)) { own })
        assertFalse(pairingKeyLost(reply(200, "reason" to "device-key", "deviceKey" to other)) { own })
    }

    @Test
    fun theOwnKeyIsOnlyReadWhenThePcSaysTheKeyChanged() {
        var reads = 0
        pairingKeyLost(reply(503, "error" to "desktop not ready")) { reads++; own }
        pairingKeyLost(reply(403, "reason" to "clock")) { reads++; own }
        assertEquals(0, reads)
    }

    /** The root cause: only DeviceIdentity may touch its key. A cleanup elsewhere deleting it locks every phone out. */
    @Test
    fun nothingButDeviceIdentityNamesTheSigningKey() {
        val sources = File(File(System.getProperty("vibecode.repo") ?: "..").absoluteFile, "app/src/main/java")
        assertTrue("app sources not found at $sources", sources.isDirectory)
        val naming = sources.walkTopDown().filter { it.isFile && it.extension == "kt" }
            .filter { it.readText().contains("vibecode.device.signing.v1") }.map { it.name }.toList()
        assertEquals(listOf("DeviceIdentity.kt"), naming)
    }
}
