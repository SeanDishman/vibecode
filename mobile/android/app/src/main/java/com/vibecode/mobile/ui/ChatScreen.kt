package com.vibecode.mobile.ui

import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.consumeWindowInsets
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.fillMaxHeight
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.lazy.rememberLazyListState
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.AltRoute
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.automirrored.filled.Send
import androidx.compose.material.icons.automirrored.outlined.HelpOutline
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.AddPhotoAlternate
import androidx.compose.material.icons.filled.AutoAwesome
import androidx.compose.material.icons.filled.Bolt
import androidx.compose.material.icons.filled.Warning
import androidx.compose.material.icons.outlined.Lock
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.Groups
import androidx.compose.material.icons.filled.Schedule
import androidx.compose.material.icons.filled.Speed
import androidx.compose.material.icons.filled.ArrowUpward
import androidx.compose.material.icons.filled.Build
import androidx.compose.material.icons.filled.CheckBox
import androidx.compose.material.icons.filled.CheckBoxOutlineBlank
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.ExpandLess
import androidx.compose.material.icons.filled.ExpandMore
import androidx.compose.material.icons.filled.Image
import androidx.compose.material.icons.filled.Language
import androidx.compose.material.icons.filled.RadioButtonChecked
import androidx.compose.material.icons.filled.RadioButtonUnchecked
import androidx.compose.material.icons.filled.Search
import androidx.compose.material.icons.filled.SmartToy
import androidx.compose.material.icons.filled.Terminal
import androidx.compose.material.icons.outlined.Description
import androidx.compose.material.icons.outlined.Edit
import androidx.compose.material.icons.outlined.Lightbulb
import androidx.compose.material.icons.outlined.Shield
import androidx.compose.material.icons.filled.Checklist
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.Stop
import androidx.compose.material.icons.filled.Mic
import androidx.compose.material.icons.filled.Tune
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.FilledTonalButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.SegmentedButton
import androidx.compose.material3.SegmentedButtonDefaults
import androidx.compose.material3.SingleChoiceSegmentedButtonRow
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TextField
import androidx.compose.material3.TextFieldDefaults
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.LaunchedEffect
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.runtime.snapshotFlow
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.draw.drawBehind
import androidx.compose.ui.geometry.CornerRadius
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.PathEffect
import androidx.compose.ui.graphics.drawscope.Stroke
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.platform.LocalConfiguration
import androidx.compose.foundation.gestures.detectHorizontalDragGestures
import androidx.compose.foundation.gestures.detectTapGestures
import androidx.compose.ui.input.pointer.pointerInput
import androidx.compose.ui.platform.LocalDensity
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.onClick
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.selected
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.semantics.stateDescription
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.vibecode.mobile.Sheet
import com.vibecode.mobile.Link
import com.vibecode.mobile.Screen
import com.vibecode.mobile.UiState
import com.vibecode.mobile.Voice
import com.vibecode.mobile.data.EffortOption
import com.vibecode.mobile.data.Message
import kotlinx.coroutines.flow.distinctUntilChanged

/** Everything the chat screen can ask the view model to do, in one bag so the signature stays readable. */
class ChatActions(
    val onBack: () -> Unit,
    val onDraftChanged: (String) -> Unit,
    val onSend: () -> Unit,
    val onStop: () -> Unit,
    val onPermission: (String, Boolean, Boolean) -> Unit,
    val onAnswer: (String, List<Triple<String, List<String>, String>>) -> Unit,
    val onPlan: (String, Boolean, Boolean, String) -> Unit,
    val onSheet: (Sheet) -> Unit,
    val onDismissSheet: () -> Unit,
    val onModel: (String?) -> Unit,
    val onEffort: (String?) -> Unit,
    val onMode: (String) -> Unit,
    val onFast: (Boolean) -> Unit,
    val onSendQueued: (Int) -> Unit,
    val onCancelQueued: (Int) -> Unit,
    val onPin: () -> Unit,
    val onArchive: () -> Unit,
    val onDelete: () -> Unit,
    val onCompact: () -> Unit,
    val onAttach: () -> Unit,
    val onRemoveImage: (Long) -> Unit,
    val onSteer: (Boolean) -> Unit,
    val onOpenFile: (String) -> Unit,
    val onSignIn: () -> Unit,
    /** The composer's robot (agent team) and three-agent (swarm) switches. PC only. */
    val onTeam: (Boolean) -> Unit = {},
    val onSwarm: (Boolean) -> Unit = {},
    /** Fetch the chat's model and effort lists, for a composer menu opened before they arrived. */
    val onLoadOptions: () -> Unit = {},
    /** Start recording (asking for the microphone first if needed), and stop to have the PC transcribe it. */
    val onMic: () -> Unit = {},
    val onStopMic: () -> Unit = {},
)

