package com.vibecode.mobile.ui

import androidx.compose.animation.core.RepeatMode
import androidx.compose.animation.core.animateFloat
import androidx.compose.animation.core.infiniteRepeatable
import androidx.compose.animation.core.rememberInfiniteTransition
import androidx.compose.animation.core.tween
import androidx.compose.foundation.ExperimentalFoundationApi
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.combinedClickable
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.consumeWindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.outlined.Chat
import androidx.compose.material.icons.filled.Add
import androidx.compose.material.icons.filled.ChevronRight
import androidx.compose.material.icons.filled.CloudOff
import androidx.compose.material.icons.filled.Computer
import androidx.compose.material.icons.filled.Dns
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.Groups
import androidx.compose.material.icons.filled.Hub
import androidx.compose.material.icons.filled.Key
import androidx.compose.material.icons.filled.MoreVert
import androidx.compose.material.icons.filled.PriorityHigh
import androidx.compose.material.icons.filled.PushPin
import androidx.compose.material.icons.filled.Schedule
import androidx.compose.material.icons.outlined.ChatBubbleOutline
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.DropdownMenu
import androidx.compose.material3.DropdownMenuItem
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.ExtendedFloatingActionButton
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.remember
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.alpha
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.Shape
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.input.nestedscroll.nestedScroll
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.SpanStyle
import androidx.compose.ui.text.buildAnnotatedString
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.text.withStyle
import androidx.compose.ui.unit.Dp
import androidx.compose.ui.unit.dp
import com.vibecode.mobile.Link
import com.vibecode.mobile.UiState
import com.vibecode.mobile.data.ChatSummary
import com.vibecode.mobile.data.PostQuantumSetting
import com.vibecode.mobile.data.TeamInfo
import androidx.compose.material3.Switch
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.semantics.contentDescription

