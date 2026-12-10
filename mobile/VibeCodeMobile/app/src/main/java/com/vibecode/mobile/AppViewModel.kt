package com.vibecode.mobile

import android.app.Application
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.net.Uri
import android.os.Build
import android.util.Base64
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import com.vibecode.mobile.data.ChannelClosedException
import com.vibecode.mobile.data.ChatDetail
import com.vibecode.mobile.data.ChatDrafts
import com.vibecode.mobile.data.ChatOptions
import com.vibecode.mobile.data.ChatSummary
import com.vibecode.mobile.data.ClaudeStatus
import com.vibecode.mobile.data.DeviceInfo
import com.vibecode.mobile.data.DesktopLink
import com.vibecode.mobile.data.DesktopPairing
import com.vibecode.mobile.data.Pending
import com.vibecode.mobile.data.PendingDecision
import com.vibecode.mobile.data.PendingEdits
import com.vibecode.mobile.data.PendingSend
import com.vibecode.mobile.data.PendingSettings
import com.vibecode.mobile.data.PendingStop
import com.vibecode.mobile.data.PendingUnqueue
import com.vibecode.mobile.data.DeviceIdentity
import com.vibecode.mobile.data.DeviceKeyChangedException
import com.vibecode.mobile.data.comparisonCode
import com.vibecode.mobile.data.AppUpdater
import com.vibecode.mobile.data.EnrolmentConfig
import com.vibecode.mobile.data.DeviceKeys
import com.vibecode.mobile.data.DeviceRejectedException
import com.vibecode.mobile.data.EcSshIdentity
import com.vibecode.mobile.data.FileContent
import com.vibecode.mobile.data.FolderList
import com.vibecode.mobile.data.HostKeyChangedException
import com.vibecode.mobile.data.HostKeyPin
import com.vibecode.mobile.data.ImageAttachment
import com.vibecode.mobile.data.InstallFailedException
import com.vibecode.mobile.data.InstallProgress
import com.vibecode.mobile.data.InstallResult
import com.vibecode.mobile.data.KeysInvalidatedException
import com.vibecode.mobile.data.LoginStart
import com.vibecode.mobile.data.Message
import com.vibecode.mobile.data.mergeTeamTranscript
import com.vibecode.mobile.data.SecureStore
import com.vibecode.mobile.data.ServerAddress
import com.vibecode.mobile.data.ServerException
import com.vibecode.mobile.data.ServerInfo
import com.vibecode.mobile.data.ServerInstaller
import com.vibecode.mobile.data.ServerKeyMismatchException
import com.vibecode.mobile.data.ServerPayload
import com.vibecode.mobile.data.ServerProfile
import com.vibecode.mobile.data.SshAuth
import com.vibecode.mobile.data.SshAuthException
import com.vibecode.mobile.data.SshClient
import com.vibecode.mobile.data.SshTunnelDialer
import com.vibecode.mobile.data.SshWire
import com.vibecode.mobile.data.TranscriptOutOfSyncException
import com.vibecode.mobile.data.UnknownHostKeyException
import com.vibecode.mobile.data.UnlockRequiredException
import com.vibecode.mobile.data.VpsChannel
import com.vibecode.mobile.data.VpsClient
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharingStarted
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.combine
import kotlinx.coroutines.flow.stateIn
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.withContext
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.IOException

/** Which surface is on screen. */
sealed interface Screen {
    data object Setup : Screen
    /** This copy was not made by VibeCode on a PC, so it has nothing to connect to and nothing to ask. */
    data object Unbuilt : Screen
    /** A desktop-built app that has not been set up yet: one field, the code shown on the PC. */
    data object Pair : Screen
    data object Chats : Screen
    data class Chat(val id: String) : Screen
    /** An agent team or swarm on the PC as one conversation. Its composer talks to [hostId], the team's first agent,
     *  and the PC routes from there exactly as its own team composer does. */
    data class Team(val id: String, val hostId: String) : Screen
    data object NewChat : Screen
    data object Server : Screen
    data class File(val path: String, val cwd: String) : Screen
}

/** Whether the server is answering right now. A dot, not a dialog: phones drop off networks constantly. */
enum class Link { Connecting, Online, Offline }

/** Which panel the chat screen's bottom sheet is showing, if any. */
enum class Sheet { None, Controls, Todos, Files, Commands }

enum class SetupStep { Form, HostKey, Installing, Done, Failed }

enum class RowState { Running, Done, Failed }

data class SetupRow(val id: String, val text: String, val state: RowState)

data class SetupState(
    val step: SetupStep = SetupStep.Form,
    val address: String = "",
    val user: String = "root",
    val password: String = "",
    val useKey: Boolean = false,
    val keyText: String = "",
    val keyPassphrase: String = "",
    val busy: Boolean = false,
    val error: String = "",
    val hostKey: HostKeyPin? = null,
    val rows: List<SetupRow> = emptyList(),
    val log: List<String> = emptyList(),
    val warnings: List<String> = emptyList(),
    val result: InstallResult? = null,
)

data class NewChatState(
    val loading: Boolean = true,
    val folders: FolderList = FolderList(),
    val cwd: String = "",
    val title: String = "",
    val mode: String = "auto",
    /** Desktop mode: which of the PC's AIs and logins the chat runs under. Blank provider is the PC's default. */
    val provider: String = "",
    val accountId: String? = null,
    /** Desktop mode: start the chat as an agent team (its robot on), as the PC's robot button does. */
    val team: Boolean = false,
    val busy: Boolean = false,
    val folderBusy: Boolean = false,
    val error: String = "",
)

data class ServerState(
    val info: ServerInfo? = null,
    val loading: Boolean = false,
    val devices: List<DeviceInfo> = emptyList(),
    val claude: ClaudeStatus? = null,
    val login: LoginStart? = null,
    val busy: String = "",
    val error: String = "",
    val message: String = "",
    val uninstalling: Boolean = false,
    val uninstallLog: List<String> = emptyList(),
)

data class FileState(val loading: Boolean = true, val content: FileContent? = null, val error: String = "")

/** Setting up a desktop-built app: the PC it belongs to, and the six-digit code being typed. */
/** Pairing a PC-built app: [code] is the six digits the PC shows next to "allow this phone?", [waiting] while it is
 *  asked, [status] a passing problem the app keeps retrying through, [error] an answer that ends the attempt. */
data class PairState(val pcName: String = "", val viaRelay: Boolean = false, val relayHost: String = "",
                     val code: String = "", val waiting: Boolean = false, val status: String = "", val error: String = "",
                     /** Asking again because the PC stopped recognising this phone's key, not for the first time. */
                     val again: Boolean = false)

/** An image waiting in the composer, already shrunk and encoded. */
data class PendingImage(val id: Long, val mimeType: String, val base64: String, val width: Int, val height: Int, val bytes: Int)

enum class Voice { Idle, Recording, Transcribing }

data class UiState(
    val screen: Screen = Screen.Unbuilt,
    val profile: ServerProfile? = null,
    val setup: SetupState = SetupState(),
    val link: Link = Link.Connecting,
    val linkError: String = "",
    /** Set when the server's identity changed. Nothing reconnects until the user decides. */
    val securityAlert: String = "",
    val claudeReady: Boolean? = null,
    val serverVersion: String = "",
    val chats: List<ChatSummary> = emptyList(),
    val openChat: ChatSummary? = null,
    val messages: List<Message> = emptyList(),
    /** On a team's screen: each member's own rows, by chat id. [messages] holds them merged into one conversation. */
    val teamRows: Map<String, List<Message>> = emptyMap(),
    val detail: ChatDetail = ChatDetail(),
    val options: ChatOptions? = null,
    val optionsBusy: Boolean = false,
    val sheet: Sheet = Sheet.None,
    val newChat: NewChatState = NewChatState(),
    val server: ServerState = ServerState(),
    val file: FileState = FileState(),
    val draft: String = "",
    /** Bumped whenever the view model itself replaces [draft] (a chat opened, a send took it, a failed send gave it
     *  back). The composer keeps what is being typed in its own state and reloads [draft] only on a new revision. */
    val draftRev: Int = 0,
    val sending: Boolean = false,
    /** While the agent works: true sends the next message into the running turn instead of queueing it. */
    val steer: Boolean = false,
    val images: List<PendingImage> = emptyList(),
    val notice: String = "",
    val locked: Boolean = false,
    val pair: PairState = PairState(),
    /** True when this app talks to the user's PC (a desktop-built app), false for a VPS server. */
    val desktopMode: Boolean = false,
    /** The composer's microphone: recording here, then transcribing on the PC. */
    val voice: Voice = Voice.Idle,
) {
    val chatsLoaded: Boolean get() = link == Link.Online || chats.isNotEmpty()
}

