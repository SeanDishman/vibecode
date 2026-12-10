package com.vibecode.mobile.data

import org.json.JSONArray
import org.json.JSONObject
import java.net.URLEncoder
import java.security.MessageDigest

/** An image attached to a prompt, already compressed by the phone. */
class ImageAttachment(val mimeType: String, val base64: String)

data class SendResult(val queued: Boolean, val steered: Boolean)

data class LoginStart(val loginId: String, val url: String)

/**
 * The phone's half of the server API. Every call is one request over the shared [VpsChannel]: encrypted, inside the
 * SSH tunnel, after the device proof - there is no way to reach any of these without having passed the handshake.
 */
class VpsClient(private val channel: suspend () -> ApiLink) {
    companion object {
        /** The server's long-poll ceiling is 30 s; stay inside it so the server, not the phone, decides. */
        const val POLL_SECONDS = 25
    }

    private suspend fun call(method: String, path: String, body: JSONObject? = null, timeoutMs: Long = 60_000): JSONObject {
        val reply = channel().request(method, path, body, timeoutMs)
        if (reply.status !in 200..299) {
            throw ServerException(reply.status, reply.body.optString("error").ifBlank { describe(reply.status) })
        }
        return reply.body
    }

    private fun describe(status: Int) = when (status) {
        400 -> "The server would not accept that."
        403 -> "The server refused that."
        404 -> "That is no longer on the server."
        409 -> "The server is not ready for that yet."
        else -> "The server replied with an error ($status)."
    }

    private fun String.esc(): String = URLEncoder.encode(this, "UTF-8").replace("+", "%20")
    private fun chat(id: String) = "/api/chats/${id.esc()}"

    // ---------------- server ----------------

    suspend fun serverInfo(): ServerInfo = ServerInfo.from(call("GET", "/api/server"))

    suspend fun devices(): List<DeviceInfo> = call("GET", "/api/devices").optJSONArray("devices").mapObjects {
        DeviceInfo(it.optString("id"), it.optString("name"), it.optString("added"), it.optStringOrNull("lastSeen").orEmpty(), it.optBoolean("current"))
    }

    suspend fun removeDevice(id: String) { call("POST", "/api/devices/remove", JSONObject().put("id", id)) }

    /** Removes this phone from the server. The connection closes right after. */
    suspend fun unpair() { call("POST", "/api/unpair", JSONObject()) }

    suspend fun renameServer(name: String) { call("POST", "/api/server/settings", JSONObject().put("name", name)) }

    /** Ships the server script bundled in this app; the server verifies the checksum and restarts itself. */
    suspend fun updateServer(script: ByteArray) {
        val sha = MessageDigest.getInstance("SHA-256").digest(script).joinToString("") { "%02x".format(it) }
        call("POST", "/api/server/update", JSONObject().put("script", script.toBase64()).put("sha256", sha), 60_000)
    }

    // ---------------- Claude account ----------------

    suspend fun claudeStatus(): ClaudeStatus = ClaudeStatus.from(call("GET", "/api/claude/status", timeoutMs = 45_000))

    suspend fun claudeLoginStart(console: Boolean): LoginStart {
        val o = call("POST", "/api/claude/login", JSONObject().put("method", if (console) "console" else "claudeai"), 45_000)
        return LoginStart(o.optString("loginId"), o.optString("url"))
    }

    suspend fun claudeLoginCode(loginId: String, code: String): ClaudeStatus =
        ClaudeStatus.from(call("POST", "/api/claude/login/code", JSONObject().put("loginId", loginId).put("code", code), 120_000).optJSONObject("status"))

    suspend fun claudeLoginCancel() { call("POST", "/api/claude/login/cancel", JSONObject()) }

    suspend fun claudeLogout() { call("POST", "/api/claude/logout", JSONObject(), 45_000) }

    suspend fun setApiKey(key: String?) { call("POST", "/api/claude/apikey", JSONObject().put("key", key ?: JSONObject.NULL)) }

