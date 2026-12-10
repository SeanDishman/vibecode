package com.vibecode.mobile.data

import org.json.JSONArray
import org.json.JSONObject
import java.io.IOException

/** One chat as it appears in the list. Mirrors Chat.summary() in vibecode-server.js. */
data class ChatSummary(
    val id: String,
    val title: String,
    val provider: String,
    val providerLabel: String,
    val folder: String,
    val cwd: String,
    val status: String,
    val working: Boolean,
    val queued: Boolean,
    val pinned: Boolean,
    val model: String,
    val attention: Boolean,
    val messages: Int,
    val preview: String,
    val mode: String,
    val modeLabel: String,
    val effort: String?,
    val fast: Boolean,
    val canFast: Boolean,
    val interrupt: Boolean,
    val todosDone: Int,
    val todosTotal: Int,
    val updatedAt: Long = 0,
    val authNeeded: Boolean = false,
    /** Set on an agent in a Bridge, agent team or swarm on the PC; null for an ordinary chat. */
    val team: TeamInfo? = null,
    /** The name the agent gave itself in its team ("Zephyrine"), its seat, and the task title it set. */
    val agentName: String = "",
    val agentRole: String = "",
    val taskTitle: String = "",
) {
    val hasTodos: Boolean get() = todosTotal > 0

    companion object {
        fun from(o: JSONObject) = ChatSummary(
            id = o.optString("id"),
            title = o.optString("title"),
            provider = o.optString("provider"),
            providerLabel = o.optString("providerLabel"),
            folder = o.optString("folder"),
            cwd = o.optString("cwd"),
            status = o.optString("status"),
            working = o.optBoolean("working"),
            queued = o.optBoolean("queued"),
            pinned = o.optBoolean("pinned"),
            model = o.optString("model"),
            attention = o.optBoolean("attention"),
            messages = o.optInt("messages"),
            preview = o.optString("preview"),
            mode = o.optString("mode"),
            modeLabel = o.optString("modeLabel"),
            effort = o.optStringOrNull("effort"),
            fast = o.optBoolean("fast"),
            canFast = o.optBoolean("canFast"),
            interrupt = o.optBoolean("interrupt"),
            todosDone = o.optInt("todosDone"),
            todosTotal = o.optInt("todosTotal"),
            updatedAt = o.optLong("updatedAt"),
            authNeeded = o.optBoolean("authNeeded"),
            team = o.optJSONObject("team")?.let { TeamInfo(it.optString("id"), it.optString("label"), it.optBoolean("swarm"), it.optInt("size")) },
            agentName = o.optString("agentName"),
            agentRole = o.optString("agentRole"),
            taskTitle = o.optString("taskTitle"),
        )

        fun list(array: JSONArray?): List<ChatSummary> =
            (0 until (array?.length() ?: 0)).map { from(array!!.getJSONObject(it)) }
    }
}

/** A Bridge, agent team or agent swarm running on the PC, as one group in the chat list. */
data class TeamInfo(val id: String, val label: String, val swarm: Boolean, val size: Int)

/** One question inside an AskUserQuestion card. [descriptions] runs parallel to [options]; blank where none was given. */
data class AgentQuestion(
    val question: String,
    val multi: Boolean,
    val options: List<String>,
    val descriptions: List<String> = emptyList(),
) {
    fun description(index: Int): String = descriptions.getOrNull(index).orEmpty()
}

/** One line of a diff: kind is add, del or ctx. */
data class DiffLine(val kind: String, val text: String)

/** One entry in the agent's task list. */
data class TodoEntry(val status: String, val text: String) {
    val done: Boolean get() = status == "completed"
    val active: Boolean get() = status == "in_progress"
}

/** A prompt waiting to be sent when the current turn finishes. */
data class QueueEntry(val ordinal: Int, val text: String)

/** A file the agent created or edited this session. */
data class FileEntry(val path: String, val name: String, val writes: Int)