/** How long a change the PC accepted keeps being drawn from the phone's side before the PC's own word takes over. */
internal const val PENDING_WINDOW_MS = 12_000L

/** The state the screens draw: the PC's last word ([this]) with the user's unconfirmed taps laid over the open chat and the
 *  chat list. Nothing here is stored: the PC's own state stays exactly as it arrived. */
internal fun UiState.withPending(pending: PendingEdits): UiState {
    if (pending.isEmpty) return this
    val chatId = when (val shown = screen) {
        is Screen.Chat -> shown.id
        is Screen.Team -> shown.hostId
        else -> null
    }
    return copy(
        chats = pending.chats(chats),
        openChat = openChat?.let(pending::summary),
        detail = if (chatId != null) pending.detail(chatId, detail, options) else detail,
        options = if (chatId != null) pending.options(chatId, options) else options,
        messages = if (chatId != null) pending.messages(chatId, messages) else messages,
    )
}

class AppViewModel(app: Application) : AndroidViewModel(app) {

    private val store = SecureStore(app)
    private val _state = MutableStateFlow(UiState())
    /** Taps the PC has not confirmed yet, kept apart from the PC's own state (see [PendingEdits]). */
    private val _pending = MutableStateFlow(PendingEdits())
    private var pendingSeq = 0L
    /** What the screens draw: the PC's last word with the user's unconfirmed taps laid on top, so every tap shows at once
     *  instead of after a round trip through the server. */
    val state: StateFlow<UiState> = combine(_state, _pending) { raw, pending -> raw.withPending(pending) }
        .stateIn(viewModelScope, SharingStarted.Eagerly, _state.value)

    private val payload by lazy {
        ServerPayload(app.assets.open("vps/install.sh").use { it.readBytes() }, app.assets.open("vps/vibecode-server.js").use { it.readBytes() })
    }
    private val deviceName = "${Build.MANUFACTURER} ${Build.MODEL}".trim().ifBlank { "Phone" }
    private val appVersion = BuildConfig.VERSION_NAME

    private var connection: Connection? = null
    /** Present in an app the desktop built for its PC: the PC's address, certificate, relay and one-time secret. */
    private val enrolment: EnrolmentConfig? = EnrolmentConfig.load(app)
    private var desktop: DesktopLink? = null
    private var desktopClient: VpsClient? = null
    private var chatsJob: Job? = null
    private var messagesJob: Job? = null
    private var setupJob: Job? = null
    private var optionsJob: Job? = null
    private var foldersJob: Job? = null
    private var teamJob: Job? = null
    private var screenGeneration = 0
    private var updateChecked = false
    /** Once per session on a PC's app: whether the PC has a newer phone app for this phone (Phone window > Developer). */
    private var appUpdateChecked = false
    private var imageSeq = 0L
    private val drafts = ChatDrafts()

    init {
        val config = enrolment
        if (config != null) startDesktop(config) else startServer()
        // Android's reason for not installing an update arrives in a broadcast, not here.
        viewModelScope.launch {
            AppUpdater.failure.collect { reason ->
                if (reason != null) {
                    AppUpdater.failure.value = null
                    _state.update { it.copy(notice = "The app update didn't install: $reason") }
                }
            }
        }
    }

    private fun startDesktop(config: EnrolmentConfig) {
        _state.update { it.copy(desktopMode = true, pair = PairState(config.pcName, config.relay != null, config.relay?.host.orEmpty())) }
        val pairing = store.loadPairing()
        if (pairing != null && pairing.fingerprint.equals(config.fingerprint, ignoreCase = true)) {
            // Starts locked: no transcript is drawn before the user has said who they are.
            _state.update { it.copy(screen = Screen.Chats, link = Link.Connecting, locked = true) }
            connectDesktop(config, pairing)
        } else {
            _state.update { it.copy(screen = Screen.Pair, link = Link.Offline) }
            startPairing()
        }
    }

    private fun connectDesktop(config: EnrolmentConfig, pairing: DesktopPairing) {
        desktop?.close()
        val link = DesktopLink(config, pairing)
        desktop = link
        desktopClient = VpsClient {
            if (_state.value.locked) throw UnlockRequiredException()
            link
        }
        startChatsPoll()
    }

    private var pairingJob: Job? = null
    /** The token of a saved pairing whose key this phone lost, sent along so the PC replaces that entry. */
    private var replacing: String? = null

    /**
     * The PC still has this phone's pairing, but for a key the phone no longer holds, so no request can be signed for
     * it again. Ask the PC to allow this phone once more, exactly as on first start. The saved pairing is kept until
     * the new one replaces it: if the app closes before the PC answers, the next start finds the same problem and
     * asks again.
     */
    private fun pairAgain() {
        if (enrolment == null) return
        replacing = store.loadPairing()?.token ?: replacing
        stopPolling()
        desktop?.close()
        desktop = null
        desktopClient = null
        _state.update {
            it.copy(screen = Screen.Pair, link = Link.Offline, linkError = "", sheet = Sheet.None, pair = it.pair.copy(again = true))
        }
        startPairing()
    }

    /**
     * Asks the PC to let this phone in, then checks back until its user answers. Nothing is typed here: the PC shows
     * "allow this phone?" with a six-digit code, and this screen shows the code worked out from this phone's own key.
     */
    fun startPairing() {
        val config = enrolment ?: return
        if (pairingJob?.isActive == true) return
        _state.update { it.copy(pair = it.pair.copy(waiting = true, status = "", error = "")) }
        pairingJob = viewModelScope.launch {
            try {
                val code = withContext(Dispatchers.IO) { comparisonCode(config.secret, DeviceIdentity.publicKey()) }
                _state.update { it.copy(pair = it.pair.copy(code = code)) }
                while (true) {
                    val reply = try {
                        val link = DesktopLink(config, null)
                        try { link.enroll(deviceName, replacing) } finally { link.close() }
                    } catch (e: java.io.IOException) {
                        // The PC, its Wi-Fi or the relay can be away for a moment: keep asking, and say why it is slow.
                        val via = config.relay?.let { " through ${it.host}" }.orEmpty()
                        _state.update { it.copy(pair = it.pair.copy(status = "Can't reach your PC$via yet. Still trying.")) }
                        delay(5_000)
                        continue
                    }
                    when (reply.status) {
                        200 -> {
                            val pairing = DesktopPairing(reply.body.getString("token"), reply.body.optString("deviceId"),
                                reply.body.optString("fingerprint").ifBlank { config.fingerprint }, reply.body.optString("host").ifBlank { config.pcName })
                            store.savePairing(pairing)
                            replacing = null
                            _state.update { it.copy(screen = Screen.Chats, link = Link.Connecting, pair = it.pair.copy(waiting = false, status = "", again = false)) }
                            connectDesktop(config, pairing)
                            return@launch
                        }
                        202 -> {
                            _state.update { it.copy(pair = it.pair.copy(status = "")) }
                            delay(3_000)
                        }
                        429, 502, 503, 504 -> delay(10_000)
                        else -> {
                            val reason = reply.body.optString("error").ifBlank { "The PC turned this phone away (${reply.status})." }
                            _state.update { it.copy(pair = it.pair.copy(waiting = false, status = "", error = reason.replaceFirstChar(Char::uppercase))) }
                            return@launch
                        }
                    }
                }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                // A problem on this phone (its key store) ends the attempt and is said as is.
                _state.update { it.copy(pair = it.pair.copy(waiting = false, status = "", error = e.message ?: e.javaClass.simpleName)) }
            }
        }
    }

    private fun startServer() {
        val saved = store.load()
        if (saved != null && DeviceKeys.exists()) {
            // Starts locked: no transcript is drawn before the user has said who they are.
            _state.update { it.copy(screen = Screen.Chats, profile = saved, link = Link.Connecting, locked = true) }
            connect(saved)
        } else {
            if (saved != null) store.clear()
            // Server details are entered on the PC, never here: a copy that was not built there has nothing to ask.
            _state.update { it.copy(screen = Screen.Unbuilt, link = Link.Offline) }
        }
    }

    // =============================================================================================================
    // connection
    // =============================================================================================================