/** Who is talking, in a team's merged conversation. */
@Composable
private fun SpeakerLabel(name: String) {
    Row(Modifier.padding(bottom = 6.dp), verticalAlignment = Alignment.CenterVertically) {
        Icon(Icons.Default.SmartToy, null, tint = VibeColors.Violet, modifier = Modifier.size(14.dp))
        Spacer(Modifier.width(6.dp))
        Text(name, style = MaterialTheme.typography.labelLarge, color = VibeColors.Violet, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ChatScreen(state: UiState, actions: ChatActions) {
    val chat = state.openChat
    // What is being typed lives here and changes synchronously with every keystroke. Shown straight from the view
    // model's state instead, each character made a round trip through its StateFlow and came back a frame later, so
    // quick typing had its newest letters overwritten by an older value. The view model still gets every change (it
    // keeps the per-chat draft and sends it), and replaces this text only when it bumps draftRev.
    var draft by remember(chat?.id, state.draftRev) { mutableStateOf(state.draft) }
    val onDraft: (String) -> Unit = { draft = it; actions.onDraftChanged(it) }
    val listState = rememberLazyListState()

    // Follow the conversation down only while the reader is already at the bottom. Yanking the view during a
    // long streaming answer while someone is scrolled up reading an earlier tool result is the single most
    // annoying thing a chat client can do.
    var stuckToBottom by remember { mutableStateOf(true) }
    LaunchedEffect(listState) {
        snapshotFlow {
            val last = listState.layoutInfo.visibleItemsInfo.lastOrNull()?.index ?: 0
            last >= listState.layoutInfo.totalItemsCount - 2
        }.distinctUntilChanged().collect { stuckToBottom = it }
    }
    LaunchedEffect(state.messages.size, state.messages.lastOrNull()?.text) {
        if (stuckToBottom && state.messages.isNotEmpty()) {
            listState.animateScrollToItem(state.messages.lastIndex)
        }
    }

    Scaffold(
        containerColor = VibeColors.Bg0,
        contentWindowInsets = WindowInsets.safeDrawing,
        topBar = { ChatTopBar(state, actions) },
        bottomBar = { Composer(state, draft, onDraft, actions) },
    ) { padding ->
        LazyColumn(
            state = listState,
            modifier = Modifier.fillMaxSize().padding(padding).consumeWindowInsets(padding),
            contentPadding = PaddingValues(horizontal = 16.dp, vertical = 12.dp),
        ) {
            itemsIndexed(state.messages) { index, message ->
                val previous = state.messages.getOrNull(index - 1)?.kind
                // A team's merged conversation names the agent whenever the speaker changes, like the PC's gutter.
                val newSpeaker = message.speaker.isNotBlank() && message.speaker != state.messages.getOrNull(index - 1)?.speaker
                val gap = when {
                    index == 0 -> 0.dp
                    newSpeaker -> 20.dp
                    message.kind == "tool" && previous == "tool" -> 0.dp
                    message.kind == "tool" || previous == "tool" || message.kind == "thinking" -> 8.dp
                    else -> 18.dp
                }
                Column(Modifier.padding(top = gap)) {
                    if (newSpeaker) SpeakerLabel(message.speaker)
                    MessageRow(message, index, actions)
                }
            }
        }
    }

    when (state.sheet) {
        Sheet.Controls -> ControlsSheet(
            state = state,
            onDismiss = actions.onDismissSheet,
            onModel = actions.onModel,
            onEffort = actions.onEffort,
            onMode = actions.onMode,
            onFast = actions.onFast,
        )
        Sheet.Todos -> TodosSheet(state, actions.onDismissSheet)
        Sheet.Files -> FilesSheet(state, actions.onDismissSheet, actions.onOpenFile)
        Sheet.Commands -> CommandsSheet(state, actions.onDismissSheet) { name ->
            onDraft("/$name ")
            actions.onDismissSheet()
        }
        Sheet.None -> Unit
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun ChatTopBar(state: UiState, actions: ChatActions) {
    val chat = state.openChat
    val detail = state.detail
    var menuOpen by remember { mutableStateOf(false) }
    // On a team's screen the bar names the team and its agents, not the first agent the composer talks to.
    val members = (state.screen as? Screen.Team)?.let { team -> state.chats.filter { it.team?.id == team.id } }
    val team = members?.firstOrNull()?.team

    Column(Modifier.background(VibeColors.Bg0)) {
    TopAppBar(
        colors = TopAppBarDefaults.topAppBarColors(
            containerColor = VibeColors.Bg0,
            titleContentColor = VibeColors.Text,
        ),
        navigationIcon = {
            IconButton(onClick = actions.onBack) {
                Icon(Icons.AutoMirrored.Filled.ArrowBack, "Back", tint = VibeColors.Muted)
            }
        },
        title = {
            Column {
                Text(
                    team?.label ?: chat?.title?.ifBlank { "Chat" } ?: "Chat",
                    style = MaterialTheme.typography.titleMedium,
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
                val teamWorking = members?.count { it.working } ?: 0
                Text(
                    when (state.link) {
                        Link.Offline -> "Offline · reconnecting"
                        Link.Connecting -> "Connecting…"
                        Link.Online -> if (members != null) {
                            "${members.size} agent${if (members.size == 1) "" else "s"} · " + if (teamWorking > 0) "$teamWorking working" else "all idle"
                        } else if (chat?.working == true) "Working…" else listOf(chat?.folder.orEmpty(),
                            detail.modelLabel.ifBlank { chat?.model.orEmpty() }).filter { it.isNotBlank() }.joinToString(" · ").ifBlank { "Connected" }
                    },
                    style = MaterialTheme.typography.bodySmall,
                    color = when {
                        state.link != Link.Online -> VibeColors.Amber
                        teamWorking > 0 || (members == null && chat?.working == true) -> VibeColors.Green
                        else -> VibeColors.Muted
                    },
                    maxLines = 1,
                    overflow = TextOverflow.Ellipsis,
                )
            }
        },
        actions = {
            Box {
                IconButton(onClick = { menuOpen = true }) {
                    Icon(Icons.Default.MoreVert, "More", tint = VibeColors.Muted)
                }
                DropdownMenu(
                    expanded = menuOpen,
                    onDismissRequest = { menuOpen = false },
                    containerColor = VibeColors.Bg2,
                ) {
                    DropdownMenuItem(
                        text = { Text("Files touched", color = VibeColors.Text) },
                        onClick = { menuOpen = false; actions.onSheet(Sheet.Files) },
                    )
                    DropdownMenuItem(
                        text = { Text("Task list", color = VibeColors.Text) },
                        onClick = { menuOpen = false; actions.onSheet(Sheet.Todos) },
                    )
                    DropdownMenuItem(
                        text = { Text("Compact context", color = VibeColors.Text) },
                        onClick = { menuOpen = false; actions.onCompact() },
                    )
                    DropdownMenuItem(
                        text = { Text(if (chat?.pinned == true) "Unpin" else "Pin to top", color = VibeColors.Text) },
                        onClick = { menuOpen = false; actions.onPin() },
                    )
                    DropdownMenuItem(
                        text = { Text("Archive chat", color = VibeColors.Text) },
                        onClick = { menuOpen = false; actions.onArchive() },
                    )
                    DropdownMenuItem(
                        text = { Text("Delete chat", color = VibeColors.Red) },
                        onClick = { menuOpen = false; actions.onDelete() },
                    )
                }
            }
        },
    )
    }
}

@Composable
private fun MessageRow(message: Message, index: Int, actions: ChatActions) {
    when (message.kind) {
        "user" -> UserBubble(message)
        "assistant" -> AssistantText(message)
        "thinking" -> ThinkingCard(message, index)
        "tool" -> ToolCard(message, index)
        "perm" -> when (message.permKind) {
            "question" -> QuestionCard(message, actions.onAnswer)
            "plan" -> PlanCard(message, actions.onPlan)
            else -> PermissionCard(message, actions.onPermission)
        }
        "banner" -> Banner(message, actions.onSignIn)
        "divider" -> Divider(message)
        "queued" -> QueuedCard(message, actions.onSendQueued, actions.onCancelQueued)
        "pending" -> PendingOrb(message)
    }
}

@Composable
private fun UserBubble(message: Message) {
    val shape = RoundedCornerShape(18.dp, 18.dp, 6.dp, 18.dp)
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
        Column(
            modifier = Modifier
                .widthIn(max = (LocalConfiguration.current.screenWidthDp * 0.85f).dp)
                .clip(shape)
                .background(VibeColors.Bubble)
                .padding(horizontal = 14.dp, vertical = 10.dp),
        ) {
            if (message.steered) {
                Text("Steered into the running turn", style = MaterialTheme.typography.labelSmall, color = VibeColors.Violet)
                Spacer(Modifier.height(4.dp))
            }
            RichText(message.text, style = MaterialTheme.typography.bodyLarge, color = VibeColors.Text)
            if (message.attachments > 0) {
                Spacer(Modifier.height(6.dp))
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Icon(Icons.Default.Image, null, tint = VibeColors.Blue, modifier = Modifier.size(14.dp))
                    Spacer(Modifier.width(4.dp))
                    Text(
                        "${message.attachments} image${if (message.attachments == 1) "" else "s"}",
                        style = MaterialTheme.typography.labelSmall,
                        color = VibeColors.Blue,
                    )
                }
            }
        }
    }
}

@Composable
private fun AssistantText(message: Message) {
    Column(Modifier.fillMaxWidth()) {
        RichText(message.text, style = MaterialTheme.typography.bodyLarge, color = VibeColors.Text)
        if (message.live) {
            Spacer(Modifier.height(4.dp))
            TypingDots()
        }
    }
}

@Composable
private fun ThinkingCard(message: Message, index: Int) {
    var expanded by remember(index) { mutableStateOf(false) }
    val hasText = message.text.isNotBlank()
    Column(Modifier.fillMaxWidth()) {
        Row(
            Modifier.clip(RoundedCornerShape(10.dp)).clickable(enabled = hasText, role = Role.Button) { expanded = !expanded }
                .heightIn(min = 40.dp).padding(end = 8.dp),
            verticalAlignment = Alignment.CenterVertically,
        ) {
            Icon(Icons.Outlined.Lightbulb, null, tint = VibeColors.Violet, modifier = Modifier.size(16.dp))
            Spacer(Modifier.width(8.dp))
            Text(if (message.live) "Thinking…" else "Thought process", style = MaterialTheme.typography.titleSmall, color = VibeColors.Muted)
            if (hasText) {
                Spacer(Modifier.width(2.dp))
                Icon(if (expanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore, if (expanded) "Hide" else "Show",
                    tint = VibeColors.Faint, modifier = Modifier.size(18.dp))
            }
        }
        if (expanded && hasText) {
            Box(Modifier.fillMaxWidth().padding(top = 4.dp).clip(RoundedCornerShape(12.dp)).background(VibeColors.Bg1).padding(12.dp)) {
                RichText(message.text, style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
            }
        }
    }
}

private fun toolIcon(message: Message): ImageVector = when {
    message.agent || message.name == "Task" || message.name == "Agent" -> Icons.Default.SmartToy
    message.name in setOf("Edit", "MultiEdit", "Write", "NotebookEdit") -> Icons.Outlined.Edit
    message.name == "Read" -> Icons.Outlined.Description
    message.name.startsWith("Bash") || message.name == "KillShell" -> Icons.Default.Terminal
    message.name == "Grep" || message.name == "Glob" -> Icons.Default.Search
    message.name.startsWith("Web") -> Icons.Default.Language
    message.name == "TodoWrite" -> Icons.Default.Checklist
    else -> Icons.Default.Build
}

@Composable
private fun ToolCard(message: Message, index: Int) {
    var expanded by remember(index) { mutableStateOf(false) }
    val expandable = message.text.isNotBlank() || message.diff.isNotEmpty()
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(10.dp))
            .clickable(enabled = expandable, role = Role.Button) { expanded = !expanded }
            .heightIn(min = 40.dp)
            .padding(horizontal = 2.dp, vertical = 8.dp),
    ) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Icon(toolIcon(message), null, tint = if (message.error) VibeColors.Red else VibeColors.Faint, modifier = Modifier.size(16.dp))
            Spacer(Modifier.width(10.dp))
            Text(
                buildAnnotatedString {
                    withStyle(SpanStyle(color = VibeColors.Muted, fontWeight = FontWeight.Medium)) {
                        append(if (message.agent) "${message.name} (agent)" else message.name)
                    }
                    if (message.summary.isNotBlank()) {
                        append("  ")
                        withStyle(SpanStyle(color = VibeColors.Faint, fontFamily = FontFamily.Monospace, fontSize = 13.sp)) { append(message.summary) }
                    }
                },
                style = MaterialTheme.typography.bodyMedium, maxLines = 1, overflow = TextOverflow.Ellipsis,
                modifier = Modifier.weight(1f),
            )
            if (message.added > 0 || message.removed > 0) {
                Spacer(Modifier.width(8.dp))
                Text("+${message.added}", style = MaterialTheme.typography.labelMedium, color = VibeColors.Green)
                Spacer(Modifier.width(4.dp))
                Text("−${message.removed}", style = MaterialTheme.typography.labelMedium, color = VibeColors.Red)
            }
            when {
                message.status == "running" -> {
                    Spacer(Modifier.width(10.dp))
                    CircularProgressIndicator(Modifier.size(14.dp), color = VibeColors.Amber, strokeWidth = 2.dp)
                }
                message.error -> {
                    Spacer(Modifier.width(8.dp))
                    Icon(Icons.Default.ErrorOutline, "Failed", tint = VibeColors.Red, modifier = Modifier.size(18.dp))
                }
                expandable -> {
                    Spacer(Modifier.width(4.dp))
                    Icon(if (expanded) Icons.Default.ExpandLess else Icons.Default.ExpandMore, if (expanded) "Hide output" else "Show output",
                        tint = VibeColors.Faint, modifier = Modifier.size(20.dp))
                }
            }
        }
        if (expanded && message.diff.isNotEmpty()) {
            Spacer(Modifier.height(10.dp))
            DiffBlock(message)
            if (message.error && message.text.isNotBlank()) { Spacer(Modifier.height(8.dp)); CodeBlock(message.text) }
        } else if (expanded && message.text.isNotBlank()) {
            Spacer(Modifier.height(10.dp))
            CodeBlock(message.text)
        }
    }
}

// ---------------- the three kinds of card the agent can block on ----------------

@Composable
private fun PermissionCard(message: Message, onPermission: (String, Boolean, Boolean) -> Unit) {
    CardShell(pending = message.status == "pending", accent = VibeColors.Amber) {
        CardHeader(Icons.Outlined.Shield, "Permission needed · ${message.name}", if (message.status == "pending") VibeColors.Amber else VibeColors.Muted)
        if (message.summary.isNotBlank()) {
            Spacer(Modifier.height(4.dp))
            Text(message.summary, style = MonoStyle, color = VibeColors.Muted)
        }
        if (message.diff.isNotEmpty()) {
            Spacer(Modifier.height(10.dp))
            DiffBlock(message)
        } else if (message.text.isNotBlank()) {
            Spacer(Modifier.height(10.dp))
            CodeBlock(message.text)
        }

        Spacer(Modifier.height(14.dp))
        if (message.status == "pending") {
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                PrimaryButton("Allow", false, { onPermission(message.requestId, true, false) }, modifier = Modifier.weight(1f))
                SecondaryButton("Deny", { onPermission(message.requestId, false, false) }, modifier = Modifier.weight(1f))
            }
            if (message.canAlways) {
                TextButton(onClick = { onPermission(message.requestId, true, true) }, modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)) {
                    Text("Always allow this", style = MaterialTheme.typography.labelLarge, color = VibeColors.Accent)
                }
            }
        } else {
            Decision(message.status)
        }
    }
}

