package com.vibecode.mobile.ui

import androidx.compose.animation.AnimatedVisibility
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.heightIn
import androidx.compose.foundation.layout.imePadding
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.selection.selectable
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.foundation.BorderStroke
import androidx.compose.material.icons.filled.Cancel
import androidx.compose.material.icons.filled.Check
import androidx.compose.material.icons.filled.CheckCircle
import androidx.compose.material.icons.filled.ErrorOutline
import androidx.compose.material.icons.filled.Visibility
import androidx.compose.material.icons.filled.WarningAmber
import androidx.compose.material.icons.filled.VisibilityOff
import androidx.compose.material3.Button
import androidx.compose.material3.ButtonDefaults
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.OutlinedTextField
import androidx.compose.material3.OutlinedTextFieldDefaults
import androidx.compose.material3.Text
import androidx.compose.material3.TextButton
import androidx.compose.runtime.Composable
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.saveable.rememberSaveable
import androidx.compose.runtime.setValue
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.semantics.Role
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.text.input.VisualTransformation
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.vibecode.mobile.RowState
import com.vibecode.mobile.SetupState
import com.vibecode.mobile.SetupStep

/**
 * Setting the phone up with a VPS, in the only order that is safe:
 *  1. where and who (address, user, password or key);
 *  2. confirm the server's SSH fingerprint - BEFORE the password goes anywhere, so a machine posing as the server
 *     never sees it;
 *  3. install and verify, with every step on screen.
 */
@Composable
fun SetupScreen(
    state: SetupState,
    onChange: ((SetupState) -> SetupState) -> Unit,
    onContinue: () -> Unit,
    onConfirmHostKey: () -> Unit,
    onBack: () -> Unit,
    onFinish: () -> Unit,
) {
    Box(Modifier.fillMaxSize().background(VibeColors.Bg0).safeDrawingPadding().imePadding(), contentAlignment = Alignment.TopCenter) {
        Column(
            Modifier.widthIn(max = 600.dp).fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 20.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            Spacer(Modifier.height(24.dp))
            BrandMark()
            Spacer(Modifier.height(16.dp))
            Text("VibeCode", style = MaterialTheme.typography.headlineSmall, color = VibeColors.Text)
            Text("Vibe code from your phone, on your own server", style = MaterialTheme.typography.bodyMedium,
                color = VibeColors.Muted, modifier = Modifier.padding(top = 4.dp))
            Spacer(Modifier.height(28.dp))

            when (state.step) {
                SetupStep.Form -> FormStep(state, onChange, onContinue)
                SetupStep.HostKey -> HostKeyStep(state, onConfirmHostKey, onBack)
                SetupStep.Installing, SetupStep.Done, SetupStep.Failed -> InstallStep(state, onBack, onFinish)
            }

            AnimatedVisibility(state.error.isNotEmpty() && state.step != SetupStep.Failed) {
                ErrorBox(state.error, Modifier.padding(top = 16.dp))
            }
            Spacer(Modifier.height(40.dp))
        }
    }
}

