package com.vibecode.mobile.data

import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.junit.AfterClass
import org.junit.Assert.*
import org.junit.Assume.assumeTrue
import org.junit.BeforeClass
import org.junit.Test
import java.io.File
import java.net.InetSocketAddress
import java.net.Socket
import java.nio.file.Files
import java.util.Base64
import java.util.concurrent.TimeUnit

/**
 * The Kotlin client against the real vibecode-server.js (under Node, with the scripted Claude CLI). This is the test
 * that proves the two halves of VIBECODE-VPS/1 - written in two languages - actually agree, byte for byte.
 */
class ServerInteropTest {
    companion object {
        private lateinit var root: File
        private var server: Process? = null
        private val port = 41000 + (Math.random() * 15000).toInt()
        private val device = SoftwareSigner()
        private lateinit var serverKey: ByteArray
        private lateinit var cwd: String

        private fun repo(): File = File(System.getProperty("vibecode.repo") ?: "..").absoluteFile
        private fun script() = File(repo(), "server/payload/vps/vibecode-server.js")
        private fun fake() = File(repo(), "server/test/fake-claude.js")
        private fun nodeAvailable() = runCatching { ProcessBuilder("node", "--version").start().waitFor(20, TimeUnit.SECONDS) }.getOrDefault(false)

        private fun node(vararg args: String): String {
            val p = ProcessBuilder(listOf("node", script().path) + args + listOf("--data", File(root, "data").path))
                .redirectErrorStream(true).also { env(it) }.start()
            val out = p.inputStream.bufferedReader().readText()
            check(p.waitFor(60, TimeUnit.SECONDS) && p.exitValue() == 0) { "node ${args.toList()} failed: $out" }
            return out.trim().lines().last()
        }

        private fun env(pb: ProcessBuilder) {
            val e = pb.environment()
            e.keys.filter { it.startsWith("CLAUDE_CODE_") || it == "CLAUDECODE" || it == "ANTHROPIC_API_KEY" }.forEach { e.remove(it) }
            e["VIBECODE_CLAUDE"] = fake().path
            e["FAKE_CLAUDE_STATE"] = File(root, "fake-state.json").path
        }

        @BeforeClass @JvmStatic fun start() {
            assumeTrue("Node.js is needed for the interop test", nodeAvailable() && script().isFile)
            root = Files.createTempDirectory("vibecode-interop").toFile()
            // Signed in from the start; sign-in itself is covered by the server's own suite.
            File(root, "fake-state.json").writeText("{\"loggedIn\":true}")
            val info = org.json.JSONObject(node("init", "--port", port.toString(), "--workspace", File(root, "ws").path))
            serverKey = Base64.getDecoder().decode(info.getString("serverKey"))
            node("add-device", "--key", Base64.getEncoder().encodeToString(device.publicKey.encoded), "--name", "Kotlin test")
            cwd = File(root, "ws/demo").apply { mkdirs() }.path
            server = ProcessBuilder("node", script().path, "serve", "--data", File(root, "data").path)
                .redirectErrorStream(true).redirectOutput(File(root, "server.out")).also { env(it) }.start()
            repeat(100) {
                if (runCatching { Socket().use { s -> s.connect(InetSocketAddress("127.0.0.1", port), 300) } }.isSuccess) return
                Thread.sleep(100)
            }
            error("server did not start")
        }

        @AfterClass @JvmStatic fun stop() {
            server?.destroy()
            server?.waitFor(10, TimeUnit.SECONDS)
            if (::root.isInitialized) root.deleteRecursively()
        }
    }

    private fun open(signer: EcSigner = device, pin: ByteArray = serverKey) =
        VpsChannel.open(DirectDialer("127.0.0.1", port), pin, signer, "Kotlin test", "test")

    @Test fun handshakeAndWelcome() {
        open().use { channel ->
            assertEquals("VIBECODE-VPS/1", channel.welcome.optString("protocol"))
            assertFalse(channel.isClosed)
        }
    }

    @Test fun unknownDeviceIsRejectedBeforeAnyRequest() {
        val e = assertThrows(DeviceRejectedException::class.java) { open(signer = SoftwareSigner()) }
        assertTrue(e.message!!.contains("not authorised"))
    }

    @Test fun impostorServerIsDetected() {
        val otherKey = SoftwareSigner().publicKey.encoded
        assertThrows(ServerKeyMismatchException::class.java) { open(pin = otherKey) }
    }