@Composable
private fun QuestionCard(
    message: Message,
    onAnswer: (String, List<Triple<String, List<String>, String>>) -> Unit,
) {
    val pending = message.status == "pending"
    // Selection lives here rather than in the view model: it is scratch state for one card, and the poll that
    // refreshes the transcript must not be able to wipe a half-made choice. Held as immutable maps so every
    // change is a single state write - a mutable set inside a state map would mutate without recomposing.
    var picked by rememberSaveable(message.requestId) { mutableStateOf<Map<String, Set<String>>>(emptyMap()) }
    var custom by rememberSaveable(message.requestId) { mutableStateOf<Map<String, String>>(emptyMap()) }

    CardShell(pending = pending, accent = VibeColors.Blue) {
        CardHeader(Icons.AutoMirrored.Outlined.HelpOutline, "The agent has a question", if (pending) VibeColors.Blue else VibeColors.Muted)

        message.questions.forEach { question ->
            Spacer(Modifier.height(12.dp))
            Text(question.question, style = MaterialTheme.typography.bodyLarge, color = VibeColors.Text)
            if (question.multi) {
                Text(
                    "Pick as many as apply",
                    style = MaterialTheme.typography.labelSmall,
                    color = VibeColors.Faint,
                )
            }
            Spacer(Modifier.height(6.dp))

            val chosen = picked[question.question].orEmpty()
            question.options.forEachIndexed { index, option ->
                val description = question.description(index)
                val selected = option in chosen
                Row(
                    Modifier
                        .fillMaxWidth()
                        .padding(vertical = 4.dp)
                        .clip(RoundedCornerShape(12.dp))
                        .background(if (selected) VibeColors.AccentSoft else VibeColors.Bg1)
                        .border(
                            1.dp,
                            if (selected) VibeColors.Accent else VibeColors.Border,
                            RoundedCornerShape(12.dp),
                        )
                        .selectable(selected = selected, enabled = pending, role = if (question.multi) Role.Checkbox else Role.RadioButton) {
                            val next = when {
                                selected -> chosen - option
                                // A single-answer question replaces rather than accumulates, which is what makes
                                // these read as radio buttons without needing a second control.
                                question.multi -> chosen + option
                                else -> setOf(option)
                            }
                            picked = picked + (question.question to next)
                        }
                        .heightIn(min = 48.dp)
                        .padding(horizontal = 12.dp, vertical = 10.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Icon(
                        when {
                            question.multi && selected -> Icons.Default.CheckBox
                            question.multi -> Icons.Default.CheckBoxOutlineBlank
                            selected -> Icons.Default.RadioButtonChecked
                            else -> Icons.Default.RadioButtonUnchecked
                        },
                        null, tint = if (selected) VibeColors.Accent else VibeColors.Faint, modifier = Modifier.size(20.dp),
                    )
                    Spacer(Modifier.width(12.dp))
                    Column(Modifier.weight(1f)) {
                        Text(
                            option,
                            style = MaterialTheme.typography.bodyMedium,
                            color = VibeColors.Text,
                        )
                        if (description.isNotBlank()) {
                            Text(description, style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
                        }
                    }
                }
            }

            if (pending) {
                Spacer(Modifier.height(6.dp))
                OutlinedTextField(
                    value = custom[question.question].orEmpty(),
                    onValueChange = { custom = custom + (question.question to it) },
                    label = { Text("Your answer") },
                    placeholder = { Text("Something else…", color = VibeColors.Faint) },
                    colors = fieldColors(),
                    shape = RoundedCornerShape(9.dp),
                    maxLines = 3,
                    textStyle = MaterialTheme.typography.bodyMedium,
                    modifier = Modifier.fillMaxWidth(),
                )
            }
        }

        Spacer(Modifier.height(10.dp))
        if (pending) {
            val ready = message.questions.any { q ->
                picked[q.question]?.isNotEmpty() == true || custom[q.question]?.isNotBlank() == true
            }
            PrimaryButton("Send answer", false, {
                onAnswer(
                    message.requestId,
                    message.questions.map { q ->
                        Triple(q.question, picked[q.question].orEmpty().toList(), custom[q.question].orEmpty())
                    },
                )
            }, enabled = ready)
        } else {
            Decision(message.status, allowed = "answered")
        }
    }
}

@Composable
private fun PlanCard(message: Message, onPlan: (String, Boolean, Boolean, String) -> Unit) {
    val pending = message.status == "pending"
    var feedback by rememberSaveable(message.requestId) { mutableStateOf("") }
    var rejecting by rememberSaveable(message.requestId) { mutableStateOf(false) }

    CardShell(pending = pending, accent = VibeColors.Violet) {
        CardHeader(Icons.Default.Checklist, "Plan ready for review", if (pending) VibeColors.Violet else VibeColors.Muted)
        if (message.text.isNotBlank()) {
            Spacer(Modifier.height(10.dp))
            RichText(message.text, style = MaterialTheme.typography.bodyMedium, color = VibeColors.Text)
        }

        Spacer(Modifier.height(12.dp))
        if (!pending) {
            Decision(message.status, allowed = "approved", denied = "kept planning")
            return@CardShell
        }

        if (!rejecting) {
            Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
                PrimaryButton("Approve · keep asking", false, { onPlan(message.requestId, true, false, "") })
                SecondaryButton("Approve · auto-accept edits", { onPlan(message.requestId, true, true, "") })
                TextButton(onClick = { rejecting = true }, modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)) {
                    Text("Keep planning", style = MaterialTheme.typography.labelLarge, color = VibeColors.Amber)
                }
            }
        } else {
            Text(
                "What should change? The agent stays in plan mode.",
                style = MaterialTheme.typography.bodySmall,
                color = VibeColors.Muted,
            )
            Spacer(Modifier.height(6.dp))
            OutlinedTextField(
                value = feedback,
                onValueChange = { feedback = it },
                label = { Text("Plan feedback") },
                placeholder = { Text("Optional feedback", color = VibeColors.Faint) },
                colors = fieldColors(),
                shape = RoundedCornerShape(9.dp),
                maxLines = 4,
                textStyle = MaterialTheme.typography.bodyMedium,
                modifier = Modifier.fillMaxWidth(),
            )
            Spacer(Modifier.height(8.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                PrimaryButton("Send", false, { onPlan(message.requestId, false, false, feedback) }, modifier = Modifier.weight(1f))
                SecondaryButton("Back", { rejecting = false }, modifier = Modifier.weight(1f))
            }
        }
    }
}

@Composable
private fun CardShell(pending: Boolean, accent: Color, content: @Composable androidx.compose.foundation.layout.ColumnScope.() -> Unit) {
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(16.dp))
            .background(VibeColors.Bg1)
            .background(if (pending) accent.copy(alpha = 0.08f) else Color.Transparent)
            .border(1.dp, if (pending) accent.copy(alpha = 0.55f) else VibeColors.BorderSoft, RoundedCornerShape(16.dp))
            .padding(16.dp),
        content = content,
    )
}

