package com.vibecode.mobile

import android.content.ActivityNotFoundException
import android.content.Intent
import android.net.Uri
import android.os.Bundle
import android.os.SystemClock
import android.provider.Settings
import androidx.activity.SystemBarStyle
import androidx.activity.compose.BackHandler
import androidx.activity.compose.rememberLauncherForActivityResult
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.PickVisualMediaRequest
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.foundation.background
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.SnackbarHost
import androidx.compose.material3.SnackbarHostState
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.DisposableEffect
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.unit.dp
import androidx.fragment.app.FragmentActivity
import androidx.lifecycle.Lifecycle
import androidx.lifecycle.LifecycleEventObserver
import androidx.lifecycle.ViewModelProvider
import androidx.lifecycle.compose.LocalLifecycleOwner
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import com.vibecode.mobile.data.AppLock
import com.vibecode.mobile.data.DeviceKeys
import com.vibecode.mobile.ui.ChatActions
import com.vibecode.mobile.ui.ChatListActions
import com.vibecode.mobile.ui.ChatListScreen
import com.vibecode.mobile.ui.PairScreen
import com.vibecode.mobile.ui.UnbuiltScreen
import com.vibecode.mobile.ui.ChatScreen
import com.vibecode.mobile.ui.FileViewerScreen
import com.vibecode.mobile.ui.LockScreen
import com.vibecode.mobile.ui.NewChatActions
import com.vibecode.mobile.ui.NewChatScreen
import com.vibecode.mobile.ui.ServerActions
import com.vibecode.mobile.ui.ServerScreen
import com.vibecode.mobile.ui.SetupScreen
import com.vibecode.mobile.ui.VibeCodeTheme
import com.vibecode.mobile.ui.VibeColors
import androidx.lifecycle.lifecycleScope
import androidx.lifecycle.repeatOnLifecycle
import kotlinx.coroutines.launch
import com.vibecode.mobile.data.AppUpdater

/** FragmentActivity because BiometricPrompt needs a fragment manager to host the system dialog. */
class MainActivity : FragmentActivity() {

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Before any connection: whether each exchange with the PC also carries the ML-KEM layer.
        com.vibecode.mobile.data.PostQuantumSetting.load(applicationContext)
        // Screenshots and screen recordings are allowed, at the user's request (this used to set FLAG_SECURE). The
        // trade-off: the recents thumbnail can show a chat too, since nothing hides the window from captures now.
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(android.graphics.Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(android.graphics.Color.TRANSPARENT),
        )
        setContent { VibeCodeTheme { App(activity = this) } }
        // An app update Android wants the user to confirm (the PC's Phone window > Developer > Auto-update). Its screen can
        // only start while this activity is in front, so it waits here until it is.
        lifecycleScope.launch {
            repeatOnLifecycle(Lifecycle.State.RESUMED) {
                AppUpdater.confirm.collect { screen ->
                    if (screen != null) {
                        AppUpdater.confirm.value = null
                        try { startActivity(screen) } catch (_: ActivityNotFoundException) { }
                    }
                }
            }
        }
        // Ten minutes out of sight without the user coming back: close, as if swiped away from Recents (KeepAlive).
        lifecycleScope.launch { KeepAlive.expired.collect { finishAndRemoveTask() } }
    }

    /** The same view model the screens use (Compose's viewModel() asks this activity's store for it). */
    private val vm by lazy { ViewModelProvider(this)[AppViewModel::class.java] }

    override fun onStart() {
        super.onStart()
        KeepAlive.stop()   // back in sight: nothing more to keep
        vm.onAppVisible()  // and a link that dropped meanwhile tries again now
    }

    override fun onStop() {
        super.onStop()
        if (!isChangingConfigurations) {
            backgroundedAt = SystemClock.elapsedRealtime()
            // Keep the connection for ten minutes, in case the user comes back. Not when the app is closing anyway, nor
            // for a copy no PC built, which has no connection to keep.
            if (!isFinishing && vm.state.value.screen !is Screen.Unbuilt) KeepAlive.appHidden(this)
        }
    }

    override fun onDestroy() {
        // Closing for good (back, swiped away, or the ten minutes ran out), not just turning the screen.
        if (!isChangingConfigurations) KeepAlive.stop()
        super.onDestroy()
    }

    /** A short grace period: glancing at a notification should not cost a fingerprint, a minute on the desk should. */
    fun shouldRelock(): Boolean {
        val elapsed = backgroundedAt.takeIf { it != 0L }?.let { SystemClock.elapsedRealtime() - it }
        backgroundedAt = 0L
        return elapsed != null && elapsed > RELOCK_AFTER_MS
    }

    fun openUrl(url: String) {
        try {
            startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } catch (_: ActivityNotFoundException) { /* no browser: nothing sensible to do */ }
    }

    private companion object {
        const val RELOCK_AFTER_MS = 60_000L
        var backgroundedAt = 0L
    }
}