/**
 * The non-transcript state of an open chat: task list, send queue, touched files, usage and the model pills.
 * Arrives alongside the transcript and is versioned with it, so a todo flipping to done wakes the poll.
 */
data class ChatDetail(
    val todos: List<TodoEntry> = emptyList(),
    val queue: List<QueueEntry> = emptyList(),
    val files: List<FileEntry> = emptyList(),
    val model: String? = null,
    val modelLabel: String = "",
    val effort: String? = null,
    val effortLabel: String = "",
    val mode: String = "",
    val modeLabel: String = "",
    val fast: Boolean = false,
    val canFast: Boolean = false,
    val canFastNow: Boolean = false,
    val tokensIn: Long = 0,
    val tokensOut: Long = 0,
    val tokensLabel: String = "",
    val cost: Double = 0.0,
    val costLabel: String = "",
    val canInterrupt: Boolean = false,
    val canSendQueuedNow: Boolean = false,
    val canSteer: Boolean = false,
    val status: String = "",
    val authNeeded: Boolean = false,
    /** The PC composer's robot (agent team) and three-agent (swarm) switches; a VPS server has neither. */
    val teamMode: Boolean = false,
    val canTeam: Boolean = false,
    val swarmMode: Boolean = false,
    val canSwarm: Boolean = false,
    val swarmCount: Int = 0,
) {
    val todosDone: Int get() = todos.count { it.done }

    companion object {
        fun from(o: JSONObject?): ChatDetail {
            if (o == null) return ChatDetail()
            return ChatDetail(
                todos = o.optJSONArray("todos").mapObjects { TodoEntry(it.optString("s"), it.optString("t")) },
                queue = o.optJSONArray("queue").mapObjects { QueueEntry(it.optInt("ord"), it.optString("t")) },
                files = o.optJSONArray("files").mapObjects { FileEntry(it.optString("p"), it.optString("n"), it.optInt("w")) },
                model = o.optStringOrNull("model"),
                modelLabel = o.optString("modelLabel"),
                effort = o.optStringOrNull("effort"),
                effortLabel = o.optString("effortLabel"),
                mode = o.optString("mode"),
                modeLabel = o.optString("modeLabel"),
                fast = o.optBoolean("fast"),
                canFast = o.optBoolean("canFast"),
                canFastNow = o.optBoolean("canFastNow"),
                tokensIn = o.optDouble("tokensIn", 0.0).toLong(),
                tokensOut = o.optDouble("tokensOut", 0.0).toLong(),
                tokensLabel = o.optString("tokensLabel"),
                cost = o.optDouble("cost", 0.0),
                costLabel = o.optString("costLabel"),
                canInterrupt = o.optBoolean("canInterrupt"),
                canSendQueuedNow = o.optBoolean("canSendQueuedNow"),
                canSteer = o.optBoolean("canSteer"),
                status = o.optString("status"),
                authNeeded = o.optBoolean("authNeeded"),
                teamMode = o.optBoolean("teamMode"),
                canTeam = o.optBoolean("canTeam"),
                swarmMode = o.optBoolean("swarmMode"),
                canSwarm = o.optBoolean("canSwarm"),
                swarmCount = o.optInt("swarmCount"),
            )
        }
    }
}

/** One selectable model in the chat's picker. */
data class ModelOption(val value: String, val label: String, val description: String, val fast: Boolean)

/** One reasoning-effort tier. [value] is null for the model's Auto default. */
data class EffortOption(val value: String?, val label: String, val description: String, val rank: Int, val steps: Int)

/** A slash command the CLI advertises for this chat. */
data class SlashCommand(val name: String, val description: String, val hint: String)