@Composable
private fun CardHeader(icon: ImageVector, title: String, color: Color) {
    Row(verticalAlignment = Alignment.CenterVertically) {
        Icon(icon, null, tint = color, modifier = Modifier.size(18.dp))
        Spacer(Modifier.width(8.dp))
        Text(title, style = MaterialTheme.typography.titleSmall, fontWeight = FontWeight.SemiBold, color = color)
    }
}

@Composable
private fun Decision(status: String, allowed: String = "allowed", denied: String = "denied") {
    val (label, color) = when (status) {
        "allow" -> allowed to VibeColors.Green
        "deny" -> denied to VibeColors.Muted
        "cancelled" -> "cancelled" to VibeColors.Muted
        else -> status to VibeColors.Muted
    }
    Row(verticalAlignment = Alignment.CenterVertically) {
        if (status == "allow") {
            Icon(Icons.Default.CheckCircle, null, tint = color, modifier = Modifier.size(16.dp))
            Spacer(Modifier.width(6.dp))
        }
        Text(label.replaceFirstChar { it.uppercase() }, style = MaterialTheme.typography.labelMedium, color = color)
    }
}

@Composable
private fun CodeBlock(text: String) {
    Box(
        Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(7.dp))
            .background(VibeColors.CodeBg)
            .padding(10.dp)
    ) {
        SelectionContainer {
            Text(text, style = MonoStyle, color = VibeColors.Text, softWrap = false,
                modifier = Modifier.horizontalScroll(rememberScrollState()))
        }
    }
}