class ChatListActions(
    val onOpen: (ChatSummary) -> Unit,
    val onRetry: () -> Unit,
    val onServer: () -> Unit,
    val onLock: () -> Unit,
    val onNewChat: () -> Unit,
    val onPin: (ChatSummary) -> Unit,
    val onRename: (ChatSummary, String) -> Unit,
    val onArchive: (ChatSummary) -> Unit,
    val onDelete: (ChatSummary) -> Unit,
    val onSetUpAgain: () -> Unit,
    val onRetryAlert: () -> Unit,
    /** A team or swarm's header: open every agent's chat as one conversation. */
    val onOpenTeam: (String) -> Unit = {},
)

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ChatListScreen(state: UiState, actions: ChatListActions) {
    var menuOpen by remember { mutableStateOf(false) }
    var renaming by remember { mutableStateOf<ChatSummary?>(null) }
    var deleting by remember { mutableStateOf<ChatSummary?>(null) }

    renaming?.let { chat ->
        RenameDialog(chat, onDismiss = { renaming = null }, onConfirm = { title -> renaming = null; actions.onRename(chat, title) })
    }
    deleting?.let { chat ->
        ConfirmDialog("Delete this chat?", "\"${chat.title.ifBlank { "New chat" }}\" and its transcript are removed from the server. Files the agent changed stay as they are.",
            "Delete", { deleting = null }) { deleting = null; actions.onDelete(chat) }
    }

    val scroll = TopAppBarDefaults.pinnedScrollBehavior()
    Scaffold(
        modifier = Modifier.nestedScroll(scroll.nestedScrollConnection),
        containerColor = VibeColors.Bg0,
        contentWindowInsets = WindowInsets.safeDrawing,
        topBar = {
            TopAppBar(
                scrollBehavior = scroll,
                colors = TopAppBarDefaults.topAppBarColors(containerColor = VibeColors.Bg0, scrolledContainerColor = VibeColors.Bg1,
                    titleContentColor = VibeColors.Text),
                title = {
                    Column(Modifier.clickable(role = Role.Button, onClick = actions.onServer)) {
                        Text(state.profile?.name ?: state.pair.pcName.ifBlank { "VibeCode" }, style = MaterialTheme.typography.titleLarge, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            LinkDot(state.link)
                            Spacer(Modifier.width(6.dp))
                            Text(linkLabel(state), style = MaterialTheme.typography.bodySmall,
                                color = if (state.link == Link.Offline) VibeColors.Amber else VibeColors.Muted, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        }
                    }
                },
                actions = {
                    IconButton(onClick = actions.onServer) {
                        Icon(if (state.desktopMode) Icons.Default.Computer else Icons.Default.Dns,
                            if (state.desktopMode) "Your PC" else "Server and Claude account", tint = VibeColors.Muted)
                    }
                    IconButton(onClick = { menuOpen = true }) { Icon(Icons.Default.MoreVert, "More", tint = VibeColors.Muted) }
                    DropdownMenu(expanded = menuOpen, onDismissRequest = { menuOpen = false }, containerColor = VibeColors.Bg2) {
                        DropdownMenuItem(text = { Text("Server & Claude account", color = VibeColors.Text) }, onClick = { menuOpen = false; actions.onServer() })
                        DropdownMenuItem(text = { Text("Reconnect now", color = VibeColors.Text) }, onClick = { menuOpen = false; actions.onRetry() })
                        DropdownMenuItem(text = { Text("Lock now", color = VibeColors.Text) }, onClick = { menuOpen = false; actions.onLock() })
                        // The post-quantum switch: every later request to the PC adds ML-KEM-768 to the AES-256 keys.
                        val context = LocalContext.current
                        var postQuantum by remember { mutableStateOf(PostQuantumSetting.enabled) }
                        DropdownMenuItem(
                            text = {
                                Column {
                                    Text("ML-KEM layer", color = VibeColors.Text)
                                    Text(if (postQuantum) "On · post-quantum keys over AES-256" else "Off · AES-256 with P-256 keys",
                                        style = MaterialTheme.typography.labelSmall, color = VibeColors.Faint)
                                }
                            },
                            trailingIcon = { Switch(checked = postQuantum, onCheckedChange = null) },
                            modifier = Modifier.semantics { contentDescription = "ML-KEM layer, post-quantum encryption, " + if (postQuantum) "on" else "off" },
                            onClick = { postQuantum = !postQuantum; PostQuantumSetting.set(context, postQuantum) },
                        )
                    }
                },
            )
        },
        floatingActionButton = {
            if (state.link == Link.Online && state.securityAlert.isEmpty()) {
                ExtendedFloatingActionButton(onClick = actions.onNewChat, containerColor = VibeColors.Text, contentColor = VibeColors.OnAccent,
                    shape = RoundedCornerShape(28.dp),
                    // This FAB clears its text's semantics (so a collapsed FAB isn't read twice); the icon carries the name.
                    icon = { Icon(Icons.Default.Add, "New chat") }, text = { Text("New chat") })
            }
        },
    ) { padding ->
        when {
            state.securityAlert.isNotEmpty() -> SecurityAlert(state.securityAlert, Modifier.padding(padding), actions)
            state.chats.isEmpty() -> Column(Modifier.padding(padding)) {
                if (state.claudeReady == false) SignInBanner(actions.onServer)
                EmptyState(state, Modifier)
            }
            else -> LazyColumn(
                modifier = Modifier.fillMaxSize().padding(padding).consumeWindowInsets(padding),
                contentPadding = PaddingValues(start = 8.dp, end = 8.dp, top = 4.dp, bottom = 104.dp),
            ) {
                if (state.claudeReady == false) item { SignInBanner(actions.onServer, Modifier.padding(bottom = 16.dp)) }
                // Each Bridge, agent team or swarm running on the PC is its own group, ahead of the ordinary chats:
                // it is live work spread over several agents, and the first thing to check on.
                val teams = state.chats.filter { it.team != null }.groupBy { it.team!!.id }
                val solo = state.chats.filter { it.team == null }
                teams.values.forEach { agents ->
                    val team = agents.first().team!!
                    item(key = "team-${team.id}") { TeamHeader(team, agents) { actions.onOpenTeam(team.id) } }
                    itemsIndexed(agents, key = { _, chat -> chat.id }) { index, chat ->
                        ChatRow(chat, groupShape(index + 1, agents.size + 1), divider = true, onClick = { actions.onOpen(chat) },
                            onPin = { actions.onPin(chat) }, onRename = { renaming = chat }, onArchive = { actions.onArchive(chat) },
                            onDelete = { deleting = chat })
                    }
                    item(key = "gap-${team.id}") { Spacer(Modifier.height(18.dp)) }
                }
                // Ordinary chats grouped by the folder they run in, as the PC's sidebar groups them. The PC sends the
                // list newest first, so a folder's place is its most recent chat, and chats keep that order inside it.
                folderGroups(solo).forEach { (folder, chats) ->
                    item(key = "folder-${folder.key}") { ListHeader(folder.label) }
                    itemsIndexed(chats, key = { _, chat -> chat.id }) { index, chat ->
                        ChatRow(chat, groupShape(index, chats.size), divider = index > 0, onClick = { actions.onOpen(chat) },
                            onPin = { actions.onPin(chat) }, onRename = { renaming = chat }, onArchive = { actions.onArchive(chat) },
                            onDelete = { deleting = chat })
                    }
                    item(key = "folder-gap-${folder.key}") { Spacer(Modifier.height(18.dp)) }
                }
            }
        }
    }
}

/** One folder's header in the chat list. [key] is the folder path, compared without case as Windows paths are. */
internal data class FolderGroup(val key: String, val label: String)

/** Chats grouped by folder, in the order each folder first appears (the list arrives newest first). */
internal fun folderGroups(chats: List<ChatSummary>): List<Pair<FolderGroup, List<ChatSummary>>> =
    chats.groupBy { it.cwd.trimEnd('\\', '/').lowercase() }.map { (key, group) ->
        val first = group.first()
        val label = first.folder.ifBlank { first.cwd.trimEnd('\\', '/').substringAfterLast('\\').substringAfterLast('/') }
            .ifBlank { "No folder" }
        FolderGroup(key.ifBlank { "none" }, label) to group
    }

/** Rows of one group share a surface: only the first and last round their outer corners. */
private fun groupShape(index: Int, count: Int, radius: Dp = 16.dp): Shape {
    val top = if (index == 0) radius else 0.dp
    val bottom = if (index == count - 1) radius else 0.dp
    return RoundedCornerShape(topStart = top, topEnd = top, bottomStart = bottom, bottomEnd = bottom)
}

@Composable
private fun ListHeader(text: String) {
    Text(text, style = MaterialTheme.typography.titleSmall, color = VibeColors.Muted,
        modifier = Modifier.padding(start = 4.dp, bottom = 8.dp).semantics { heading() })
}

/** A team's own row at the top of its group: what kind of team, how many agents, how many are busy. Tapping it opens
 *  the whole team as one conversation - on the PC a team or swarm is one terminal, not separate chats. */
@Composable
private fun TeamHeader(team: TeamInfo, agents: List<ChatSummary>, onOpen: () -> Unit) {
    val working = agents.count { it.working }
    val waiting = agents.count { it.attention || it.authNeeded }
    val tint = if (team.swarm) VibeColors.Violet else VibeColors.Accent
    Row(
        Modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp))
            .clickable(role = Role.Button, onClickLabel = "Open all ${agents.size} agents together", onClick = onOpen)
            .padding(start = 12.dp, end = 4.dp, top = 6.dp, bottom = 4.dp)
            .semantics(mergeDescendants = true) { heading() },
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Icon(if (team.swarm) Icons.Default.Hub else Icons.Default.Groups, null, tint = tint, modifier = Modifier.size(20.dp))
        Spacer(Modifier.width(12.dp))
        Column(Modifier.weight(1f)) {
            Text(team.label, style = MaterialTheme.typography.titleSmall, color = tint)
            Text(
                buildString {
                    append("${agents.size} agent${if (agents.size == 1) "" else "s"}")
                    if (working > 0) append(" · $working working")
                    if (waiting > 0) append(" · $waiting need${if (waiting == 1) "s" else ""} you")
                },
                style = MaterialTheme.typography.bodySmall, color = if (waiting > 0) VibeColors.Amber else VibeColors.Muted,
            )
        }
        Text("View all", style = MaterialTheme.typography.labelLarge, color = tint)
        Icon(Icons.Default.ChevronRight, null, tint = tint, modifier = Modifier.size(20.dp))
    }
}

