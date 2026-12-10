package com.vibecode.mobile.data

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import org.json.JSONObject
import java.io.BufferedInputStream
import java.io.Closeable
import java.io.DataInputStream
import java.io.EOFException
import java.io.IOException
import java.io.InputStream
import java.io.OutputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.net.SocketTimeoutException
import java.util.Base64
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.atomic.AtomicInteger

/** A byte stream to the server's port, whatever carries it: an SSH tunnel on a phone, a plain socket in tests. */
class Duplex(val input: InputStream, val output: OutputStream, private val onClose: () -> Unit) : Closeable {
    override fun close() { runCatching { onClose() } }
}

fun interface Dialer { fun dial(): Duplex }

/** Straight TCP. Used by the JVM tests against a local server; the app always goes through [SshTunnelDialer]. */
class DirectDialer(private val host: String, private val port: Int, private val timeoutMs: Int = 10_000) : Dialer {
    override fun dial(): Duplex {
        val socket = Socket()
        socket.connect(InetSocketAddress(host, port), timeoutMs)
        socket.tcpNoDelay = true
        return Duplex(socket.getInputStream(), socket.getOutputStream()) { socket.close() }
    }
}

/** A request the server answered with an error status. */
class ServerException(val status: Int, message: String) : IOException(message)

/** The channel is gone; [reason] says why when the server told us. */
class ChannelClosedException(message: String, val revoked: Boolean = false) : IOException(message)

data class Reply(val status: Int, val body: JSONObject)

/** Anything the chat API can run over: the desktop bridge (directly or through the relay server) or a VPS server. */
interface ApiLink {
    suspend fun request(method: String, path: String, body: JSONObject? = null, timeoutMs: Long = 60_000): Reply
}

/**
 * One authenticated, encrypted connection to the server, shared by every request the app makes.
 *
 * Requests carry an id and their replies can arrive in any order, so a 25-second long poll for the chat list and a
 * button tap never wait on each other. A ping every 20 seconds keeps idle tunnels alive and notices dead ones; the
 * app reconnects lazily on the next request after this one closes.
 */