    /** One SSH tunnel + one encrypted channel, shared by every request. Reopened lazily after a drop. */
    private inner class Connection(val profile: ServerProfile) {
        private val dialer = SshTunnelDialer(profile.host, profile.sshPort, profile.sshUser, profile.hostKey,
            profile.serverPort, EcSshIdentity(DeviceKeys.ssh))
        private val mutex = Mutex()
        @Volatile private var channel: VpsChannel? = null
        @Volatile var closed = false
        val client = VpsClient { open() }

        suspend fun open(): VpsChannel {
            if (closed) throw ChannelClosedException("Disconnected.")
            if (_state.value.locked) throw UnlockRequiredException()
            channel?.takeIf { !it.isClosed }?.let { return it }
            return mutex.withLock {
                channel?.takeIf { !it.isClosed }?.let { return@withLock it }
                withContext(Dispatchers.IO) {
                    val opened = try {
                        VpsChannel.open(dialer, profile.serverKeyBytes, DeviceKeys.device, deviceName, appVersion)
                    } catch (e: Exception) {
                        // Whatever went wrong, the next attempt starts from a fresh SSH session.
                        dialer.close()
                        throw e
                    }
                    channel = opened
                    _state.update { it.copy(serverVersion = opened.welcome.optString("version")) }
                    opened
                }
            }
        }

        fun close() {
            closed = true
            channel?.close()
            dialer.close()
        }
    }

    private fun client(): VpsClient = desktopClient ?: connection?.client ?: throw ChannelClosedException("Not connected to a server.")

    private fun connect(profile: ServerProfile) {
        connection?.close()
        connection = Connection(profile)
        startChatsPoll()
    }

    private fun disconnectLocal() {
        stopPolling()
        connection?.close()
        connection = null
    }

    private sealed interface Failure {
        data object Unlock : Failure
        /** Stop and let the user decide: an identity changed, or the server stopped accepting this phone's key. */
        data class Security(val message: String) : Failure
        data class Revoked(val message: String) : Failure
        /** A PC-built app whose PC no longer recognises this phone's key: ask that PC to allow it again. */
        data object Repair : Failure
        data class Transient(val message: String) : Failure
    }

    private fun classify(e: Throwable): Failure = when (e) {
        is UnlockRequiredException -> Failure.Unlock
        is DeviceKeyChangedException -> if (enrolment != null) Failure.Repair else Failure.Transient(friendly(e))
        is HostKeyChangedException, is ServerKeyMismatchException -> Failure.Security(e.message ?: "The server's identity changed.")
        is KeysInvalidatedException -> Failure.Revoked(e.message ?: "This phone's keys were reset.")
        is DeviceRejectedException -> Failure.Revoked(e.message ?: "This phone is not authorised any more.")
        is ChannelClosedException -> if (e.revoked) Failure.Revoked(e.message ?: "This phone was removed from the server.") else Failure.Transient(friendly(e))
        is SshAuthException -> if (e.unlockRequired) Failure.Unlock else Failure.Security(e.message ?: "The server refused this phone's key.")
        else -> Failure.Transient(friendly(e))
    }

    /** Applies a failure from any background call. Returns true when the caller should stop what it was doing. */
    private fun handleFailure(e: Throwable, notify: Boolean = true): Boolean {
        if (e is CancellationException) throw e
        return when (val f = classify(e)) {
            Failure.Unlock -> { _state.update { it.copy(locked = true) }; false }
            is Failure.Security -> {
                disconnectLocal()
                _state.update { it.copy(securityAlert = f.message, link = Link.Offline, screen = Screen.Chats, sheet = Sheet.None) }
                true
            }
            is Failure.Revoked -> { forgetServer(f.message); true }
            Failure.Repair -> { pairAgain(); true }
            is Failure.Transient -> {
                if (notify) _state.update { it.copy(notice = f.message) }
                false
            }
        }
    }

    // =============================================================================================================
    // app lock
    // =============================================================================================================

    fun onUnlocked() = _state.update { it.copy(locked = false) }

    fun lock() = _state.update { if (it.profile == null && it.setup.step != SetupStep.Installing) it else it.copy(locked = true) }

    private suspend fun awaitUnlocked() { state.first { !it.locked } }

    // =============================================================================================================
    // setup
    // =============================================================================================================

    fun onSetupChanged(transform: (SetupState) -> SetupState) =
        _state.update { it.copy(setup = transform(it.setup).copy(error = "")) }

    fun backToSetupForm() {
        setupJob?.cancel()
        _state.update { it.copy(setup = it.setup.copy(step = SetupStep.Form, busy = false, error = "", hostKey = null)) }
    }

    /** Step one: learn the server's SSH host key, so the user can vouch for it BEFORE the password is sent. */
    fun probeServer() {
        val s = _state.value.setup
        if (s.busy) return
        val address = try { ServerAddress.parse(s.address) } catch (e: IllegalArgumentException) {
            _state.update { it.copy(setup = it.setup.copy(error = e.message.orEmpty())) }
            return
        }
        val user = s.user.trim()
        if (user.isEmpty() || user.any { it.isWhitespace() }) {
            _state.update { it.copy(setup = it.setup.copy(error = "Enter the SSH username, such as root or ubuntu.")) }
            return
        }
        if (!s.useKey && s.password.isEmpty()) {
            _state.update { it.copy(setup = it.setup.copy(error = "Enter the SSH password.")) }
            return
        }
        if (s.useKey && !s.keyText.contains("PRIVATE KEY")) {
            _state.update { it.copy(setup = it.setup.copy(error = "Paste the whole private key, including its BEGIN and END lines.")) }
            return
        }
        _state.update { it.copy(setup = it.setup.copy(busy = true, error = "")) }
        setupJob = viewModelScope.launch {
            try {
                val pin = withContext(Dispatchers.IO) { SshClient.probeHostKey(address.host, address.port, user) }
                _state.update { it.copy(setup = it.setup.copy(busy = false, step = SetupStep.HostKey, hostKey = pin)) }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                _state.update { it.copy(setup = it.setup.copy(busy = false, error = friendly(e))) }
            }
        }
    }

    /** Step two: the user trusts that key. Sign in, install, and prove the tunnel works end to end. */
    fun confirmHostKey() {
        val s = _state.value.setup
        val pin = s.hostKey ?: return
        val address = runCatching { ServerAddress.parse(s.address) }.getOrNull() ?: return
        val user = s.user.trim()
        val auth: SshAuth = if (s.useKey) SshAuth.PrivateKey(s.keyText, s.keyPassphrase.ifBlank { null })
        else SshAuth.Password(s.password.toCharArray())
        // A non-root account installs system packages through sudo, with the same password it logged in with.
        val sudo = if (!s.useKey && user != "root") s.password.toCharArray() else null
        _state.update {
            it.copy(setup = it.setup.copy(step = SetupStep.Installing, busy = true, error = "", log = emptyList(), warnings = emptyList(),
                rows = listOf(SetupRow("connect", "Signing in to ${address.host}", RowState.Running))))
        }
        setupJob = viewModelScope.launch {
            try {
                val result = withContext(Dispatchers.IO) {
                    // Fresh keys for every server: a phone never reuses an identity another server has seen.
                    DeviceKeys.regenerate()
                    val session = SshClient.connect(address.host, address.port, user, auth, pin)
                    try {
                        setupRow("connect", RowState.Done)
                        ServerInstaller(payload).install(session, DeviceKeys.device.publicKey.encoded,
                            SshWire.authorizedKey(DeviceKeys.ssh.publicKey), deviceName, sudo) { progress -> onInstallProgress(progress) }
                    } finally {
                        session.disconnect()
                    }
                }
                _state.update { it.copy(setup = it.setup.copy(password = "", keyText = "", keyPassphrase = "")) }
                (auth as? SshAuth.Password)?.password?.fill('\u0000')
                sudo?.fill('\u0000')
                val profile = ServerProfile(address.host, address.port, user, pin, result.serverKey, result.port,
                    result.hostname.ifBlank { address.host }, result.serviceUser, result.version, System.currentTimeMillis())
                verifyTunnel(profile)
                store.save(profile)
                _state.update {
                    it.copy(profile = profile, setup = it.setup.copy(step = SetupStep.Done, busy = false, result = result,
                        rows = it.setup.rows.map { r -> if (r.state == RowState.Running) r.copy(state = RowState.Done) else r } +
                            SetupRow("verify", "Encrypted tunnel verified", RowState.Done)))
                }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                val log = (e as? InstallFailedException)?.log
                _state.update {
                    it.copy(setup = it.setup.copy(step = SetupStep.Failed, busy = false, error = friendly(e),
                        log = log ?: it.setup.log,
                        rows = it.setup.rows.map { r -> if (r.state == RowState.Running) r.copy(state = RowState.Failed) else r }))
                }
            }
        }
    }

