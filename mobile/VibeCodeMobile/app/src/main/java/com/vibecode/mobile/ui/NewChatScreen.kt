package com.vibecode.mobile.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.WindowInsetsSides
import androidx.compose.foundation.layout.consumeWindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.only
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.windowInsetsPadding
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.selection.toggleable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.SmartToy
import androidx.compose.material3.AlertDialog
import androidx.compose.material3.Checkbox
import androidx.compose.material3.CheckboxDefaults
import androidx.compose.material3.HorizontalDivider
import androidx.compose.material3.RadioButton
import androidx.compose.material3.RadioButtonDefaults
import androidx.compose.material3.Switch
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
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
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.draw.clip
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.vibecode.mobile.NewChatState

class NewChatActions(
    val onChange: ((NewChatState) -> NewChatState) -> Unit,
    val onCreateFolder: (String, Boolean) -> Unit,
    val onClone: (String) -> Unit,
    val onCreate: () -> Unit,
    val onCancel: () -> Unit,
)

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun NewChatScreen(state: NewChatState, actions: NewChatActions) {
    var dialog by remember { mutableStateOf("") }
    when (dialog) {
        "folder" -> FolderDialog(onDismiss = { dialog = "" }) { name, git -> dialog = ""; actions.onCreateFolder(name, git) }
        "clone" -> CloneDialog(onDismiss = { dialog = "" }) { url -> dialog = ""; actions.onClone(url) }
    }

    Scaffold(
        containerColor = VibeColors.Bg0,
        contentWindowInsets = WindowInsets.safeDrawing,
        topBar = {
            TopAppBar(
                colors = TopAppBarDefaults.topAppBarColors(containerColor = VibeColors.Bg0, titleContentColor = VibeColors.Text),
                navigationIcon = { IconButton(onClick = actions.onCancel) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "Back", tint = VibeColors.Muted) } },
                title = { Text("New chat", style = MaterialTheme.typography.titleMedium) },
            )
        },
        bottomBar = {
            Column(Modifier.fillMaxWidth().background(VibeColors.Bg0)
                .windowInsetsPadding(WindowInsets.safeDrawing.only(WindowInsetsSides.Horizontal))
                .imePadding().navigationBarsPadding().padding(horizontal = 16.dp, vertical = 12.dp)) {
                PrimaryButton(if (state.team && state.folders.providers.isNotEmpty()) "Start agent team" else "Start chat",
                    state.busy, actions.onCreate, enabled = state.cwd.isNotBlank() && !state.folderBusy)
            }
        },
    ) { padding ->
        if (state.loading) {
            Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.Center) {
                CircularProgressIndicator(color = VibeColors.Accent, strokeWidth = 2.dp)
            }
            return@Scaffold
        }
        LazyColumn(
            Modifier.fillMaxSize().padding(padding).consumeWindowInsets(padding),
            contentPadding = PaddingValues(16.dp),
            verticalArrangement = Arrangement.spacedBy(4.dp),
        ) {
            if (state.error.isNotBlank()) item { ErrorBox(state.error, Modifier.padding(bottom = 8.dp)) }
            item {
                Label("Agent")
                val folders = state.folders
                if (folders.providers.isEmpty()) {
                    // A VPS server runs Claude Code alone, under the login made on that server.
                    Row(Modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp)).background(VibeColors.Bg1)
                        .border(1.dp, VibeColors.Border, RoundedCornerShape(12.dp)).padding(12.dp), verticalAlignment = Alignment.CenterVertically) {
                        Box(Modifier.size(8.dp).clip(CircleShape).background(VibeColors.Accent))
                        Spacer(Modifier.width(10.dp))
                        Column {
                            Text("Claude Code", style = MaterialTheme.typography.titleSmall, color = VibeColors.Text)
                            Text("Runs on your server; pick the model inside the chat.", style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint)
                        }
                    }
                } else {
                    // The PC's own AIs and logins, as its New chat panel lists them. The chat runs on the PC.
                    FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        folders.providers.forEach { provider ->
                            ChoiceChip(provider.label, selected = state.provider == provider.id, enabled = provider.usable && !state.busy) {
                                actions.onChange { it.copy(provider = provider.id, accountId = folders.defaultAccount(provider.id)?.id) }
                            }
                        }
                    }
                    val accounts = folders.accounts.filter { it.provider == state.provider }
                    if (accounts.isNotEmpty()) {
                        Spacer(Modifier.height(10.dp))
                        Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp)).background(VibeColors.Bg1)
                            .border(1.dp, VibeColors.Border, RoundedCornerShape(12.dp))) {
                            accounts.forEachIndexed { index, account ->
                                val selected = account.usable && state.accountId == account.id
                                Row(
                                    Modifier.fillMaxWidth()
                                        .selectable(selected, enabled = account.usable && !state.busy, role = Role.RadioButton) {
                                            actions.onChange { it.copy(accountId = account.id) }
                                        }
                                        .heightIn(min = 52.dp).padding(horizontal = 12.dp, vertical = 8.dp),
                                    verticalAlignment = Alignment.CenterVertically,
                                ) {
                                    RadioButton(selected = selected, onClick = null, enabled = account.usable,
                                        colors = RadioButtonDefaults.colors(selectedColor = VibeColors.Accent))
                                    Spacer(Modifier.width(10.dp))
                                    Column(Modifier.weight(1f)) {
                                        Text(account.label, style = MaterialTheme.typography.titleSmall,
                                            color = if (account.usable) VibeColors.Text else VibeColors.Faint, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                        Text(when {
                                            account.atLimit -> "At usage limit"
                                            !account.usable -> "Sign in again on the PC"
                                            else -> account.detail
                                        }, style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                    }
                                }
                                if (index < accounts.lastIndex) HorizontalDivider(color = VibeColors.BorderSoft)
                            }
                        }
                    }
                    Text("Runs on your PC under its own login, so there's nothing to sign in to on the phone.",
                        style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint, modifier = Modifier.padding(start = 4.dp, top = 8.dp))
                }
            }
            // The PC's robot button, at the start: each message goes to a free agent, and another joins when all are busy,
            // so several messages can run at once. A VPS server has no agent teams.
            if (state.folders.providers.isNotEmpty()) item {
                Spacer(Modifier.height(12.dp))
                Row(
                    Modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp))
                        .background(if (state.team) VibeColors.Accent.copy(alpha = 0.10f) else VibeColors.Bg1)
                        .border(1.dp, if (state.team) VibeColors.Accent else VibeColors.Border, RoundedCornerShape(12.dp))
                        .toggleable(state.team, enabled = !state.busy, role = Role.Switch) { on -> actions.onChange { it.copy(team = on) } }
                        .heightIn(min = 56.dp).padding(horizontal = 12.dp, vertical = 10.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Icon(Icons.Default.SmartToy, null, tint = if (state.team) VibeColors.Accent else VibeColors.Muted, modifier = Modifier.size(22.dp))
                    Spacer(Modifier.width(12.dp))
                    Column(Modifier.weight(1f)) {
                        Text("Agent team", style = MaterialTheme.typography.titleSmall, color = VibeColors.Text)
                        Text("Each message goes to a free agent, and another joins when they're all busy, so you can send several at once.",
                            style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint)
                    }
                    Spacer(Modifier.width(10.dp))
                    Switch(checked = state.team, onCheckedChange = null, enabled = !state.busy)
                }
            }
            item {
                Spacer(Modifier.height(12.dp))
                Label("Permissions")
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                    listOf("auto" to "Auto", "default" to "Ask", "plan" to "Plan", "acceptEdits" to "Accept edits").forEach { (value, label) ->
                        val selected = state.mode == value
                        val accent = VibeColors.Accent
                        Box(Modifier.clip(RoundedCornerShape(9.dp)).background(if (selected) accent.copy(alpha = 0.14f) else VibeColors.Bg1)
                            .border(1.dp, if (selected) accent else VibeColors.BorderSoft, RoundedCornerShape(9.dp))
                            .selectable(selected, enabled = !state.busy, role = Role.RadioButton) { actions.onChange { it.copy(mode = value) } }
                            .heightIn(min = 44.dp).padding(horizontal = 14.dp, vertical = 10.dp), contentAlignment = Alignment.Center) {
                            Text(label, style = MaterialTheme.typography.titleSmall, color = if (selected) accent else VibeColors.Muted)
                        }
                    }
                }
                Text(modeHelp(state.mode), style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint, modifier = Modifier.padding(top = 6.dp))
            }
            item {
                Spacer(Modifier.height(12.dp))
                Label("Name (optional)")
                OutlinedTextField(value = state.title, onValueChange = { v -> actions.onChange { it.copy(title = v) } }, enabled = !state.busy,
                    placeholder = { Text("Named after your first message", color = VibeColors.Faint) }, colors = fieldColors(),
                    shape = RoundedCornerShape(10.dp), singleLine = true, textStyle = MaterialTheme.typography.bodyMedium,
                    modifier = Modifier.fillMaxWidth().padding(bottom = 6.dp))
            }
            item {
                Spacer(Modifier.height(12.dp))
                Row(verticalAlignment = Alignment.CenterVertically) {
                    Label(if (state.folders.providers.isEmpty()) "Project on the server" else "Project on the PC", Modifier.weight(1f))
                    if (state.folderBusy) CircularProgressIndicator(Modifier.size(16.dp), color = VibeColors.Accent, strokeWidth = 2.dp)
                }
                FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), modifier = Modifier.padding(bottom = 8.dp)) {
                    SmallAction("New folder", !state.folderBusy && !state.busy) { dialog = "folder" }
                    SmallAction("Clone a Git repo", !state.folderBusy && !state.busy) { dialog = "clone" }
                }
                if (state.folders.folders.isEmpty()) {
                    Text("No projects yet in ${state.folders.root.ifBlank { "~/projects" }}. Create a folder or clone a repository to start.",
                        style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint, modifier = Modifier.padding(vertical = 10.dp))
                }
            }
            items(state.folders.folders, key = { it.cwd }) { folder ->
                val selected = folder.cwd == state.cwd
                Row(
                    Modifier.fillMaxWidth().padding(vertical = 3.dp).clip(RoundedCornerShape(10.dp))
                        .background(if (selected) VibeColors.Bg2 else Color.Transparent)
                        .border(1.dp, if (selected) VibeColors.Muted else VibeColors.BorderSoft, RoundedCornerShape(10.dp))
                        .selectable(selected, enabled = !state.busy, role = Role.RadioButton) { actions.onChange { it.copy(cwd = folder.cwd) } }
                        .heightIn(min = 48.dp).padding(horizontal = 12.dp, vertical = 11.dp),
                    verticalAlignment = Alignment.CenterVertically,
                ) {
                    Column(Modifier.weight(1f)) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text(folder.name, style = MaterialTheme.typography.titleSmall,
                                fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                                color = if (selected) VibeColors.Text else VibeColors.Muted)
                            if (folder.git) { Spacer(Modifier.width(6.dp)); Chip("git", VibeColors.Bg3, VibeColors.Green) }
                        }
                        Text(folder.cwd, style = MonoStyle, color = VibeColors.Faint, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                    if (selected) { Spacer(Modifier.width(10.dp)); Box(Modifier.size(8.dp).clip(CircleShape).background(VibeColors.Accent)) }
                }
            }
        }
    }
}