class VpsChannel private constructor(
    private val duplex: Duplex,
    private val input: DataInputStream,
    private val cipher: RecordCipher,
    /** What the server said about itself after accepting this phone. */
    val welcome: JSONObject,
) : Closeable, ApiLink {
    private val pending = ConcurrentHashMap<Int, CompletableDeferred<Reply>>()
    private val nextId = AtomicInteger()
    private val writeLock = Any()
    @Volatile var isClosed = false
        private set
    @Volatile private var reason: String? = null
    @Volatile private var revoked = false
    @Volatile private var lastHeard = System.currentTimeMillis()

    init {
        Thread({ readLoop() }, "vibecode-channel-reader").apply { isDaemon = true }.start()
        Thread({ pingLoop() }, "vibecode-channel-ping").apply { isDaemon = true }.start()
    }

    companion object {
        /**
         * Dials, runs the handshake against [pinnedServerKey], proves this device with [device], and returns once the
         * server has accepted it. Nothing about the phone - not even which device it is - crosses the wire in clear.
         */
        fun open(dialer: Dialer, pinnedServerKey: ByteArray, device: EcSigner, deviceName: String, appVersion: String): VpsChannel {
            val duplex = dialer.dial()
            try {
                val session = VpsProtocol.clientHandshake(duplex.input, duplex.output, pinnedServerKey)
                val proof = VpsProtocol.clientProof(session.transcriptHash, device)
                val hello = JSONObject()
                    .put("t", "hello")
                    .put("device", Base64.getEncoder().encodeToString(device.publicKey.encoded))
                    .put("sig", Base64.getEncoder().encodeToString(proof))
                    .put("name", deviceName)
                    .put("app", appVersion)
                duplex.output.write(session.cipher.seal(hello.toString().toByteArray(Charsets.UTF_8)))
                duplex.output.flush()
                val input = DataInputStream(BufferedInputStream(duplex.input, 64 * 1024))
                val reply = try {
                    JSONObject(String(session.cipher.read(input), Charsets.UTF_8))
                } catch (e: EOFException) {
                    throw IOException("The server closed the connection before accepting this phone.", e)
                }
                when (reply.optString("t")) {
                    "welcome" -> return VpsChannel(duplex, input, session.cipher, reply.optJSONObject("server") ?: JSONObject())
                    "denied" -> throw DeviceRejectedException(
                        reply.optString("error").ifBlank { "This phone is not authorised on the server any more." })
                    else -> throw IOException("The server answered the handshake with something unexpected.")
                }
            } catch (e: Throwable) {
                duplex.close()
                throw e
            }
        }
    }

    /** Sends one request and waits for its reply. Failures are thrown, never retried here: a send may have landed. */
    override suspend fun request(method: String, path: String, body: JSONObject?, timeoutMs: Long): Reply {
        if (isClosed) throw ChannelClosedException(reason ?: "Disconnected from the server.", revoked)
        val id = nextId.incrementAndGet()
        val reply = CompletableDeferred<Reply>()
        pending[id] = reply
        try {
            withContext(Dispatchers.IO) {
                send(JSONObject().put("t", "req").put("id", id).put("m", method).put("p", path).put("b", body ?: JSONObject.NULL))
            }
            return withTimeout(timeoutMs) { reply.await() }
        } catch (e: TimeoutCancellationException) {
            throw SocketTimeoutException("The server did not answer in time.")
        } finally {
            pending.remove(id)
        }
    }

    private fun send(message: JSONObject) {
        val bytes = message.toString().toByteArray(Charsets.UTF_8)
        try {
            synchronized(writeLock) {
                duplex.output.write(cipher.seal(bytes))
                duplex.output.flush()
            }
        } catch (e: IOException) {
            shutdown(e.message ?: "The connection dropped.")
            throw ChannelClosedException(reason ?: "The connection dropped.", revoked)
        } finally {
            bytes.fill(0)
        }
    }

    private fun readLoop() {
        try {
            while (!isClosed) {
                val plain = cipher.read(input)
                val message = try { JSONObject(String(plain, Charsets.UTF_8)) } finally { plain.fill(0) }
                lastHeard = System.currentTimeMillis()
                when (message.optString("t")) {
                    "res" -> pending.remove(message.optInt("id"))
                        ?.complete(Reply(message.optInt("s", 500), message.optJSONObject("b") ?: JSONObject()))
                    "bye" -> {
                        revoked = message.optString("reason") == "revoked"
                        reason = if (revoked) "This phone was removed from the server." else "The server closed the connection."
                    }
                }
            }
        } catch (e: Exception) {
            if (!isClosed) shutdown(reason ?: when (e) {
                is EOFException -> "The server closed the connection."
                is javax.crypto.AEADBadTagException -> "A message from the server failed its integrity check."
                else -> e.message ?: "The connection dropped."
            })
        } finally {
            shutdown(reason ?: "Disconnected from the server.")
        }
    }

    private fun pingLoop() {
        var lastPing = 0L
        var seq = 0
        while (!isClosed) {
            try { Thread.sleep(5_000) } catch (_: InterruptedException) { return }
            val now = System.currentTimeMillis()
            // Two missed pings: the path is dead even if neither TCP stack has noticed yet.
            if (now - lastHeard > 50_000) { shutdown("The server stopped answering."); return }
            if (now - lastHeard > 20_000 && now - lastPing > 20_000) {
                lastPing = now
                runCatching { send(JSONObject().put("t", "ping").put("id", --seq)) }
            }
        }
    }

    private fun shutdown(why: String) {
        synchronized(this) {
            if (isClosed) return
            isClosed = true
            if (reason == null) reason = why
        }
        duplex.close()
        val error = ChannelClosedException(reason ?: why, revoked)
        pending.values.forEach { it.completeExceptionally(error) }
        pending.clear()
    }

    override fun close() = shutdown("Closed.")
}