    /** Opens the real tunnel with the keystore keys and completes a handshake, so "installed" means "works". */
    private suspend fun verifyTunnel(profile: ServerProfile) {
        setupRowStart("verify", "Opening the encrypted tunnel")
        while (true) {
            try {
                withContext(Dispatchers.IO) {
                    val dialer = SshTunnelDialer(profile.host, profile.sshPort, profile.sshUser, profile.hostKey, profile.serverPort,
                        EcSshIdentity(DeviceKeys.ssh))
                    try {
                        VpsChannel.open(dialer, profile.serverKeyBytes, DeviceKeys.device, deviceName, appVersion).close()
                    } finally { dialer.close() }
                }
                return
            } catch (e: UnlockRequiredException) {
                // The keys only sign shortly after the phone was unlocked. Ask, then carry on where we were.
                _state.update { it.copy(locked = true) }
                awaitUnlocked()
            }
        }
    }

    private fun onInstallProgress(progress: InstallProgress) = _state.update { st ->
        val s = st.setup
        when (progress) {
            is InstallProgress.Step -> {
                val rows = s.rows.map { if (it.state == RowState.Running) it.copy(state = RowState.Done) else it } +
                    SetupRow(progress.id, progress.text, RowState.Running)
                st.copy(setup = s.copy(rows = rows))
            }
            is InstallProgress.Line -> st.copy(setup = s.copy(log = (s.log + progress.text).takeLast(300)))
            is InstallProgress.Warning -> st.copy(setup = s.copy(warnings = s.warnings + progress.text, log = (s.log + "! ${progress.text}").takeLast(300)))
        }
    }

    private fun setupRow(id: String, state: RowState) = _state.update { st ->
        st.copy(setup = st.setup.copy(rows = st.setup.rows.map { if (it.id == id) it.copy(state = state) else it }))
    }

    private fun setupRowStart(id: String, text: String) = _state.update { st ->
        st.copy(setup = st.setup.copy(rows = st.setup.rows.map { if (it.state == RowState.Running) it.copy(state = RowState.Done) else it } +
            SetupRow(id, text, RowState.Running)))
    }

    /** Leaves the setup's success screen for the chat list. */
    fun finishSetup() {
        val profile = _state.value.profile ?: return
        _state.update { it.copy(screen = Screen.Chats, link = Link.Connecting, setup = SetupState(), securityAlert = "") }
        connect(profile)
    }

    // =============================================================================================================
    // server management
    // =============================================================================================================

    fun openServer() {
        // A desktop-built app has no server to manage: the PC runs everything. Say how this phone reaches it.
        if (_state.value.desktopMode) {
            val pair = _state.value.pair
            val via = if (pair.viaRelay) "through your server ${pair.relayHost}" else "over your Wi-Fi"
            _state.update { it.copy(notice = "Connected to ${pair.pcName.ifBlank { "your PC" }} $via. Pinned TLS + AES-256-GCM, every request signed by this phone's key.") }
            return
        }
        changeScreen()
        _state.update { it.copy(screen = Screen.Server, server = it.server.copy(error = "", message = "")) }
        refreshServer()
    }

    fun closeServer() {
        val login = _state.value.server.login
        if (login != null) viewModelScope.launch { runCatching { client().claudeLoginCancel() } }
        _state.update { it.copy(screen = Screen.Chats, server = it.server.copy(login = null, busy = "", error = "")) }
    }

    fun refreshServer() {
        _state.update { it.copy(server = it.server.copy(loading = true)) }
        viewModelScope.launch {
            try {
                val info = client().serverInfo()
                val devices = runCatching { client().devices() }.getOrDefault(_state.value.server.devices)
                _state.update {
                    it.copy(claudeReady = info.claude.loggedIn, serverVersion = info.version,
                        server = it.server.copy(info = info, devices = devices, claude = info.claude, loading = false))
                }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                if (!handleFailure(e, notify = false)) _state.update { it.copy(server = it.server.copy(loading = false, error = friendly(e))) }
            }
        }
    }

    private fun serverAction(label: String, block: suspend (VpsClient) -> String?) {
        if (_state.value.server.busy.isNotEmpty()) return
        _state.update { it.copy(server = it.server.copy(busy = label, error = "", message = "")) }
        viewModelScope.launch {
            try {
                val message = block(client())
                _state.update { it.copy(server = it.server.copy(busy = "", message = message.orEmpty())) }
                refreshServer()
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                if (!handleFailure(e, notify = false)) _state.update { it.copy(server = it.server.copy(busy = "", error = friendly(e))) }
            }
        }
    }

    /** Claude subscription sign-in: the server runs `claude auth login`; the phone opens its link in the browser. */
    fun claudeSignInStart(console: Boolean) = serverAction("login") { client ->
        val login = client.claudeLoginStart(console)
        _state.update { it.copy(server = it.server.copy(login = login)) }
        null
    }

    fun claudeSignInCode(code: String) {
        val login = _state.value.server.login ?: return
        serverAction("code") { client ->
            val status = client.claudeLoginCode(login.loginId, code.trim())
            _state.update { it.copy(claudeReady = status.loggedIn, server = it.server.copy(login = null, claude = status)) }
            "Claude is signed in on the server."
        }
    }

    fun claudeSignInCancel() {
        _state.update { it.copy(server = it.server.copy(login = null)) }
        viewModelScope.launch { runCatching { client().claudeLoginCancel() } }
    }

    fun setApiKey(key: String) = serverAction("apikey") { it.setApiKey(key.trim()); "API key saved on the server." }

    fun setToken(token: String) = serverAction("token") { it.setToken(token.trim()); "Token saved on the server." }

    fun claudeSignOut() = serverAction("logout") { it.claudeLogout(); "Signed out of Claude on the server." }

    fun updateClaude() = serverAction("claude-update") { it.updateClaude().lines().lastOrNull { l -> l.isNotBlank() } ?: "Claude Code is up to date." }

    fun removeDevice(id: String) = serverAction("device") { it.removeDevice(id); "Device removed." }

    fun updateServerNow() = serverAction("server-update") {
        it.updateServer(payload.server)
        "The server is restarting with version ${payload.serverVersion}."
    }

    val bundledServerVersion: String get() = payload.serverVersion

    /** Removes this phone from the server, then forgets the server here. */
    fun disconnectPhone() {
        val client = connection?.client
        // Polls stop first, so the server's goodbye is not mistaken for an unexpected revocation.
        stopPolling()
        viewModelScope.launch {
            if (client != null) runCatching { client.unpair() }
            forgetServer("")
        }
    }

    /** Removes the server software from the VPS (projects stay), using the SSH password once more. */
    fun uninstallServer(password: String) {
        val profile = _state.value.profile ?: return
        _state.update { it.copy(server = it.server.copy(uninstalling = true, error = "", uninstallLog = emptyList())) }
        viewModelScope.launch {
            try {
                withContext(Dispatchers.IO) {
                    val session = SshClient.connect(profile.host, profile.sshPort, profile.sshUser, SshAuth.Password(password.toCharArray()), profile.hostKey)
                    try {
                        ServerInstaller(payload).uninstall(session, if (profile.sshUser != "root") password.toCharArray() else null) { p ->
                            val line = when (p) { is InstallProgress.Step -> p.text; is InstallProgress.Line -> p.text; is InstallProgress.Warning -> "! ${p.text}" }
                            _state.update { st -> st.copy(server = st.server.copy(uninstallLog = st.server.uninstallLog + line)) }
                        }
                    } finally { session.disconnect() }
                }
                forgetServer("VibeCode was removed from ${profile.name}. Your projects are still on the server.")
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                _state.update { it.copy(server = it.server.copy(uninstalling = false, error = friendly(e))) }
            }
        }
    }

    /** Forgets the server on this phone and destroys both keys. Lands on the "get this app from your PC" screen. */
    private fun forgetServer(reason: String) {
        _pending.value = PendingEdits()
        val profile = _state.value.profile
        disconnectLocal()
        drafts.clear()
        store.clear()
        DeviceKeys.reset()
        _state.value = UiState(
            screen = Screen.Unbuilt, link = Link.Offline, notice = reason,
        )
    }

    /** From the security alert: start again from scratch against this server. */
    fun setUpAgain() = forgetServer("")

    /** From the security alert: try once more, for a network that was briefly hijacked by a captive portal. */
    fun retryAfterAlert() {
        val profile = _state.value.profile ?: return
        _state.update { it.copy(securityAlert = "", link = Link.Connecting) }
        connect(profile)
    }

    // =============================================================================================================
    // navigation
    // =============================================================================================================

    /** The chat the composer, the controls and every chat action talk to: the open chat, or a team's first agent. */
    private fun openChatId(): String? = when (val screen = _state.value.screen) {
        is Screen.Chat -> screen.id
        is Screen.Team -> screen.hostId
        else -> null
    }

