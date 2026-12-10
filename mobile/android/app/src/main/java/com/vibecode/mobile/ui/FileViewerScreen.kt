package com.vibecode.mobile.ui

import androidx.compose.foundation.background
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.Box
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.PaddingValues
import androidx.compose.foundation.layout.Row
import androidx.compose.foundation.layout.WindowInsets
import androidx.compose.foundation.layout.consumeWindowInsets
import androidx.compose.foundation.layout.fillMaxSize
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.foundation.layout.padding
import androidx.compose.foundation.layout.safeDrawing
import androidx.compose.foundation.layout.width
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.selection.SelectionContainer
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material3.CircularProgressIndicator
import androidx.compose.material3.ExperimentalMaterial3Api
import androidx.compose.material3.Icon
import androidx.compose.material3.IconButton
import androidx.compose.material3.MaterialTheme
import androidx.compose.material3.Scaffold
import androidx.compose.material3.Text
import androidx.compose.material3.TopAppBar
import androidx.compose.material3.TopAppBarDefaults
import androidx.compose.runtime.Composable
import androidx.compose.runtime.remember
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.text.style.TextAlign
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import com.vibecode.mobile.FileState

/** Read-only view of a file on the server, with line numbers and sideways scrolling so code keeps its shape. */
@OptIn(ExperimentalMaterial3Api::class)
@Composable
fun FileViewerScreen(path: String, state: FileState, onBack: () -> Unit) {
    Scaffold(
        containerColor = VibeColors.Bg0,
        contentWindowInsets = WindowInsets.safeDrawing,
        topBar = {
            TopAppBar(
                colors = TopAppBarDefaults.topAppBarColors(containerColor = VibeColors.Bg1, titleContentColor = VibeColors.Text),
                navigationIcon = { IconButton(onClick = onBack) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "Back", tint = VibeColors.Muted) } },
                title = {
                    Column {
                        Text(state.content?.name ?: path.substringAfterLast('/'), style = MaterialTheme.typography.titleMedium,
                            maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text(state.content?.path ?: path, style = MaterialTheme.typography.labelSmall, color = VibeColors.Faint,
                            maxLines = 1, overflow = TextOverflow.StartEllipsis)
                    }
                },
            )
        },
    ) { padding ->
        val content = state.content
        when {
            state.loading -> Box(Modifier.fillMaxSize().padding(padding), contentAlignment = Alignment.Center) {
                CircularProgressIndicator(color = VibeColors.Accent, strokeWidth = 2.dp)
            }
            state.error.isNotEmpty() -> Box(Modifier.fillMaxSize().padding(padding).padding(20.dp)) { ErrorBox(state.error) }
            content == null -> Unit
            content.binary -> Box(Modifier.fillMaxSize().padding(padding).padding(24.dp), contentAlignment = Alignment.Center) {
                Text("This is a binary file (${content.size} bytes), so there is nothing to show as text.",
                    style = MaterialTheme.typography.bodyMedium, color = VibeColors.Faint, textAlign = TextAlign.Center)
            }
            else -> {
                val lines = remember(content.text) { content.text.split('\n') }
                val gutter = lines.size.toString().length
                val scroll = rememberScrollState()
                SelectionContainer {
                    LazyColumn(
                        Modifier.fillMaxSize().padding(padding).consumeWindowInsets(padding).background(VibeColors.CodeBg).horizontalScroll(scroll),
                        contentPadding = PaddingValues(vertical = 10.dp),
                    ) {
                        if (content.truncated) item {
                            Text("Showing the first ${content.text.length / 1024} KB of ${content.size / 1024} KB.",
                                style = MaterialTheme.typography.labelSmall, color = VibeColors.Amber, modifier = Modifier.padding(horizontal = 12.dp, vertical = 6.dp))
                        }
                        itemsIndexed(lines) { index, line ->
                            Row(Modifier.fillMaxWidth()) {
                                Text((index + 1).toString().padStart(gutter), style = MonoStyle, color = VibeColors.Faint,
                                    modifier = Modifier.padding(start = 10.dp).width((gutter * 8 + 6).dp))
                                Text(line.ifEmpty { " " }, style = MonoStyle, color = VibeColors.Text, softWrap = false,
                                    modifier = Modifier.padding(start = 10.dp, end = 16.dp))
                            }
                        }
                    }
                }
            }
        }
    }
}
