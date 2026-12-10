package com.vibecode.mobile

import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.compose.runtime.*
import com.vibecode.mobile.data.*
import com.vibecode.mobile.ui.*
import org.json.JSONObject

/** Debug-only layout fixture. Every callback changes in-memory synthetic state; nothing connects anywhere. */
class UiFixtureActivity : ComponentActivity() {
    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(android.graphics.Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(android.graphics.Color.TRANSPARENT),
        )
        val scenario = intent.getStringExtra("screen") ?: "chats"
        setContent { VibeCodeTheme { Fixture(scenario) } }
    }
}

private val sampleChat = ChatSummary.from(JSONObject("""{
    "id":"fixture-chat","title":"Add rate limiting to the API and write tests",
    "provider":"claude","providerLabel":"Claude","folder":"shop-api",
    "cwd":"/home/vibecode/projects/shop-api","model":"Opus","mode":"auto",
    "modeLabel":"Auto","working":true,"attention":false,"todosTotal":5,"todosDone":2,
    "preview":"Adding a token bucket in middleware/rate-limit.ts and wiring it into the router."
}"""))

private val sampleProfile = ServerProfile("203.0.113.10", 22, "root", HostKeyPin("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAIA" + "x".repeat(40)),
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE" + "A".repeat(84), 47820, "dev-box", "vibecode", "1.0.0", 0)

/** A swarm of three and a team of two, the way the PC reports agents it runs in a Bridge. */
private fun teamAgents(): List<ChatSummary> {
    val swarm = TeamInfo("swarm-1", "Agent swarm", true, 3)
    val team = TeamInfo("team-1", "Agent team", false, 2)
    fun agent(i: Int, t: TeamInfo, name: String, task: String, working: Boolean) = sampleChat.copy(
        id = "agent-$i", title = task, team = t, agentName = name, agentRole = "Agent $i · Claude", taskTitle = task,
        working = working, attention = false, pinned = false, todosTotal = 0,
        preview = if (working) "Running the test suite against the new limiter…" else "Finished: 22/22 tests pass.")
    return listOf(
        agent(1, swarm, "Nova", "Redesign checkout", true), agent(2, swarm, "Pixel", "Checkout API", true),
        agent(3, swarm, "Quill", "Checkout tests", false),
        agent(4, team, "Zephyrine", "Phone pairs to desktop", true), agent(5, team, "Tamarind", "Bridge urgent messages", false),
    )
}

private fun fixtureState(scenario: String): UiState {
    val edit = Message("tool", name = "Edit", status = "done", summary = "src/middleware/rate-limit.ts", added = 3, removed = 1,
        diff = listOf(DiffLine("ctx", "export function limiter(opts: Options) {"), DiffLine("del", "  return next()"),
            DiffLine("add", "  const bucket = buckets.get(key) ?? fresh(opts)"), DiffLine("add", "  if (!bucket.take()) return tooMany(res)"),
            DiffLine("add", "  return next()")))
    val permission = Message("perm", name = "Bash", status = "pending", requestId = "permission", summary = "Delete the build folder", text = "rm -rf build/")
    val question = Message("perm", status = "pending", requestId = "question", permKind = "question",
        questions = listOf(AgentQuestion("Which store should back the rate limiter?", false, listOf("In-memory (single server)", "Redis (shared)"),
            listOf("Fastest, but limits reset when the server restarts", "Survives restarts and works across servers; needs Redis"))))
    val messages = when (scenario) {
        "permission" -> listOf(Message("user", "Clean the build and rebuild.", ordinal = 0), permission)
        "question" -> listOf(question)
        "plan" -> listOf(Message("perm", text = "## Plan\n1. Add a token-bucket limiter\n2. Configure per-route limits\n3. Tests for 429s",
            status = "pending", requestId = "plan", permKind = "plan"))
        "auth" -> listOf(Message("user", "say hi", ordinal = 0),
            Message("banner", level = "auth", text = "Claude is not signed in on this server. Open Server › Claude account to sign in, then send your message again."))
        else -> listOf(
            Message("user", "Add rate limiting to the API and write tests.", ordinal = 0),
            Message("thinking", "Looking at how routes are registered before choosing where the limiter goes."),
            Message("tool", name = "Read", status = "done", summary = "src/router.ts", text = "import express from 'express'\n…"),
            edit,
            Message("assistant", "**Done.** The limiter allows 60 requests a minute per key.\n\n```ts\napp.use('/api', limiter({ perMinute: 60 }))\n```"),
            Message("user", "use a sliding window instead", ordinal = 1, steered = true),
            Message("pending", quiet = true),
        )
    }
    val sheet = when (scenario) { "controls" -> Sheet.Controls; "todos" -> Sheet.Todos; "files" -> Sheet.Files; "commands" -> Sheet.Commands; else -> Sheet.None }
    // "pc-*" and "team" are an app built by the PC for itself: its AIs, logins and team switches come from the PC.
    val pc = scenario.startsWith("pc-") || scenario == "team"
    // The swarm of three as one conversation, in the order the PC's shared terminal shows it.
    val teamRows = if (scenario != "team") null else mergeTeamTranscript(listOf(
        "Nova" to listOf(Message("user", "Redesign the checkout page and make the tests pass.", ordinal = 0, seq = 1),
            Message("assistant", "I'll take the layout and the payment form.", seq = 4),
            Message("tool", name = "Edit", status = "done", summary = "src/checkout/Page.tsx", added = 42, removed = 17, seq = 7)),
        "Pixel" to listOf(Message("assistant", "Taking the checkout API: totals, tax and the order endpoint.", seq = 5),
            Message("tool", name = "Bash", status = "running", summary = "npm test -- checkout-api", seq = 8)),
        "Quill" to listOf(Message("assistant", "I'll write the end-to-end checkout tests once the API settles.", seq = 6),
            Message("tool", name = "Read", status = "done", summary = "tests/checkout.spec.ts", seq = 9),
            Message("assistant", "**22/22 checkout tests pass** against Pixel's new endpoint.", seq = 10)),
    ))
    return UiState(
        screen = if (scenario == "team") Screen.Team("swarm-1", "agent-1") else Screen.Chat(sampleChat.id), profile = sampleProfile,
        desktopMode = pc,
        link = if (scenario.contains("offline")) Link.Offline else Link.Online,
        claudeReady = scenario != "chats-signin",
        securityAlert = if (scenario == "alert") "The server's SSH identity changed (expected SHA256:abc…, got SHA256:xyz…)." else "",
        openChat = if (scenario == "team") teamAgents().first() else sampleChat, steer = scenario == "steer",
        chats = List(8) { sampleChat.copy(id = "chat-$it", title = listOf("Add rate limiting to the API", "Fix flaky checkout test", "Upgrade to Node 26", "Landing page copy")[it % 4],
            working = it == 0, attention = it == 1, pinned = it == 2, todosTotal = if (it < 3) 5 else 0) }.take(3) + teamAgents(),
        messages = teamRows ?: messages, sheet = sheet,
        images = if (scenario == "steer") listOf(PendingImage(1, "image/jpeg", "", 1568, 1176, 212_000)) else emptyList(),
        detail = ChatDetail(mode = "auto", modeLabel = "Auto", modelLabel = "Opus", canFast = true, canFastNow = true, tokensLabel = "48.2k in · 3.1k out", costLabel = "$0.214",
            effort = "high", effortLabel = "High",
            teamMode = scenario == "team" || scenario == "pc-chat", canTeam = pc, swarmMode = scenario == "team",
            canSwarm = scenario == "team" || scenario == "pc-chat", swarmCount = 3,
            todos = listOf(TodoEntry("completed", "Read the router"), TodoEntry("completed", "Add limiter middleware"), TodoEntry("in_progress", "Writing tests"),
                TodoEntry("pending", "Document the limits"), TodoEntry("pending", "Run the suite")),
            files = List(4) { FileEntry("/home/vibecode/projects/shop-api/src/file-$it.ts", "file-$it.ts", it + 1) }),
        options = ChatOptions(mode = "auto", model = "opus", canFast = true,
            models = listOf(ModelOption("default", "Default (recommended)", "Opus 5.5", true), ModelOption("opus", "Opus", "Opus 5.5 · complex coding", true),
                ModelOption("sonnet", "Sonnet", "Sonnet 5.5 · everyday coding", false), ModelOption("haiku", "Haiku", "Haiku 5.5 · fastest", false)),
            efforts = listOf(EffortOption(null, "Auto", "Let the model decide", 0, 5), EffortOption("low", "Low", "Quickest", 1, 5),
                EffortOption("medium", "Medium", "Balanced", 2, 5), EffortOption("high", "High", "Thinks harder", 3, 5),
                EffortOption("xhigh", "Extra high", "Hardest problems", 4, 5), EffortOption("max", "Max", "No limit", 5, 5)),
            commands = listOf(SlashCommand("compact", "Compact the conversation", "[instructions]"), SlashCommand("review", "Review a pull request", ""))),
        newChat = NewChatState(loading = false, cwd = "/home/vibecode/projects/shop-api",
            provider = if (pc) "claude" else "", accountId = if (pc) "claude-work" else null,
            folders = FolderList(listOf(Folder("/home/vibecode/projects/shop-api", "shop-api", true), Folder("/home/vibecode/projects/landing", "landing", false)),
                root = "/home/vibecode/projects",
                // The PC's AIs and logins, as its New chat panel lists them (sample names only).
                providers = if (!pc) emptyList() else listOf(ProviderChoice("claude", "Claude Code", "2 accounts", true),
                    ProviderChoice("codex", "OpenAI Codex", "1 account", true), ProviderChoice("glm", "GLM", "1 account", true)),
                accounts = if (!pc) emptyList() else listOf(
                    AccountChoice("claude", "claude-work", "Work", "Claude · Max", true, isDefault = true),
                    AccountChoice("claude", "claude-home", "Personal", "Claude · Pro", true),
                    AccountChoice("claude", "claude-gateway", "Other service", "Claude Code · API key", false),
                    AccountChoice("codex", "codex-1", "Work", "ChatGPT Pro", true, isDefault = true)))),
        server = ServerState(
            info = ServerInfo(name = "dev-box", hostname = "dev-box", version = "1.0.0", node = "v26.13.0", distro = "Ubuntu 24.04 LTS", arch = "x64",
                user = "vibecode", workspace = "/home/vibecode/projects", uptimeServer = 7200, uptimeHost = 864000, load = listOf(0.12, 0.2, 0.18),
                memTotal = 4L shl 30, memFree = 3L shl 30, cpus = 2, diskFreeKb = 60_000_000, diskTotalKb = 80_000_000, devices = 1, chats = 4, running = 1,
                claude = ClaudeStatus(true, "2.1.322", scenario != "server-signin", "claude.ai", "you@example.com"), systemd = true),
            claude = ClaudeStatus(true, "2.1.322", scenario != "server-signin", if (scenario == "server-signin") "none" else "claude.ai", if (scenario == "server-signin") "" else "you@example.com"),
            login = if (scenario == "server-login") LoginStart("x", "https://claude.com/cai/oauth/authorize?code=true") else null,
            devices = listOf(DeviceInfo("a1", "Google Pixel 9", "2026-11-10T00:00:00Z", "2026-11-11T09:30:00Z", true))),
        file = FileState(loading = false, content = FileContent("/home/vibecode/projects/shop-api/src/router.ts", "router.ts", 420, false, false,
            "import express from 'express'\nimport { limiter } from './middleware/rate-limit'\n\nexport const app = express()\napp.use('/api', limiter({ perMinute: 60 }))\n")),
    )
}

private fun setupState(scenario: String) = when (scenario) {
    "setup-hostkey" -> SetupState(step = SetupStep.HostKey, address = "203.0.113.10", user = "root",
        hostKey = HostKeyPin("ssh-ed25519", "AAAAC3NzaC1lZDI1NTE5AAAAIOlXh3m0sFqW8a0b1c2d3e4f5g6h7i8j9k0l1m2n3o4"))
    "setup-installing" -> SetupState(step = SetupStep.Installing, address = "203.0.113.10", busy = true, rows = listOf(
        SetupRow("connect", "Signing in to 203.0.113.10", RowState.Done), SetupRow("node", "Installing Node.js", RowState.Done),
        SetupRow("claude", "Installing Claude Code", RowState.Running)), log = listOf("downloading node-v26.13.0-linux-x64.tar.gz", "installed Node v26.13.0"))
    "setup-done" -> SetupState(step = SetupStep.Done, address = "203.0.113.10", rows = listOf(
        SetupRow("connect", "Signing in to 203.0.113.10", RowState.Done), SetupRow("claude", "Installing Claude Code", RowState.Done),
        SetupRow("verify", "Encrypted tunnel verified", RowState.Done)),
        result = InstallResult(47820, "", "vibecode", "root", "1.0.0", "v26.13.0", "2.1.322", "systemd", "yes", "dev-box", "Ubuntu 24.04 LTS", true))
    "setup-failed" -> SetupState(step = SetupStep.Failed, address = "203.0.113.10", error = "Claude Code could not be installed. Check that this server can reach claude.ai.",
        rows = listOf(SetupRow("node", "Installing Node.js", RowState.Done), SetupRow("claude", "Installing Claude Code", RowState.Failed)))
    else -> SetupState(address = "203.0.113.10", user = "root")
}

@Composable
private fun Fixture(initial: String) {
    var screen by remember { mutableStateOf(initial) }
    var state by remember { mutableStateOf(fixtureState(initial)) }
    var setup by remember { mutableStateOf(setupState(initial)) }
    val typed = remember { object { var text = "" } }
    var pair by remember {
        mutableStateOf(PairState(pcName = "DEV-PC", viaRelay = initial != "pair-lan", relayHost = "203.0.113.10", code = "482913",
            waiting = initial != "pair-error",
            error = if (initial == "pair-error") "This PC refused this phone; generate a new app on the PC" else ""))
    }
    BackHandler(enabled = state.sheet == Sheet.None && screen != "chats") { screen = "chats" }
    val back = { screen = "chats" }
    when {
        screen == "unbuilt" -> UnbuiltScreen()
        screen.startsWith("pair") -> PairScreen(pair) { pair = pair.copy(waiting = true, error = "") }
        screen.startsWith("setup") -> SetupScreen(setup, { setup = it(setup) }, { setup = setupState("setup-hostkey") },
            { setup = setupState("setup-installing") }, { setup = setupState("setup") }, back)
        screen.startsWith("lock") -> LockScreen({ screen = "chats" }, authenticationUnavailable = screen == "lock-unavailable")
        screen.startsWith("server") -> ServerScreen(state.server, state.profile, KeySecurity(true, false, true), "1.0.0", ServerActions(
            back, {}, {}, {}, {}, {}, {}, {}, {}, {}, {}, {}, {}, {}))
        screen == "file" -> FileViewerScreen("src/router.ts", state.file, back)
        screen == "new" || screen == "pc-new" -> NewChatScreen(state.newChat, NewChatActions({ state = state.copy(newChat = it(state.newChat)) }, { _, _ -> }, {}, { screen = "chat" }, back))
        screen.startsWith("chats") || screen == "offline" || screen == "alert" -> ChatListScreen(state, ChatListActions(
            { screen = "chat" }, {}, { screen = "server" }, {}, { screen = "new" }, {}, { _, _ -> }, {}, {}, {}, {},
            onOpenTeam = { state = fixtureState("team"); screen = "team" }))
        else -> ChatScreen(state, ChatActions(
            onBack = back, onDraftChanged = { typed.text = it },
            onSend = { state = state.copy(messages = state.messages + Message("user", typed.text), draft = "", draftRev = state.draftRev + 1); typed.text = "" },
            onStop = { state = state.copy(openChat = sampleChat.copy(working = false)) },
            onPermission = { id, allow, _ -> state = state.copy(messages = state.messages.map { if (it.requestId == id) it.copy(status = if (allow) "allow" else "deny") else it }) },
            onAnswer = { id, _ -> state = state.copy(messages = state.messages.map { if (it.requestId == id) it.copy(status = "allow") else it }) },
            onPlan = { id, allow, _, _ -> state = state.copy(messages = state.messages.map { if (it.requestId == id) it.copy(status = if (allow) "allow" else "deny") else it }) },
            onSheet = { state = state.copy(sheet = it) }, onDismissSheet = { state = state.copy(sheet = Sheet.None) },
            onModel = { state = state.copy(options = state.options?.copy(model = it)) },
            onEffort = { value -> state = state.copy(options = state.options?.copy(effort = value), detail = state.detail.copy(effort = value,
                effortLabel = state.options?.efforts?.firstOrNull { it.value == value }?.label.orEmpty())) },
            onMode = { state = state.copy(detail = state.detail.copy(mode = it), options = state.options?.copy(mode = it)) },
            onFast = { state = state.copy(detail = state.detail.copy(fast = it)) },
            onSendQueued = {}, onCancelQueued = {}, onPin = {}, onArchive = back, onDelete = back, onCompact = {}, onAttach = {},
            onRemoveImage = { id -> state = state.copy(images = state.images.filterNot { it.id == id }) },
            onSteer = { state = state.copy(steer = it) }, onOpenFile = { screen = "file" }, onSignIn = { screen = "server" },
            onTeam = { on -> state = state.copy(detail = state.detail.copy(teamMode = on, swarmMode = state.detail.swarmMode && on, canSwarm = on)) },
            onSwarm = { on -> state = state.copy(detail = state.detail.copy(swarmMode = on)) },
        ))
    }
}