    private fun changeScreen() {
        cancelVoice()
        screenGeneration++
        optionsJob?.cancel(); optionsJob = null
        foldersJob?.cancel(); foldersJob = null
        messagesJob?.cancel(); messagesJob = null
        teamJob?.cancel(); teamJob = null
    }

    fun openChat(chat: ChatSummary) {
        changeScreen()
        _state.update {
            it.copy(screen = Screen.Chat(chat.id), openChat = chat, messages = emptyList(), teamRows = emptyMap(), detail = ChatDetail(),
                options = null, optionsBusy = false, sheet = Sheet.None, draft = drafts.get(chat.id), draftRev = it.draftRev + 1,
                sending = drafts.isSending(chat.id), steer = false, images = emptyList())
        }
        startMessagesPoll(chat.id)
        // The composer's effort dots need the chat's effort tiers, not only the chosen one.
        loadOptions()
    }

    /** Open an agent team or swarm as one conversation: every member's rows together, as on the PC's terminal. */
    fun openTeam(teamId: String) {
        val host = _state.value.chats.firstOrNull { it.team?.id == teamId } ?: return
        changeScreen()
        _state.update {
            it.copy(screen = Screen.Team(teamId, host.id), openChat = host, messages = emptyList(), teamRows = emptyMap(),
                detail = ChatDetail(), options = null, optionsBusy = false, sheet = Sheet.None, draft = drafts.get(host.id),
                draftRev = it.draftRev + 1, sending = drafts.isSending(host.id), steer = false, images = emptyList())
        }
        startTeamPoll(teamId, host.id)
        loadOptions()
    }

    fun closeChatScreen() {
        changeScreen()
        _state.update {
            it.copy(screen = Screen.Chats, openChat = null, messages = emptyList(), teamRows = emptyMap(), detail = ChatDetail(), options = null,
                optionsBusy = false, sheet = Sheet.None, sending = false, draft = "", draftRev = it.draftRev + 1, images = emptyList(), steer = false)
        }
    }

    fun showSheet(sheet: Sheet) {
        _state.update { it.copy(sheet = sheet) }
        if (sheet == Sheet.Controls || sheet == Sheet.Commands) loadOptions()
    }

    fun dismissSheet() = _state.update { it.copy(sheet = Sheet.None) }

    fun dismissNotice() = _state.update { it.copy(notice = "") }
    fun showNotice(text: String) = _state.update { it.copy(notice = text) }

    fun openFile(path: String) {
        val cwd = _state.value.openChat?.cwd.orEmpty()
        val back = _state.value.screen
        _state.update { it.copy(screen = Screen.File(path, cwd), sheet = Sheet.None, file = FileState(loading = true)) }
        fileReturn = back
        viewModelScope.launch {
            try {
                val content = client().readFile(path, cwd)
                _state.update { it.copy(file = FileState(loading = false, content = content)) }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                if (!handleFailure(e, notify = false)) _state.update { it.copy(file = FileState(loading = false, error = friendly(e))) }
            }
        }
    }

    private var fileReturn: Screen? = null

    fun closeFile() {
        val back = fileReturn
        fileReturn = null
        if (back is Screen.Chat) _state.update { it.copy(screen = back) } else _state.update { it.copy(screen = Screen.Chats) }
    }

    // =============================================================================================================
    // polling
    // =============================================================================================================

    private fun stopPolling() {
        chatsJob?.cancel(); chatsJob = null
        messagesJob?.cancel(); messagesJob = null
        setupJob?.cancel(); setupJob = null
        changeScreen()
    }

    /** The chat list long poll doubles as the "is the server there" signal behind the status dot. */
    private fun startChatsPoll() {
        chatsJob?.cancel()
        chatsJob = viewModelScope.launch {
            var version = -1
            var backoff = 1_000L
            while (isActive) {
                if (connection == null && desktopClient == null) break
                if (_state.value.locked || _state.value.securityAlert.isNotEmpty()) { delay(400); continue }
                try {
                    val result = client().chats(version, VpsClient.POLL_SECONDS)
                    version = result.optInt("version", version)
                    if (!result.optBoolean("unchanged")) {
                        val chats = ChatSummary.list(result.optJSONArray("chats"))
                        _state.update { current ->
                            current.copy(chats = chats, link = Link.Online, linkError = "",
                                openChat = chats.firstOrNull { it.id == current.openChat?.id } ?: current.openChat)
                        }
                        _pending.update { it.caughtUp(chats) }
                    } else _state.update { it.copy(link = Link.Online, linkError = "") }
                    backoff = 1_000L
                    if (!updateChecked && desktopClient == null) { updateChecked = true; afterFirstContact() }
                    if (!appUpdateChecked && desktopClient != null) { appUpdateChecked = true; checkAppUpdate() }
                } catch (e: Exception) {
                    if (e is CancellationException) throw e
                    version = -1
                    if (handleFailure(e, notify = false)) return@launch
                    if (e !is UnlockRequiredException) {
                        _state.update { it.copy(link = Link.Offline, linkError = friendly(e)) }
                        delay(backoff)
                        backoff = (backoff * 2).coerceAtMost(15_000L)
                    }
                }
            }
        }
    }

    /** Once per session: learn whether Claude is signed in, and bring an older server up to this app's version. */
    private fun afterFirstContact() {
        viewModelScope.launch {
            try {
                val info = client().serverInfo()
                _state.update { it.copy(claudeReady = info.claude.loggedIn, serverVersion = info.version) }
                if (newer(payload.serverVersion, info.version) && info.running == 0) {
                    _state.update { it.copy(notice = "Updating the server to ${payload.serverVersion}…") }
                    try {
                        client().updateServer(payload.server)
                    } catch (e: ServerException) {
                        // The server answered and refused. Say so: otherwise the phone quietly keeps an old server.
                        _state.update { it.copy(notice = "The server didn't update to ${payload.serverVersion}: ${e.message}. Retry from the Server screen.") }
                    }
                }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                handleFailure(e, notify = false)
            }
        }
    }

    /** A PC with auto-update on has built a newer copy of this app for this phone: fetch it through the server and
     *  install it. Failing is never worth interrupting the session for; the next start asks again. */
    private fun checkAppUpdate() {
        val config = enrolment ?: return
        viewModelScope.launch {
            try {
                AppUpdater.run(getApplication<Application>(), client(), config.build)?.let { line -> _state.update { it.copy(notice = line) } }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                // A PC without auto-update answers 404; anything else is shown, so a stuck update is not silent.
                if (!(e is ServerException && e.status == 404)) _state.update { it.copy(notice = "The app update didn't download: ${friendly(e)}") }
            }
        }
    }

    private fun newer(a: String, b: String): Boolean {
        val x = a.split('.').map { it.toIntOrNull() ?: 0 }
        val y = b.split('.').map { it.toIntOrNull() ?: 0 }
        for (i in 0 until maxOf(x.size, y.size)) {
            val d = x.getOrElse(i) { 0 } - y.getOrElse(i) { 0 }
            if (d != 0) return d > 0
        }
        return false
    }

    /** The transcript poll only runs while a chat is open. */
    private fun startMessagesPoll(chatId: String) {
        messagesJob?.cancel()
        messagesJob = viewModelScope.launch {
            var version = -1
            var backoff = 1_000L
            while (isActive) {
                if (connection == null && desktopClient == null) break
                if (_state.value.locked || _state.value.securityAlert.isNotEmpty()) { delay(400); continue }
                try {
                    val update = client().messages(chatId, version, VpsClient.POLL_SECONDS)
                    if (!update.unchanged) {
                        _state.update { current ->
                            if ((current.screen as? Screen.Chat)?.id != chatId) current
                            else current.copy(
                                messages = update.applyTo(current.messages),
                                openChat = update.chat ?: current.openChat,
                                detail = update.detail ?: current.detail,
                                steer = current.steer && (update.chat?.working ?: true),
                                link = Link.Online, linkError = "",
                            )
                        }
                        val now = _state.value
                        if ((now.screen as? Screen.Chat)?.id == chatId)
                            _pending.update { it.caughtUp(chatId, now.messages, update.detail, update.chat) }
                    }
                    version = update.version
                    backoff = 1_000L
                } catch (e: Exception) {
                    if (e is CancellationException) throw e
                    version = -1
                    if (e is TranscriptOutOfSyncException) continue
                    if (e is ServerException && e.status == 404) {
                        _state.update { it.copy(notice = "That chat is no longer on the server.") }
                        closeChatScreen()
                        return@launch
                    }
                    if (handleFailure(e, notify = false)) return@launch
                    if (e !is UnlockRequiredException) {
                        _state.update { it.copy(link = Link.Offline, linkError = friendly(e)) }
                        delay(backoff)
                        backoff = (backoff * 2).coerceAtMost(15_000L)
                    }
                }
            }
        }
    }

