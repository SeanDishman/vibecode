package com.vibecode.mobile.data

import kotlinx.coroutines.runBlocking
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.Test
import java.io.File
import java.io.IOException

/**
 * The phone's whole setup path - JSch, host key pinning, the installer, the restricted tunnel key and the encrypted
 * channel - against a REAL SSH server. Opt-in, because it installs software on that server:
 *
 *   VIBECODE_TEST_SSH=root:password@127.0.0.1:2222 ./gradlew testDebugUnitTest --tests '*SshInstallIntegrationTest*'
 *
 * Point it only at a disposable machine.
 */
class SshInstallIntegrationTest {
    private val target = System.getenv("VIBECODE_TEST_SSH")

    private fun repo(): File = File(System.getProperty("vibecode.repo") ?: "..").absoluteFile

    @Test fun installThenTalkThroughTheTunnel() = runBlocking<Unit> {
        assumeTrue("set VIBECODE_TEST_SSH=user:password@host:port to run against a disposable server", !target.isNullOrBlank())
        val user = target!!.substringBefore(':')
        val password = target.substringAfter(':').substringBeforeLast('@')
        val address = ServerAddress.parse(target.substringAfterLast('@'))
        val payload = ServerPayload(File(repo(), "server/payload/vps/install.sh").readBytes(), File(repo(), "server/payload/vps/vibecode-server.js").readBytes())

        // 1. First contact presents the host key and sends nothing secret.
        val pin = SshClient.probeHostKey(address.host, address.port, user)
        assertTrue(pin.fingerprint.startsWith("SHA256:"))

        // 2. A wrong password is refused, and an impostor key is caught before authenticating.
        val wrong = runCatching {
            SshClient.connect(address.host, address.port, user, SshAuth.Password("definitely-wrong".toCharArray()), pin).disconnect()
        }.exceptionOrNull()
        assertTrue("wrong password must be an auth failure, was ${wrong?.javaClass?.simpleName}: ${wrong?.message} / ${wrong?.cause}",
            wrong is SshAuthException)
        val fakePin = HostKeyPin(pin.type, java.util.Base64.getEncoder().encodeToString(ByteArray(51) { 7 }))
        assertThrows(HostKeyChangedException::class.java) {
            SshClient.connect(address.host, address.port, user, SshAuth.Password(password.toCharArray()), fakePin).disconnect()
        }

        // 3. Install with the password, exactly as the app does.
        val device = SoftwareSigner()
        val ssh = SoftwareSigner()
        val steps = mutableListOf<String>()
        val session = SshClient.connect(address.host, address.port, user, SshAuth.Password(password.toCharArray()), pin)
        val result = try {
            ServerInstaller(payload).install(session, device.publicKey.encoded, SshWire.authorizedKey(ssh.publicKey), "JVM test",
                if (user == "root") null else password.toCharArray()) { if (it is InstallProgress.Step) steps += it.id }
        } finally { session.disconnect() }
        assertTrue("installer reported its steps: $steps", steps.containsAll(listOf("upload", "detect", "node", "claude", "server", "ssh", "service")))
        assertTrue(result.port in 1..65535)
        assertEquals(payload.serverVersion, result.version)

        // 4. The tunnel key opens the server's port and nothing else.
        val identity = EcSshIdentity(ssh)
        val tunnelSession = SshClient.connect(address.host, address.port, user, SshAuth.Key(identity), pin)
        try {
            val out = StringBuilder()
            SshClient.exec(tunnelSession, "echo SHOULD-NOT-RUN; id") { out.appendLine(it) }
            assertFalse("the tunnel key cannot run commands: $out", out.contains("SHOULD-NOT-RUN") || out.contains("uid="))
            assertThrows(IOException::class.java) { SshClient.tunnel(tunnelSession, address.port).close() }
        } finally { tunnelSession.disconnect() }

        // 5. And through it, the encrypted channel accepts this device and nobody else.
        val dialer = SshTunnelDialer(address.host, address.port, user, pin, result.port, identity)
        try {
            val serverKey = java.util.Base64.getDecoder().decode(result.serverKey)
            VpsChannel.open(dialer, serverKey, device, "JVM test", "test").use { channel ->
                val info = VpsClient { channel }.serverInfo()
                assertTrue(info.claude.installed)
                assertEquals(result.serviceUser, info.user)
            }
            assertThrows(DeviceRejectedException::class.java) { VpsChannel.open(dialer, serverKey, SoftwareSigner(), "stranger", "test") }
        } finally { dialer.close() }
    }
}