/** Everything the chat's control sheet needs. Fetched on demand - these change rarely. */
data class ChatOptions(
    val models: List<ModelOption> = emptyList(),
    val efforts: List<EffortOption> = emptyList(),
    val commands: List<SlashCommand> = emptyList(),
    val model: String? = null,
    val effort: String? = null,
    val mode: String = "",
    val fast: Boolean = false,
    val canFast: Boolean = false,
    val provider: String = "",
) {
    companion object {
        fun from(o: JSONObject) = ChatOptions(
            models = o.optJSONArray("models").mapObjects {
                ModelOption(it.optString("value"), it.optString("label"), it.optString("description"), it.optBoolean("fast"))
            },
            efforts = o.optJSONArray("efforts").mapObjects {
                EffortOption(it.optStringOrNull("value"), it.optString("label"), it.optString("description"), it.optInt("rank"), it.optInt("steps"))
            },
            commands = o.optJSONArray("commands").mapObjects {
                SlashCommand(it.optString("name"), it.optString("description"), it.optString("hint"))
            },
            model = o.optStringOrNull("model"),
            effort = o.optStringOrNull("effort"),
            mode = o.optString("mode"),
            fast = o.optBoolean("fast"),
            canFast = o.optBoolean("canFast"),
            provider = o.optString("provider"),
        )
    }
}

/** A project folder on the server. */
data class Folder(val cwd: String, val name: String, val git: Boolean = false)

/** One AI the PC can start a chat with, as its New chat panel lists it. */
data class ProviderChoice(val id: String, val label: String, val detail: String, val usable: Boolean)

/** One of the PC's own logins or keys. A chat started with it runs on the PC, so the phone never signs in. */
data class AccountChoice(
    val provider: String,
    val id: String,
    val label: String,
    val detail: String,
    val usable: Boolean,
    val isDefault: Boolean = false,
    val atLimit: Boolean = false,
)

/** The server's answer to "where could I start something?". */
data class FolderList(
    val folders: List<Folder> = emptyList(),
    val preferred: String = "",
    val defaultProvider: String = "claude",
    val root: String = "",
    /** Desktop mode only: the PC's AIs and accounts. Empty from a VPS server, which runs Claude alone. */
    val providers: List<ProviderChoice> = emptyList(),
    val accounts: List<AccountChoice> = emptyList(),
) {
    /** The account a new chat of [provider] starts with unless the user picks another: the PC's default login. */
    fun defaultAccount(provider: String): AccountChoice? {
        val usable = accounts.filter { it.provider == provider && it.usable }
        return usable.firstOrNull { it.isDefault } ?: usable.firstOrNull()
    }

    companion object {
        fun from(o: JSONObject) = FolderList(
            folders = o.optJSONArray("folders").mapObjects { Folder(it.optString("cwd"), it.optString("name"), it.optBoolean("git")) },
            preferred = o.optString("preferred"),
            defaultProvider = o.optString("defaultProvider").ifBlank { "claude" },
            root = o.optString("root"),
            providers = o.optJSONArray("providers").mapObjects {
                ProviderChoice(it.optString("id"), it.optString("label"), it.optString("detail"), it.optBoolean("usable"))
            },
            accounts = o.optJSONArray("accounts").mapObjects {
                AccountChoice(it.optString("provider"), it.optString("id"), it.optString("label"), it.optString("detail"),
                    it.optBoolean("usable"), it.optBoolean("default"), it.optBoolean("atLimit"))
            },
        )
    }
}

/**
 * One transcript row, already flattened by the server so the phone never re-implements grouping rules.
 */