@Composable
private fun SignInBanner(onServer: () -> Unit, modifier: Modifier = Modifier.padding(14.dp)) {
    Row(
        modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp)).background(VibeColors.AmberSoft)
            .border(1.dp, VibeColors.Amber.copy(alpha = 0.5f), RoundedCornerShape(12.dp))
            .clickable(role = Role.Button, onClick = onServer).padding(14.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(Modifier.weight(1f)) {
            Text("Claude isn't signed in on your server", style = MaterialTheme.typography.titleSmall, color = VibeColors.Amber)
            Text("Sign in once from the phone and every chat can start working.", style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
        }
        Spacer(Modifier.width(8.dp))
        Text("Sign in", style = MaterialTheme.typography.titleSmall, color = VibeColors.Accent)
    }
}

@Composable
private fun SecurityAlert(message: String, modifier: Modifier, actions: ChatListActions) {
    Box(modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(20.dp), contentAlignment = Alignment.TopCenter) {
        Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(VibeColors.RedSoft)
            .border(1.dp, VibeColors.Red.copy(alpha = 0.6f), RoundedCornerShape(14.dp)).padding(18.dp)) {
            Text("VibeCode stopped connecting", style = MaterialTheme.typography.titleMedium, color = VibeColors.Red)
            Spacer(Modifier.height(8.dp))
            Text(message, style = MaterialTheme.typography.bodyMedium, color = VibeColors.Text)
            Spacer(Modifier.height(8.dp))
            Text("Nothing is sent to the server until you choose. If you did not reinstall or rebuild the server, do not set it up again from this network.",
                style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
            Spacer(Modifier.height(14.dp))
            PrimaryButton("Try again", false, actions.onRetryAlert)
            TextButton(onClick = actions.onSetUpAgain, modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)) {
                Text("Forget this server and set up again", color = VibeColors.Red)
            }
        }
    }
}

