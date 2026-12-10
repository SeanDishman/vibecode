package com.vibecode.mobile.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.navigationBarsPadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.LazyListScope
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.Switch
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.Close
import androidx.compose.material.icons.filled.RadioButtonUnchecked
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.ModalBottomSheet
import androidx.compose.material3.Text
import androidx.compose.material3.rememberModalBottomSheetState
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.vibecode.mobile.UiState
import com.vibecode.mobile.Link
import com.vibecode.mobile.data.EffortOption
import com.vibecode.mobile.data.ModelOption

/** The permission modes the desktop offers, in the order its own picker lists them. */
private val Modes = listOf(
    Triple("auto", "Auto", "Edits and routine commands run; risky ones (deleting, sudo, force-push) ask you first."),
    Triple("default", "Ask", "Ask before every edit and command."),
    Triple("plan", "Plan", "Research and propose, but change nothing until you approve a plan."),
    Triple("acceptEdits", "Accept edits", "File edits go through without asking. Commands still ask."),
)

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun ControlsSheet(
    state: UiState,
    onDismiss: () -> Unit,
    onModel: (String?) -> Unit,
    onEffort: (String?) -> Unit,
    onMode: (String) -> Unit,
    onFast: (Boolean) -> Unit,
) {
    val options = state.options
    val detail = state.detail
    SheetShell(onDismiss) {
        item { SheetTitle("Session settings") }
        val usage = listOf(detail.tokensLabel, detail.costLabel).filter { it.isNotBlank() }.joinToString(" · ")
        if (usage.isNotBlank()) {
            item { Text(usage, style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted, modifier = Modifier.padding(bottom = 10.dp)) }
        }
        if (state.link != Link.Online) {
            item { EmptyNote("Reconnect to the server to change session settings.") }
        }

        // --- mode ---
        item { SectionLabel("Permissions") }
        items(Modes) { (value, label, description) ->
            val selected = value == (options?.mode?.takeIf { it.isNotBlank() } ?: detail.mode)
            PickerRow(
                label = label,
                description = description,
                selected = selected,
                enabled = state.link == Link.Online,
                // Bypass is the one choice that removes every guardrail on a machine the user cannot see.
                accent = VibeColors.Accent,
                onClick = { onMode(value) },
            )
        }

        // --- fast mode ---
        if (detail.canFast || options?.canFast == true) {
            item {
            Spacer(Modifier.height(14.dp))
            SectionLabel("Speed")
            PickerRow(
                label = "Fast mode",
                description = if (detail.canFastNow) "Same model, faster output."
                else "Not available on the model this chat is using.",
                selected = detail.fast,
                enabled = state.link == Link.Online && (detail.canFastNow || detail.fast),
                toggle = true,
                onClick = { onFast(!detail.fast) },
            )
            }
        }

        // --- model ---
        if (options == null) {
            item {
            Spacer(Modifier.height(14.dp))
            Text(
                if (state.optionsBusy) "Loading the model list…" else "The server did not send a model list.",
                style = MaterialTheme.typography.bodySmall,
                color = VibeColors.Faint,
                modifier = Modifier.padding(horizontal = 4.dp, vertical = 8.dp),
            )
            }
        } else {
            if (options.models.isNotEmpty()) {
                item {
                Spacer(Modifier.height(14.dp))
                SectionLabel("Model")
                }
                items(options.models) { model -> ModelRow(model, options.model, state.link == Link.Online, onModel) }
            }
            if (options.efforts.isNotEmpty()) {
                item {
                Spacer(Modifier.height(14.dp))
                SectionLabel("Reasoning effort")
                }
                items(options.efforts) { effort -> EffortRow(effort, options.effort, state.link == Link.Online, onEffort) }
            }
        }
    }
}

@Composable
private fun ModelRow(model: ModelOption, current: String?, enabled: Boolean, onPick: (String?) -> Unit) {
    PickerRow(
        label = model.label,
        description = model.description,
        selected = model.value == current,
        enabled = enabled,
        onClick = { onPick(model.value) },
    )
}

