package com.vibecode.mobile.data

import com.jcraft.jsch.ChannelDirectTCPIP
import com.jcraft.jsch.ChannelExec
import com.jcraft.jsch.HostKey
import com.jcraft.jsch.HostKeyRepository
import com.jcraft.jsch.JSch
import com.jcraft.jsch.JSchException
import com.jcraft.jsch.Session
import com.jcraft.jsch.UIKeyboardInteractive
import com.jcraft.jsch.UserInfo
import java.io.BufferedReader
import java.io.IOException
import java.io.InputStreamReader
import java.net.ConnectException
import java.net.NoRouteToHostException
import java.net.SocketTimeoutException
import java.net.UnknownHostException

/** An SSH host key as recorded at install time. */
data class HostKeyPin(val type: String, val key: String) {
    val blob: ByteArray get() = key.fromBase64()
    val fingerprint: String get() = SshWire.fingerprint(blob)
    fun matches(other: HostKeyPin) = key == other.key

    companion object {
        fun of(blob: ByteArray) = HostKeyPin(SshWire.keyType(blob), blob.toBase64())
    }
}

/** First contact: the user has to confirm this key before any password is sent. */
class UnknownHostKeyException(val presented: HostKeyPin) : IOException("Confirm the server's identity before signing in.")

/** The server is presenting a different SSH host key from the one recorded at install. */
class HostKeyChangedException(val presented: HostKeyPin, val expected: HostKeyPin) : IOException(
    "The server's SSH identity changed (expected ${expected.fingerprint}, got ${presented.fingerprint}). " +
        "If you rebuilt the server, set the phone up again; otherwise something may be intercepting the connection."
)

/** The SSH server refused the credentials. */
class SshAuthException(message: String, val unlockRequired: Boolean = false) : IOException(message)

/** A keystore key could not sign because the user has not authenticated recently enough. */
class UnlockRequiredException(cause: Throwable? = null) : IOException("Unlock VibeCode to connect.", cause)

sealed interface SshAuth {
    class Password(val password: CharArray) : SshAuth
    class PrivateKey(val keyText: String, val passphrase: String?) : SshAuth
    class Key(val identity: EcSshIdentity) : SshAuth
}

/**
 * Everything SSH. Install-time sessions authenticate with the user's password (or a pasted key) after the host key
 * has been confirmed; every later session authenticates with the phone's keystore key against a pinned host key.
 */
object SshClient {
    // AES-256 first so the outer layer matches the inner one; AES-128 only for servers that offer nothing else.
    private const val CIPHERS = "aes256-gcm@openssh.com,aes256-ctr,aes128-gcm@openssh.com,aes128-ctr"

    init {
        // Android ignores multi-release jars, so the JDK 11+/15+ classes JSch would use for X25519, Ed25519 and ML-KEM
        // are not there. Bouncy Castle provides all of them; point JSch at it explicitly.
        JSch.setConfig("xdh", "com.jcraft.jsch.bc.XDH")
        JSch.setConfig("ssh-ed25519", "com.jcraft.jsch.bc.SignatureEd25519")
        JSch.setConfig("ssh-ed448", "com.jcraft.jsch.bc.SignatureEd448")
        JSch.setConfig("keypairgen.eddsa", "com.jcraft.jsch.bc.KeyPairGenEdDSA")
        JSch.setConfig("mlkem768", "com.jcraft.jsch.bc.MLKEM768")
        JSch.setConfig("mlkem1024", "com.jcraft.jsch.bc.MLKEM1024")
    }