    suspend fun setToken(token: String?) { call("POST", "/api/claude/token", JSONObject().put("token", token ?: JSONObject.NULL)) }

    suspend fun updateClaude(): String = call("POST", "/api/claude/update", JSONObject(), 330_000).optString("output")

    // ---------------- projects and files ----------------

    suspend fun folders(): FolderList = FolderList.from(call("GET", "/api/folders"))

    suspend fun newFolder(name: String, git: Boolean): Folder {
        val o = call("POST", "/api/folders/new", JSONObject().put("name", name).put("git", git))
        return Folder(o.optString("cwd"), o.optString("name"), git)
    }

    suspend fun cloneRepo(url: String): Folder {
        val o = call("POST", "/api/folders/clone", JSONObject().put("url", url), 11 * 60_000)
        return Folder(o.optString("cwd"), o.optString("name"), true)
    }

    suspend fun readFile(path: String, cwd: String): FileContent {
        val o = call("GET", "/api/files?path=${path.esc()}&cwd=${cwd.esc()}")
        return FileContent(o.optString("path"), o.optString("name"), o.optLong("size"), o.optBoolean("truncated"),
            o.optBoolean("binary"), o.optString("text"))
    }

    // ---------------- chats ----------------

    suspend fun chats(version: Int, waitSeconds: Int): JSONObject =
        call("GET", "/api/chats?v=$version&wait=$waitSeconds", timeoutMs = (waitSeconds + 20) * 1000L)

    suspend fun messages(chatId: String, version: Int, waitSeconds: Int): TranscriptUpdate {
        val o = call("GET", "${chat(chatId)}/messages?v=$version&wait=$waitSeconds", timeoutMs = (waitSeconds + 20) * 1000L)
        val items = o.optJSONArray("items")
        return TranscriptUpdate(
            version = o.optInt("version"),
            unchanged = o.optBoolean("unchanged"),
            total = o.optInt("total"),
            base = o.optInt("base"),
            items = (0 until (items?.length() ?: 0)).map { Message.from(items!!.getJSONObject(it)) },
            chat = o.optJSONObject("chat")?.let { ChatSummary.from(it) },
            detail = o.optJSONObject("detail")?.let { ChatDetail.from(it) },
        )
    }

    suspend fun options(chatId: String): ChatOptions = ChatOptions.from(call("GET", "${chat(chatId)}/options"))

    /** [provider] and [accountId] pick one of the PC's own logins (desktop mode); a VPS server runs Claude only.
     *  [team] starts it as an agent team, with the robot on (PC only). */
    suspend fun newChat(cwd: String, title: String?, mode: String?, model: String?,
                        provider: String = "claude", accountId: String? = null, team: Boolean = false): String {
        val body = JSONObject().put("cwd", cwd).put("provider", provider).put("title", title.orEmpty())
            .put("mode", mode ?: JSONObject.NULL).put("model", model ?: JSONObject.NULL)
        if (accountId != null) body.put("accountId", accountId)
        if (team) body.put("team", true)
        return call("POST", "/api/chats/new", body).optString("id")
    }

    // ---------------- phone app updates (PC only) ----------------

    /** Whether the PC has a newer phone app for this phone (Phone window > Developer > Auto-update). [build] is the one
     *  baked into this copy; the answer says "available" with the update's size and SHA-256 when this phone should update. */
    suspend fun appUpdate(build: String): JSONObject = call("GET", "/api/app/update?build=${build.esc()}")

    /** One piece of this phone's update, base64 in "data", starting at [offset]. */
    suspend fun appUpdateChunk(build: String, offset: Long): JSONObject =
        call("GET", "/api/app/update/chunk?build=${build.esc()}&offset=$offset", timeoutMs = 120_000)

    /** The composer's robot: a free teammate takes each prompt, and a new one joins when all are busy (PC only). */
    suspend fun setTeam(chatId: String, on: Boolean) { call("POST", "${chat(chatId)}/team", JSONObject().put("on", on)) }