@Composable
private fun RenameDialog(chat: ChatSummary, onDismiss: () -> Unit, onConfirm: (String) -> Unit) {
    var text by remember(chat.id) { mutableStateOf(chat.title) }
    AlertDialog(
        onDismissRequest = onDismiss, containerColor = VibeColors.Bg2,
        title = { Text("Rename chat", color = VibeColors.Text) },
        text = {
            OutlinedTextField(value = text, onValueChange = { text = it }, label = { Text("Chat name") }, singleLine = true,
                colors = fieldColors(), shape = RoundedCornerShape(9.dp), textStyle = MaterialTheme.typography.bodyMedium)
        },
        confirmButton = {
            TextButton(onClick = { onConfirm(text) }, enabled = text.isNotBlank()) {
                Text("Rename", color = if (text.isNotBlank()) VibeColors.Accent else VibeColors.Faint)
            }
        },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel", color = VibeColors.Muted) } },
    )
}

private fun linkLabel(state: UiState) = when (state.link) {
    Link.Online -> buildString {
        append(state.profile?.let { "${it.sshUser}@${it.host}" }
            ?: if (state.desktopMode) (if (state.pair.viaRelay) "via ${state.pair.relayHost}" else "on Wi-Fi") else "connected")
        append(" · encrypted")
    }
    Link.Connecting -> "connecting…"
    Link.Offline -> state.linkError.ifBlank { "can't reach the server" }
}

@Composable
internal fun LinkDot(link: Link) {
    val color = when (link) {
        Link.Online -> VibeColors.Green
        Link.Connecting -> VibeColors.Amber
        Link.Offline -> VibeColors.Red
    }
    val pulse = rememberInfiniteTransition(label = "link")
    val alpha by pulse.animateFloat(1f, if (link == Link.Online) 1f else 0.3f, infiniteRepeatable(tween(900), RepeatMode.Reverse), label = "linkAlpha")
    Box(Modifier.size(7.dp).alpha(alpha).clip(CircleShape).background(color))
}