@Composable
private fun App(activity: MainActivity, vm: AppViewModel = viewModel()) {
    val state by vm.state.collectAsStateWithLifecycle()
    val snackbar = remember { SnackbarHostState() }
    val picker = rememberLauncherForActivityResult(ActivityResultContracts.PickMultipleVisualMedia(4)) { uris -> vm.attachImages(uris) }
    // The composer's microphone asks once; a refusal says why the button did nothing.
    val micPermission = rememberLauncherForActivityResult(ActivityResultContracts.RequestPermission()) { granted ->
        if (granted) vm.startVoice() else vm.showNotice("Allow the microphone in Android settings to speak messages.")
    }
    val startMic = {
        if (androidx.core.content.ContextCompat.checkSelfPermission(activity, android.Manifest.permission.RECORD_AUDIO)
            == android.content.pm.PackageManager.PERMISSION_GRANTED) vm.startVoice()
        else micPermission.launch(android.Manifest.permission.RECORD_AUDIO)
    }

    val lifecycle = LocalLifecycleOwner.current.lifecycle
    DisposableEffect(lifecycle) {
        val observer = LifecycleEventObserver { _, event -> if (event == Lifecycle.Event.ON_START && activity.shouldRelock()) vm.lock() }
        lifecycle.addObserver(observer)
        onDispose { lifecycle.removeObserver(observer) }
    }

    if (state.locked) {
        var unavailable by remember { mutableStateOf(false) }
        val unlock = {
            unavailable = false
            AppLock.prompt(activity, onSuccess = vm::onUnlocked, onUnavailable = { unavailable = true })
        }
        LaunchedEffect(Unit) { unlock() }
        LockScreen(onUnlock = unlock, authenticationUnavailable = unavailable,
            onSecuritySettings = { activity.startActivity(Intent(Settings.ACTION_SECURITY_SETTINGS)) })
        return
    }

    LaunchedEffect(state.notice) {
        if (state.notice.isNotBlank()) {
            snackbar.showSnackbar(state.notice)
            vm.dismissNotice()
        }
    }

    val screen = state.screen
    BackHandler(enabled = (screen is Screen.Chat || screen is Screen.Team) && state.sheet == Sheet.None) { vm.closeChatScreen() }
    BackHandler(enabled = screen is Screen.NewChat) { vm.cancelNewChat() }
    BackHandler(enabled = screen is Screen.Server) { vm.closeServer() }
    BackHandler(enabled = screen is Screen.File) { vm.closeFile() }
    BackHandler(enabled = screen is Screen.Setup && state.setup.step == SetupStep.HostKey) { vm.backToSetupForm() }

    Scaffold(
        containerColor = VibeColors.Bg0,
        contentWindowInsets = WindowInsets(0, 0, 0, 0),
        snackbarHost = {
            SnackbarHost(snackbar, modifier = Modifier.imePadding().safeDrawingPadding()) { data ->
                Box(Modifier.padding(14.dp).clip(RoundedCornerShape(10.dp)).background(VibeColors.Bg3).padding(14.dp)) {
                    Text(data.visuals.message, style = MaterialTheme.typography.bodyMedium, color = VibeColors.Text)
                }
            }
        },
    ) { outer ->
        Box(Modifier.fillMaxSize().padding(outer).background(VibeColors.Bg0)) {
            when (screen) {
                is Screen.Pair -> PairScreen(state.pair, vm::startPairing)
                is Screen.Unbuilt -> UnbuiltScreen()
                is Screen.Setup -> SetupScreen(
                    state = state.setup,
                    onChange = vm::onSetupChanged,
                    onContinue = vm::probeServer,
                    onConfirmHostKey = vm::confirmHostKey,
                    onBack = vm::backToSetupForm,
                    onFinish = vm::finishSetup,
                )

                is Screen.Chats -> ChatListScreen(state, ChatListActions(
                    onOpen = vm::openChat, onRetry = vm::retryNow, onServer = vm::openServer, onLock = vm::lock,
                    onNewChat = vm::openNewChat, onPin = vm::togglePin, onRename = vm::rename,
                    onArchive = vm::archive, onDelete = vm::delete, onSetUpAgain = vm::setUpAgain, onRetryAlert = vm::retryAfterAlert,
                    onOpenTeam = vm::openTeam,
                ))

                is Screen.NewChat -> NewChatScreen(state.newChat, NewChatActions(
                    onChange = vm::onNewChat, onCreateFolder = vm::createFolder, onClone = vm::cloneRepo,
                    onCreate = vm::createChat, onCancel = vm::cancelNewChat,
                ))

                is Screen.Server -> ServerScreen(
                    state = state.server,
                    profile = state.profile,
                    keys = remember(state.profile) { runCatching { DeviceKeys.security() }.getOrDefault(com.vibecode.mobile.data.KeySecurity(false, false, false)) },
                    bundledVersion = vm.bundledServerVersion,
                    actions = ServerActions(
                        onBack = vm::closeServer, onRefresh = vm::refreshServer, onSignIn = vm::claudeSignInStart,
                        onOpenUrl = activity::openUrl, onSubmitCode = vm::claudeSignInCode, onCancelSignIn = vm::claudeSignInCancel,
                        onApiKey = vm::setApiKey, onToken = vm::setToken, onSignOut = vm::claudeSignOut, onUpdateClaude = vm::updateClaude,
                        onUpdateServer = vm::updateServerNow, onRemoveDevice = vm::removeDevice, onDisconnect = vm::disconnectPhone,
                        onUninstall = vm::uninstallServer,
                    ),
                )

                is Screen.File -> FileViewerScreen(screen.path, state.file, vm::closeFile)

                is Screen.Chat, is Screen.Team -> ChatScreen(
                    state = state,
                    actions = remember(vm) { ChatActions(
                        onBack = vm::closeChatScreen,
                        onDraftChanged = vm::onDraftChanged,
                        onSend = vm::send,
                        onStop = vm::stopTurn,
                        onPermission = vm::respondToPermission,
                        onAnswer = vm::answerQuestion,
                        onPlan = vm::decidePlan,
                        onSheet = vm::showSheet,
                        onDismissSheet = vm::dismissSheet,
                        onModel = vm::setModel,
                        onEffort = vm::setEffort,
                        onMode = vm::setMode,
                        onFast = vm::setFastMode,
                        onSendQueued = vm::sendQueuedNow,
                        onCancelQueued = vm::cancelQueued,
                        // Read when tapped, not when built: these actions are made once for the screen.
                        onPin = { vm.state.value.openChat?.let(vm::togglePin) },
                        onArchive = { vm.state.value.openChat?.let(vm::archive) },
                        onDelete = { vm.state.value.openChat?.let(vm::delete) },
                        onCompact = vm::compact,
                        onAttach = { picker.launch(PickVisualMediaRequest(ActivityResultContracts.PickVisualMedia.ImageOnly)) },
                        onRemoveImage = vm::removeImage,
                        onSteer = vm::setSteer,
                        onOpenFile = vm::openFile,
                        onSignIn = vm::openServer,
                        onTeam = vm::setTeam,
                        onSwarm = vm::setSwarm,
                        onLoadOptions = vm::loadOptions,
                        onMic = startMic,
                        onStopMic = vm::stopVoice,
                    ) },
                )
            }
        }
    }
}