@Composable
private fun FormStep(state: SetupState, onChange: ((SetupState) -> SetupState) -> Unit, onContinue: () -> Unit) {
    var showPassword by rememberSaveable { mutableStateOf(false) }
    SetupCard {
        CardTitle("Connect your server")
        Text(
            "Enter your VPS's SSH login. VibeCode installs its server there - Node.js and Claude Code - and from then on " +
                "talks to it through an encrypted tunnel.",
            style = MaterialTheme.typography.bodyMedium, color = VibeColors.Muted, modifier = Modifier.padding(top = 8.dp, bottom = 16.dp),
        )
        OutlinedTextField(
            value = state.address, onValueChange = { v -> onChange { it.copy(address = v) } }, enabled = !state.busy, singleLine = true,
            label = { Text("Server IP or hostname") }, placeholder = { Text("203.0.113.10", color = VibeColors.Faint) },
            supportingText = { Text("Add :port if SSH is not on 22", color = VibeColors.Faint) },
            textStyle = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 15.sp),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Uri, imeAction = ImeAction.Next),
            colors = fieldColors(), shape = RoundedCornerShape(10.dp), modifier = Modifier.fillMaxWidth(),
        )
        Spacer(Modifier.height(8.dp))
        OutlinedTextField(
            value = state.user, onValueChange = { v -> onChange { it.copy(user = v) } }, enabled = !state.busy, singleLine = true,
            label = { Text("SSH username") }, placeholder = { Text("root", color = VibeColors.Faint) },
            textStyle = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 15.sp),
            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Ascii, imeAction = ImeAction.Next, autoCorrectEnabled = false),
            colors = fieldColors(), shape = RoundedCornerShape(10.dp), modifier = Modifier.fillMaxWidth(),
        )
        Spacer(Modifier.height(14.dp))
        Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            Segment("Password", !state.useKey, !state.busy) { onChange { it.copy(useKey = false) } }
            Segment("Private key", state.useKey, !state.busy) { onChange { it.copy(useKey = true) } }
        }
        Spacer(Modifier.height(10.dp))
        if (!state.useKey) {
            OutlinedTextField(
                value = state.password, onValueChange = { v -> onChange { it.copy(password = v) } }, enabled = !state.busy, singleLine = true,
                label = { Text("SSH password") },
                visualTransformation = if (showPassword) VisualTransformation.None else PasswordVisualTransformation(),
                trailingIcon = {
                    IconButton(onClick = { showPassword = !showPassword }) {
                        Icon(if (showPassword) Icons.Default.VisibilityOff else Icons.Default.Visibility,
                            if (showPassword) "Hide password" else "Show password", tint = VibeColors.Muted)
                    }
                },
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password, imeAction = ImeAction.Go, autoCorrectEnabled = false),
                keyboardActions = KeyboardActions(onGo = { if (!state.busy) onContinue() }),
                colors = fieldColors(), shape = RoundedCornerShape(10.dp), modifier = Modifier.fillMaxWidth(),
            )
        } else {
            OutlinedTextField(
                value = state.keyText, onValueChange = { v -> onChange { it.copy(keyText = v) } }, enabled = !state.busy,
                label = { Text("Private key") },
                placeholder = { Text("OpenSSH private key", color = VibeColors.Faint) },
                textStyle = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 11.sp),
                minLines = 4, maxLines = 8,
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Ascii, autoCorrectEnabled = false),
                colors = fieldColors(), shape = RoundedCornerShape(10.dp), modifier = Modifier.fillMaxWidth(),
            )
            Spacer(Modifier.height(8.dp))
            OutlinedTextField(
                value = state.keyPassphrase, onValueChange = { v -> onChange { it.copy(keyPassphrase = v) } }, enabled = !state.busy,
                singleLine = true, label = { Text("Key passphrase (if any)") }, visualTransformation = PasswordVisualTransformation(),
                keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password), colors = fieldColors(),
                shape = RoundedCornerShape(10.dp), modifier = Modifier.fillMaxWidth(),
            )
        }
        Spacer(Modifier.height(16.dp))
        PrimaryButton("Continue", state.busy, onContinue,
            enabled = state.address.isNotBlank() && state.user.isNotBlank() && (if (state.useKey) state.keyText.isNotBlank() else state.password.isNotEmpty()))
    }
    Spacer(Modifier.height(14.dp))
    SecurityNotes()
}

@Composable
private fun SecurityNotes() {
    Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(VibeColors.Bg1).padding(16.dp)) {
        Text("How your server stays yours", style = MaterialTheme.typography.titleSmall, color = VibeColors.Text)
        Spacer(Modifier.height(8.dp))
        listOf(
            "Your password is used once, to install, and is never stored on the phone or the server.",
            "This phone's private keys are created inside its hardware keystore and can't be copied out. The server only ever receives public keys.",
            "Everything after setup is AES-256-GCM inside an SSH tunnel. The server listens only on its own loopback and refuses every request until this phone proves itself with its key.",
            "The keys only work within an hour of unlocking this phone, so a locked, lost phone can't reach your server.",
        ).forEach { line ->
            Row(Modifier.padding(bottom = 8.dp)) {
                Icon(Icons.Default.Check, null, tint = VibeColors.Green, modifier = Modifier.padding(top = 1.dp).size(16.dp))
                Spacer(Modifier.width(10.dp))
                Text(line, style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
            }
        }
    }
}