/** One choice in a row of choices: outlined, filled with the accent while chosen. */
@Composable
private fun ChoiceChip(label: String, selected: Boolean, enabled: Boolean, onClick: () -> Unit) {
    Box(
        Modifier.clip(RoundedCornerShape(9.dp)).background(if (selected) VibeColors.Accent.copy(alpha = 0.14f) else VibeColors.Bg1)
            .border(1.dp, if (selected) VibeColors.Accent else VibeColors.BorderSoft, RoundedCornerShape(9.dp))
            .selectable(selected, enabled = enabled, role = Role.RadioButton, onClick = onClick)
            .heightIn(min = 44.dp).padding(horizontal = 14.dp, vertical = 10.dp),
        contentAlignment = Alignment.Center,
    ) {
        Text(label, style = MaterialTheme.typography.labelLarge,
            color = when { selected -> VibeColors.Accent; enabled -> VibeColors.Text; else -> VibeColors.Faint })
    }
}

private fun modeHelp(mode: String) = when (mode) {
    "auto" -> "Edits and routine commands run; anything risky (deleting, sudo, force-push) asks you first."
    "default" -> "Asks before every edit and command."
    "plan" -> "Researches and proposes a plan; changes nothing until you approve it."
    "acceptEdits" -> "File edits go through; commands still ask."
    else -> ""
}