/** What a chat is doing, said three ways at once: a colour, an icon, and a word a screen reader can speak. */
private class RowStatus(val label: String, val color: Color, val icon: ImageVector?, val quiet: Boolean = false)

private fun rowStatus(chat: ChatSummary) = when {
    chat.authNeeded -> RowStatus("Sign-in needed", VibeColors.Amber, Icons.Default.Key)
    chat.attention -> RowStatus("Needs you", VibeColors.Amber, Icons.Default.PriorityHigh)
    chat.working -> RowStatus("Working", VibeColors.Green, null)
    chat.queued -> RowStatus("Queued", VibeColors.Muted, Icons.Default.Schedule, quiet = true)
    chat.status == "error" -> RowStatus("Stopped", VibeColors.Red, Icons.Default.ErrorOutline)
    else -> RowStatus("Idle", VibeColors.Muted, Icons.Outlined.ChatBubbleOutline, quiet = true)
}

@Composable
private fun StatusBadge(status: RowStatus) {
    Box(
        Modifier.size(32.dp).clip(CircleShape).background(if (status.quiet) VibeColors.Bg2 else status.color.copy(alpha = 0.16f)),
        contentAlignment = Alignment.Center,
    ) {
        if (status.icon == null) CircularProgressIndicator(Modifier.size(16.dp), color = status.color, strokeWidth = 2.dp)
        else Icon(status.icon, null, tint = status.color, modifier = Modifier.size(16.dp))
    }
}

@OptIn(ExperimentalFoundationApi::class)
@Composable
private fun ChatRow(
    chat: ChatSummary, shape: Shape, divider: Boolean,
    onClick: () -> Unit, onPin: () -> Unit, onRename: () -> Unit, onArchive: () -> Unit, onDelete: () -> Unit,
) {
    var menu by remember(chat.id) { mutableStateOf(false) }
    val status = rowStatus(chat)
    // An agent in a team goes by the name it gave itself, with the task it is on next to its state; a chat by its title.
    val agent = chat.team != null && chat.agentName.isNotBlank()
    val title = if (agent) chat.agentName else chat.title.ifBlank { "New chat" }
    val meta = buildAnnotatedString {
        withStyle(SpanStyle(color = status.color)) { append(status.label) }
        val parts = buildList {
            if (agent && chat.taskTitle.isNotBlank()) add(chat.taskTitle to VibeColors.Text)
            // Agents of one team share a folder and usually a model; their task is what tells them apart. A chat's folder
            // is the header of the group it sits in, so the row does not repeat it.
            if (!agent && chat.model.isNotBlank()) add(chat.model to VibeColors.Muted)
            if (chat.mode == "bypassPermissions") add("Bypass" to VibeColors.Red)
            else if (chat.modeLabel.isNotBlank() && chat.mode != "auto") add(chat.modeLabel to VibeColors.Muted)
            if (chat.hasTodos) add("${chat.todosDone}/${chat.todosTotal} tasks" to
                if (chat.todosDone == chat.todosTotal) VibeColors.Green else VibeColors.Muted)
        }
        parts.forEach { (text, color) ->
            withStyle(SpanStyle(color = VibeColors.Faint)) { append("  ·  ") }
            withStyle(SpanStyle(color = color)) { append(text) }
        }
    }
    Column(
        Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp))
            .background(if (chat.attention || chat.authNeeded) VibeColors.AmberSoft else Color.Transparent),
    ) {
        if (divider && !chat.attention && !chat.authNeeded)
            HorizontalDivider(Modifier.padding(start = 60.dp, end = 12.dp), thickness = 1.dp, color = VibeColors.BorderSoft)
        Row(
            Modifier.fillMaxWidth()
                .combinedClickable(onClick = onClick, onLongClickLabel = "Chat actions", onLongClick = { menu = true })
                .padding(start = 12.dp, top = 14.dp, bottom = 14.dp, end = 12.dp),
            verticalAlignment = Alignment.Top,
        ) {
            StatusBadge(status)
            Spacer(Modifier.width(16.dp))
            Column(Modifier.weight(1f).padding(top = 1.dp)) {
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Text(title, style = MaterialTheme.typography.titleMedium, color = VibeColors.Text,
                        maxLines = 1, overflow = TextOverflow.Ellipsis, modifier = Modifier.weight(1f, fill = false))
                    if (chat.pinned) {
                        Spacer(Modifier.width(6.dp))
                        Icon(Icons.Default.PushPin, "Pinned", tint = VibeColors.Faint, modifier = Modifier.size(14.dp))
                    }
                }
                Spacer(Modifier.height(2.dp))
                Text(meta, style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                if (chat.preview.isNotBlank()) {
                    Spacer(Modifier.height(6.dp))
                    Text(chat.preview, style = MaterialTheme.typography.bodyMedium, color = VibeColors.Muted,
                        maxLines = 2, overflow = TextOverflow.Ellipsis)
                }
            }
            Box {
                DropdownMenu(expanded = menu, onDismissRequest = { menu = false }, containerColor = VibeColors.Bg2) {
                    DropdownMenuItem(text = { Text(if (chat.pinned) "Unpin" else "Pin to top") }, onClick = { menu = false; onPin() })
                    DropdownMenuItem(text = { Text("Rename") }, onClick = { menu = false; onRename() })
                    DropdownMenuItem(text = { Text("Archive") }, onClick = { menu = false; onArchive() })
                    DropdownMenuItem(text = { Text("Delete", color = VibeColors.Red) }, onClick = { menu = false; onDelete() })
                }
            }
        }
    }
}