@Composable
private fun EffortRow(effort: EffortOption, current: String?, enabled: Boolean, onPick: (String?) -> Unit) {
    // The desktop draws effort as a filled/empty dot meter; reproducing it keeps the two surfaces legible as one app.
    PickerRow(
        label = effort.label,
        description = effort.description,
        meter = if (effort.steps > 0) effort.rank to effort.steps else null,
        selected = effort.value == current,
        enabled = enabled,
        onClick = { onPick(effort.value) },
    )
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun TodosSheet(state: UiState, onDismiss: () -> Unit) {
    SheetShell(onDismiss) {
        val todos = state.detail.todos
        item { SheetTitle(if (todos.isEmpty()) "Task list" else "Task list · ${state.detail.todosDone}/${todos.size}") }
        if (todos.isEmpty()) {
            item { EmptyNote("The agent's task list appears here once it starts planning.") }
        } else {
            items(todos) { todo ->
                val color = when {
                    todo.done -> VibeColors.Green
                    todo.active -> VibeColors.Amber
                    else -> VibeColors.Faint
                }
                Row(
                    Modifier.fillMaxWidth().padding(vertical = 8.dp),
                    verticalAlignment = Alignment.Top,
                ) {
                    Box(Modifier.padding(top = 1.dp).size(20.dp), contentAlignment = Alignment.Center) {
                        when {
                            todo.done -> Icon(Icons.Default.CheckCircle, "Done", tint = color, modifier = Modifier.size(20.dp))
                            todo.active -> CircularProgressIndicator(Modifier.size(16.dp), color = color, strokeWidth = 2.dp)
                            else -> Icon(Icons.Default.RadioButtonUnchecked, "To do", tint = color, modifier = Modifier.size(20.dp))
                        }
                    }
                    Spacer(Modifier.width(12.dp))
                    Text(
                        todo.text,
                        style = MaterialTheme.typography.bodyLarge,
                        color = if (todo.done) VibeColors.Muted else VibeColors.Text,
                    )
                }
            }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun FilesSheet(state: UiState, onDismiss: () -> Unit, onOpen: (String) -> Unit) {
    SheetShell(onDismiss) {
        val files = state.detail.files
        item { SheetTitle(if (files.isEmpty()) "Files" else "Files · ${files.size}") }
        if (files.isEmpty()) {
            item { EmptyNote("Files the agent creates or edits show up here.") }
        } else {
                items(files) { file ->
                    Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(9.dp)).clickable(role = Role.Button) { onOpen(file.path) }
                        .heightIn(min = 48.dp).padding(horizontal = 6.dp, vertical = 7.dp)) {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Text(
                                file.name,
                                style = MaterialTheme.typography.bodyMedium,
                                color = VibeColors.Text,
                                maxLines = 1,
                                overflow = TextOverflow.Ellipsis,
                                modifier = Modifier.weight(1f),
                            )
                            if (file.writes > 1) {
                                Spacer(Modifier.width(8.dp))
                                Text(
                                    "${file.writes} edits",
                                    style = MaterialTheme.typography.labelSmall,
                                    color = VibeColors.Faint,
                                )
                            }
                        }
                        Text(
                            file.path,
                            style = MonoStyle,
                            color = VibeColors.Faint,
                        )
                    }
                }
        }
    }
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun CommandsSheet(state: UiState, onDismiss: () -> Unit, onPick: (String) -> Unit) {
    SheetShell(onDismiss) {
        val commands = state.options?.commands.orEmpty()
        item { SheetTitle("Slash commands") }
        if (commands.isEmpty()) {
            item {
            EmptyNote(
                if (state.optionsBusy) "Asking the server what this chat supports…"
                else "This chat's CLI has not advertised any commands."
            )
            }
        } else {
                items(commands) { command ->
                    Column(
                        Modifier
                            .fillMaxWidth()
                            .clip(RoundedCornerShape(9.dp))
                            .clickable(role = Role.Button) { onPick(command.name) }
                            .heightIn(min = 48.dp)
                            .padding(horizontal = 8.dp, vertical = 9.dp),
                    ) {
                        Column {
                            Text("/${command.name}", style = MonoStyle, color = VibeColors.Accent)
                            if (command.hint.isNotBlank()) {
                                Text(command.hint, style = MonoStyle, color = VibeColors.Faint)
                            }
                        }
                        if (command.description.isNotBlank()) {
                            Text(
                                command.description,
                                style = MaterialTheme.typography.bodySmall,
                                color = VibeColors.Muted,
                            )
                        }
                    }
                }
        }
    }
}

// ---------------- shared sheet furniture ----------------

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun SheetShell(onDismiss: () -> Unit, content: LazyListScope.() -> Unit) {
    ModalBottomSheet(
        onDismissRequest = onDismiss,
        sheetState = rememberModalBottomSheetState(skipPartiallyExpanded = true),
        containerColor = VibeColors.Bg1,
        contentColor = VibeColors.Text,
    ) {
        Row(Modifier.fillMaxWidth().padding(horizontal = 8.dp), horizontalArrangement = Arrangement.End) {
            IconButton(onClick = onDismiss, modifier = Modifier.size(48.dp)) {
                Icon(Icons.Default.Close, contentDescription = "Close panel", tint = VibeColors.Muted)
            }
        }
        LazyColumn(
            Modifier.fillMaxWidth().weight(1f, fill = false),
            contentPadding = PaddingValues(start = 16.dp, end = 16.dp, bottom = 24.dp),
            content = content,
        )
    }
}

@Composable
private fun SheetTitle(text: String) {
    Text(
        text,
        style = MaterialTheme.typography.titleLarge,
        color = VibeColors.Text,
        modifier = Modifier.padding(bottom = 12.dp).semantics { heading() },
    )
}

@Composable
private fun SectionLabel(text: String) {
    Text(
        text,
        style = MaterialTheme.typography.titleSmall,
        color = VibeColors.Muted,
        modifier = Modifier.padding(bottom = 6.dp, top = 8.dp).semantics { heading() },
    )
}

@Composable
private fun EmptyNote(text: String) {
    Text(
        text,
        style = MaterialTheme.typography.bodySmall,
        color = VibeColors.Faint,
        modifier = Modifier.padding(vertical = 14.dp),
    )
}

@Composable
private fun PickerRow(
    label: String,
    description: String = "",
    trailing: String = "",
    meter: Pair<Int, Int>? = null,
    selected: Boolean,
    enabled: Boolean = true,
    toggle: Boolean = false,
    accent: Color = VibeColors.Accent,
    onClick: () -> Unit,
) {
    Row(
        modifier = Modifier
            .fillMaxWidth()
            .padding(vertical = 4.dp)
            .clip(RoundedCornerShape(12.dp))
            .background(if (selected) VibeColors.Bg3 else Color.Transparent)
            .selectable(selected = selected, enabled = enabled, role = if (toggle) Role.Switch else Role.RadioButton, onClick = onClick)
            .heightIn(min = 52.dp)
            .padding(horizontal = 14.dp, vertical = 11.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        Column(Modifier.weight(1f)) {
            Text(
                label,
                style = MaterialTheme.typography.titleSmall,
                fontWeight = if (selected) FontWeight.SemiBold else FontWeight.Normal,
                color = when {
                    !enabled -> VibeColors.Faint
                    selected -> accent
                    else -> VibeColors.Text
                },
            )
            if (description.isNotBlank()) {
                Text(description, style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
            }
        }
        meter?.let { (rank, steps) ->
            Spacer(Modifier.width(10.dp))
            Row(horizontalArrangement = Arrangement.spacedBy(3.dp)) {
                repeat(steps) { i ->
                    Box(Modifier.size(7.dp).clip(CircleShape).background(if (i < rank) accent else VibeColors.Border))
                }
            }
        }
        if (trailing.isNotBlank()) {
            Spacer(Modifier.width(10.dp))
            Text(trailing, style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
        }
        if (toggle) {
            Spacer(Modifier.width(10.dp))
            Switch(checked = selected, onCheckedChange = null, enabled = enabled)
        } else if (selected) {
            Spacer(Modifier.width(10.dp))
            Icon(Icons.Default.Check, "Selected", tint = accent, modifier = Modifier.size(20.dp))
        }
    }
}

/** Small rounded status pill used across the chat header. */
@Composable
fun Pill(
    text: String,
    color: Color = VibeColors.Muted,
    onClick: (() -> Unit)? = null,
) {
    Box(
        Modifier
            .clip(RoundedCornerShape(7.dp))
            .background(color.copy(alpha = 0.13f))
            .then(if (onClick != null) Modifier.clickable(role = Role.Button, onClick = onClick).heightIn(min = 48.dp) else Modifier)
            .padding(horizontal = 8.dp, vertical = 4.dp),
        contentAlignment = Alignment.Center,
    ) {
        Text(
            text,
            style = MaterialTheme.typography.labelSmall,
            color = color,
            maxLines = 1,
            overflow = TextOverflow.Ellipsis,
        )
    }
}

/** Row of pills under the chat title. Shared so the list and the transcript read identically. */
@Composable
fun PillRow(items: List<Pair<String, Color>>, contentPadding: PaddingValues = PaddingValues(0.dp)) {
    Row(
        Modifier.padding(contentPadding),
        horizontalArrangement = Arrangement.spacedBy(6.dp),
        verticalAlignment = Alignment.CenterVertically,
    ) {
        items.forEach { (text, color) -> Pill(text, color) }
    }
}