@Composable
private fun HostKeyStep(state: SetupState, onConfirm: () -> Unit, onBack: () -> Unit) {
    val pin = state.hostKey ?: return
    SetupCard {
        CardTitle("Confirm it's your server")
        Text(
            "This is the first connection to ${state.address.trim()}. Before your password is sent, check that this fingerprint " +
                "is your server's. Your provider's console shows it, or run the command below on the server.",
            style = MaterialTheme.typography.bodyMedium, color = VibeColors.Muted, modifier = Modifier.padding(top = 8.dp, bottom = 14.dp),
        )
        Box(Modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp)).background(VibeColors.CodeBg).padding(14.dp)) {
            SelectionContainer {
                Text(pin.fingerprint, style = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 15.sp, fontWeight = FontWeight.SemiBold,
                    lineHeight = 22.sp), color = VibeColors.Accent)
            }
        }
        Spacer(Modifier.height(8.dp))
        Text("Key type ${pin.type}", style = MaterialTheme.typography.labelSmall, color = VibeColors.Faint)
        Spacer(Modifier.height(6.dp))
        val file = when {
            pin.type.contains("ed25519") -> "ssh_host_ed25519_key.pub"
            pin.type.startsWith("ecdsa") -> "ssh_host_ecdsa_key.pub"
            pin.type.contains("rsa") -> "ssh_host_rsa_key.pub"
            else -> "ssh_host_*_key.pub"
        }
        Box(Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).background(VibeColors.Bg2).horizontalScroll(rememberScrollState()).padding(10.dp)) {
            SelectionContainer { Text("ssh-keygen -lf /etc/ssh/$file", style = MonoStyle, color = VibeColors.Muted, softWrap = false) }
        }
        Spacer(Modifier.height(16.dp))
        PrimaryButton("It matches - install", state.busy, onConfirm)
        TextButton(onClick = onBack, enabled = !state.busy, modifier = Modifier.fillMaxWidth().heightIn(min = 48.dp)) {
            Text("Back", color = VibeColors.Muted)
        }
    }
}

@Composable
private fun InstallStep(state: SetupState, onBack: () -> Unit, onFinish: () -> Unit) {
    var showLog by rememberSaveable { mutableStateOf(false) }
    SetupCard {
        CardTitle(when (state.step) {
            SetupStep.Done -> "Ready"
            SetupStep.Failed -> "Setup stopped"
            else -> "Setting up ${state.address.trim()}"
        })
        Spacer(Modifier.height(12.dp))
        state.rows.forEach { row ->
            Row(Modifier.fillMaxWidth().padding(vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
                Box(Modifier.size(22.dp), contentAlignment = Alignment.Center) {
                    when (row.state) {
                        RowState.Running -> CircularProgressIndicator(Modifier.size(16.dp), color = VibeColors.Accent, strokeWidth = 2.dp)
                        RowState.Done -> Icon(Icons.Default.CheckCircle, "Done", tint = VibeColors.Green, modifier = Modifier.size(20.dp))
                        RowState.Failed -> Icon(Icons.Default.Cancel, "Failed", tint = VibeColors.Red, modifier = Modifier.size(20.dp))
                    }
                }
                Spacer(Modifier.width(10.dp))
                Text(row.text, style = MaterialTheme.typography.bodyMedium,
                    color = when (row.state) { RowState.Running -> VibeColors.Text; RowState.Done -> VibeColors.Muted; RowState.Failed -> VibeColors.Red })
            }
        }
        state.warnings.forEach { warning ->
            Row(Modifier.padding(top = 8.dp)) {
                Icon(Icons.Default.WarningAmber, null, tint = VibeColors.Amber, modifier = Modifier.size(16.dp))
                Spacer(Modifier.width(8.dp))
                Text(warning, style = MaterialTheme.typography.bodySmall, color = VibeColors.Amber)
            }
        }
        if (state.step == SetupStep.Failed && state.error.isNotEmpty()) ErrorBox(state.error, Modifier.padding(top = 12.dp))
        state.result?.takeIf { state.step == SetupStep.Done }?.let { r ->
            Spacer(Modifier.height(12.dp))
            Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(10.dp)).background(VibeColors.GreenSoft).padding(12.dp)) {
                Text("VibeCode server ${r.version} is running on ${r.hostname.ifBlank { "your server" }}", style = MaterialTheme.typography.bodyMedium, color = VibeColors.Green)
                Text("Node ${r.node} · Claude Code ${r.claude} · agents run as ${r.serviceUser} · ${r.service}",
                    style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted, modifier = Modifier.padding(top = 4.dp))
            }
            Text("Next: sign Claude in on the server from the Server screen, then start a chat.",
                style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint, modifier = Modifier.padding(top = 10.dp))
        }
        if (state.log.isNotEmpty()) {
            TextButton(onClick = { showLog = !showLog }, modifier = Modifier.heightIn(min = 48.dp)) {
                Text(if (showLog) "Hide details" else "Show details", color = VibeColors.Muted)
            }
            if (showLog) {
                Box(Modifier.fillMaxWidth().heightIn(max = 320.dp).clip(RoundedCornerShape(8.dp)).background(VibeColors.CodeBg)
                    .verticalScroll(rememberScrollState()).horizontalScroll(rememberScrollState()).padding(10.dp)) {
                    SelectionContainer { Text(state.log.joinToString("\n"), style = MonoStyle, color = VibeColors.Muted, softWrap = false) }
                }
            }
        }
        Spacer(Modifier.height(12.dp))
        when (state.step) {
            SetupStep.Done -> PrimaryButton("Start vibe coding", false, onFinish)
            SetupStep.Failed -> PrimaryButton("Try again", false, onBack)
            else -> Text("Installing takes a minute or two on a fresh server. Keep the app open.",
                style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint)
        }
    }
}

