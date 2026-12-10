package com.vibecode.mobile.ui

import androidx.compose.foundation.isSystemInDarkTheme
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Typography
import androidx.compose.material3.darkColorScheme
import androidx.compose.runtime.Composable
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.text.TextStyle
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.unit.sp

/**
 * Near-black and neutral, the way the phone apps for Codex, Claude and Cursor look: surfaces separate by tone rather
 * than outlines, primary actions are white, and the blue accent is kept for selection, links and live state.
 *
 * There is no light scheme. VibeCode has never had one, and inventing one here would make the phone the odd one
 * out on every screenshot.
 */
object VibeColors {
    val Bg0 = Color(0xFF0F0F11)
    val Bg1 = Color(0xFF1A1A1D)
    val Bg2 = Color(0xFF232327)
    val Bg3 = Color(0xFF2C2C31)
    val CodeBg = Color(0xFF151517)
    val Border = Color(0xFF36363C)
    val BorderSoft = Color(0xFF26262A)
    val Text = Color(0xFFF3F3F4)
    val Muted = Color(0xFFA6A6AF)
    val Faint = Color(0xFF8D8D97)
    val Accent = Color(0xFF4C8DF5)
    val AccentHover = Color(0xFF6BA0F7)
    val AccentSoft = Color(0x244C8DF5)
    val AccentDim = Color(0x664C8DF5)
    val OnAccent = Color(0xFF141518)
    val Green = Color(0xFF7ED0A6)
    val GreenSoft = Color(0x1E7ED0A6)
    val Red = Color(0xFFE86A78)
    val RedSoft = Color(0x22E86A78)
    val Amber = Color(0xFFE0B24D)
    val AmberSoft = Color(0x1FE0B24D)
    val Blue = Color(0xFF8FAEE6)
    val Violet = Color(0xFF8B7CF6)
    val VioletSoft = Color(0x228B7CF6)
    /** The user's own messages: a solid blue-graphite fill, so they need no outline to stand apart. */
    val Bubble = Color(0xFF26262B)

    val Brand = Brush.linearGradient(listOf(Accent, Violet))

    /** One colour per CLI, so a glance at the list says which agent a chat belongs to. */
    fun provider(provider: String): Color = when (provider) {
        "codex" -> Green


        else -> Accent
    }
}

private val Scheme = darkColorScheme(
    primary = VibeColors.Accent,
    onPrimary = VibeColors.OnAccent,
    primaryContainer = VibeColors.AccentSoft,
    onPrimaryContainer = VibeColors.Text,
    secondary = VibeColors.Blue,
    background = VibeColors.Bg0,
    onBackground = VibeColors.Text,
    surface = VibeColors.Bg1,
    onSurface = VibeColors.Text,
    surfaceVariant = VibeColors.Bg2,
    onSurfaceVariant = VibeColors.Muted,
    outline = VibeColors.Border,
    outlineVariant = VibeColors.BorderSoft,
    error = VibeColors.Red,
    onError = VibeColors.OnAccent,
)

/** Material's roles at phone reading sizes: prose at 16, list titles at 16, metadata never under 11.5. */
private val VibeTypography = Typography(
    headlineSmall = TextStyle(fontSize = 24.sp, lineHeight = 30.sp, fontWeight = FontWeight.SemiBold, letterSpacing = (-0.3).sp),
    titleLarge = TextStyle(fontSize = 20.sp, lineHeight = 26.sp, fontWeight = FontWeight.SemiBold, letterSpacing = (-0.2).sp),
    titleMedium = TextStyle(fontSize = 16.sp, lineHeight = 22.sp, fontWeight = FontWeight.SemiBold),
    titleSmall = TextStyle(fontSize = 14.sp, lineHeight = 20.sp, fontWeight = FontWeight.Medium),
    bodyLarge = TextStyle(fontSize = 16.sp, lineHeight = 24.sp),
    bodyMedium = TextStyle(fontSize = 14.sp, lineHeight = 21.sp),
    bodySmall = TextStyle(fontSize = 12.5.sp, lineHeight = 18.sp),
    labelLarge = TextStyle(fontSize = 14.sp, lineHeight = 20.sp, fontWeight = FontWeight.SemiBold),
    labelMedium = TextStyle(fontSize = 12.5.sp, lineHeight = 16.sp, fontWeight = FontWeight.Medium),
    labelSmall = TextStyle(fontSize = 11.5.sp, lineHeight = 15.sp, fontWeight = FontWeight.Medium, letterSpacing = 0.2.sp),
)

val MonoStyle = TextStyle(fontFamily = FontFamily.Monospace, fontSize = 12.5.sp, lineHeight = 18.sp)

@Composable
fun VibeCodeTheme(content: @Composable () -> Unit) {
    @Suppress("UNUSED_EXPRESSION")
    isSystemInDarkTheme()   // read so the app is honest about ignoring it: VibeCode is dark, always.
    MaterialTheme(colorScheme = Scheme, typography = VibeTypography, content = content)
}