    fun connect(host: String, port: Int, user: String, auth: SshAuth, pin: HostKeyPin?, timeoutMs: Int = 20_000): Session {
        val jsch = JSch()
        val repository = PinnedHostKeys(pin)
        jsch.hostKeyRepository = repository
        when (auth) {
            is SshAuth.PrivateKey -> try {
                jsch.addIdentity("install-key", auth.keyText.trim().toByteArray(), null, auth.passphrase?.toByteArray())
            } catch (e: JSchException) {
                throw SshAuthException("That private key could not be read${if (auth.passphrase.isNullOrEmpty()) " (is it protected by a passphrase?)" else ""}.")
            }
            is SshAuth.Key -> jsch.addIdentity(auth.identity, null)
            is SshAuth.Password -> Unit
        }
        val session = jsch.getSession(user, host, port)
        session.setConfig("StrictHostKeyChecking", "yes")
        session.setConfig("HashKnownHosts", "no")
        session.setConfig("cipher.c2s", CIPHERS)
        session.setConfig("cipher.s2c", CIPHERS)
        session.setConfig(
            "PreferredAuthentications",
            if (auth is SshAuth.Password) "password,keyboard-interactive" else "publickey",
        )
        if (pin != null) {
            // Ask for the algorithm that produced the pinned key first, or a server with several host keys could
            // legitimately answer with a different one and look like an impostor.
            val rest = session.getConfig("server_host_key").split(',').filter { it != pin.type }
            session.setConfig("server_host_key", (listOf(pin.type) + rest).joinToString(","))
        }
        if (auth is SshAuth.Password) {
            val password = String(auth.password)
            session.setPassword(password.toByteArray(Charsets.UTF_8))
            session.userInfo = PasswordPrompts(password)
        }
        session.setServerAliveInterval(15_000)
        session.serverAliveCountMax = 3
        try {
            session.connect(timeoutMs)
        } catch (e: JSchException) {
            session.disconnect()
            repository.presented?.let { presented ->
                if (pin == null) throw UnknownHostKeyException(presented)
                if (!presented.matches(pin)) throw HostKeyChangedException(presented, pin)
            }
            throw translate(e, auth)
        }
        return session
    }

    /** Learns the host key without authenticating. Nothing secret is sent. */
    fun probeHostKey(host: String, port: Int, user: String, timeoutMs: Int = 20_000): HostKeyPin {
        try {
            connect(host, port, user, SshAuth.Password(CharArray(0)), null, timeoutMs).disconnect()
        } catch (e: UnknownHostKeyException) {
            return e.presented
        }
        throw IOException("The server did not present a host key.")
    }

    /**
     * Runs [command], streaming merged stdout/stderr lines to [onLine]. [stdin] is written then closed, so a command
     * that reads one line (the installer's sudo password) gets it and then EOF.
     */
    fun exec(session: Session, command: String, stdin: ByteArray? = null, onLine: (String) -> Unit = {}): Int {
        val channel = session.openChannel("exec") as ChannelExec
        channel.setCommand(command)
        channel.setPty(false)
        val out = channel.inputStream
        val err = channel.extInputStream
        val input = channel.outputStream
        channel.connect(20_000)
        try {
            if (stdin != null) input.write(stdin)
            input.flush()
            input.close()
            val errReader = Thread {
                runCatching { BufferedReader(InputStreamReader(err, Charsets.UTF_8)).forEachLine { onLine(it) } }
            }.apply { isDaemon = true; start() }
            BufferedReader(InputStreamReader(out, Charsets.UTF_8)).forEachLine { onLine(it) }
            errReader.join(5_000)
            var waited = 0
            while (!channel.isClosed && waited < 10_000) { Thread.sleep(50); waited += 50 }
            return channel.exitStatus
        } finally {
            channel.disconnect()
            stdin?.fill(0)
        }
    }

    /** Writes [bytes] to [remotePath] (relative to the login home) through `cat`, which every server has. */
    fun upload(session: Session, remotePath: String, bytes: ByteArray) {
        val dir = remotePath.substringBeforeLast('/', "")
        val mk = if (dir.isNotEmpty()) "mkdir -p ${quote(dir)} && chmod 700 ${quote(dir)} && " else ""
        val output = StringBuilder()
        val code = exec(session, "${mk}cat > ${quote(remotePath)} && chmod 700 ${quote(remotePath)} && wc -c < ${quote(remotePath)}",
            bytes.copyOf()) { output.appendLine(it) }
        val written = output.toString().trim().lines().lastOrNull()?.trim()?.toLongOrNull()
        if (code != 0 || written != bytes.size.toLong()) {
            throw IOException("Uploading ${remotePath.substringAfterLast('/')} failed: ${output.toString().trim().take(300)}")
        }
    }

    /** Opens a channel to 127.0.0.1:[port] on the server - the only destination the phone's key is allowed. */
    fun tunnel(session: Session, port: Int): Duplex {
        val channel = session.openChannel("direct-tcpip") as ChannelDirectTCPIP
        channel.setHost("127.0.0.1")
        channel.setPort(port)
        val input = channel.inputStream
        val output = channel.outputStream
        try {
            channel.connect(15_000)
        } catch (e: JSchException) {
            channel.disconnect()
            throw IOException(
                "The server's SSH refused the encrypted tunnel. Check that AllowTcpForwarding is enabled in its sshd_config.", e)
        }
        return Duplex(input, output) { channel.disconnect() }
    }

    fun quote(value: String): String = "'" + value.replace("'", "'\\''") + "'"

