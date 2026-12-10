package com.vibecode.mobile.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.ExperimentalLayoutApi
import androidx.compose.foundation.layout.FlowRow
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
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.Refresh
import androidx.compose.material3.AlertDialog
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
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.input.KeyboardType
import androidx.compose.ui.text.input.PasswordVisualTransformation
import androidx.compose.ui.unit.dp
import com.vibecode.mobile.ServerState
import com.vibecode.mobile.data.KeySecurity
import com.vibecode.mobile.data.ServerProfile
import com.vibecode.mobile.data.VpsProtocol

class ServerActions(
    val onBack: () -> Unit,
    val onRefresh: () -> Unit,
    val onSignIn: (console: Boolean) -> Unit,
    val onOpenUrl: (String) -> Unit,
    val onSubmitCode: (String) -> Unit,
    val onCancelSignIn: () -> Unit,
    val onApiKey: (String) -> Unit,
    val onToken: (String) -> Unit,
    val onSignOut: () -> Unit,
    val onUpdateClaude: () -> Unit,
    val onUpdateServer: () -> Unit,
    val onRemoveDevice: (String) -> Unit,
    val onDisconnect: () -> Unit,
    val onUninstall: (String) -> Unit,
)

@OptIn(ExperimentalMaterial3Api::class, ExperimentalLayoutApi::class)
@Composable
fun ServerScreen(
    state: ServerState,
    profile: ServerProfile?,
    keys: KeySecurity,
    bundledVersion: String,
    actions: ServerActions,
) {
    var dialog by remember { mutableStateOf("") }
    val info = state.info
    val claude = state.claude ?: info?.claude

    when (dialog) {
        "apikey" -> SecretDialog("Use an Anthropic API key", "Billed to your Anthropic Console account. Stored only on the server, readable only by its own account.",
            "sk-ant-…", { dialog = "" }) { actions.onApiKey(it); dialog = "" }
        "token" -> SecretDialog("Use a long-lived token", "Run `claude setup-token` on any computer signed in to your Claude subscription and paste the token it prints.",
            "sk-ant-oat01-…", { dialog = "" }) { actions.onToken(it); dialog = "" }
        "disconnect" -> ConfirmDialog("Disconnect this phone?",
            "The server forgets this phone's key and this phone deletes its keys. Your chats and projects stay on the server. To connect again you will need the SSH password.",
            "Disconnect", { dialog = "" }) { dialog = ""; actions.onDisconnect() }
        "uninstall" -> SecretDialog("Remove VibeCode from the server", "Stops the VibeCode server and deletes it, its chats and its keys from the server. Your projects folder stays. Enter the SSH password for ${profile?.sshUser ?: "the server"}.",
            "SSH password", { dialog = "" }, confirm = "Remove") { actions.onUninstall(it); dialog = "" }
    }

    Scaffold(
        containerColor = VibeColors.Bg0,
        contentWindowInsets = WindowInsets.safeDrawing,
        topBar = {
            TopAppBar(
                colors = TopAppBarDefaults.topAppBarColors(containerColor = VibeColors.Bg0, titleContentColor = VibeColors.Text),
                navigationIcon = { IconButton(onClick = actions.onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "Back", tint = VibeColors.Muted) } },
                title = {
                    Column {
                        Text(profile?.name ?: "Server", style = MaterialTheme.typography.titleMedium)
                        Text(profile?.let { "${it.sshUser}@${it.address}" }.orEmpty(), style = MaterialTheme.typography.labelSmall, color = VibeColors.Muted)
                    }
                },
                actions = {
                    if (state.loading) CircularProgressIndicator(Modifier.size(20.dp).padding(end = 4.dp), color = VibeColors.Accent, strokeWidth = 2.dp)
                    IconButton(onClick = actions.onRefresh) { Icon(Icons.Default.Refresh, "Refresh", tint = VibeColors.Muted) }
                },
            )
        },
    ) { padding ->
        LazyColumn(
            Modifier.fillMaxSize().padding(padding).consumeWindowInsets(padding),
            contentPadding = PaddingValues(16.dp),
            verticalArrangement = Arrangement.spacedBy(14.dp),
        ) {
            if (state.error.isNotEmpty()) item { ErrorBox(state.error) }
            if (state.message.isNotEmpty()) item {
                Box(Modifier.fillMaxWidth().clip(RoundedCornerShape(10.dp)).background(VibeColors.GreenSoft).padding(14.dp)) {
                    Text(state.message, style = MaterialTheme.typography.bodySmall, color = VibeColors.Green)
                }
            }

            // ---------------- Claude ----------------
            item {
                Section("Claude account") {
                    if (claude == null) {
                        Note(if (state.loading) "Asking the server…" else "Not loaded yet.")
                    } else {
                        Row(verticalAlignment = Alignment.CenterVertically) {
                            Dot(if (claude.loggedIn) VibeColors.Green else VibeColors.Amber)
                            Spacer(Modifier.width(8.dp))
                            Text(
                                if (claude.loggedIn) "Signed in · ${claude.methodLabel}${if (claude.email.isNotBlank()) " · ${claude.email}" else ""}"
                                else if (!claude.installed) "Claude Code is not installed on the server" else "Not signed in",
                                style = MaterialTheme.typography.bodyMedium, color = VibeColors.Text,
                            )
                        }
                        if (claude.version.isNotBlank()) Note("Claude Code ${claude.version}")
                    }
                    val login = state.login
                    if (login != null) {
                        Spacer(Modifier.height(12.dp))
                        Text("1. Open the sign-in page and approve VibeCode's server.", style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
                        Spacer(Modifier.height(6.dp))
                        PrimaryButton("Open sign-in page", false, { actions.onOpenUrl(login.url) })
                        Spacer(Modifier.height(12.dp))
                        Text("2. Copy the code it shows and paste it here.", style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
                        var code by remember(login.loginId) { mutableStateOf("") }
                        OutlinedTextField(value = code, onValueChange = { code = it }, singleLine = true, label = { Text("Authentication code") },
                            colors = fieldColors(), shape = RoundedCornerShape(10.dp), modifier = Modifier.fillMaxWidth().padding(top = 6.dp),
                            keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Ascii, autoCorrectEnabled = false))
                        Spacer(Modifier.height(8.dp))
                        PrimaryButton("Finish sign-in", state.busy == "code", { actions.onSubmitCode(code) }, enabled = code.isNotBlank())
                        TextButton(onClick = actions.onCancelSignIn, modifier = Modifier.heightIn(min = 48.dp)) { Text("Cancel", color = VibeColors.Muted) }
                    } else {
                        Spacer(Modifier.height(12.dp))
                        if (claude?.loggedIn != true) {
                            PrimaryButton("Sign in with Claude (Pro or Max)", state.busy == "login", { actions.onSignIn(false) })
                            Spacer(Modifier.height(8.dp))
                        }
                        FlowRow(horizontalArrangement = Arrangement.spacedBy(8.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
                            SmallAction("Console account", state.busy.isEmpty()) { actions.onSignIn(true) }
                            SmallAction("API key", state.busy.isEmpty()) { dialog = "apikey" }
                            SmallAction("Long-lived token", state.busy.isEmpty()) { dialog = "token" }
                            if (claude?.loggedIn == true) SmallAction("Sign out", state.busy.isEmpty(), VibeColors.Red) { actions.onSignOut() }
                            SmallAction(if (state.busy == "claude-update") "Updating…" else "Update Claude Code", state.busy.isEmpty()) { actions.onUpdateClaude() }
                        }
                    }
                }
            }

            // ---------------- server ----------------
            item {
                Section("Server") {
                    if (info == null) Note(if (state.loading) "Loading…" else "Unavailable.")
                    else {
                        KeyValue("Host", info.hostname.ifBlank { profile?.host.orEmpty() })
                        if (info.distro.isNotBlank()) KeyValue("System", "${info.distro} · ${info.arch}")
                        KeyValue("VibeCode server", "v${info.version}${if (info.systemd) " · systemd" else ""}")
                        KeyValue("Node.js", info.node)
                        KeyValue("Agents run as", info.user)
                        KeyValue("Projects", info.workspace)
                        KeyValue("Uptime", "${duration(info.uptimeServer)} (machine ${duration(info.uptimeHost)})")
                        if (info.load.isNotEmpty()) KeyValue("Load", "${info.load.joinToString(" ")} on ${info.cpus} CPU${if (info.cpus == 1) "" else "s"}")
                        if (info.memTotal > 0) KeyValue("Memory", "${gib(info.memTotal - info.memFree)} of ${gib(info.memTotal)} used")
                        if (info.diskTotalKb > 0) KeyValue("Disk free", "${gib(info.diskFreeKb * 1024)} of ${gib(info.diskTotalKb * 1024)}")
                        KeyValue("Chats", "${info.chats} · ${info.running} working")
                        if (newer(bundledVersion, info.version)) {
                            Spacer(Modifier.height(10.dp))
                            PrimaryButton("Update server to v$bundledVersion", state.busy == "server-update", actions.onUpdateServer,
                                enabled = state.busy.isEmpty())
                            if (info.running > 0) Note("Running chats stop while it restarts.")
                        }
                    }
                }
            }

            // ---------------- security ----------------
            item {
                Section("Encryption and keys") {
                    KeyValue("Channel", "AES-256-GCM · ECDH P-256 · HKDF-SHA256")
                    KeyValue("Carried by", "SSH tunnel (AES-256-GCM) to the server's loopback port ${profile?.serverPort ?: ""}")
                    KeyValue("This phone's keys", buildString {
                        append(if (keys.strongBox) "StrongBox" else if (keys.hardware) "Hardware keystore (TEE)" else "Software keystore")
                        append(if (keys.userAuth) " · unlock-bound" else " · not unlock-bound")
                    })
                    profile?.let {
                        KeyValue("Server identity", VpsProtocol.shortFingerprint(it.serverKeyBytes))
                        KeyValue("SSH host key", it.hostKey.fingerprint)
                    }
                    Note("The server holds only this phone's public keys. It refuses every request until the phone signs the connection with its private key.")
                }
            }

            // ---------------- devices ----------------
            item {
                Section("Phones with access") {
                    if (state.devices.isEmpty()) Note("No devices listed.")
                    state.devices.forEach { d ->
                        Row(Modifier.fillMaxWidth().padding(vertical = 6.dp), verticalAlignment = Alignment.CenterVertically) {
                            Column(Modifier.weight(1f)) {
                                Text(d.name + if (d.current) " · this phone" else "", style = MaterialTheme.typography.bodyMedium, color = VibeColors.Text)
                                Text("added ${d.added.take(10)}${if (d.lastSeen.isNotBlank()) " · last seen ${d.lastSeen.take(16).replace('T', ' ')}" else ""}",
                                    style = MaterialTheme.typography.labelSmall, color = VibeColors.Faint)
                            }
                            if (!d.current) SmallAction("Remove", state.busy.isEmpty(), VibeColors.Red) { actions.onRemoveDevice(d.id) }
                        }
                    }
                }
            }

            // ---------------- leave ----------------
            item {
                Section("This phone") {
                    SmallAction("Disconnect this phone", !state.uninstalling, VibeColors.Red) { dialog = "disconnect" }
                    Spacer(Modifier.height(8.dp))
                    SmallAction(if (state.uninstalling) "Removing…" else "Remove VibeCode from the server", !state.uninstalling, VibeColors.Red) { dialog = "uninstall" }
                    if (state.uninstallLog.isNotEmpty()) {
                        Spacer(Modifier.height(8.dp))
                        Box(Modifier.fillMaxWidth().clip(RoundedCornerShape(8.dp)).background(VibeColors.CodeBg).padding(10.dp)) {
                            SelectionContainer { Text(state.uninstallLog.takeLast(12).joinToString("\n"), style = MonoStyle, color = VibeColors.Muted) }
                        }
                    }
                }
            }
            item { Spacer(Modifier.height(24.dp)) }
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

private fun duration(seconds: Long): String = when {
    seconds < 90 -> "${seconds}s"
    seconds < 5400 -> "${seconds / 60}m"
    seconds < 172_800 -> "${seconds / 3600}h"
    else -> "${seconds / 86_400}d"
}

private fun gib(bytes: Long): String = if (bytes >= 1L shl 30) "%.1f GB".format(bytes / 1073741824.0) else "${bytes / 1048576} MB"

@Composable
private fun Section(title: String, content: @Composable ColumnScope.() -> Unit) {
    Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(14.dp)).background(VibeColors.Bg1)
        .border(1.dp, VibeColors.BorderSoft, RoundedCornerShape(14.dp)).padding(16.dp)) {
        CardTitle(title)
        Spacer(Modifier.height(10.dp))
        content()
    }
}

@Composable
private fun KeyValue(key: String, value: String) {
    Row(Modifier.fillMaxWidth().padding(vertical = 3.dp)) {
        Text(key, style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint, modifier = Modifier.width(120.dp))
        SelectionContainer(Modifier.weight(1f)) { Text(value, style = MaterialTheme.typography.bodySmall, color = VibeColors.Text) }
    }
}

@Composable
private fun Note(text: String) {
    Text(text, style = MaterialTheme.typography.bodySmall, color = VibeColors.Faint, modifier = Modifier.padding(top = 6.dp))
}

@Composable
private fun Dot(color: Color) { Box(Modifier.size(8.dp).clip(CircleShape).background(color)) }

@Composable
internal fun SmallAction(label: String, enabled: Boolean, color: Color = VibeColors.Text, onClick: () -> Unit) {
    TextButton(
        onClick = onClick, enabled = enabled,
        modifier = Modifier.heightIn(min = 44.dp).clip(RoundedCornerShape(8.dp))
            .border(1.dp, if (enabled) color.copy(alpha = 0.7f) else VibeColors.Border, RoundedCornerShape(8.dp)),
    ) { Text(label, style = MaterialTheme.typography.titleSmall, color = if (enabled) color else VibeColors.Faint) }
}

@Composable
private fun SecretDialog(title: String, body: String, placeholder: String, onDismiss: () -> Unit, confirm: String = "Save", onConfirm: (String) -> Unit) {
    var value by remember { mutableStateOf("") }
    AlertDialog(
        onDismissRequest = onDismiss, containerColor = VibeColors.Bg2,
        title = { Text(title, color = VibeColors.Text) },
        text = {
            Column {
                Text(body, style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted)
                Spacer(Modifier.height(10.dp))
                OutlinedTextField(value = value, onValueChange = { value = it }, singleLine = true, placeholder = { Text(placeholder, color = VibeColors.Faint) },
                    visualTransformation = PasswordVisualTransformation(), colors = fieldColors(), shape = RoundedCornerShape(9.dp),
                    keyboardOptions = KeyboardOptions(keyboardType = KeyboardType.Password, autoCorrectEnabled = false))
            }
        },
        confirmButton = { TextButton(onClick = { onConfirm(value) }, enabled = value.isNotBlank()) { Text(confirm, color = VibeColors.Accent) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel", color = VibeColors.Muted) } },
    )
}

@Composable
internal fun ConfirmDialog(title: String, body: String, confirm: String, onDismiss: () -> Unit, onConfirm: () -> Unit) {
    AlertDialog(
        onDismissRequest = onDismiss, containerColor = VibeColors.Bg2,
        title = { Text(title, color = VibeColors.Text) },
        text = { Text(body, color = VibeColors.Muted) },
        confirmButton = { TextButton(onClick = onConfirm) { Text(confirm, color = VibeColors.Red) } },
        dismissButton = { TextButton(onClick = onDismiss) { Text("Cancel", color = VibeColors.Muted) } },
    )
}