    /** The composer's three agents: each prompt goes to a group of teammates at once. Needs the robot (PC only). */
    suspend fun setSwarm(chatId: String, on: Boolean) { call("POST", "${chat(chatId)}/swarm", JSONObject().put("on", on)) }

    suspend fun send(chatId: String, text: String, images: List<ImageAttachment> = emptyList(), steer: Boolean = false): SendResult {
        val body = JSONObject().put("text", text).put("steer", steer)
        if (images.isNotEmpty()) {
            body.put("images", JSONArray().apply { images.forEach { put(JSONObject().put("type", it.mimeType).put("data", it.base64)) } })
        }
        val o = call("POST", "${chat(chatId)}/send", body, 90_000)
        return SendResult(o.optBoolean("queued"), o.optBoolean("steered"))
    }

    suspend fun stop(chatId: String) { call("POST", "${chat(chatId)}/stop", JSONObject()) }

    suspend fun respondToPermission(chatId: String, requestId: String, allow: Boolean, always: Boolean = false) {
        call("POST", "${chat(chatId)}/permission", JSONObject().put("requestId", requestId).put("allow", allow).put("always", always))
    }

    /** Answers an AskUserQuestion card: each question's text, the labels chosen, and any typed answer. */
    suspend fun answerQuestion(chatId: String, requestId: String, answers: List<Triple<String, List<String>, String>>) {
        val array = JSONArray()
        answers.forEach { (question, choices, custom) ->
            array.put(JSONObject().put("q", question).put("choices", JSONArray(choices)).put("custom", custom))
        }
        call("POST", "${chat(chatId)}/answer", JSONObject().put("requestId", requestId).put("answers", array))
    }

    suspend fun decidePlan(chatId: String, requestId: String, approve: Boolean, autoAccept: Boolean, feedback: String) {
        call("POST", "${chat(chatId)}/plan", JSONObject().put("requestId", requestId).put("approve", approve)
            .put("autoAccept", autoAccept).put("feedback", feedback))
    }

    suspend fun setModel(chatId: String, model: String?) {
        call("POST", "${chat(chatId)}/model", JSONObject().put("model", model ?: JSONObject.NULL))
    }

    suspend fun setEffort(chatId: String, effort: String?) {
        call("POST", "${chat(chatId)}/effort", JSONObject().put("effort", effort ?: JSONObject.NULL))
    }

    suspend fun setMode(chatId: String, mode: String) { call("POST", "${chat(chatId)}/mode", JSONObject().put("mode", mode)) }

    /** A recording from the phone's microphone, transcribed by the PC's own speech engine. [audioBase64] is AAC in an
     *  MPEG-4 container. Local transcription on the PC can take a while, hence the long timeout. */
    suspend fun transcribe(audioBase64: String): String =
        call("POST", "/api/transcribe", JSONObject().put("audio", audioBase64), timeoutMs = 180_000).optString("text")

    suspend fun setFastMode(chatId: String, on: Boolean) { call("POST", "${chat(chatId)}/fast", JSONObject().put("on", on)) }

    suspend fun sendQueuedNow(chatId: String, ordinal: Int) = queue(chatId, ordinal, "send")

    suspend fun cancelQueued(chatId: String, ordinal: Int) = queue(chatId, ordinal, "cancel")

    private suspend fun queue(chatId: String, ordinal: Int, action: String) {
        call("POST", "${chat(chatId)}/queue", JSONObject().put("ord", ordinal).put("action", action))
    }

    suspend fun togglePin(chatId: String): Boolean = call("POST", "${chat(chatId)}/pin", JSONObject()).optBoolean("pinned")

    suspend fun rename(chatId: String, title: String) { call("POST", "${chat(chatId)}/title", JSONObject().put("title", title)) }

    suspend fun close(chatId: String) { call("POST", "${chat(chatId)}/close", JSONObject()) }

    suspend fun delete(chatId: String) { call("POST", "${chat(chatId)}/delete", JSONObject()) }

    suspend fun compact(chatId: String) { call("POST", "${chat(chatId)}/compact", JSONObject()) }
}