    /** A team's screen polls each member like an open chat and merges what they say. Members come and go - a busy team
     *  summons another agent - so the roster is re-read from the chat list every couple of seconds. */
    private fun startTeamPoll(teamId: String, hostId: String) {
        teamJob?.cancel()
        teamJob = viewModelScope.launch {
            val polls = mutableMapOf<String, Job>()
            while (isActive) {
                val members = _state.value.chats.filter { it.team?.id == teamId }.map { it.id }.toSet()
                (polls.keys - members).forEach { id ->
                    polls.remove(id)?.cancel()
                    _state.update { it.copy(teamRows = it.teamRows - id).withTeamMessages() }
                }
                (members - polls.keys).forEach { id -> polls[id] = launch { pollTeamMember(teamId, id, host = id == hostId) } }
                delay(2_000)
            }
        }
    }

    private suspend fun CoroutineScope.pollTeamMember(teamId: String, chatId: String, host: Boolean) {
        var version = -1
        var backoff = 1_000L
        while (isActive) {
            if (connection == null && desktopClient == null) return
            if (_state.value.locked || _state.value.securityAlert.isNotEmpty()) { delay(400); continue }
            try {
                val update = client().messages(chatId, version, VpsClient.POLL_SECONDS)
                if (!update.unchanged) {
                    _state.update { current ->
                        if ((current.screen as? Screen.Team)?.id != teamId) current
                        else current.copy(
                            teamRows = current.teamRows + (chatId to update.applyTo(current.teamRows[chatId].orEmpty())),
                            // The composer and its switches belong to the first agent, as on the PC's team terminal.
                            openChat = if (host) update.chat ?: current.openChat else current.openChat,
                            detail = if (host) update.detail ?: current.detail else current.detail,
                            steer = if (host) current.steer && (update.chat?.working ?: true) else current.steer,
                            link = Link.Online, linkError = "",
                        ).withTeamMessages()
                    }
                    val now = _state.value
                    if (host && (now.screen as? Screen.Team)?.id == teamId)
                        _pending.update { it.caughtUp(chatId, now.messages, update.detail, update.chat) }
                }
                version = update.version
                backoff = 1_000L
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                version = -1
                if (e is TranscriptOutOfSyncException) continue
                // The agent left the team; the roster check drops its rows.
                if (e is ServerException && e.status == 404) return
                if (handleFailure(e, notify = false)) return
                if (e !is UnlockRequiredException) {
                    delay(backoff)
                    backoff = (backoff * 2).coerceAtMost(15_000L)
                }
            }
        }
    }

    /** On a team's screen, [UiState.messages] is every member's rows as one conversation, each naming its agent. */
    private fun UiState.withTeamMessages(): UiState {
        val team = screen as? Screen.Team ?: return this
        val members = chats.filter { it.team?.id == team.id }
        val names = members.associate { it.id to it.agentName.ifBlank { it.title } }
        val order = members.map { it.id }.filter { it in teamRows } + teamRows.keys.filter { id -> members.none { it.id == id } }
        return copy(messages = mergeTeamTranscript(order.map { (names[it] ?: "Agent") to teamRows.getValue(it) }))
    }

    /** "Reconnect now": a fresh connection, then every poll tries again at once. */
    fun retryNow() {
        val config = enrolment
        if (config != null) {
            // A PC's app. While it is pairing there is no link yet, and the pairing loop is already asking.
            val pairing = store.loadPairing() ?: return
            if (desktop == null) return
            _state.update { it.copy(link = Link.Connecting, linkError = "") }
            connectDesktop(config, pairing)   // a new relay session, and the chat list poll
            restartOpenPolls()
            return
        }
        val profile = _state.value.profile ?: return
        _state.update { it.copy(link = Link.Connecting, linkError = "") }
        connect(profile)
        restartOpenPolls()
    }

    /** The app is back on screen. A link that is down tries again now, instead of after its retry delay of up to 15
     *  seconds. The link itself is kept, because it may be fine and only the PC slow; "Reconnect now" starts a new one. */
    fun onAppVisible() {
        val s = _state.value
        if (s.link != Link.Offline || s.securityAlert.isNotEmpty() || (connection == null && desktopClient == null)) return
        startChatsPoll()
        restartOpenPolls()
    }

    /** The open chat's or team's polls, started again so they ask now. */
    private fun restartOpenPolls() {
        when (val screen = _state.value.screen) {
            is Screen.Chat -> startMessagesPoll(screen.id)
            is Screen.Team -> startTeamPoll(screen.id, screen.hostId)
            else -> Unit
        }
    }

    // =============================================================================================================
    // the turn
    // =============================================================================================================

    /** Every keystroke lands here. It only records the per-chat draft: publishing it in [UiState] made each letter
     *  redraw the whole chat screen, which on a slow phone took seconds and dropped keystrokes. */
    fun onDraftChanged(value: String) {
        val chatId = openChatId() ?: return
        drafts.set(chatId, value)
    }

    fun setSteer(on: Boolean) = _state.update { it.copy(steer = on) }

    // ---------------- voice ----------------

    private var recorder: android.media.MediaRecorder? = null
    private var recording: java.io.File? = null

    /** Start recording for the open chat. The caller has the microphone permission already. AAC at 16 kHz mono and
     *  24 kbps is about 180 KB a minute, so the three-minute cap stays under the PC channel's 1 MB request limit. */
    fun startVoice() {
        if (_state.value.voice != Voice.Idle || openChatId() == null) return
        val app = getApplication<Application>()
        val file = java.io.File(app.cacheDir, "voice-${System.currentTimeMillis()}.m4a")
        val mic = if (android.os.Build.VERSION.SDK_INT >= 31) android.media.MediaRecorder(app)
        else @Suppress("DEPRECATION") android.media.MediaRecorder()
        try {
            mic.setAudioSource(android.media.MediaRecorder.AudioSource.VOICE_RECOGNITION)
            mic.setOutputFormat(android.media.MediaRecorder.OutputFormat.MPEG_4)
            mic.setAudioEncoder(android.media.MediaRecorder.AudioEncoder.AAC)
            mic.setAudioSamplingRate(16_000)
            mic.setAudioChannels(1)
            mic.setAudioEncodingBitRate(24_000)
            mic.setMaxDuration(180_000)
            mic.setOutputFile(file.absolutePath)
            mic.setOnInfoListener { _, what, _ ->
                if (what == android.media.MediaRecorder.MEDIA_RECORDER_INFO_MAX_DURATION_REACHED) viewModelScope.launch { stopVoice() }
            }
            mic.prepare()
            mic.start()
        } catch (e: Exception) {
            mic.release(); file.delete()
            _state.update { it.copy(notice = "Could not use the microphone: ${e.message ?: "unknown error"}") }
            return
        }
        recorder = mic
        recording = file
        _state.update { it.copy(voice = Voice.Recording) }
    }

    /** Stop recording and have the PC transcribe it; the text joins whatever is already in the message box. */
    fun stopVoice() {
        val mic = recorder ?: return
        val file = recording
        recorder = null; recording = null
        val stopped = runCatching { mic.stop() }.isSuccess   // throws when stopped before any audio was captured
        mic.release()
        val chatId = openChatId()
        if (!stopped || file == null || chatId == null || file.length() == 0L) {
            file?.delete()
            _state.update { it.copy(voice = Voice.Idle) }
            return
        }
        _state.update { it.copy(voice = Voice.Transcribing) }
        viewModelScope.launch {
            try {
                val audio = withContext(Dispatchers.IO) {
                    android.util.Base64.encodeToString(file.readBytes(), android.util.Base64.NO_WRAP)
                }
                val text = client().transcribe(audio).trim()
                if (text.isEmpty()) _state.update { it.copy(notice = "No speech was heard in that recording.") }
                else {
                    val before = drafts.get(chatId)
                    val joined = if (before.isBlank()) text else before.trimEnd() + " " + text
                    drafts.set(chatId, joined)
                    _state.update { if (openChatId() == chatId) it.copy(draft = joined, draftRev = it.draftRev + 1) else it }
                }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                handleFailure(e)
            } finally {
                withContext(NonCancellable) { file.delete() }
                _state.update { it.copy(voice = Voice.Idle) }
            }
        }
    }

