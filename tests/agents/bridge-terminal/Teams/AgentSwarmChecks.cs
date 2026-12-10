using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using VibeCode;
using VibeCode.Protocol;
using VibeCode.Services;
using VibeCode.Terminal;
using VibeCode.UI;

internal static partial class Program
{
    private static void VerifyAgentSwarm(bool settingsOnly = false)
    {
        var runtime = Environment.GetEnvironmentVariable("VIBECODE_CODEX_PATH");
        var previousLog = Environment.GetEnvironmentVariable("VIBECODE_TEAM_FIXTURE_LOG");
        var previousProcessLog = Environment.GetEnvironmentVariable("VIBECODE_FIXTURE_PROCESS_LOG_DIR");
        var count = AppSettings.Current.AgentTeamSwarmCount;
        var enabled = AppSettings.Current.AgentTeamSwarmEnabled;
        var limit = AppSettings.Current.BridgeAgentLimit;
        var resources = Application.Current.Resources.MergedDictionaries;
        var originalResources = resources.ToArray();
        Environment.SetEnvironmentVariable("VIBECODE_CODEX_PATH", Path.ChangeExtension(Assembly.GetExecutingAssembly().Location, ".exe"));
        SeedBridgeCodexAccount("swarm-fixture", "Swarm fixture");
        try
        {
            resources.Clear();
            resources.Add((ResourceDictionary)Application.LoadComponent(new Uri("/VibeCode;component/Themes/Dark.xaml", UriKind.Relative)));
            AppSettings.Current.AgentTeamSwarmEnabled = false;
            VerifySwarmSettings();
            VerifySwarmSettingsRouting();
            if (!settingsOnly)
            {
                VerifySwarmCommunication();
                VerifySwarmReuse();
                VerifySwarmStartup();
                VerifySwarmDesktopStartup();
                VerifySwarmClassicPane();
            }
            VerifySwarmControls();
        }
        finally
        {
            AppSettings.Current.AgentTeamSwarmCount = count;
            AppSettings.Current.AgentTeamSwarmEnabled = enabled;
            AppSettings.Current.BridgeAgentLimit = limit;
            resources.Clear(); foreach (var resource in originalResources) resources.Add(resource);
            Environment.SetEnvironmentVariable("VIBECODE_CODEX_PATH", runtime);
            Environment.SetEnvironmentVariable("VIBECODE_TEAM_FIXTURE_LOG", previousLog);
            Environment.SetEnvironmentVariable("VIBECODE_FIXTURE_PROCESS_LOG_DIR", previousProcessLog);
        }
    }