@Composable
private fun DiffBlock(message: Message) {
    SelectionContainer {
    Column(
        Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(7.dp))
            .background(VibeColors.CodeBg)
            .horizontalScroll(rememberScrollState())
            .padding(vertical = 8.dp),
    ) {
        message.diff.forEach { line ->
            val (color, background) = when (line.kind) {
                "add" -> VibeColors.Green to VibeColors.GreenSoft
                "del" -> VibeColors.Red to VibeColors.RedSoft
                else -> VibeColors.Muted to Color.Transparent
            }
            Text(
                (if (line.kind == "add") "+ " else if (line.kind == "del") "− " else "  ") + line.text,
                style = MonoStyle,
                color = color,
                softWrap = false,
                modifier = Modifier.fillMaxWidth().background(background).padding(horizontal = 10.dp),
            )
        }
    }
    }
}

@Composable
private fun Banner(message: Message, onSignIn: () -> Unit) {
    val color = when (message.level) {
        "error" -> VibeColors.Red
        "auth", "warn" -> VibeColors.Amber
        else -> VibeColors.Blue
    }
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .clip(RoundedCornerShape(10.dp))
            .background(color.copy(alpha = 0.12f))
            .padding(12.dp),
    ) {
        Text(message.text, style = MaterialTheme.typography.bodySmall, color = color)
        if (message.level == "auth") {
            Spacer(Modifier.height(8.dp))
            SecondaryButton("Sign Claude in", onSignIn, modifier = Modifier, color = VibeColors.Accent)
        }
    }
}

@Composable
private fun Divider(message: Message) {
    Row(Modifier.fillMaxWidth().padding(vertical = 4.dp), verticalAlignment = Alignment.CenterVertically) {
        Box(Modifier.weight(1f).height(1.dp).background(VibeColors.BorderSoft))
        Text(
            message.text,
            style = MaterialTheme.typography.labelSmall,
            color = VibeColors.Faint,
            modifier = Modifier.padding(horizontal = 10.dp),
        )
        Box(Modifier.weight(1f).height(1.dp).background(VibeColors.BorderSoft))
    }
}

@Composable
private fun QueuedCard(message: Message, onSendNow: (Int) -> Unit, onCancel: (Int) -> Unit) {
    // A dashed outline is the bubble the message will become, not yet filled in: it has not been sent.
    val dash = VibeColors.Border
    Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.End) {
        Column(
            modifier = Modifier
                .widthIn(max = (LocalConfiguration.current.screenWidthDp * 0.85f).dp)
                .drawBehind {
                    drawRoundRect(dash, cornerRadius = CornerRadius(18.dp.toPx()), style = Stroke(1.5.dp.toPx(),
                        pathEffect = PathEffect.dashPathEffect(floatArrayOf(6.dp.toPx(), 4.dp.toPx()))))
                }
                .padding(start = 14.dp, end = 6.dp, top = 10.dp, bottom = if (message.ordinal >= 0) 2.dp else 10.dp),
        ) {
            Text(
                "Queued · sends when the agent finishes",
                style = MaterialTheme.typography.labelSmall,
                color = VibeColors.Muted,
                modifier = Modifier.padding(end = 8.dp),
            )
            Spacer(Modifier.height(4.dp))
            Text(message.text, style = MaterialTheme.typography.bodyLarge, color = VibeColors.Text, modifier = Modifier.padding(end = 8.dp))
            if (message.ordinal >= 0) {
                Row(Modifier.align(Alignment.End)) {
                    TextButton(onClick = { onCancel(message.ordinal) }) {
                        Text("Cancel", style = MaterialTheme.typography.labelLarge, color = VibeColors.Muted)
                    }
                    TextButton(onClick = { onSendNow(message.ordinal) }) {
                        Text("Send now", style = MaterialTheme.typography.labelLarge, color = VibeColors.Accent)
                    }
                }
            }
        }
    }
}

@Composable
private fun PendingOrb(message: Message) {
    if (!message.quiet) return   // words are already arriving; a spinner under them is noise
    Row(Modifier.fillMaxWidth().padding(vertical = 2.dp), verticalAlignment = Alignment.CenterVertically) {
        TypingDots()
        Spacer(Modifier.width(8.dp))
        Text("working…", style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint)
    }
}

@Composable
private fun TypingDots() {
    val transition = rememberInfiniteTransition(label = "dots")
    Row(verticalAlignment = Alignment.CenterVertically) {
        repeat(3) { i ->
            val alpha by transition.animateFloat(
                initialValue = 0.25f,
                targetValue = 1f,
                animationSpec = infiniteRepeatable(tween(600, delayMillis = i * 180), RepeatMode.Reverse),
                label = "dot$i",
            )
            Box(
                Modifier
                    .padding(end = 4.dp)
                    .size(5.dp)
                    .alpha(alpha)
                    .clip(CircleShape)
                    .background(VibeColors.Accent)
            )
        }
    }
}