data class Message(
    val kind: String,
    val text: String = "",
    val name: String = "",
    val status: String = "",
    val summary: String = "",
    val live: Boolean = false,
    val error: Boolean = false,
    val agent: Boolean = false,
    val added: Int = 0,
    val removed: Int = 0,
    val attachments: Int = 0,
    val level: String = "",
    val requestId: String = "",
    val permKind: String = "",
    val quiet: Boolean = true,
    val questions: List<AgentQuestion> = emptyList(),
    /** Position among this chat's user prompts (or queued prompts). -1 for every other row. */
    val ordinal: Int = -1,
    /** Whether this permission offers a rule to remember, i.e. whether "Always allow" is real here. */
    val canAlways: Boolean = false,
    val diff: List<DiffLine> = emptyList(),
    /** A prompt that was steered into a running turn rather than queued. */
    val steered: Boolean = false,
    /** Where the row falls among all the PC's chats: arrival order, and when a row from saved history was written
     *  (ms, 0 for a live row). A team's merged view orders by these, as the desktop's shared terminal does. */
    val seq: Long = 0,
    val at: Long = 0,
    /** In a team's merged view, the agent this row came from; blank in an ordinary chat. */
    val speaker: String = "",
) {
    companion object {
        fun from(o: JSONObject): Message {
            val questions = o.optJSONArray("questions").mapObjects { q ->
                val options = q.optJSONArray("options")
                val descs = q.optJSONArray("descs")
                AgentQuestion(
                    question = q.optString("q"),
                    multi = q.optBoolean("multi"),
                    options = (0 until (options?.length() ?: 0)).map { options!!.getString(it) },
                    descriptions = (0 until (descs?.length() ?: 0)).map { descs!!.optString(it) },
                )
            }
            return Message(
                kind = o.optString("k"),
                text = o.optString("t"),
                name = o.optString("n"),
                status = o.optString("st"),
                summary = o.optString("sum"),
                live = o.optBoolean("live"),
                error = o.optBoolean("err"),
                agent = o.optBoolean("agent"),
                added = o.optInt("add"),
                removed = o.optInt("del"),
                attachments = o.optInt("att"),
                level = o.optString("level"),
                requestId = o.optString("id"),
                permKind = o.optString("kind"),
                quiet = o.optBoolean("quiet", true),
                questions = questions,
                ordinal = o.optInt("ord", -1),
                canAlways = o.optBoolean("always"),
                diff = o.optJSONArray("diff").mapObjects { DiffLine(it.optString("s"), it.optString("t")) },
                steered = o.optBoolean("steer"),
                seq = o.optLong("seq"),
                at = o.optLong("at"),
            )
        }
    }
}

/**
 * An agent team or swarm as one conversation: every member's rows, in the order the PC's shared terminal shows them.
 * Rows from saved history come first, by when they were written; live rows follow in arrival order. A PC too old to
 * send the order keeps each member's rows together, in roster order. Each row names its agent.
 */
fun mergeTeamTranscript(members: List<Pair<String, List<Message>>>): List<Message> {
    val tagged = members.flatMapIndexed { member, (name, rows) ->
        rows.mapIndexed { index, row -> Triple(row.copy(speaker = name), member, index) }
    }
    val ordered = tagged.any { it.first.seq > 0 }
    return (if (!ordered) tagged else tagged.sortedWith(compareBy<Triple<Message, Int, Int>>(
        { if (it.first.at > 0) 0 else 1 }, { it.first.at }, { it.first.seq }, { it.second }, { it.third })))
        .map { it.first }
}

/**
 * One transcript poll. The server only resends from [base] onward, so applying an update is a splice rather than a
 * replace - a long transcript is not re-downloaded every time a streaming message grows by a word.
 */
data class TranscriptUpdate(
    val version: Int,
    val unchanged: Boolean,
    val total: Int,
    val base: Int,
    val items: List<Message>,
    val chat: ChatSummary?,
    val detail: ChatDetail?,
) {
    fun applyTo(existing: List<Message>): List<Message> {
        if (unchanged) return existing
        // Never accept a tail as a complete transcript: ask for a fresh snapshot instead.
        if (base < 0 || base > existing.size || total < base || items.size != total - base) {
            throw TranscriptOutOfSyncException()
        }
        return existing.take(base) + items
    }
}

class TranscriptOutOfSyncException : IOException("Refreshing the chat after an incomplete update.")