    /** Leaving the chat or the app drops a recording rather than sending it somewhere unexpected. */
    fun cancelVoice() {
        val mic = recorder ?: return
        recorder = null
        runCatching { mic.stop() }
        mic.release()
        recording?.delete(); recording = null
        _state.update { it.copy(voice = Voice.Idle) }
    }

    fun send() {
        val chatId = openChatId() ?: return
        val images = _state.value.images
        // A photo on its own is a complete message; it does not go through the text draft at all.
        val imageOnly = drafts.get(chatId).isBlank() && images.isNotEmpty()
        if (imageOnly && _state.value.sending) return
        val text = if (imageOnly) "" else drafts.beginSend(chatId) ?: return
        val working = _state.value.openChat?.working == true
        val steer = _state.value.steer && working
        // The message shows at once, as the user's bubble, or as a queued one while the agent is busy; the PC's own copy
        // takes its place when it arrives. A failed send takes it away again and hands the text back to the box.
        val sendId = ++pendingSeq
        _pending.update {
            it.withSend(PendingSend(sendId, chatId, text, images.size, steer, queued = working && !steer, starts = !working,
                seen = PendingSend.seenIn(_state.value.messages, text, images.size)))
        }
        _state.update {
            it.copy(draft = if (imageOnly) it.draft else "", draftRev = if (imageOnly) it.draftRev else it.draftRev + 1,
                sending = true, images = emptyList())
        }
        viewModelScope.launch {
            var failed = false
            try {
                val result = client().send(chatId, text, images.map { ImageAttachment(it.mimeType, it.base64) }, steer)
                // The agent may have turned busy (or free) meanwhile: the bubble becomes what the PC actually did with it,
                // queued, steered into the running turn, or a new turn with the working row under it.
                _pending.update {
                    it.mapSend(sendId) { s -> s.copy(queued = result.queued, steer = result.steered, starts = !result.queued && !result.steered) }
                }
                forgetLater(sendId)
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                failed = true
                _pending.update { it.without(sendId) }
                handleFailure(e)
                if (openChatId() == chatId) _state.update { it.copy(images = images + it.images) }
            } finally {
                if (!imageOnly) drafts.finishSend(chatId, failed)
                // Only a failed send hands text back to the box; otherwise it holds whatever was typed meanwhile.
                _state.update {
                    if (openChatId() == chatId) it.copy(sending = false, draft = drafts.get(chatId),
                        draftRev = if (failed && !imageOnly) it.draftRev + 1 else it.draftRev) else it
                }
            }
        }
    }

    /** The turn stops showing as working at once; if the PC refuses, it shows as working again. */
    fun stopTurn() {
        val chatId = openChatId() ?: return
        val id = ++pendingSeq
        _pending.update { it.withStop(PendingStop(id, chatId)) }
        act(pendingId = id) { client, chat -> client.stop(chat) }
    }

    /** Shrinks picked photos to what Claude can use (long edge 1568 px), as JPEG, before they go anywhere. */
    fun attachImages(uris: List<Uri>) {
        if (uris.isEmpty()) return
        viewModelScope.launch {
            val added = withContext(Dispatchers.IO) {
                uris.take(4).mapNotNull { uri -> runCatching { encodeImage(uri) }.getOrNull() }
            }
            if (added.size < uris.size.coerceAtMost(4)) _state.update { it.copy(notice = "Some images could not be read.") }
            _state.update { it.copy(images = (it.images + added).take(4)) }
        }
    }

    fun removeImage(id: Long) = _state.update { it.copy(images = it.images.filterNot { img -> img.id == id }) }

    private fun encodeImage(uri: Uri): PendingImage {
        val resolver = getApplication<Application>().contentResolver
        val bounds = BitmapFactory.Options().apply { inJustDecodeBounds = true }
        resolver.openInputStream(uri).use { BitmapFactory.decodeStream(it, null, bounds) }
        require(bounds.outWidth > 0 && bounds.outHeight > 0) { "not an image" }
        var sample = 1
        while (maxOf(bounds.outWidth, bounds.outHeight) / (sample * 2) >= 1568) sample *= 2
        val decoded = resolver.openInputStream(uri).use {
            BitmapFactory.decodeStream(it, null, BitmapFactory.Options().apply { inSampleSize = sample })
        } ?: throw IOException("unreadable image")
        val scale = 1568f / maxOf(decoded.width, decoded.height)
        val bitmap = if (scale < 1f) Bitmap.createScaledBitmap(decoded, (decoded.width * scale).toInt(), (decoded.height * scale).toInt(), true) else decoded
        val out = ByteArrayOutputStream()
        bitmap.compress(Bitmap.CompressFormat.JPEG, 85, out)
        val bytes = out.toByteArray()
        return PendingImage(++imageSeq, "image/jpeg", Base64.encodeToString(bytes, Base64.NO_WRAP), bitmap.width, bitmap.height, bytes.size)
    }

    // ---------------- answering the agent ----------------

    fun respondToPermission(requestId: String, allow: Boolean, always: Boolean = false) =
        decide(requestId, if (allow) "allow" else "deny") { client, chatId -> client.respondToPermission(chatId, requestId, allow, always) }

    fun answerQuestion(requestId: String, answers: List<Triple<String, List<String>, String>>) =
        decide(requestId, "allow") { client, chatId -> client.answerQuestion(chatId, requestId, answers) }

    fun decidePlan(requestId: String, approve: Boolean, autoAccept: Boolean, feedback: String = "") =
        decide(requestId, if (approve) "allow" else "deny") { client, chatId -> client.decidePlan(chatId, requestId, approve, autoAccept, feedback) }

    /** An answered card shows its answer ("allow" or "deny", as the PC words it) at once, and asks again if the PC refuses. */
    private fun decide(requestId: String, status: String, block: suspend (VpsClient, String) -> Unit) {
        val chatId = openChatId() ?: return
        val id = ++pendingSeq
        _pending.update { it.withDecision(PendingDecision(id, chatId, requestId, status)) }
        act(pendingId = id, block = block)
    }

    // ---------------- session controls ----------------

    fun loadOptions() {
        val chatId = openChatId() ?: return
        if (_state.value.optionsBusy) return
        val generation = screenGeneration
        _state.update { it.copy(optionsBusy = true) }
        optionsJob = viewModelScope.launch {
            try {
                val options = client().options(chatId)
                _state.update { if (screenGeneration != generation) it else it.copy(options = options, optionsBusy = false) }
                _pending.update { it.caughtUp(chatId, options) }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                _state.update { it.copy(optionsBusy = false) }
                if (screenGeneration == generation) handleFailure(e)
            }
        }
    }

    fun setModel(model: String?) = setting({ s, id -> s.copy(model = Pending(id, model)) }) { client, chatId -> client.setModel(chatId, model) }
    fun setEffort(effort: String?) = setting({ s, id -> s.copy(effort = Pending(id, effort)) }) { client, chatId -> client.setEffort(chatId, effort) }
    fun setMode(mode: String) = setting({ s, id -> s.copy(mode = Pending(id, mode)) }) { client, chatId -> client.setMode(chatId, mode) }
    fun setFastMode(on: Boolean) = setting({ s, id -> s.copy(fast = Pending(id, on)) }) { client, chatId -> client.setFastMode(chatId, on) }

    /** The composer's robot. Turning it off also turns the swarm off, as on the PC. */
    fun setTeam(on: Boolean) = setting({ s, id -> s.copy(team = Pending(id, on)) }, reload = false) { client, chatId -> client.setTeam(chatId, on) }

    fun setSwarm(on: Boolean) = setting({ s, id -> s.copy(swarm = Pending(id, on)) }, reload = false) { client, chatId -> client.setSwarm(chatId, on) }

    /** A session setting or switch: it shows at once, and goes back if the PC says no. The PC's own answer replaces it
     *  as soon as a poll brings it. */
    private fun setting(change: (PendingSettings, Long) -> PendingSettings, reload: Boolean = true, block: suspend (VpsClient, String) -> Unit) {
        val chatId = openChatId() ?: return
        val id = ++pendingSeq
        _pending.update { it.withSetting(chatId) { s -> change(s, id) } }
        act(reload = reload, pendingId = id, block = block)
    }
    fun compact() = act { client, chatId -> client.compact(chatId) }
    fun sendQueuedNow(ordinal: Int) = unqueue(ordinal) { client, chatId -> client.sendQueuedNow(chatId, ordinal) }
    fun cancelQueued(ordinal: Int) = unqueue(ordinal) { client, chatId -> client.cancelQueued(chatId, ordinal) }