@Composable
private fun Composer(state: UiState, draft: String, onDraft: (String) -> Unit, actions: ChatActions) {
    val working = state.openChat?.working == true
    val online = state.link == Link.Online
    var addMenu by remember { mutableStateOf(false) }
    Column(
        modifier = Modifier
            .fillMaxWidth()
            .background(VibeColors.Bg0)
            .windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Horizontal))
            .imePadding()
            .navigationBarsPadding()
            .padding(start = 12.dp, end = 12.dp, top = 4.dp, bottom = 10.dp),
    ) {
        if (!online) {
            Text("Reconnecting to the server. You can keep writing.", style = MaterialTheme.typography.labelSmall,
                color = VibeColors.Faint, modifier = Modifier.padding(start = 8.dp, bottom = 6.dp))
        }
        if (state.images.isNotEmpty()) {
            Row(Modifier.fillMaxWidth().horizontalScroll(rememberScrollState()).padding(bottom = 8.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                state.images.forEach { img ->
                    Row(Modifier.clip(RoundedCornerShape(10.dp)).background(VibeColors.Bg2).padding(start = 10.dp), verticalAlignment = Alignment.CenterVertically) {
                        Icon(Icons.Default.Image, null, tint = VibeColors.Muted, modifier = Modifier.size(16.dp))
                        Spacer(Modifier.width(6.dp))
                        Text("${img.width}×${img.height} · ${img.bytes / 1024} KB", style = MaterialTheme.typography.labelMedium, color = VibeColors.Muted)
                        IconButton(onClick = { actions.onRemoveImage(img.id) }, modifier = Modifier.size(36.dp)) {
                            Icon(Icons.Default.Close, "Remove image", tint = VibeColors.Faint, modifier = Modifier.size(16.dp))
                        }
                    }
                }
            }
        }
        // One rounded box, as in every chat app: the text on top, its controls along the bottom edge.
        Column(
            Modifier.fillMaxWidth().clip(RoundedCornerShape(26.dp)).background(VibeColors.Bg1)
                .border(1.dp, VibeColors.BorderSoft, RoundedCornerShape(26.dp)).padding(start = 4.dp, end = 4.dp, bottom = 4.dp),
        ) {
            TextField(
                value = draft,
                onValueChange = onDraft,
                placeholder = {
                    Text(when {
                        working && state.steer -> "Guide the running turn…"
                        working -> "Queue the next message…"
                        state.screen is Screen.Team -> "Message the team"
                        else -> "Message ${state.openChat?.providerLabel?.ifBlank { null } ?: "Claude"}"
                    }, color = VibeColors.Faint, maxLines = 1, overflow = TextOverflow.Ellipsis)
                },
                colors = TextFieldDefaults.colors(
                    focusedContainerColor = Color.Transparent, unfocusedContainerColor = Color.Transparent,
                    disabledContainerColor = Color.Transparent, focusedIndicatorColor = Color.Transparent,
                    unfocusedIndicatorColor = Color.Transparent, disabledIndicatorColor = Color.Transparent,
                    focusedTextColor = VibeColors.Text, unfocusedTextColor = VibeColors.Text, cursorColor = VibeColors.Accent,
                ),
                maxLines = if (LocalConfiguration.current.screenHeightDp < 480) 2 else 6,
                textStyle = MaterialTheme.typography.bodyLarge,
                modifier = Modifier.fillMaxWidth().semantics { contentDescription = "Message" },
            )
            Row(verticalAlignment = Alignment.CenterVertically) {
              // The controls share what the send button leaves; the model chip gives up width first, so the effort
              // bubbles always fit.
              Row(Modifier.weight(1f), verticalAlignment = Alignment.CenterVertically) {
                Box {
                    IconButton(onClick = { addMenu = true }, modifier = Modifier.size(44.dp)) {
                        Icon(Icons.Default.Add, "Add a photo or a slash command", tint = VibeColors.Muted)
                    }
                    DropdownMenu(expanded = addMenu, onDismissRequest = { addMenu = false }, containerColor = VibeColors.Bg2) {
                        DropdownMenuItem(text = { Text("Photo") }, enabled = state.images.size < 4,
                            leadingIcon = { Icon(Icons.Default.AddPhotoAlternate, null) }, onClick = { addMenu = false; actions.onAttach() })
                        DropdownMenuItem(text = { Text("Slash command") },
                            leadingIcon = { Text("/", style = MonoStyle.copy(fontSize = 17.sp, fontWeight = FontWeight.SemiBold), color = VibeColors.Muted) },
                            onClick = { addMenu = false; actions.onSheet(Sheet.Commands) })
                    }
                }
                // Only the model is words. Everything else in this row is an icon that names itself to TalkBack:
                // permission mode, effort, the PC's robot and swarm switches, and queue-or-steer while it works.
                ComposerChip(modelLabel(state), VibeColors.Muted, "Model: ${modelLabel(state)}. Opens the session settings",
                    Modifier.weight(1f, fill = false)) {
                    actions.onSheet(Sheet.Controls)
                }
                ModeButton(state, online, actions)
                EffortButton(state, online, actions)
                val detail = state.detail
                if (state.desktopMode && (detail.canTeam || detail.teamMode)) {
                    ComposerToggle(Icons.Default.SmartToy, detail.teamMode, VibeColors.Accent, online,
                        if (detail.teamMode) "Agent team on: a free agent takes each message, and another joins when all are busy. Tap to turn off"
                        else "Agent team off. Tap so a free agent takes each message") { actions.onTeam(!detail.teamMode) }
                }
                if (state.desktopMode && detail.teamMode && (detail.canSwarm || detail.swarmMode)) {
                    ComposerToggle(Icons.Default.Groups, detail.swarmMode, VibeColors.Violet, online,
                        if (detail.swarmMode) "Agent swarm on: each message goes to ${detail.swarmCount.coerceAtLeast(2)} agents at once. Tap to turn off"
                        else "Agent swarm off. Tap to send each message to a group of agents") { actions.onSwarm(!detail.swarmMode) }
                }
                if (working && online) {
                    // While the agent works, a message either waits its turn or is folded into the running one.
                    ComposerToggle(if (state.steer) Icons.AutoMirrored.Filled.AltRoute else Icons.Default.Schedule, state.steer, VibeColors.Accent, true,
                        if (state.steer) "Steer now: the message joins the running turn. Tap to queue instead"
                        else "Queue: the message waits for this turn to finish. Tap to steer instead") { actions.onSteer(!state.steer) }
                }
              }
                val hasContent = draft.isNotBlank() || state.images.isNotEmpty()
                val canSend = online && hasContent && !state.sending
                // While the agent works the round button stops it, so the microphone sits beside it rather than vanishing:
                // the next message can still be spoken, to queue or to steer the running turn.
                if (working && !hasContent && state.desktopMode && state.voice == Voice.Idle) {
                    ComposerIcon(Icons.Default.Mic, if (online) VibeColors.Text else VibeColors.Faint, online, "Speak a message") { actions.onMic() }
                }
                when {
                    // The microphone: recording on the phone, transcribed by the PC, the text dropped into this box.
                    state.voice == Voice.Recording -> RoundAction(VibeColors.Red, "Stop recording and transcribe", enabled = true,
                        onClick = actions.onStopMic) {
                        Icon(Icons.Default.Stop, null, tint = VibeColors.OnAccent, modifier = Modifier.size(20.dp))
                    }
                    state.voice == Voice.Transcribing -> RoundAction(VibeColors.Bg3, "Transcribing on the PC", enabled = false) {
                        CircularProgressIndicator(Modifier.size(18.dp), color = VibeColors.Muted, strokeWidth = 2.dp)
                    }
                    state.sending -> RoundAction(VibeColors.Bg3, "Sending", enabled = false) {
                        CircularProgressIndicator(Modifier.size(18.dp), color = VibeColors.Muted, strokeWidth = 2.dp)
                    }
                    // With nothing to send while the agent works, the round button stops it, as in every chat app.
                    working && !hasContent -> RoundAction(VibeColors.Text, "Stop the agent", enabled = online, onClick = actions.onStop) {
                        Icon(Icons.Default.Stop, null, tint = VibeColors.OnAccent, modifier = Modifier.size(20.dp))
                    }
                    // An empty box offers the microphone where Send would sit; the PC transcribes, so only a PC-built app has it.
                    !hasContent && state.desktopMode -> RoundAction(VibeColors.Bg3, "Speak a message", enabled = online, onClick = actions.onMic) {
                        Icon(Icons.Default.Mic, null, tint = if (online) VibeColors.Text else VibeColors.Faint, modifier = Modifier.size(20.dp))
                    }
                    else -> RoundAction(if (canSend) VibeColors.Text else VibeColors.Bg3, "Send", enabled = canSend, onClick = actions.onSend) {
                        Icon(Icons.Default.ArrowUpward, null, tint = if (canSend) VibeColors.OnAccent else VibeColors.Faint, modifier = Modifier.size(20.dp))
                    }
                }
            }
        }
    }
}