/** What `claude auth status` says on the server. */
data class ClaudeStatus(
    val installed: Boolean = false,
    val version: String = "",
    val loggedIn: Boolean = false,
    val authMethod: String = "none",
    val email: String = "",
    val usingApiKey: Boolean = false,
    val usingToken: Boolean = false,
) {
    val methodLabel: String get() = when {
        usingApiKey || authMethod == "api_key" -> "Anthropic API key"
        usingToken || authMethod == "oauth_token" -> "Long-lived token"
        authMethod == "none" -> "Not signed in"
        else -> "Claude subscription"
    }

    companion object {
        fun from(o: JSONObject?) = if (o == null) ClaudeStatus() else ClaudeStatus(
            installed = o.optBoolean("installed"),
            version = o.optString("version"),
            loggedIn = o.optBoolean("loggedIn"),
            authMethod = o.optString("authMethod").ifBlank { "none" },
            email = o.optStringOrNull("email").orEmpty(),
            usingApiKey = o.optBoolean("usingApiKey"),
            usingToken = o.optBoolean("usingToken"),
        )
    }
}

/** The server's own description of itself (GET /api/server). */
data class ServerInfo(
    val name: String = "",
    val hostname: String = "",
    val version: String = "",
    val node: String = "",
    val distro: String = "",
    val arch: String = "",
    val user: String = "",
    val workspace: String = "",
    val uptimeServer: Long = 0,
    val uptimeHost: Long = 0,
    val load: List<Double> = emptyList(),
    val memTotal: Long = 0,
    val memFree: Long = 0,
    val cpus: Int = 0,
    val diskFreeKb: Long = 0,
    val diskTotalKb: Long = 0,
    val devices: Int = 0,
    val chats: Int = 0,
    val running: Int = 0,
    val claude: ClaudeStatus = ClaudeStatus(),
    val systemd: Boolean = false,
) {
    companion object {
        fun from(o: JSONObject) = ServerInfo(
            name = o.optString("name"),
            hostname = o.optString("hostname"),
            version = o.optString("version"),
            node = o.optString("node"),
            distro = o.optString("distro"),
            arch = o.optString("arch"),
            user = o.optString("user"),
            workspace = o.optString("workspace"),
            uptimeServer = o.optLong("uptimeServer"),
            uptimeHost = o.optLong("uptimeHost"),
            load = o.optJSONArray("load")?.let { a -> (0 until a.length()).map { a.optDouble(it) } }.orEmpty(),
            memTotal = o.optLong("memTotal"),
            memFree = o.optLong("memFree"),
            cpus = o.optInt("cpus"),
            diskFreeKb = o.optJSONObject("disk")?.optLong("freeKb") ?: 0,
            diskTotalKb = o.optJSONObject("disk")?.optLong("totalKb") ?: 0,
            devices = o.optInt("devices"),
            chats = o.optInt("chats"),
            running = o.optInt("running"),
            claude = ClaudeStatus.from(o.optJSONObject("claude")),
            systemd = o.optBoolean("systemd"),
        )
    }
}

/** A phone enrolled on the server. */
data class DeviceInfo(val id: String, val name: String, val added: String, val lastSeen: String, val current: Boolean)

/** A file read back for the viewer. */
data class FileContent(val path: String, val name: String, val size: Long, val truncated: Boolean, val binary: Boolean, val text: String)

// ---------------- small JSON helpers ----------------

/** JSONObject.optString returns the literal string "null" for a JSON null; this returns a real null. */
internal fun JSONObject.optStringOrNull(key: String): String? =
    if (isNull(key)) null else optString(key).takeIf { it.isNotEmpty() }

internal inline fun <T> JSONArray?.mapObjects(transform: (JSONObject) -> T): List<T> {
    if (this == null) return emptyList()
    return (0 until length()).mapNotNull { i -> optJSONObject(i)?.let(transform) }
}