    @Test fun fullChatThroughTheKotlinClient() = runBlocking<Unit> {
        open().use { channel ->
            val client = VpsClient { channel }
            val info = client.serverInfo()
            assertTrue(info.claude.installed)
            assertTrue(info.claude.loggedIn)
            val folder = client.newFolder("kotlin-${System.nanoTime()}", git = false)
            val id = client.newChat(folder.cwd, null, "default", null)
            assertTrue(id.isNotBlank())
            client.send(id, "hello from kotlin")
            var version = -1
            var messages = emptyList<Message>()
            var detail = ChatDetail()
            var summary: ChatSummary? = null
            val deadline = System.currentTimeMillis() + 20_000
            while (System.currentTimeMillis() < deadline) {
                val update = client.messages(id, version, 3)
                if (!update.unchanged) {
                    messages = update.applyTo(messages)
                    detail = update.detail ?: detail
                    summary = update.chat ?: summary
                }
                version = update.version
                if (summary?.working == false && messages.any { it.kind == "assistant" && it.text == "Hi! You said: hello from kotlin" }) break
            }
            assertTrue("assistant answered: ${messages.map { it.kind to it.text }}",
                messages.any { it.kind == "assistant" && it.text == "Hi! You said: hello from kotlin" })
            assertTrue(messages.any { it.kind == "user" && it.ordinal == 0 })
            assertTrue(detail.tokensLabel.isNotBlank())

            // A permission round trip through the Kotlin API.
            client.send(id, "please edit the file")
            var perm: Message? = null
            val permDeadline = System.currentTimeMillis() + 20_000
            while (perm == null && System.currentTimeMillis() < permDeadline) {
                val update = client.messages(id, version, 3)
                if (!update.unchanged) messages = update.applyTo(messages)
                version = update.version
                perm = messages.firstOrNull { it.kind == "perm" && it.status == "pending" }
            }
            assertNotNull("permission card arrived", perm)
            assertTrue(perm!!.diff.any { it.kind == "add" })
            client.respondToPermission(id, perm.requestId, allow = true)
            val doneDeadline = System.currentTimeMillis() + 20_000
            while (System.currentTimeMillis() < doneDeadline && messages.none { it.text == "Edited hello.txt." }) {
                val update = client.messages(id, version, 3)
                if (!update.unchanged) messages = update.applyTo(messages)
                version = update.version
            }
            assertTrue(messages.any { it.kind == "assistant" && it.text == "Edited hello.txt." })

            // A question card carries each option's description alongside its label, and the answer gets back.
            client.send(id, "ask me a question")
            var question: Message? = null
            val questionDeadline = System.currentTimeMillis() + 20_000
            while (question == null && System.currentTimeMillis() < questionDeadline) {
                val update = client.messages(id, version, 3)
                if (!update.unchanged) messages = update.applyTo(messages)
                version = update.version
                question = messages.firstOrNull { it.kind == "perm" && it.permKind == "question" && it.status == "pending" }
            }
            assertNotNull("question card arrived", question)
            val asked = question!!.questions.single()
            assertEquals("Which colour?", asked.question)
            assertEquals(listOf("Red", "Blue"), asked.options)
            assertEquals(listOf("warm", "cool"), asked.descriptions)
            assertEquals("Which colour?", messages.first { it.kind == "tool" && it.name == "AskUserQuestion" }.summary)
            client.answerQuestion(id, question.requestId, listOf(Triple("Which colour?", listOf("Blue"), "")))
            val answerDeadline = System.currentTimeMillis() + 20_000
            while (System.currentTimeMillis() < answerDeadline && messages.none { it.text == "You picked Blue." }) {
                val update = client.messages(id, version, 3)
                if (!update.unchanged) messages = update.applyTo(messages)
                version = update.version
            }
            assertTrue(messages.any { it.kind == "assistant" && it.text == "You picked Blue." })

            val list = client.chats(-1, 0)
            assertTrue(ChatSummary.list(list.optJSONArray("chats")).any { it.id == id })
            val bad = runCatching { client.setModel(id, "not-a-model") }.exceptionOrNull()
            assertTrue(bad is ServerException && bad.status == 400)
        }
    }

    @Test fun requestsAreMultiplexed() = runBlocking<Unit> {
        open().use { channel ->
            val client = VpsClient { channel }
            // A 6-second long poll and a quick request share the channel; the quick one must not wait behind it.
            val poll = async { client.chats(client.chats(-1, 0).optInt("version"), 6) }
            delay(200)
            val t0 = System.currentTimeMillis()
            client.serverInfo()
            assertTrue("answered while a long poll was open", System.currentTimeMillis() - t0 < 3_000)
            poll.await()
        }
    }
}
