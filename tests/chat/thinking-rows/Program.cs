using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VibeCode;
using VibeCode.Services;
using VibeCode.UI;

/// <summary>
/// Back-to-back thinking blocks show as ONE "Thought process" row. Feeds the real ingest code the event shapes Claude
/// Code emits - streamed live, and replayed from a saved transcript - offline, then renders a transcript to look at.
/// </summary>
internal static class Program
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly List<ChatViewModel> Chats = [];
    private static readonly string Pictures = Path.Combine(Path.GetTempPath(), "vibecode-thinking-rows");
    private static int _checks, _ids;
    private static string _root = "";

    [STAThread]
    private static int Main()
    {
        _root = Path.Combine(Path.GetTempPath(), "vibecode-thinking-row-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        Directory.CreateDirectory(Pictures);
        Environment.SetEnvironmentVariable("VIBECODE_DATA_DIR", Path.Combine(_root, "settings"));
        Environment.SetEnvironmentVariable("VIBECODE_HIDDEN", "1");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(app.Dispatcher));
        AppSettings.Current.AgentMemoryEnabled = false;
        AppSettings.Current.CompactMode = true;
        AppSettings.Current.NotifyOnTurnEnd = AppSettings.Current.NotifyOnAwaitingInput = false;
        try
        {
            StreamedBlocksShareARow();
            OneFinalMessageForBothBlocks();
            ReplayedHistorySharesARow();
            VisibleRowsKeepThoughtsApart();
            HiddenToolCallsDoNotSplitARow();
            TaskActionsKeepTheirOrder();
            RenderedTranscript();
            Console.WriteLine($"PASS: {_checks} thinking row checks. No live model calls.");
            Console.WriteLine("Rendered transcript: " + Pictures);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error is TargetInvocationException { InnerException: not null } wrapped
                ? wrapped.InnerException : error);
            return 1;
        }
        finally
        {
            foreach (var chat in Chats.Where(chat => chat.Status != "closed")) chat.Close();
            app.Shutdown();
            var tempRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (Path.GetFullPath(_root).StartsWith(tempRoot, StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(_root).StartsWith("vibecode-thinking-row-tests-", StringComparison.Ordinal))
                Directory.Delete(_root, recursive: true);
        }
    }

    /// <summary>Claude Code's live order: each block streams, then its finished copy arrives as its own message.</summary>
    private static void StreamedBlocksShareARow()
    {
        var chat = Chat("streamed");
        Ingest(chat, MessageStart("m1"));
        Ingest(chat, BlockStart(0, Thinking("")));
        Ingest(chat, ThinkingDelta(0, "Check the firewall first."));
        Ingest(chat, BlockStop(0));
        Ingest(chat, Assistant("m1", Thinking("Check the firewall first.")));
        Ingest(chat, BlockStart(1, Thinking("")));
        Ingest(chat, ThinkingDelta(1, "Then reload it"));
        var row = Rows<ThinkingItem>(chat).Single();
        Check("live: the second thinking block joins the first row instead of adding one", chat.Items.Count == 1);
        Check("live: the row shows both blocks while the second one streams",
            row.Text == "Check the firewall first.\n\nThen reload it" && row.Streaming && row.Header == "Thinking…");
        Ingest(chat, ThinkingDelta(1, " and test SSH."));
        Ingest(chat, BlockStop(1));
        Ingest(chat, Assistant("m1", Thinking("Then reload it and test SSH, carefully.")));
        Check("live: a block's finished text replaces that block alone",
            row.Text == "Check the firewall first.\n\nThen reload it and test SSH, carefully.");
        Check("live: the row settles as one Thought process", !row.Streaming && row.Header == "Thought process" && row.HasText);
        ToolCall(chat, "m1", 2, "Bash", new JsonObject { ["command"] = "sudo ufw reload" });
        var group = Rows<CompactToolGroupItem>(chat).Single();
        Check("live: the shell dropdown contains the original thinking row followed by the settled command",
            chat.Items.Count == 1 && group.Rows.SequenceEqual(new ItemVm[] { row, group.Tools.Single() })
            && group.Tools[0].Result == "ok");
    }

    /// <summary>Some adapters send one finished message for the whole reply, after every block has streamed.</summary>
    private static void OneFinalMessageForBothBlocks()
    {
        var chat = Chat("one-final-message");
        Ingest(chat, MessageStart("m2"));
        Ingest(chat, BlockStart(0, Thinking("")));
        Ingest(chat, ThinkingDelta(0, "First"));
        Ingest(chat, BlockStop(0));
        Ingest(chat, BlockStart(1, Thinking("")));
        Ingest(chat, ThinkingDelta(1, "Second"));
        Ingest(chat, BlockStop(1));
        Ingest(chat, Assistant("m2", Thinking("First, finished."), Thinking("Second, finished.")));
        var row = Rows<ThinkingItem>(chat).Single();
        Check("one message for both: each finished block lands in its own place",
            row.Text == "First, finished.\n\nSecond, finished." && !row.Streaming);
    }

    /// <summary>Reopening a chat replays its saved transcript, one block per entry and nothing streamed.</summary>
    private static void ReplayedHistorySharesARow()
    {
        var chat = Chat("history");
        Replay(chat, "assistant", Message("m3", Thinking("Old first thought.")));
        Replay(chat, "assistant", Message("m3", Thinking("Old second thought.")));
        var id = "tool-" + ++_ids;
        Replay(chat, "assistant", Message("m3", ToolUse(id, "Bash", new JsonObject { ["command"] = "ls" })));
        Replay(chat, "user", ToolResult(id));
        Replay(chat, "assistant", Message("m4", Thinking("Old third thought.")));
        var second = "tool-" + ++_ids;
        Replay(chat, "assistant", Message("m4", ToolUse(second, "Bash", new JsonObject { ["command"] = "pwd" })));
        Replay(chat, "user", ToolResult(second, failed: true));
        Replay(chat, "assistant", Message("m4", Thinking("Ready to reply."), Text("Done.")));
        var group = Rows<CompactToolGroupItem>(chat).Single();
        Check("history: alternating thoughts and commands reopen in order inside one shell dropdown",
            group.Rows.ToList() is [ThinkingItem { Text: "Old first thought.\n\nOld second thought." },
                ToolItem { Result: "ok" }, ThinkingItem { Text: "Old third thought." }, ToolItem { IsError: true }]
            && group.CountText == "2 commands" && group.SuccessCount == 1 && group.FailureCount == 1);
        Check("history: thoughts before an answer stay beside the answer",
            chat.Items.ToList() is [CompactToolGroupItem, ThinkingItem { Text: "Ready to reply." }, TextItem { Text: "Done." }]);

        var mirror = typeof(PhoneBridgeMirror).GetMethod("SerializeItems", BindingFlags.Static | BindingFlags.NonPublic)!;
        var phoneRows = ((List<string>)mirror.Invoke(null, [chat])!).Select(json => JsonNode.Parse(json)!).ToList();
        Check("the phone still receives each individual row in its original order",
            phoneRows.Select(r => (string?)r["k"]).SequenceEqual(["thinking", "tool", "thinking", "tool", "thinking", "assistant"])
            && phoneRows.Zip(phoneRows.Skip(1)).All(pair => (long)pair.First["seq"]! < (long)pair.Second["seq"]!));
    }

    private static void VisibleRowsKeepThoughtsApart()
    {
        var chat = Chat("apart");
        Replay(chat, "assistant", Message("m5", Thinking("Before the answer.")));
        Replay(chat, "assistant", Message("m5", Text("Here is what I found.")));
        Replay(chat, "assistant", Message("m5", Thinking("After the answer.")));
        Check("text between thoughts keeps them in separate rows", Rows<ThinkingItem>(chat).Count == 2);
        chat.Items.Add(new UserItem { Text = "Next question", Owner = chat });
        Replay(chat, "assistant", Message("m6", Thinking("A new turn's thought.")));
        var thoughts = Rows<ThinkingItem>(chat);
        Check("a new prompt starts a new row", thoughts.Count == 3 && thoughts[2].Text == "A new turn's thought."
            && thoughts[1].Text == "After the answer.");
    }

    /// <summary>Task status updates are folded into the Todos panel and never shown, so the thoughts on either side
    /// of one sit next to each other on screen.</summary>
    private static void HiddenToolCallsDoNotSplitARow()
    {
        var chat = Chat("hidden-tool");
        StreamThinking(chat, "m7", 0, "Mark the task done.");
        ToolCall(chat, "m7", 1, "TaskUpdate", new JsonObject { ["taskId"] = "1", ["status"] = "completed" });
        StreamThinking(chat, "m8", 0, "Now deploy.");
        var row = Rows<ThinkingItem>(chat).Single();
        Check("a hidden task update between thoughts leaves one row",
            row.Text == "Mark the task done.\n\nNow deploy." && chat.Items.Count == 1);
    }

    private static void TaskActionsKeepTheirOrder()
    {
        var chat = Chat("task-actions");
        var bridge = typeof(ChatViewModel).Assembly.GetType("VibeCode.Services.BridgeMcpConnection")!;
        var server = (string)bridge.GetProperty("RuntimeName", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var wrapped = new JsonObject { ["tool_name"] = server + "__bridge_file_edits",
            ["tool_input"] = new JsonObject { ["path"] = "first.cs" } };
        var checkpoint = "mcp__" + server + "__chat_checkpoint";
        ToolCall(chat, "task", 0, checkpoint, new JsonObject { ["objective"] = "Check the build" });
        var first = Rows<CompactToolGroupItem>(chat).Single();
        Check("a lone checkpoint keeps its ordinary tool card", !first.UseCompactDisplay);
        Ingest(chat, BlockStart(1, ToolUse("late", "use_tool", new JsonObject())));
        StreamThinking(chat, "next", 0, "Check the other file.");
        ToolCall(chat, "next", 1, "mcp_" + server + "_bridge_file_edits", new JsonObject { ["path"] = "second.cs" });
        Ingest(chat, Assistant("task", ToolUse("late", "use_tool", wrapped)));
        Ingest(chat, ToolResult("late", failed: true));
        Check("mixed provider names and a late wrapper become one task dropdown in call order",
            chat.Items.Count == 1 && first.UseCompactDisplay && first.Name == "Task activity" && first.CountText == "3 actions"
            && first.Rows.ToList() is [ToolItem { DisplayName: "Save task checkpoint" },
                ToolItem { DisplayName: "Check file edit history", HeaderSummary: "first.cs", IsError: true }, ThinkingItem,
                ToolItem { DisplayName: "Check file edit history", HeaderSummary: "second.cs" }]);
        ToolCall(chat, "next", 2, "mcp__another_server__chat_checkpoint", new JsonObject());
        ToolCall(chat, "next", 3, checkpoint, new JsonObject());
        Check("a tool of the same name on another server breaks the run",
            chat.Items.ToList() is [CompactToolGroupItem, CompactToolGroupItem { Kind: CompactToolGroupItem.WebKind },
                CompactToolGroupItem { Kind: CompactToolGroupItem.TaskKind, UseCompactDisplay: false }]);
        chat.Items.Add(new UserItem { Text = "Next turn", Owner = chat });
        ToolCall(chat, "next-turn", 0, checkpoint, new JsonObject());
        Check("a user prompt starts a fresh group", Rows<CompactToolGroupItem>(chat).Count(group => group.Kind == CompactToolGroupItem.TaskKind) == 3);
    }

    private static void RenderedTranscript()
    {
        var resources = Application.Current.Resources;
        resources.MergedDictionaries.Add((ResourceDictionary)Application.LoadComponent(
            new Uri("/VibeCode;component/Themes/Dark.xaml", UriKind.Relative)));
        resources["BoolVis"] = new BooleanToVisibilityConverter();
        resources["ShowIf"] = new NonEmptyToVisibilityConverter();
        var vm = new MainViewModel();
        var chat = Chat("rendered");
        vm.Chats.Add(chat);
        chat.Items.Add(new UserItem { Text = "Check the build and save a task checkpoint.", Owner = chat });
        string[] commands = ["git status --short", "dotnet build", "dotnet test", "git diff --check"];
        string[] notes = ["Check the working tree.", "Build the project.", "Run the tests.", "Check the diff."];
        for (var i = 0; i < commands.Length; i++)
        {
            StreamThinking(chat, "shell" + i, 0, notes[i]);
            ToolCall(chat, "shell" + i, 1, "Bash", new JsonObject { ["command"] = commands[i] });
        }
        ToolCall(chat, "actions", 0, "chat_checkpoint", new JsonObject { ["objective"] = "Verify the desktop build" });
        ToolCall(chat, "actions", 1, "bridge_file_edits", new JsonObject { ["path"] = "UI/ChatViewModel.cs" });
        ToolCall(chat, "actions", 2, "bridge_file_edits", new JsonObject { ["path"] = "UI/Items.cs" });
        StreamText(chat, "actions", 3, "The build and tests passed.");
        Property(vm, "ActiveChat", chat);
        var shell = (MainWindow)typeof(MainWindow).GetConstructors(Hidden)
            .Single(ctor => ctor.GetParameters().Length == 3).Invoke([vm, null, true]);
        shell.Width = 1400;
        shell.Height = 900;
        // Deferred tool bodies instantiate only under a visible ancestor. Keep the fixture offscreen.
        shell.WindowStartupLocation = WindowStartupLocation.Manual;
        shell.Left = shell.Top = -32000;
        shell.ShowInTaskbar = shell.ShowActivated = false;
        shell.Show();
        Layout(shell);

        var list = (ListBox)shell.FindName("MsgList");
        var bash = Rows<CompactToolGroupItem>(chat).Single(g => g.Kind == CompactToolGroupItem.BashKind);
        var task = Rows<CompactToolGroupItem>(chat).Single(g => g.Kind == CompactToolGroupItem.TaskKind);
        var labels = Descendants<TextBlock>(list).Select(label => label.Text).ToList();
        Check("rendered: both screenshot sequences collapse to two headers with the right counts",
            chat.Items.Count == 4 && labels.Contains("Bash") && labels.Contains("4 commands")
            && labels.Contains("Task activity") && labels.Contains("3 actions")
            && !Descendants<ToggleButton>(list).Any(t => t.Name is "thToggle" or "compactRowToggle"));
        Render(shell, Path.Combine(Pictures, "collapsed.png"));

        var bashToggle = Descendants<ToggleButton>(list).Single(t => ReferenceEquals(t.DataContext, bash));
        bashToggle.IsChecked = true;
        Layout(shell);
        var rows = Descendants<ToggleButton>(list).Where(t => t.Name is "thToggle" or "compactRowToggle").ToList();
        Check("rendered: opening Bash reveals each thought and command in order",
            bash.Expanded && rows.Count == 8 && rows.Select(t => t.DataContext).SequenceEqual(bash.Rows));
        rows[0].IsChecked = true;
        rows[1].IsChecked = true;
        Layout(shell);
        var bodies = Descendants<TextBox>(list).Select(box => box.Text).ToList();
        Check("rendered: individual thought, command and result details open",
            bodies.Contains(notes[0]) && bodies.Contains(commands[0]) && bodies.Contains("ok"));
        Render(shell, Path.Combine(Pictures, "expanded.png"));

        bashToggle.IsChecked = false;
        Descendants<ToggleButton>(list).Single(t => ReferenceEquals(t.DataContext, task)).IsChecked = true;
        Layout(shell);
        rows = Descendants<ToggleButton>(list).Where(t => t.Name == "compactRowToggle").ToList();
        Check("rendered: each task action has its own visible name and objective or path",
            rows.Select(t => t.DataContext).SequenceEqual(task.Tools) && rows.All(t =>
            {
                var tool = (ToolItem)t.DataContext;
                var text = Descendants<TextBlock>(t).Where(label => label.Visibility == Visibility.Visible).Select(label => label.Text).ToList();
                return text.Contains(tool.DisplayName) && text.Contains(tool.HeaderSummary);
            }));
        Render(shell, Path.Combine(Pictures, "task-activity.png"));
        rows[1].IsChecked = true;
        Layout(shell);
        var action = task.Tools[1];
        var actionDetails = Descendants<TextBox>(list).Where(box => box.IsVisible && ReferenceEquals(box.DataContext, action))
            .Select(box => box.Text).ToList();
        Check("rendered: a task action exposes its individual input and result", actionDetails.Contains(action.InputPretty)
            && actionDetails.Contains("ok"));

        chat.SetCompactMode(false);
        Layout(shell);
        var full = Descendants<ToggleButton>(list).Where(t => t.DataContext is ToolItem or ThinkingItem).Select(t => t.DataContext);
        Check("rendered: turning off compact mode restores all individual rows in order",
            full.SequenceEqual(bash.Rows.Concat(task.Rows)));

        chat.SetCompactMode(true);
        var passage = string.Join("\n", Enumerable.Repeat("A line in the expanded thought.", 75));
        StreamThinking(chat, "reading", 0, passage);
        var reading = Rows<ThinkingItem>(chat).Single();
        CheckWhileReading(reading, reading, () => ToolCall(chat, "reading", 1, "Bash", new JsonObject { ["command"] = "git status" }),
            "a command arriving under an open thought preserves its selection and screen position");

        StreamThinking(chat, "reading-task", 0, passage);
        var taskThought = Rows<ThinkingItem>(chat).Last();
        ToolCall(chat, "reading-task", 1, "chat_checkpoint", new JsonObject { ["objective"] = "Verify scrolling" });
        var firstTask = Rows<CompactToolGroupItem>(chat).Last();
        CheckWhileReading(taskThought, firstTask, () => ToolCall(chat, "reading-task", 2, "bridge_file_edits", new JsonObject { ["path"] = "UI.cs" }),
            "a second task action keeps the first action's open thought in place");

        void CheckWhileReading(ThinkingItem thought, ItemVm row, Action append, string description)
        {
            list.ScrollIntoView(row);
            Layout(shell);
            var toggle = Descendants<ToggleButton>(list).Single(t => ReferenceEquals(t.DataContext, thought));
            toggle.IsChecked = true;
            Layout(shell);
            var reader = Descendants<StreamingTextBox>(list).Single(t => ReferenceEquals(t.DataContext, thought));
            reader.Select(reader.Text.Length - 24, 12);
            Layout(shell);
            var selected = reader.SelectedText;
            double LineY() => reader.TranslatePoint(reader.GetRectFromCharacterIndex(reader.SelectionStart).TopLeft, list).Y;
            var y = LineY();
            append();
            Layout(shell);
            Check(description, reader.IsVisible && ReferenceEquals(reader.DataContext, thought)
                && reader.SelectedText == selected && Math.Abs(LineY() - y) < 1);
            toggle.IsChecked = false;
        }
    }

    // ---------- Claude Code stream-json shapes ----------

    private static void StreamThinking(ChatViewModel chat, string message, int index, string text)
    {
        if (index == 0) Ingest(chat, MessageStart(message));
        Ingest(chat, BlockStart(index, Thinking("")));
        Ingest(chat, ThinkingDelta(index, text));
        Ingest(chat, BlockStop(index));
        Ingest(chat, Assistant(message, Thinking(text)));
    }

    private static void StreamText(ChatViewModel chat, string message, int index, string text)
    {
        Ingest(chat, BlockStart(index, Text("")));
        Ingest(chat, Stream(new JsonObject
        {
            ["type"] = "content_block_delta",
            ["index"] = index,
            ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text },
        }));
        Ingest(chat, BlockStop(index));
        Ingest(chat, Assistant(message, Text(text)));
    }

    private static void ToolCall(ChatViewModel chat, string message, int index, string name, JsonObject input)
    {
        var id = "tool-" + ++_ids;
        Ingest(chat, BlockStart(index, ToolUse(id, name, new JsonObject())));
        Ingest(chat, BlockStop(index));
        Ingest(chat, Assistant(message, ToolUse(id, name, input)));
        Ingest(chat, ToolResult(id));
    }

    private static JsonObject Stream(JsonObject ev) => new() { ["type"] = "stream_event", ["event"] = ev };
    private static JsonObject MessageStart(string id) => Stream(new JsonObject
    {
        ["type"] = "message_start",
        ["message"] = new JsonObject { ["id"] = id, ["role"] = "assistant", ["content"] = new JsonArray() },
    });
    private static JsonObject BlockStart(int index, JsonObject block) =>
        Stream(new JsonObject { ["type"] = "content_block_start", ["index"] = index, ["content_block"] = block });
    private static JsonObject ThinkingDelta(int index, string text) => Stream(new JsonObject
    {
        ["type"] = "content_block_delta",
        ["index"] = index,
        ["delta"] = new JsonObject { ["type"] = "thinking_delta", ["thinking"] = text },
    });
    private static JsonObject BlockStop(int index) => Stream(new JsonObject { ["type"] = "content_block_stop", ["index"] = index });
    private static JsonObject Assistant(string id, params JsonObject[] blocks) =>
        new() { ["type"] = "assistant", ["message"] = Message(id, blocks) };
    private static JsonObject Message(string id, params JsonObject[] blocks) =>
        new() { ["id"] = id, ["role"] = "assistant", ["content"] = new JsonArray(blocks) };
    private static JsonObject Thinking(string text) => new() { ["type"] = "thinking", ["thinking"] = text, ["signature"] = "sig" };
    private static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };
    private static JsonObject ToolUse(string id, string name, JsonObject input) =>
        new() { ["type"] = "tool_use", ["id"] = id, ["name"] = name, ["input"] = input };
    private static JsonObject ToolResult(string id, bool failed = false) => new()
    {
        ["type"] = "user",
        ["message"] = new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray(new JsonObject { ["type"] = "tool_result", ["tool_use_id"] = id,
                ["content"] = failed ? "failed" : "ok", ["is_error"] = failed }),
        },
    };

    private static void Ingest(ChatViewModel chat, JsonObject node) => Call(chat, "IngestSdk", node);

    /// <summary>The history path: what reopening a chat runs for each saved transcript entry.</summary>
    private static void Replay(ChatViewModel chat, string type, JsonObject node)
    {
        var message = node["type"]?.GetValue<string>() == "user" ? node["message"]! : node;
        Call(chat, "IngestMessagePayload", type, message, null, false, null);
    }

    // ---------- fixture ----------

    private static ChatViewModel Chat(string name)
    {
        var cwd = Path.Combine(_root, name);
        Directory.CreateDirectory(cwd);
        var chat = new ChatViewModel(cwd, title: name, provider: "claude", accountId: "offline-thinking-test");
        Chats.Add(chat);
        return chat;
    }

    private static List<T> Rows<T>(ChatViewModel chat) => chat.Items.OfType<T>().ToList();

    private static void Layout(MainWindow shell)
    {
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        var content = (FrameworkElement)shell.Content;
        content.Measure(new Size(1400, 900));
        content.Arrange(new Rect(0, 0, 1400, 900));
        content.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void Render(MainWindow shell, string path)
    {
        Layout(shell);
        var bitmap = new RenderTargetBitmap(1400, 900, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render((Visual)shell.Content);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private static void Property(object target, string name, object? value) => target.GetType().GetProperty(name, Hidden)!.SetValue(target, value);
    private static object? Call(object target, string name, params object?[] args) => target.GetType().GetMethods(Hidden)
        .Single(method => method.Name == name && method.GetParameters().Length == args.Length).Invoke(target, args);

    private static void Check(string text, bool condition)
    {
        if (!condition) throw new Exception("FAIL: " + text);
        _checks++;
        Console.WriteLine("PASS: " + text);
    }
}