    /** "Send now" or "Cancel" on a queued message: its card leaves the queue at once, and comes back if the PC refuses. */
    private fun unqueue(ordinal: Int, block: suspend (VpsClient, String) -> Unit) {
        val chatId = openChatId() ?: return
        val shown = _state.value.messages
        val row = shown.firstOrNull { it.kind == "queued" && it.ordinal == ordinal }
        if (row == null) { act(block = block); return }
        val id = ++pendingSeq
        _pending.update {
            it.withUnqueue(PendingUnqueue(id, chatId, row.text, ordinal, seen = shown.count { m -> m.kind == "queued" && m.text == row.text }))
        }
        act(pendingId = id, block = block)
    }

    // ---------------- chat lifecycle ----------------

    fun togglePin(chat: ChatSummary) {
        // Flip what the screen shows, which already includes a pin the PC has not confirmed yet.
        val pinned = !(state.value.chats.firstOrNull { it.id == chat.id } ?: chat).pinned
        val id = ++pendingSeq
        _pending.update { it.withChatEdit(chat.id) { e -> e.copy(pinned = Pending(id, pinned)) } }
        chatEdit(id) { it.togglePin(chat.id) }
    }

    fun rename(chat: ChatSummary, title: String) {
        val trimmed = title.trim()
        if (trimmed.isEmpty()) return
        val id = ++pendingSeq
        _pending.update { it.withChatEdit(chat.id) { e -> e.copy(title = Pending(id, trimmed)) } }
        chatEdit(id) { it.rename(chat.id, trimmed) }
    }

    fun archive(chat: ChatSummary) = remove(chat) { it.close(chat.id) }

    fun delete(chat: ChatSummary) = remove(chat) { it.delete(chat.id) }

    /** Archive or delete: the chat leaves the list, and its screen closes, at once. If the PC refuses, it comes back. */
    private fun remove(chat: ChatSummary, block: suspend (VpsClient) -> Unit) {
        val id = ++pendingSeq
        _pending.update { it.withChatEdit(chat.id) { e -> e.copy(hidden = Pending(id, true)) } }
        if (openChatId() == chat.id) closeChatScreen()
        chatEdit(id, block)
    }

    private fun chatEdit(id: Long, block: suspend (VpsClient) -> Unit) {
        viewModelScope.launch {
            try {
                block(client())
                forgetLater(id)
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                _pending.update { it.without(id) }
                handleFailure(e)
            }
        }
    }

    /** A change the PC accepted stops being drawn once the PC shows it, or after [PENDING_WINDOW_MS] whatever happens: by
     *  then the PC's own word is what the screen should show, even where it words the change differently (a model's short
     *  name resolved to its full one). */
    private fun forgetLater(id: Long) {
        viewModelScope.launch {
            delay(PENDING_WINDOW_MS)
            _pending.update { it.without(id) }
        }
    }

    // ---------------- starting a chat ----------------

    fun openNewChat() {
        changeScreen()
        val generation = screenGeneration
        _state.update { it.copy(screen = Screen.NewChat, newChat = NewChatState(loading = true)) }
        foldersJob = viewModelScope.launch { loadFolders(generation, select = null) }
    }

    private suspend fun loadFolders(generation: Int, select: String?) {
        try {
            val folders = client().folders()
            _state.update {
                if (screenGeneration != generation) it else {
                    // The PC's default AI and its default login, unless the user already picked others here.
                    val provider = it.newChat.provider.ifBlank {
                        folders.defaultProvider.takeIf { p -> folders.providers.any { c -> c.id == p && c.usable } }
                            ?: folders.providers.firstOrNull { c -> c.usable }?.id.orEmpty()
                    }
                    it.copy(newChat = it.newChat.copy(
                        loading = false, folders = folders, folderBusy = false,
                        cwd = select ?: it.newChat.cwd.ifBlank { folders.preferred.ifBlank { folders.folders.firstOrNull()?.cwd.orEmpty() } },
                        provider = provider,
                        accountId = it.newChat.accountId?.takeIf { id -> folders.accounts.any { a -> a.provider == provider && a.id == id && a.usable } }
                            ?: folders.defaultAccount(provider)?.id,
                    ))
                }
            }
        } catch (e: Exception) {
            if (e is CancellationException) throw e
            if (screenGeneration == generation && !handleFailure(e, notify = false)) {
                _state.update { it.copy(newChat = it.newChat.copy(loading = false, folderBusy = false, error = friendly(e))) }
            }
        }
    }

    fun onNewChat(transform: (NewChatState) -> NewChatState) = _state.update { it.copy(newChat = transform(it.newChat).copy(error = "")) }

    fun createFolder(name: String, git: Boolean) = folderAction { it.newFolder(name.trim(), git).cwd }

    fun cloneRepo(url: String) = folderAction { it.cloneRepo(url.trim()).cwd }

    private fun folderAction(block: suspend (VpsClient) -> String) {
        if (_state.value.newChat.folderBusy) return
        val generation = screenGeneration
        _state.update { it.copy(newChat = it.newChat.copy(folderBusy = true, error = "")) }
        viewModelScope.launch {
            try {
                val cwd = block(client())
                loadFolders(generation, select = cwd)
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                if (!handleFailure(e, notify = false)) _state.update { it.copy(newChat = it.newChat.copy(folderBusy = false, error = friendly(e))) }
            }
        }
    }

    fun cancelNewChat() {
        changeScreen()
        _state.update { it.copy(screen = Screen.Chats, newChat = NewChatState()) }
    }

    fun createChat() {
        val form = _state.value.newChat
        if (form.busy || _state.value.screen != Screen.NewChat) return
        if (form.cwd.isBlank()) { _state.update { it.copy(newChat = it.newChat.copy(error = "Pick or create a project folder first.")) }; return }
        val generation = screenGeneration
        _state.update { it.copy(newChat = it.newChat.copy(busy = true, error = "")) }
        viewModelScope.launch {
            try {
                // A VPS server runs Claude only. The PC runs any of its AIs, under the login picked here.
                val provider = form.provider.ifBlank { "claude" }
                val id = client().newChat(form.cwd, form.title.ifBlank { null }, form.mode, null,
                    provider = provider, accountId = if (_state.value.desktopMode) form.accountId else null,
                    team = _state.value.desktopMode && form.team)
                if (id.isBlank()) throw IOException("The server did not start a chat.")
                if (screenGeneration != generation) return@launch
                val summary = _state.value.chats.firstOrNull { it.id == id } ?: ChatSummary.from(
                    JSONObject().put("id", id).put("title", form.title.ifBlank { "New chat" }).put("provider", provider)
                        .put("providerLabel", form.folders.providers.firstOrNull { it.id == provider }?.label ?: "Claude")
                        .put("cwd", form.cwd).put("mode", form.mode)
                        .put("folder", form.folders.folders.firstOrNull { it.cwd == form.cwd }?.name.orEmpty()))
                _state.update { it.copy(newChat = NewChatState()) }
                openChat(summary)
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                if (!handleFailure(e, notify = false) && screenGeneration == generation) {
                    _state.update { it.copy(newChat = it.newChat.copy(busy = false, error = friendly(e))) }
                }
            }
        }
    }

    // =============================================================================================================
    // plumbing
    // =============================================================================================================

    /** One-shot call against the open chat; failures become a notice, never a crash. */
    private fun act(reload: Boolean = false, pendingId: Long? = null, block: suspend (VpsClient, String) -> Unit) {
        val chatId = openChatId() ?: return
        val generation = screenGeneration
        viewModelScope.launch {
            try {
                block(client(), chatId)
                pendingId?.let(::forgetLater)
                if (reload && screenGeneration == generation) {
                    optionsJob?.cancel()
                    _state.update { it.copy(optionsBusy = false) }
                    loadOptions()
                }
            } catch (e: Exception) {
                if (e is CancellationException) throw e
                // The PC said no: the tap that was already showing goes back to what the PC has.
                pendingId?.let { id -> _pending.update { it.without(id) } }
                if (screenGeneration == generation) handleFailure(e) else handleFailure(e, notify = false)
            }
        }
    }

    override fun onCleared() {
        cancelVoice()
        connection?.close()
        // The relay's SSH session too, so an app that closed (KeepAlive's ten minutes ran out) leaves no session behind.
        desktop?.close()
        super.onCleared()
    }

    private fun friendly(e: Throwable): String = when (e) {
        is UnknownHostKeyException -> e.message.orEmpty()
        is ServerException -> e.message ?: "The server refused that."
        is java.net.SocketTimeoutException -> "The server did not answer in time."
        is java.net.ConnectException -> "Can't reach the server. Check its address and that it is running."
        is IllegalStateException -> e.message ?: "Something went wrong."
        else -> e.message ?: "Something went wrong."
    }
}