    private fun translate(e: JSchException, auth: SshAuth): IOException {
        val cause = e.cause
        val message = e.message.orEmpty()
        if (auth is SshAuth.Key && auth.identity.lastError != null) {
            val failure = auth.identity.lastError
            if (failure is UnlockRequiredException || failure?.javaClass?.simpleName == "UserNotAuthenticatedException") {
                return UnlockRequiredException(failure)
            }
        }
        return when {
            cause is UnknownHostException -> IOException("Could not find that server. Check the address.", e)
            cause is ConnectException -> IOException("Nothing is answering on that address and port. Check the IP and that SSH is running.", e)
            cause is NoRouteToHostException -> IOException("This phone has no route to that server.", e)
            cause is SocketTimeoutException || message.contains("timeout", ignoreCase = true) ->
                IOException("The server did not answer in time.", e)
            message.startsWith("Auth fail") || message.contains("Auth cancel") ||
                message.contains("Too many authentication failures", ignoreCase = true) -> when (auth) {
                is SshAuth.Password -> SshAuthException("The server rejected that username or password.")
                is SshAuth.PrivateKey -> SshAuthException("The server rejected that private key for this user.")
                is SshAuth.Key -> SshAuthException("The server no longer accepts this phone's key. Set the phone up again with the SSH password.")
            }
            message.contains("Algorithm negotiation fail", ignoreCase = true) ->
                IOException("The server's SSH offers no algorithm this app accepts.", e)
            else -> IOException(message.ifBlank { "The SSH connection failed." }, e)
        }
    }

    /**
     * Exactly one try. setPassword already supplies the first attempt; answering JSch's re-prompts would replay a
     * wrong password until sshd hangs up ("Too many authentication failures") - and trip fail2ban on a real VPS.
     */
    private class PasswordPrompts(private val password: String) : UserInfo, UIKeyboardInteractive {
        private var keyboardAnswered = false
        override fun getPassphrase(): String? = null
        override fun getPassword(): String = password
        override fun promptPassword(message: String?): Boolean = false
        override fun promptPassphrase(message: String?): Boolean = false
        // Never "yes": unknown host keys are confirmed by the user through UnknownHostKeyException, not here.
        override fun promptYesNo(message: String?): Boolean = false
        override fun showMessage(message: String?) {}
        override fun promptKeyboardInteractive(destination: String?, name: String?, instruction: String?,
                                               prompt: Array<out String>?, echo: BooleanArray?): Array<String>? {
            if (prompt == null || keyboardAnswered) return null
            keyboardAnswered = true
            return Array(prompt.size) { password }
        }
    }

    /** Records whatever key the server presents and accepts only the pinned one. */
    private class PinnedHostKeys(private val pin: HostKeyPin?) : HostKeyRepository {
        @Volatile var presented: HostKeyPin? = null

        override fun check(host: String?, key: ByteArray?): Int {
            if (key == null) return HostKeyRepository.NOT_INCLUDED
            val seen = HostKeyPin.of(key)
            presented = seen
            return when {
                pin == null -> HostKeyRepository.NOT_INCLUDED
                seen.matches(pin) -> HostKeyRepository.OK
                else -> HostKeyRepository.CHANGED
            }
        }

        override fun add(hostkey: HostKey?, ui: UserInfo?) {}
        override fun remove(host: String?, type: String?) {}
        override fun remove(host: String?, type: String?, key: ByteArray?) {}
        override fun getKnownHostsRepositoryID(): String = "vibecode-pinned"
        override fun getHostKey(): Array<HostKey> = emptyArray()
        override fun getHostKey(host: String?, type: String?): Array<HostKey> = emptyArray()
    }
}

/**
 * Dials the server through an SSH tunnel, keeping one SSH session alive across channels so a reconnect is a cheap
 * channel open rather than a new key exchange.
 */
class SshTunnelDialer(
    private val host: String,
    private val sshPort: Int,
    private val user: String,
    private val pin: HostKeyPin,
    private val serverPort: Int,
    private val identity: EcSshIdentity,
) : Dialer, java.io.Closeable {
    private var session: Session? = null

    @Synchronized
    override fun dial(): Duplex {
        val existing = session?.takeIf { it.isConnected }
        if (existing != null) {
            try { return SshClient.tunnel(existing, serverPort) } catch (e: IOException) {
                // A half-dead session can still claim to be connected; start over once before giving up.
                existing.disconnect()
            }
        }
        val fresh = SshClient.connect(host, sshPort, user, SshAuth.Key(identity), pin)
        session = fresh
        return SshClient.tunnel(fresh, serverPort)
    }

    @Synchronized
    override fun close() {
        session?.disconnect()
        session = null
    }
}