@Composable
internal fun Chip(text: String, background: androidx.compose.ui.graphics.Color, foreground: androidx.compose.ui.graphics.Color) {
    Box(Modifier.clip(RoundedCornerShape(999.dp)).background(background).padding(horizontal = 8.dp, vertical = 3.dp)) {
        Text(text, style = MaterialTheme.typography.labelSmall, color = foreground, maxLines = 1, overflow = TextOverflow.Ellipsis)
    }
}

@Composable
private fun EmptyState(state: UiState, modifier: Modifier) {
    Box(modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(32.dp), contentAlignment = Alignment.Center) {
        Column(Modifier.widthIn(max = 360.dp), horizontalAlignment = Alignment.CenterHorizontally) {
            Box(Modifier.size(56.dp).clip(CircleShape).background(VibeColors.Bg2), contentAlignment = Alignment.Center) {
                when (state.link) {
                    Link.Online -> Icon(Icons.AutoMirrored.Outlined.Chat, null, tint = VibeColors.Accent, modifier = Modifier.size(26.dp))
                    Link.Connecting -> CircularProgressIndicator(Modifier.size(24.dp), color = VibeColors.Accent, strokeWidth = 2.dp)
                    Link.Offline -> Icon(Icons.Default.CloudOff, null, tint = VibeColors.Amber, modifier = Modifier.size(26.dp))
                }
            }
            Spacer(Modifier.height(18.dp))
            Text(
                when (state.link) {
                    Link.Online -> "No chats yet"
                    Link.Connecting -> "Connecting to your server…"
                    Link.Offline -> "Can't reach your server"
                },
                style = MaterialTheme.typography.titleMedium, color = VibeColors.Text,
            )
            Spacer(Modifier.height(8.dp))
            Text(
                when (state.link) {
                    Link.Online -> "Tap New chat, pick or create a project folder, and tell Claude what to build."
                    Link.Connecting -> "Opening the encrypted tunnel."
                    Link.Offline -> state.linkError.ifBlank { "It reconnects on its own when the server is reachable again." }
                },
                style = MaterialTheme.typography.bodyMedium, color = VibeColors.Muted, textAlign = TextAlign.Center,
                modifier = Modifier.padding(top = 2.dp),
            )
        }
    }
}
