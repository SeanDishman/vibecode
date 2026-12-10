package com.vibecode.mobile.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.ColumnScope
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.Spacer
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.height
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawingPadding
import androidx.compose.foundation.layout.size
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.layout.widthIn
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.CircleShape
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Public
import androidx.compose.material.icons.filled.Wifi
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.Icon
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.semantics.contentDescription
import androidx.compose.ui.semantics.heading
import androidx.compose.ui.semantics.semantics
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.vibecode.mobile.PairState

/**
 * The first screen of an app built by VibeCode on a PC. Nothing is typed here: the app asks the PC on its own, the PC
 * shows "allow this phone?" with a six-digit code, and this screen shows the same code - worked out from this phone's
 * own key, so it only matches when this phone is the one asking.
 */
@Composable
fun PairScreen(state: PairState, onRetry: () -> Unit) {
    CenteredPage {
        Text(
            if (state.pcName.isNotBlank()) "Allow this phone on ${state.pcName}" else "Allow this phone on your PC",
            style = MaterialTheme.typography.headlineSmall, color = VibeColors.Text, textAlign = TextAlign.Center,
            modifier = Modifier.semantics { heading() },
        )
        Spacer(Modifier.height(10.dp))
        Text(
            if (state.again) "Your PC no longer recognised this phone's key, so it is asking to let this phone in once more. Choose Yes there if it shows this code."
            else "VibeCode on your PC is asking whether to let this phone in. Choose Yes there if it shows this code.",
            style = MaterialTheme.typography.bodyMedium, color = VibeColors.Muted, textAlign = TextAlign.Center,
        )
        Spacer(Modifier.height(32.dp))
        CodeDisplay(state.code, dimmed = state.error.isNotBlank())
        Spacer(Modifier.height(24.dp))
        when {
            state.error.isNotBlank() -> {
                ErrorBox(state.error)
                Spacer(Modifier.height(16.dp))
                SecondaryButton("Check again", onRetry)
            }
            state.waiting -> Row(verticalAlignment = Alignment.CenterVertically) {
                CircularProgressIndicator(Modifier.size(16.dp), color = VibeColors.Accent, strokeWidth = 2.dp)
                Spacer(Modifier.width(10.dp))
                Text(state.status.ifBlank { "Waiting for your PC…" }, style = MaterialTheme.typography.bodyMedium,
                    color = if (state.status.isBlank()) VibeColors.Muted else VibeColors.Amber)
            }
        }
        Spacer(Modifier.height(32.dp))
        Row(Modifier.fillMaxWidth()) {
            Icon(if (state.viaRelay) Icons.Default.Public else Icons.Default.Wifi, null, tint = VibeColors.Faint,
                modifier = Modifier.padding(top = 1.dp).size(18.dp))
            Spacer(Modifier.width(12.dp))
            Text(
                if (state.viaRelay) "Works from anywhere: this app reaches your PC through your server ${state.relayHost}, which only passes along traffic it cannot read."
                else "Works on the same Wi-Fi as your PC. Set up a relay server in VibeCode's Phone window to use it from anywhere.",
                style = MaterialTheme.typography.bodySmall, color = VibeColors.Muted,
            )
        }
    }
}

/**
 * A copy of the app that VibeCode on a PC did not build has nothing to connect to. Server details are entered on the
 * PC, never here, so this screen only says where the right copy comes from.
 */
@Composable
fun UnbuiltScreen() {
    CenteredPage {
        Text("Get this app from your PC", style = MaterialTheme.typography.headlineSmall, color = VibeColors.Text,
            textAlign = TextAlign.Center, modifier = Modifier.semantics { heading() })
        Spacer(Modifier.height(10.dp))
        Text(
            "VibeCode for your phone is made by VibeCode on your PC, already set up for it. Nothing is entered on the phone.",
            style = MaterialTheme.typography.bodyMedium, color = VibeColors.Muted, textAlign = TextAlign.Center,
        )
        Spacer(Modifier.height(32.dp))
        Column(Modifier.fillMaxWidth().clip(RoundedCornerShape(16.dp)).background(VibeColors.Bg1).padding(vertical = 8.dp)) {
            listOf(
                "On your PC, open VibeCode and go to Phone. Add your server there if you want to use the phone away from home.",
                "Choose Generate the app.",
                "Remove this copy from your phone, then scan the new app's QR code on your PC and install the download.",
                "Open the new app. Your PC asks you to allow it, and that's all.",
            ).forEachIndexed { i, step -> Step(i + 1, step) }
        }
    }
}

@Composable
private fun Step(number: Int, text: String) {
    Row(Modifier.fillMaxWidth().padding(horizontal = 16.dp, vertical = 10.dp)) {
        Box(Modifier.size(26.dp).clip(CircleShape).background(VibeColors.AccentSoft), contentAlignment = Alignment.Center) {
            Text("$number", style = MaterialTheme.typography.labelLarge, color = VibeColors.Accent)
        }
        Spacer(Modifier.width(14.dp))
        Text(text, style = MaterialTheme.typography.bodyMedium, color = VibeColors.Text, modifier = Modifier.padding(top = 2.dp))
    }
}

@Composable
private fun CenteredPage(content: @Composable ColumnScope.() -> Unit) {
    Box(Modifier.fillMaxSize().background(VibeColors.Bg0).safeDrawingPadding(), contentAlignment = Alignment.TopCenter) {
        Column(
            modifier = Modifier.widthIn(max = 480.dp).fillMaxWidth().verticalScroll(rememberScrollState()).padding(horizontal = 24.dp),
            horizontalAlignment = Alignment.CenterHorizontally,
        ) {
            Spacer(Modifier.height(56.dp))
            BrandMark()
            Spacer(Modifier.height(28.dp))
            content()
            Spacer(Modifier.height(32.dp))
        }
    }
}

/** Six read-only cells, split 3 + 3 the way the PC prints the code. Blank while the phone works the code out. */
@Composable
private fun CodeDisplay(code: String, dimmed: Boolean) {
    Row(
        Modifier.fillMaxWidth().semantics(mergeDescendants = true) {
            contentDescription = if (code.length == 6) "Code " + code.toList().joinToString(" ") else "Working out the code"
        },
        verticalAlignment = Alignment.CenterVertically,
    ) {
        repeat(6) { i ->
            if (i == 3) Spacer(Modifier.width(14.dp)) else if (i > 0) Spacer(Modifier.width(8.dp))
            Box(
                Modifier.weight(1f).height(64.dp).clip(RoundedCornerShape(12.dp)).background(VibeColors.Bg1)
                    .border(1.dp, if (dimmed) VibeColors.BorderSoft else VibeColors.Border, RoundedCornerShape(12.dp)),
                contentAlignment = Alignment.Center,
            ) {
                Text(code.getOrNull(i)?.toString() ?: "",
                    style = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 28.sp, fontWeight = FontWeight.SemiBold),
                    color = if (dimmed) VibeColors.Faint else VibeColors.Text)
            }
        }
    }
}
