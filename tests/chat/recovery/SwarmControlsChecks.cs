using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VibeCode;
using VibeCode.Protocol;
using VibeCode.Services;
using VibeCode.UI;

internal static partial class Program
{
    private static void SwarmControlsChecks()
    {
        var legacy = JsonSerializer.Deserialize<AppSettings>(
            """{"AgentSwarmsEnabled":false,"AgentSwarmsInBridge":false,"AgentTeamSwarmCount":4,"NotifyOnTurnEnd":false}""")!;
        var saved = JsonSerializer.SerializeToNode(legacy)!;
        Check("public team size and notification settings survive a legacy settings load",
            legacy.AgentTeamSwarmCount == 4 && !legacy.NotifyOnTurnEnd
            && saved["AgentSwarmsEnabled"] is null && saved["AgentSwarmsInBridge"] is null);
        var catalog = JarvisSettingsCatalog.Snapshot(legacy).ToJsonString();
        Check("settings tools expose the team swarm controls",
            catalog.Contains(nameof(AppSettings.AgentTeamSwarmEnabled)) && catalog.Contains(nameof(AppSettings.AgentTeamSwarmCount)));

        foreach (var provider in new[] { "claude", "codex" })
            foreach (var bridge in new[] { false, true })
            {
                var (chat, session) = NewChat("natural-swarm-" + provider + "-" + bridge, provider);
                try
                {
                    if (bridge) chat.BridgeLabel = provider + " 1";
                    chat.SetExtendedQueueEnabled(false);
                    const string request = "Use two subagents to check the parser and the UI in parallel.";
                    Check("native-subagent request accepted: " + provider + "/" + bridge, chat.Send(request));
                    Pump(() => session.Sent.Count == 1);
                    Check("provider receives the request and exposes its native roster",
                        session.Sent[0].Contains(request) && chat.ShowSubagentsControl);
                    const string followUp = "Continue using the workers for verification.";
                    chat.Send(followUp);
                    Check("follow-up stays queued until the active turn finishes", chat.HasQueued && session.Sent.Count == 1);
                    End(chat, new JsonObject { ["is_error"] = false });
                    Pump(() => session.Sent.Count == 2);
                    Check("next turn receives the queued follow-up", session.Sent[1].Contains(followUp));
                    End(chat, new JsonObject { ["is_error"] = false });
                }
                finally { chat.Close(); }
            }

        var claude = (ProcessStartInfo)typeof(ClaudeSession).GetMethod("CreateStartInfo", Flags)!.Invoke(null,
            [new ClaudeSessionOptions { Cwd = Root, SubagentsEnabled = true, McpServers = [] }])!;
        Check("Claude forwards native child output", claude.ArgumentList.Contains("--forward-subagent-text")
            && claude.Environment["CLAUDE_CODE_FORWARD_SUBAGENT_TEXT"] == "1");
        var codex = CodexEnvironment.CreateAppServerStartInfo(Root, Path.Combine(Root, "swarm-codex-home"),
            subagentsEnabled: true, mcpServers: []);
        Check("Codex enables the supported native child protocol", codex.ArgumentList.Contains("features.multi_agent=true")
            && codex.ArgumentList.Contains("features.multi_agent_v2=false"));
    }

    private static void SwarmSettingsControls(SettingsWindow window)
    {
        Check("retired swarm controls are absent", window.FindName("SwarmsEnabledToggle") is null
            && window.FindName("BridgeSwarmsToggle") is null);
        var picker = (ComboBox)window.FindName("AgentSwarmCountPicker");
        var original = picker.SelectedItem;
        try
        {
            Check("team size picker offers the supported range", picker.Items.Cast<int>().SequenceEqual(
                Enumerable.Range(AgentSwarmPolicy.MinimumCount, AgentSwarmPolicy.MaximumCount - AgentSwarmPolicy.MinimumCount + 1)));
            picker.SelectedItem = 4;
            var reloaded = (AppSettings)typeof(AppSettings).GetMethod("Load", Flags)!.Invoke(null, null)!;
            Check("team size survives settings save/reload", reloaded.AgentTeamSwarmCount == 4);
            ((FrameworkElement)window.FindName("PaneGeneral")).Visibility = Visibility.Collapsed;
            var panel = (FrameworkElement)window.FindName("PaneBridge");
            panel.Visibility = Visibility.Visible;
            window.UpdateLayout();
            var group = ParentOf<SettingGroup>(picker)!;
            group.BringIntoView();
            var rendering = Stopwatch.StartNew();
            Pump(() => rendering.Elapsed > TimeSpan.FromMilliseconds(300));
            window.UpdateLayout();
            var bitmap = new RenderTargetBitmap((int)Math.Ceiling(group.ActualWidth),
                (int)Math.Ceiling(group.ActualHeight), 96, 96, PixelFormats.Pbgra32);
            // Render in local coordinates instead of keeping the group's offset inside the scrolled page.
            var visual = new DrawingVisual();
            using (var drawing = visual.RenderOpen())
                drawing.DrawRectangle(new VisualBrush(group), null, new Rect(0, 0, group.ActualWidth, group.ActualHeight));
            bitmap.Render(visual);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var output = File.Create(Path.Combine(Root, "swarm-limit-settings.png")); encoder.Save(output);
        }
        finally { picker.SelectedItem = original; }
    }

    private static T? ParentOf<T>(DependencyObject value) where T : DependencyObject
    {
        for (var parent = VisualTreeHelper.GetParent(value); parent is not null; parent = VisualTreeHelper.GetParent(parent))
            if (parent is T result) return result;
        return null;
    }
}