    private static void VerifySwarmSettings()
    {
        var settings = JsonSerializer.Deserialize<AppSettings>("{}")!;
        Check("older settings default to three swarm agents", settings.AgentTeamSwarmCount == 3);
        Check("older settings keep the swarm default off", !settings.AgentTeamSwarmEnabled);
        settings.AgentTeamSwarmEnabled = true;
        Check("the settings switch survives serialization", JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!.AgentTeamSwarmEnabled);
        settings.AgentTeamSwarmCount = -1;
        Check("swarm count has a lower bound of two", settings.AgentTeamSwarmCount == 2);
        settings.AgentTeamSwarmCount = 100;
        Check("swarm count respects the supported maximum", settings.AgentTeamSwarmCount == 20);
        settings.AgentTeamSwarmCount = 5;
        Check("swarm count survives settings serialization", JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(settings))!.AgentTeamSwarmCount == 5);
        var chat = new OpenChatState { AgentTeamMode = true, AgentTeamSwarmMode = true };
        var saved = JsonSerializer.Deserialize<OpenChatState>(JsonSerializer.Serialize(chat))!;
        Check("per-chat swarm state is persisted", saved.AgentTeamMode && saved.AgentTeamSwarmMode);
        Check("older chats do not opt into swarm mode", !JsonSerializer.Deserialize<OpenChatState>("{}")!.AgentTeamSwarmMode);
        var note = AgentSwarmPolicy.PromptNote("fixture", 0, [new("one", "Agent 1"), new("two", "Agent 2"), new("three", "Agent 3")]);
        const string prompt = "Keep my first paragraph.\n\nAnd my second.";
        Check("history replay strips the swarm note while preserving the user's paragraphs",
            (string)typeof(ChatViewModel).GetMethod("StripInjectedPrelude", Flags)!.Invoke(null, [note + "\n\n" + prompt])! == prompt);
        AppSettings.Current.AgentTeamSwarmCount = 3;
    }

    private static void VerifySwarmSettingsRouting()
    {
        var (vm, team) = RobotTeam("swarm-settings", 3, "codex");
        var host = team[0]; host.IsBridgeHost = true; vm.ActiveChat = host;
        foreach (var agent in team) agent.Status = "idle";
        vm.SetAgentTeamMode(host, true);
        var settings = new SettingsWindow();
        var (_, advanced) = BridgeHost("swarm-settings-advanced", "codex", "Advanced");
        Property(advanced, "IsBridgeManager", true);
        try
        {
            settings.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
            settings.SelectCategory("Bridge & agents");
            var toggle = (ToggleButton)settings.FindName("AgentSwarmToggle");
            var picker = (ComboBox)settings.FindName("AgentSwarmCountPicker");
            var row = (FrameworkElement)settings.FindName("AgentSwarmCountRow");
            CaptureShell(settings, 900, 780, "swarm-settings-off.png");
            Check("Settings has an accessible off switch and hides its count until enabled",
                toggle.Visibility == Visibility.Visible && toggle.IsChecked == false
                && AutomationProperties.GetName(toggle) == "Agent team swarm" && row.Visibility == Visibility.Collapsed);
            ToggleSpeed(toggle); Settle();
            Check("enabling swarm in Settings updates the whole open team", AppSettings.Current.AgentTeamSwarmEnabled && team.All(a => a.AgentTeamSwarmMode));
            Check("Settings never enables swarm for an Advanced Bridge role", !advanced.AgentTeamSwarmMode);
            Check("enabling swarm reveals the count below the switch", row.Visibility == Visibility.Visible && picker.IsEnabled);
            CaptureShell(settings, 900, 780, "swarm-settings-on.png");
            CaptureShell(settings, 740, 520, "swarm-settings-compact.png");
            // SettingGroup presents each card's content in its own visual row; measure those actual controls.
            var settingsContent = (UIElement)settings.Content;
            var pickerPosition = picker.TranslatePoint(new Point(), settingsContent);
            var togglePosition = toggle.TranslatePoint(new Point(), settingsContent);
            Check("the switch and count fit the minimum Settings width", toggle.ActualWidth > 0 && picker.ActualWidth > 0
                && pickerPosition.X >= 0 && pickerPosition.X + picker.ActualWidth <= 740
                && pickerPosition.Y > togglePosition.Y);
            Check("the Settings switch sends the next message to three agents", vm.SendToAgentTeam(host, "Settings enabled swarm", null));
            PumpUntil(() => team.Sum(a => Session(a).Sent.Count) == 3);
            Check("each member receives the same Settings-enabled message", team.All(a => Session(a).Sent.Single().Contains("Settings enabled swarm")));
            foreach (var agent in team) agent.Status = "idle";
            picker.SelectedItem = 2; Settle();
            Check("the count applies to the next swarm message", vm.SendToAgentTeam(host, "Settings changed count", null));
            PumpUntil(() => team.Sum(a => Session(a).Sent.Count) == 5);
            Check("the selected count sends exactly two copies", team.Count(a => Session(a).Sent.Any(s => s.Contains("Settings changed count"))) == 2);
            var (newVm, newChat) = BridgeHost("swarm-settings-new", "codex", "New chat");
            Check("new chats inherit the enabled default without enabling Agent Teams automatically", newChat.AgentTeamSwarmMode && !newChat.AgentTeamMode);
            newVm.SetAgentTeamMode(newChat, true);
            Check("the robot's first click starts a team with the swarm off, though Settings has it on",
                newChat.AgentTeamMode && !newChat.AgentTeamSwarmMode);
            newVm.SetAgentTeamSwarmMode(newChat, true);
            newVm.SetAgentTeamMode(newChat, true);
            Check("clicking the robot on a team that is already on leaves its swarm alone", newChat.AgentTeamMode && newChat.AgentTeamSwarmMode);
            newVm.SetAgentTeamMode(newChat, false);
            newVm.SetAgentTeamMode(newChat, true);
            Check("a swarm the user chose survives turning the robot off and on", newChat.AgentTeamMode && newChat.AgentTeamSwarmMode);
            newChat.Close();
            var (inheritVm, inherited) = BridgeHost("swarm-settings-inherited", "codex", "Inherited");
            inheritVm.SetAgentTeamMode(inherited, true);
            inheritVm.SetAgentTeamMode(inherited, false);
            AppSettings.Current.AgentTeamSwarmEnabled = false; AppSettings.Current.Save(); Settle();
            AppSettings.Current.AgentTeamSwarmEnabled = true; AppSettings.Current.Save(); Settle();
            Check("Settings turning the swarm on for a robot-off chat does not make the next click arrive with it",
                inherited.AgentTeamSwarmMode && !inherited.AgentTeamMode);
            inheritVm.SetAgentTeamMode(inherited, true);
            Check("the swarm Settings gave it is dropped at the click", inherited.AgentTeamMode && !inherited.AgentTeamSwarmMode);
            inherited.Close();
            vm.SetAgentTeamSwarmMode(host, false);
            AppSettings.Current.Save(); Settle();
            Check("unrelated saves preserve a team's composer override", team.All(a => !a.AgentTeamSwarmMode));
            vm.SetAgentTeamSwarmMode(host, true);
            ToggleSpeed(toggle); Settle();
            Check("switching swarm off restores single-agent routing and retains the count", !AppSettings.Current.AgentTeamSwarmEnabled
                && team.All(a => !a.AgentTeamSwarmMode && a.AgentTeamMode) && AppSettings.Current.AgentTeamSwarmCount == 2
                && row.Visibility == Visibility.Collapsed);
            foreach (var agent in team) agent.Status = "idle";
            Check("the next message is accepted after disabling swarm", vm.SendToAgentTeam(host, "Single agent again", null));
            PumpUntil(() => team.Sum(a => Session(a).Sent.Count) == 6);
            Check("disabling swarm sends exactly one copy without replacing sessions", team.Count(a => Session(a).Sent.Any(s => s.Contains("Single agent again"))) == 1);
        }
        finally
        {
            settings.Close(); advanced.Close(); foreach (var agent in team) agent.Close();
            AppSettings.Current.AgentTeamSwarmEnabled = false;
            AppSettings.Current.AgentTeamSwarmCount = 3;
            AppSettings.Current.Save();
        }
    }

    private static void VerifySwarmReuse()
    {
        AppSettings.Current.BridgeAgentLimit = 4;
        var (vm, team) = RobotTeam("swarm-reuse", 5, "codex");
        var host = team[0]; host.IsBridgeHost = true; vm.ActiveChat = host;
        foreach (var agent in team) agent.Status = "idle";
        vm.SetAgentTeamMode(host, true);
        vm.SetAgentTeamSwarmMode(host, true);
        Check("the swarm switch is shared by all members of one team", team.All(a => a.AgentTeamSwarmMode));
        using var terminal = new TerminalSession(vm, host, Dispatcher.CurrentDispatcher);
        var ids = team.Select(a => a.BridgeAgentId).ToArray();
        var sessions = team.Select(a => a.SessionId).ToArray();
        try
        {
            var attachments = new[] { new Attachment { Kind = "text", FileName = "case.txt", Text = "shared attachment payload" } };
            Check("one desktop prompt is accepted by a three-agent swarm", vm.SendToAgentTeam(host, "Fix the same issue", attachments));
            PumpUntil(() => team.Sum(a => Session(a).Sent.Count) == 3);
            Check("free members are reused even after the cap is lowered below the existing roster", vm.BridgePanes.Count == 5 && team.Select(a => a.BridgeAgentId).SequenceEqual(ids)
                && team.Select(a => a.SessionId).SequenceEqual(sessions));
            var chosen = team.Where(a => Session(a).Sent.Count == 1).ToArray();
            Check("exactly three members each receive one unchanged prompt and attachment", chosen.Length == 3 && chosen.All(a =>
                Session(a).Sent[0].Contains("Fix the same issue") && Session(a).Sent[0].Contains("shared attachment payload")
                && a.Items.OfType<UserItem>().Single(u => u.IsUserPrompt).Text == "Fix the same issue"));
            var assignments = chosen.Select(a => Regex.Match(Session(a).Sent[0], "Assignment ([a-f0-9]{32}):").Groups[1].Value).ToArray();
            Check("all members receive the same nonempty assignment identity", assignments.All(a => a.Length == 32) && assignments.Distinct().Count() == 1);
            Check("every member knows the complete selected roster", chosen.All(a => chosen.All(b => Session(a).Sent[0].Contains("agent_id=" + b.BridgeAgentId))));
            Check("each member gets its own role in the three-member group", Enumerable.Range(1, 3).All(n => chosen.Any(a => Session(a).Sent[0].Contains($"You are member {n} of 3"))));
            Check("busy members are not given a second prompt and capacity rejection is atomic", !vm.SendToAgentTeam(host, "Keep this draft", attachments)
                && team.Sum(a => Session(a).Sent.Count) == 3 && vm.BridgePanes.Count == 5 && team.All(a => !a.HasQueued));

            foreach (var agent in team) agent.Status = "idle";
            AppSettings.Current.AgentTeamSwarmCount = 2;
            Check("terminal swarm sends use the configured count", terminal.HandleInput("Two agents only").Accepted);
            PumpUntil(() => team.Sum(a => Session(a).Sent.Count) == 5);
            Check("a two-agent request creates no spare agent", team.Count(a => Session(a).Sent.Any(s => s.Contains("Two agents only"))) == 2 && vm.BridgePanes.Count == 5);
            Check("terminal swarm can be disabled without disabling agent teams", terminal.HandleInput("/swarm off").Accepted
                && team.All(a => !a.AgentTeamSwarmMode && a.AgentTeamMode));
            foreach (var agent in team) agent.Status = "idle";
            Check("normal terminal routing still sends to one free teammate", terminal.HandleInput("One agent again").Accepted);
            PumpUntil(() => team.Sum(a => Session(a).Sent.Count) == 6);
            Check("turning swarm back on preserves the chosen count", terminal.HandleInput("/swarm on").Accepted
                && team.All(a => a.AgentTeamSwarmMode) && AppSettings.Current.AgentTeamSwarmCount == 2);

            foreach (var agent in team) agent.Status = "running";
            host.Status = "idle";
            team[1].Status = "idle";
            Call(host, "OnPermissionRequested", new PermissionRequest
            { RequestId = "swarm-question", ToolName = "AskUserQuestion", ToolUseId = "swarm-q", Input = CodexColorQuestion() });
            Check("an unanswered question is excluded from the free swarm roster", !terminal.HandleInput("Do not consume the waiting question").Accepted
                && host.Items.OfType<PermItem>().Last().IsPending && team.Sum(a => Session(a).Sent.Count) == 6);
        }
        finally { foreach (var agent in team) agent.Close(); }
        AppSettings.Current.AgentTeamSwarmCount = 3;
        AppSettings.Current.BridgeAgentLimit = 9;
    }

    private static void VerifySwarmStartup()
    {
        var log = Path.Combine(_root, "swarm-startup.log");
        Environment.SetEnvironmentVariable("VIBECODE_TEAM_FIXTURE_LOG", log);
        var processLogs = Path.Combine(_root, "swarm-startup-processes", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(processLogs);
        Environment.SetEnvironmentVariable("VIBECODE_FIXTURE_PROCESS_LOG_DIR", processLogs);
        var (vm, source) = BridgeHost("swarm-startup", "codex", "Swarm startup");
        source.SetMode("default", remember: false);
        var host = vm.CreateTerminalTeam(source); Chats.Add(host);
        vm.SetAgentTeamSwarmMode(host, true);
        using var terminal = new TerminalSession(vm, host, Dispatcher.CurrentDispatcher);
        try
        {
            Check("a new terminal swarm accepts its first prompt", terminal.HandleInput("Solve the shared startup task").Accepted);
            var roster = vm.TerminalTeamRoster(host).ToArray();
            foreach (var agent in roster) if (!Chats.Contains(agent)) Chats.Add(agent);
            Check("the full three-agent roster is prepared synchronously", roster.Length == 3);
            PumpUntil(() => roster.All(a => a.Status == "idle" && a.Items.OfType<TextItem>().Any()), 30_000);
            var requests = ReadSwarmRequests(processLogs);
            Check("each new provider receives exactly one shared prompt", requests.Length == 3 && requests.All(r => r.Contains("Solve the shared startup task")));
            CheckSwarmCommunicationNote("new terminal providers", requests);
            Check("even the first provider request includes every teammate", requests.All(r => roster.All(a => r.Contains("agent_id=" + a.BridgeAgentId))));
            Check("new teammates inherit swarm mode", roster.All(a => a.AgentTeamMode && a.AgentTeamSwarmMode));
            Check("the real Bridge roster exposes all three members", Tool(host, "bridge_list_agents")["agents"]!.AsArray().Count == 3);
            var identities = roster.Select(a => (a.BridgeAgentId, a.SessionId)).ToArray();
            Check("a finished swarm accepts a second shared prompt", terminal.HandleInput("Reuse the whole swarm").Accepted);
            PumpUntil(() => roster.All(a => a.Status == "idle" && a.Items.OfType<UserItem>().Count(u => u.IsUserPrompt) == 2), 30_000);
            Check("repeated swarm prompts preserve all three identities and sessions", vm.TerminalTeamRoster(host).Count == 3
                && roster.Select(a => (a.BridgeAgentId, a.SessionId)).SequenceEqual(identities));
            var saved = AppSettings.Current.SavedBridges.Single(b => b.HostSessionId == host.SessionId);
            Check("saved whole-team Bridge retains swarm mode", saved.AgentTeamSwarmMode && saved.Peers.All(p => p.AgentTeamSwarmMode));

            AppSettings.Current.AgentTeamSwarmCount = 4;
            Check("raising the count creates only the missing member", terminal.HandleInput("One more member for this task").Accepted
                && vm.TerminalTeamRoster(host).Count == 4);
            roster = vm.TerminalTeamRoster(host).ToArray();
            foreach (var agent in roster) if (!Chats.Contains(agent)) Chats.Add(agent);
            WaitForSwarm(roster, () => roster.All(a => a.Status == "idle" && a.Items.OfType<UserItem>().Any(u => u.Text == "One more member for this task")));
            var last = ReadSwarmRequests(processLogs).Where(l => l.Contains("One more member for this task")).ToArray();
            Check("all four recipients get the updated complete roster", last.Length == 4 && last.All(r => roster.All(a => r.Contains("agent_id=" + a.BridgeAgentId))));
        }
        finally
        {
            foreach (var agent in vm.TerminalTeamRoster(host)) agent.Close();
            source.Close();
            AppSettings.Current.AgentTeamSwarmCount = 3;
        }
    }

    private static void VerifySwarmClassicPane()
    {
        var log = Path.Combine(_root, "swarm-pane.log");
        Environment.SetEnvironmentVariable("VIBECODE_TEAM_FIXTURE_LOG", log);
        var (vm, panes) = Team("swarm-pane", 3, "codex");
        panes[0].IsBridgeHost = true; vm.ActiveChat = panes[0]; vm.ShowBridge = true;
        foreach (var pane in panes) pane.Status = "idle";
        vm.SetAgentTeamMode(panes[1], true); vm.SetAgentTeamSwarmMode(panes[1], true);
        try
        {
            Check("a classic Bridge pane can launch its own swarm", vm.SendToAgentTeam(panes[1], "Only this pane shares the task", null));
            var roster = vm.BridgePanes.ToArray();
            foreach (var agent in roster) if (!Chats.Contains(agent)) Chats.Add(agent);
            var cohort = roster.Where(a => (string?)Property(a, "AgentTeamAnchorId") == panes[1].BridgeAgentId).ToArray();
            Check("a pane swarm leaves other Bridge panes outside the assignment", cohort.Length == 3 && roster.Length == 5
                && !panes[0].AgentTeamMode && !panes[2].AgentTeamMode);
            PumpUntil(() => Session(panes[1]).Sent.Count == 1 && cohort.Where(a => a != panes[1]).All(a => a.Status == "idle" && a.Items.OfType<TextItem>().Any()), 30_000);
            Check("unrelated panes receive no copy of the swarm prompt", Session(panes[0]).Sent.Count == 0 && Session(panes[2]).Sent.Count == 0);
            Check("new pane members share the same swarm switch", cohort.All(a => a.AgentTeamSwarmMode));
            vm.SetAgentTeamSwarmMode(cohort[1], false);
            Check("changing a pane swarm switch stays within its pane team", cohort.All(a => !a.AgentTeamSwarmMode) && !panes[0].AgentTeamSwarmMode);
        }
        finally { foreach (var agent in vm.BridgePanes) agent.Close(); }
    }

    private static void VerifySwarmDesktopStartup()
    {
        var processLogs = Path.Combine(_root, "swarm-desktop-processes", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(processLogs);
        Environment.SetEnvironmentVariable("VIBECODE_FIXTURE_PROCESS_LOG_DIR", processLogs);
        var (vm, host) = BridgeHost("swarm-desktop", "codex", "Desktop swarm");
        vm.SetAgentTeamMode(host, true); vm.SetAgentTeamSwarmMode(host, true);
        try
        {
            var image = new Attachment { Kind = "image", FileName = "pixel.png", MediaType = "image/png",
                Data = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAusB9Wl6s1sAAAAASUVORK5CYII=") };
            Check("an image-only prompt can start a swarm from an ordinary desktop chat", vm.SendToAgentTeam(host, "", [image]));
            var roster = vm.BridgePanes.ToArray();
            foreach (var agent in roster) if (!Chats.Contains(agent)) Chats.Add(agent);
            Check("the first desktop prompt creates one shared team of exactly three", roster.Length == 3 && roster.Contains(host)
                && roster.All(a => a.IsAgentTeamMember));
            WaitForSwarm(roster, () => Steerable(host).Sent.Count == 1 && roster.Where(a => a != host).All(a => a.Status == "idle" && a.Items.OfType<TextItem>().Any()));
            Check("every desktop swarm member retains the user's attachment", roster.All(a => a.Items.OfType<UserItem>().Any(u => u.Attachments?.Count == 1)));
            var requests = ReadSwarmRequests(processLogs);
            bool HasOriginalImage(string request)
            {
                using var json = JsonDocument.Parse(request);
                return json.RootElement.GetProperty("params").GetProperty("input").EnumerateArray().Any(item =>
                    item.GetProperty("type").GetString() == "localImage"
                    && File.ReadAllBytes(item.GetProperty("path").GetString()!).SequenceEqual(image.Data!));
            }
            Check("new desktop members receive the image and complete roster", requests.Length == 2
                && requests.All(r => HasOriginalImage(r) && roster.All(a => r.Contains("agent_id=" + a.BridgeAgentId))));
            CheckSwarmCommunicationNote("new desktop providers", requests.Append(Steerable(host).Sent[0]).ToArray());
        }
        finally { foreach (var agent in vm.BridgePanes) agent.Close(); host.Close(); }
    }

    private static string[] ReadSwarmRequests(string directory) => Directory.GetFiles(directory, "*.log")
        .SelectMany(ReadShared).Where(line => line.Contains("turn/start")).ToArray();

    private static void WaitForSwarm(IReadOnlyList<ChatViewModel> roster, Func<bool> done)
    {
        try { PumpUntil(done, 30_000); }
        catch
        {
            foreach (var agent in roster)
            {
                Console.Error.WriteLine($"Swarm diagnostic: {agent.BridgeAgentId}, session={agent.SessionId}, status={agent.Status}, queued={agent.HasQueued}");
                foreach (var item in agent.Items)
                    if (item is UserItem user) Console.Error.WriteLine("User: " + user.Text);
                    else if (item is BannerItem banner) Console.Error.WriteLine("Banner: " + banner.Text);
            }
            throw;
        }
    }

    private static void VerifySwarmControls()
    {
        var (vm, chat) = BridgeHost("swarm-ui", "codex", "Swarm controls");
        var shell = (MainWindow)typeof(MainWindow).GetConstructors(Flags).Single(c => c.GetParameters().Length == 3).Invoke([vm, null, true]);
        try
        {
            CaptureShell(shell, 1300, 820, "swarm-team-off.png");
            var robot = (ToggleButton)shell.FindName("AgentTeamToggle");
            var swarm = (ToggleButton)shell.FindName("AgentSwarmToggle");
            Check("swarm is hidden while Agent Teams is off", swarm.Visibility == Visibility.Collapsed);
            ToggleSpeed(robot); Settle();
            Check("enabling Agent Teams reveals the swarm button", chat.AgentTeamMode && swarm.Visibility == Visibility.Visible);
            Check("the new button has an accessible name and a vector glyph", AutomationProperties.GetName(swarm) == "Agent team swarm" && swarm.Content is AgentSwarmGlyph);
            ToggleSpeed(swarm); Settle();
            Check("the swarm button toggles the real team setting", chat.AgentTeamSwarmMode && swarm.IsChecked == true);
            CaptureShell(shell, 1300, 820, "swarm-main-dark.png");
            Check("the triangle fits within its button", swarm.ActualWidth >= 24 && swarm.ActualHeight >= 24 && swarm.ActualWidth <= 40);
            ToggleSpeed(robot); Settle();
            Check("turning Agent Teams off hides the swarm button immediately", !chat.AgentTeamMode && swarm.Visibility == Visibility.Collapsed);
            ToggleSpeed(robot); Settle();
            Check("reenabling teams retains the swarm choice", swarm.Visibility == Visibility.Visible && swarm.IsChecked == true);

            var pane = (FrameworkElement)((DataTemplate)shell.FindResource("BridgeComposerTemplate")).LoadContent();
            pane.DataContext = chat;
            Capture(pane, 760, 220, "swarm-pane-dark.png");
            var paneSwarm = Descendants<ToggleButton>(pane).Single(b => b.Name == "PaneAgentSwarmToggle");
            Check("the Bridge composer exposes the same swarm control", paneSwarm.Visibility == Visibility.Visible && paneSwarm.IsChecked == true && paneSwarm.Content is AgentSwarmGlyph);
            ToggleSpeed(paneSwarm); Settle();
            Check("the Bridge composer writes through to the shared team setting", !chat.AgentTeamSwarmMode && swarm.IsChecked == false);
            vm.SetAgentTeamMode(chat, false); Settle();
            Check("the Bridge composer also hides swarm when teams are off", paneSwarm.Visibility == Visibility.Collapsed);
            vm.SetAgentTeamMode(chat, true); vm.SetAgentTeamSwarmMode(chat, true);
            Application.Current.Resources.MergedDictionaries.Clear();
            Application.Current.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(new Uri("/VibeCode;component/Themes/Dark.xaml", UriKind.Relative)));
            Application.Current.Resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(new Uri("/VibeCode;component/Themes/Cli.xaml", UriKind.Relative)));
            CaptureShell(shell, 1000, 850, "swarm-main-cli-compact.png");
            Capture(pane, 420, 240, "swarm-pane-cli-compact.png");
            Check("the swarm toggle remains operable in the compact layout", swarm.IsEnabled && paneSwarm.IsEnabled);
            vm.SetAgentTeamSwarmMode(chat, false);
            Property(chat, "IsBridgeManager", true); Settle();
            vm.SetAgentTeamSwarmMode(chat, true);
            Check("Advanced Bridge roles cannot enable or show the swarm toggle", !chat.AgentTeamSwarmMode && swarm.Visibility == Visibility.Collapsed);
            Property(chat, "IsBridgeManager", false); Settle();

            var settings = new SettingsWindow();
            try
            {
                // Offscreen rendering never raises a Window's normal Loaded lifecycle automatically.
                settings.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));
                settings.SelectCategory("Bridge & agents");
                var picker = (ComboBox)settings.FindName("AgentSwarmCountPicker");
                ToggleSpeed((ToggleButton)settings.FindName("AgentSwarmToggle")); Settle();
                Check("Bridge settings offer every supported swarm count", picker.Items.Cast<int>().SequenceEqual(Enumerable.Range(2, 19)) && (int)picker.SelectedItem == 3);
                picker.SelectedItem = 5;
                Check("choosing the count saves it immediately", AppSettings.Current.AgentTeamSwarmCount == 5);
                CaptureShell(settings, 1060, 760, "swarm-count-settings.png");
                picker.SelectedItem = 3;
                ToggleSpeed((ToggleButton)settings.FindName("AgentSwarmToggle")); Settle();
            }
            finally { settings.Close(); }
        }
        finally { shell.Close(); chat.Close(); }
    }
}