@Composable
private fun Label(text: String, modifier: Modifier = Modifier) {
    Text(text, style = MaterialTheme.typography.titleSmall, color = VibeColors.Muted, modifier = modifier.padding(bottom = 8.dp))
}

@Composable
private fun FolderDialog(onDismiss: () -> Unit, onCreate: (String, Boolean) -> Unit) {
    var name by remember { mutableStateOf("") }
    var git by remember { mutableStateOf(true) }
    AlertDialog(
        onDismissRequest = onDismiss, containerColor = VibeColors.Bg2,
        title = { Text("New project folder", color = VibeColors.Text) },
        text = {
            Column {
                OutlinedTextField(value = name, onValueChange = { name = it }, singleLine = true, label = { Text("Folder name") },
                    placeholder = { Text("my-app", color = VibeColors.Faint) }, colors = fieldColors(), shape = RoundedCornerShape(9.dp),
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Ascii, autoCorrectEnabled = false))
                Row(verticalAlignment = Alignment.CenterVertically, modifier = Modifier.padding(top = 8.dp)) {
                    Checkbox(checked = git, onCheckedChange = { git = it }, colors = CheckboxDefaults.colors(checkedColor = VibeColors.Accent))
                    Text("Initialise a Git repository", style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
                }
            }
        },
        confirmButton = { TextButton(onClick = { onCreate(name, git) }, enabled = name.isNotBlank()) { Text("Create", color = VibeColors.Accent) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel", color = VibeColors.Muted) } },
    )
}

@Composable
private fun CloneDialog(onDismiss: () -> Unit, onClone: (String) -> Unit) {
    var url by remember { mutableStateOf("") }
    AlertDialog(
        onDismissRequest = onDismiss, containerColor = VibeColors.Bg2,
        title = { Text("Clone a repository", color = VibeColors.Text) },
        text = {
            Column {
                OutlinedTextField(value = url, onValueChange = { url = it }, singleLine = true, label = { Text("Repository URL") },
                    placeholder = { Text("https://github.com/you/project.git", color = VibeColors.Faint) }, colors = fieldColors(),
                    shape = RoundedCornerShape(9.dp), keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, autoCorrectEnabled = false))
                Text("Private repositories: use an https URL with an access token, or set up a deploy key on the server.",
                    style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint, modifier = Modifier.padding(top = 8.dp))
            }
        },
        confirmButton = { TextButton(onClick = { onClone(url) }, enabled = url.isNotBlank()) { Text("Clone", color = VibeColors.Accent) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel", color = VibeColors.Muted) } },
    )
}