@Composable
internal fun BrandMark() {
    Box(Modifier.size(72.dp).clip(RoundedCornerShape(20.dp)).background(VibeColors.Brand), contentAlignment = Alignment.Center) {
        Text(">_", style = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 26.sp, fontWeight = FontWeight.Bold), color = VibeColors.OnAccent)
    }
}

@Composable
private fun Segment(label: String, selected: Boolean, enabled: Boolean, onClick: () -> Unit) {
    Box(
        Modifier.clip(RoundedCornerShape(9.dp))
            .background(if (selected) VibeColors.AccentSoft else VibeColors.Bg2)
            .border(1.dp, if (selected) VibeColors.Accent else VibeColors.BorderSoft, RoundedCornerShape(9.dp))
            .selectable(selected = selected, enabled = enabled, role = Role.RadioButton, onClick = onClick)
            .heightIn(min = 44.dp).padding(horizontal = 16.dp, vertical = 10.dp),
        contentAlignment = Alignment.Center,
    ) { Text(label, style = MaterialTheme.typography.titleSmall, color = if (selected) VibeColors.Text else VibeColors.Muted) }
}

@Composable
internal fun SetupCard(content: @Composable ColumnScope.() -> Unit) {
    Column(
        Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(VibeColors.Bg1)
            .border(1.dp, VibeColors.BorderSoft, RoundedCornerShape(16.dp)).padding(20.dp),
        content = content,
    )
}

/** The heading a card or section opens with. */
@Composable
internal fun CardTitle(text: String) {
    Text(text, style = MaterialTheme.typography.titleMedium, color = VibeColors.Text, modifier = Modifier.semantics { heading() })
}

@Composable
internal fun ErrorBox(text: String, modifier: Modifier = Modifier) {
    Row(modifier.fillMaxWidth().clip(RoundedCornerShape(12.dp)).background(VibeColors.RedSoft).padding(14.dp)) {
        Icon(Icons.Default.ErrorOutline, null, tint = VibeColors.Red, modifier = Modifier.size(18.dp))
        Spacer(Modifier.width(10.dp))
        Text(text, style = MaterialTheme.typography.bodySmall, color = VibeColors.Red)
    }
}

@Composable
internal fun PrimaryButton(
    label: String, busy: Boolean, onClick: () -> Unit, enabled: Boolean = true, color: Color = VibeColors.Text,
    modifier: Modifier = Modifier.fillMaxWidth(),
) {
    Button(
        onClick = onClick, enabled = enabled && !busy, shape = RoundedCornerShape(12.dp),
        colors = ButtonDefaults.buttonColors(containerColor = color, contentColor = VibeColors.OnAccent,
            disabledContainerColor = VibeColors.Bg3, disabledContentColor = VibeColors.Faint),
        modifier = modifier.heightIn(min = 50.dp),
    ) {
        if (busy) {
            CircularProgressIndicator(Modifier.size(18.dp), color = VibeColors.Faint, strokeWidth = 2.dp)
            Spacer(Modifier.width(10.dp))
        }
        Text(label, style = MaterialTheme.typography.labelLarge)
    }
}

/** The second choice next to a [PrimaryButton]: same shape and height, outlined, never coloured for emphasis. */
@Composable
internal fun SecondaryButton(
    label: String, onClick: () -> Unit, modifier: Modifier = Modifier.fillMaxWidth(), enabled: Boolean = true,
    color: Color = VibeColors.Text,
) {
    OutlinedButton(
        onClick = onClick, enabled = enabled, shape = RoundedCornerShape(12.dp),
        border = BorderStroke(1.dp, if (enabled) VibeColors.Border else VibeColors.BorderSoft),
        colors = ButtonDefaults.outlinedButtonColors(contentColor = color, disabledContentColor = VibeColors.Faint),
        modifier = modifier.heightIn(min = 50.dp),
    ) { Text(label, style = MaterialTheme.typography.labelLarge) }
}

@Composable
internal fun fieldColors() = OutlinedTextFieldDefaults.colors(
    focusedTextColor = VibeColors.Text,
    unfocusedTextColor = VibeColors.Text,
    disabledTextColor = VibeColors.Muted,
    focusedContainerColor = VibeColors.CodeBg,
    unfocusedContainerColor = VibeColors.CodeBg,
    disabledContainerColor = VibeColors.CodeBg,
    focusedBorderColor = VibeColors.Accent,
    unfocusedBorderColor = VibeColors.Border,
    cursorColor = VibeColors.Accent,
    focusedLabelColor = VibeColors.Accent,
    unfocusedLabelColor = VibeColors.Muted,
)