/** The model the next message runs on: the one composer control that stays in words. */
private fun modelLabel(state: UiState): String =
    state.detail.modelLabel.ifBlank { state.openChat?.model.orEmpty() }.ifBlank { "Model" }

@Composable
private fun ComposerChip(text: String, color: Color, description: String, modifier: Modifier = Modifier, onClick: () -> Unit) {
    Row(
        modifier.clip(RoundedCornerShape(999.dp)).clickable(role = Role.Button, onClickLabel = null, onClick = onClick)
            .semantics(mergeDescendants = true) { contentDescription = description }
            .heightIn(min = 40.dp).widthIn(max = 128.dp).padding(start = 8.dp, end = 4.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Text(text, style = MaterialTheme.typography.labelLarge, color = color, maxLines = 1, overflow = TextOverflow.Ellipsis,
            modifier = Modifier.weight(1f, fill = false))
        Icon(Icons.Default.ExpandMore, null, tint = color, modifier = Modifier.size(16.dp))
    }
}

/** The permission modes, in the order the PC's own picker lists them, with the glyphs and colours of its mode pill: ask is a
 *  lock, auto a sparkle, plan a document, accept edits the lightning bolt, and bypass a red warning sign. */
private val ComposerModes = listOf("auto" to "Auto", "default" to "Ask", "plan" to "Plan", "acceptEdits" to "Accept edits",
    "bypassPermissions" to "Bypass")

private fun modeIcon(mode: String): ImageVector = when (mode) {
    "auto" -> Icons.Default.AutoAwesome
    "plan" -> Icons.Outlined.Description
    "acceptEdits" -> Icons.Default.Bolt
    "bypassPermissions" -> Icons.Default.Warning
    else -> Icons.Outlined.Lock
}

private fun modeTint(mode: String): Color = when (mode) {
    "auto" -> VibeColors.Green
    "plan" -> VibeColors.Blue
    "acceptEdits" -> VibeColors.Amber
    "bypassPermissions" -> VibeColors.Red
    else -> VibeColors.Muted
}

/** The permission mode as one icon; a tap lists the five. */
@Composable
private fun ModeButton(state: UiState, online: Boolean, actions: ChatActions) {
    val mode = state.detail.mode.ifBlank { state.openChat?.mode.orEmpty() }
    val label = ComposerModes.firstOrNull { it.first == mode }?.second ?: "Permissions"
    var open by remember { mutableStateOf(false) }
    Box {
        ComposerIcon(modeIcon(mode), modeTint(mode), online, "Permissions: $label. Tap to change") { open = true }
        DropdownMenu(expanded = open, onDismissRequest = { open = false }, containerColor = VibeColors.Bg2) {
            ComposerModes.forEach { (value, name) ->
                DropdownMenuItem(
                    text = { Text(name, color = if (value == "bypassPermissions") VibeColors.Red else VibeColors.Text) },
                    leadingIcon = { Icon(modeIcon(value), null, tint = modeTint(value)) },
                    trailingIcon = { if (value == mode) Icon(Icons.Default.Check, "Current", tint = VibeColors.Accent) },
                    onClick = { open = false; if (value != mode) actions.onMode(value) },
                )
            }
        }
    }
}

/**
 * Effort as the PC's meter of dots, inline: dot n is the chat's n-th tier, filled up to the chosen one, with the gauge in
 * front for Auto, the model's own default. Until the chat's tiers arrive it is the compact meter with a menu; a model with
 * no tiers shows nothing.
 */
@Composable
private fun EffortButton(state: UiState, online: Boolean, actions: ChatActions) {
    val efforts = state.options?.efforts.orEmpty()
    val effort = state.detail.effort ?: state.openChat?.effort
    if (efforts.isNotEmpty()) {
        EffortMeter(efforts, effort, online) { picked -> if (picked != effort) actions.onEffort(picked) }
        return
    }
    if (state.options != null) return
    val chosen = efforts.firstOrNull { it.value == effort }
    val label = state.detail.effortLabel.ifBlank { chosen?.label.orEmpty() }.ifBlank { effort ?: "Auto" }
    val total = efforts.maxOfOrNull { it.steps }?.takeIf { it > 0 } ?: 5
    var open by remember { mutableStateOf(false) }
    Box {
        Box(
            Modifier.size(36.dp).clip(CircleShape)
                .clickable(enabled = online, role = Role.Button) { open = true; if (state.options == null) actions.onLoadOptions() }
                .semantics { contentDescription = "Effort: $label. Tap to change" },
            contentAlignment = Alignment.Center,
        ) {
            // As on the PC: a tier's rank is how many dots are filled, its steps how many the meter has.
            if (effort == null) Icon(Icons.Default.Speed, null, tint = VibeColors.Muted, modifier = Modifier.size(20.dp))
            else EffortDots(chosen?.rank?.takeIf { it > 0 } ?: effortSteps(effort), total)
        }
        DropdownMenu(expanded = open, onDismissRequest = { open = false }, containerColor = VibeColors.Bg2) {
            if (efforts.isEmpty()) DropdownMenuItem(text = { Text("Loading…", color = VibeColors.Faint) }, enabled = false, onClick = {})
            efforts.forEach { option ->
                DropdownMenuItem(
                    text = { Text(option.label, color = VibeColors.Text) },
                    leadingIcon = {
                        if (option.value == null) Icon(Icons.Default.Speed, null, tint = VibeColors.Muted)
                        else EffortDots(option.rank.takeIf { it > 0 } ?: effortSteps(option.value), total)
                    },
                    trailingIcon = { if (option.value == effort) Icon(Icons.Default.Check, "Current", tint = VibeColors.Accent) },
                    onClick = { open = false; if (option.value != effort) actions.onEffort(option.value) },
                )
            }
        }
    }
}

/**
 * The inline effort meter, kept small: 6 dp dots 9 dp apart and a 16 dp gauge for Auto, so six tiers take 74 dp of the
 * composer row instead of the 134 dp the first bubbles did. Dots that small are no target for a finger one at a time, so
 * the whole meter is the touch area: a tap picks the tier under the finger, and sliding along it scrubs through the tiers,
 * filling the dots as it goes, until the finger lifts. TalkBack still reaches each tier as its own item.
 */
@Composable
private fun EffortMeter(efforts: List<EffortOption>, effort: String?, online: Boolean, onPick: (String?) -> Unit) {
    val levels = efforts.filter { it.value != null }.sortedBy { it.rank }
    val hasAuto = efforts.any { it.value == null }
    val autoWidth = if (hasAuto) 20.dp else 0.dp
    val slot = 9.dp
    val density = LocalDensity.current
    val current = levels.indexOfFirst { it.value == effort }
    // Where the finger is while it slides along the meter: -1 on the Auto gauge, otherwise a tier.
    var scrub by remember { mutableStateOf<Int?>(null) }
    val autoLit = scrub?.let { it < 0 } ?: (effort == null)
    val filledTo = scrub ?: current
    fun indexAt(x: Float): Int {
        val autoPx = with(density) { autoWidth.toPx() }
        if (hasAuto && x < autoPx) return -1
        return ((x - autoPx) / with(density) { slot.toPx() }).toInt().coerceIn(0, levels.lastIndex)
    }
    fun valueAt(index: Int): String? = if (index < 0) null else levels[index].value
    Row(
        Modifier.height(40.dp)
            .pointerInput(levels, hasAuto, online) {
                if (online) detectTapGestures { onPick(valueAt(indexAt(it.x))) }
            }
            .pointerInput(levels, hasAuto, online) {
                if (online) detectHorizontalDragGestures(
                    onDragStart = { scrub = indexAt(it.x) },
                    onDragEnd = { scrub?.let { onPick(valueAt(it)) }; scrub = null },
                    onDragCancel = { scrub = null },
                ) { change, _ -> change.consume(); scrub = indexAt(change.position.x) }
            },
        verticalAlignment = Alignment.CenterVertically,
    ) {
        if (hasAuto) Box(
            Modifier.width(autoWidth).fillMaxHeight().semantics {
                contentDescription = "Effort Auto"
                selected = effort == null
                onClick(label = "Choose Auto") { if (online) onPick(null); online }
            },
            contentAlignment = Alignment.Center,
        ) { Icon(Icons.Default.Speed, null, tint = if (autoLit) VibeColors.Accent else VibeColors.Muted, modifier = Modifier.size(16.dp)) }
        levels.forEachIndexed { index, option ->
            Box(
                Modifier.width(slot).fillMaxHeight().semantics {
                    contentDescription = "Effort ${option.label}"
                    selected = index == current
                    onClick(label = "Choose ${option.label}") { if (online) onPick(option.value); online }
                },
                contentAlignment = Alignment.Center,
            ) {
                Box(Modifier.size(6.dp).clip(CircleShape).then(
                    if (!autoLit && filledTo >= 0 && index <= filledTo) Modifier.background(VibeColors.Accent)
                    else Modifier.border(1.dp, VibeColors.Muted, CircleShape)))
            }
        }
    }
}

/** The meter for a tier when the chat's own list has not arrived yet. */
private fun effortSteps(effort: String?): Int = when (effort) {
    "low" -> 1; "medium" -> 2; "high" -> 3; "xhigh" -> 4; "max" -> 5; else -> 3
}

/** One dot per step, filled up to the chosen tier, as in the PC's agent gutter. */
@Composable
private fun EffortDots(filled: Int, total: Int) {
    Row(horizontalArrangement = Arrangement.spacedBy(2.dp), verticalAlignment = Alignment.CenterVertically) {
        repeat(total.coerceIn(1, 6)) { step ->
            Box(
                Modifier.size(5.dp).clip(CircleShape).then(
                    if (step < filled) Modifier.background(VibeColors.Accent) else Modifier.border(1.dp, VibeColors.Muted, CircleShape))
            )
        }
    }
}

/** A 36 dp icon button for the composer row. */
@Composable
private fun ComposerIcon(icon: ImageVector, tint: Color, enabled: Boolean, description: String, onClick: () -> Unit) {
    Box(
        Modifier.size(36.dp).clip(CircleShape).clickable(enabled = enabled, role = Role.Button, onClick = onClick)
            .semantics { contentDescription = description },
        contentAlignment = Alignment.Center,
    ) {
        Icon(icon, null, tint = tint, modifier = Modifier.size(20.dp))
    }
}

/** A 36 dp switch for the composer row: tinted and backed while on, muted while off. */
@Composable
private fun ComposerToggle(icon: ImageVector, on: Boolean, tint: Color, enabled: Boolean, description: String, onClick: () -> Unit) {
    Box(
        Modifier.size(36.dp).clip(CircleShape).background(if (on) tint.copy(alpha = 0.16f) else Color.Transparent)
            .clickable(enabled = enabled, role = Role.Switch, onClick = onClick)
            .semantics { contentDescription = description; stateDescription = if (on) "On" else "Off" },
        contentAlignment = Alignment.Center,
    ) {
        Icon(icon, null, tint = if (on) tint else VibeColors.Muted, modifier = Modifier.size(20.dp))
    }
}

/** A 40 dp round button inside a 48 dp touch target. */
@Composable
private fun RoundAction(background: Color, description: String, enabled: Boolean = true, onClick: () -> Unit = {}, content: @Composable () -> Unit) {
    Box(
        Modifier.size(48.dp).clip(CircleShape).clickable(enabled = enabled, role = Role.Button, onClick = onClick)
            .semantics { contentDescription = description },
        contentAlignment = Alignment.Center,
    ) {
        Box(Modifier.size(40.dp).clip(CircleShape).background(background), contentAlignment = Alignment.Center) { content() }
    }
}
