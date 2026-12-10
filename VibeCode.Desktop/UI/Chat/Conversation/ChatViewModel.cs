using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Data;
using System.Windows.Threading;
using VibeCode.Protocol;
using VibeCode.Services;

namespace VibeCode.UI;

public sealed class FileArtifact : Observable
{
    public required string Path { get; init; }
    private int _writes;
    public int Writes { get => _writes; set => Set(ref _writes, value); }
    public string FileName => System.IO.Path.GetFileName(Path);
    public bool IsHtml => Path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || Path.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
}

public sealed class ModelChoice
{
    /// <summary>The CLI provider that supplied this model. Used only to keep cross-provider picker previews safe.</summary>
    public string Provider { get; init; } = "";
    public required string Value { get; init; }
    public required string Display { get; init; }
    public string? Description { get; init; }
    // Per-model reasoning metadata straight from the CLI initialize response.
    public string? ResolvedModel { get; init; }
    public IReadOnlyList<string> EffortLevels { get; init; } = Array.Empty<string>();
    public bool SupportsEffort { get; init; }
    public bool SupportsAutoMode { get; init; }
    public bool SupportsFastMode { get; init; }
    public bool SupportsUltrafastMode { get; init; }

    /// <summary>Compact model name for the composer pill. Descriptions stay secondary text in the model picker.</summary>
    public string ShortName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Description))
            {
                // Some catalogs prefix a tagline with the product name ("Name · ..."). Keep that
                // compatibility, but never promote a plain description sentence into the model title.
                var i = Description.IndexOf('·');   // middle dot
                if (i > 0)
                {
                    var name = Description[..i].Trim();
                    if (name.Length > 0) return name;
                }
            }
            return Display;
        }
    }

    public override string ToString() => Display;
}

/// <summary>One reasoning-effort option in the composer picker. Value null = Auto (CLI default).</summary>
public sealed class EffortChoice : Observable
{
    private bool _isSelected;
    public string? Value { get; init; }          // null = auto | low | medium | high | xhigh | max | ultra
    public required string Label { get; init; }
    public string? Description { get; init; }
    public int Rank { get; init; }               // 0 auto .. N, where N is this model's number of effort tiers
    public int MeterSteps { get; init; }
    public string Filled => new('●', Rank);        // ● filled dots
    public string Empty => new('○', Math.Max(0, MeterSteps - Rank)); // ○ empty dots
    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }
}

public sealed class CommandChoice
{
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? ArgumentHint { get; init; }
    /// <summary>What the composer's menu writes before the name (see <see cref="TeammateChoice"/>, which has none).</summary>
    public string Prefix => "/";
}

public sealed partial class ChatViewModel : Observable
{
    private readonly Dispatcher _ui;
    private ICodingSession? _session;
    private readonly Dictionary<string, ToolItem> _toolById = new();
    private readonly Dictionary<string, List<ItemVm?>> _streams = new(); // parentKey -> index-mapped streamed items
    // Claude emits one usage snapshot per streamed model message. Keep them keyed by message id so
    // message_start, message_delta, and the final assistant envelope update the same entry instead of
    // double-counting it. Codex bypasses these maps and sends a turn-wide usage_update snapshot.
    private readonly Dictionary<string, LiveUsage> _liveUsageByMessage = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _liveMessageByStream = new(StringComparer.Ordinal);
    // Characters of text/thinking streamed for each message so far, which is the ONLY signal that moves while a
    // message is being generated - see EstimateLiveOutput.
    private readonly Dictionary<string, double> _liveOutputCharsByMessage = new(StringComparer.Ordinal);
    private long _lastLiveEstimateAt;
    /// <summary>Keeps this chat's in-flight turn on the telemetry wall while nothing else is moving - a long tool
    /// call generates no stream events at all, and the wall drops a row it has not heard from.</summary>
    private DispatcherTimer? _livePulse;
    private int _anonymousLiveMessageId;
    private readonly Dictionary<string, PermItem> _pendingPerms = new();
    private bool _autoApprovalIntegrityWarningShown;
    private bool _interruptRequested;
    private readonly Queue<QueuedItem> _sendQueue = new();   // messages typed while a turn is running; auto-sent when it ends
    private bool _sendAllQueuedNowRequested;
    private sealed record ExtendedQueueDispatch(IReadOnlyList<QueuedItem> Items, UserItem UserItem);
    private ExtendedQueueDispatch? _activeExtendedDispatch;
    private bool _extendedQueueEnabled;
    private int _extendedQueueChunkSize = 1;
    private string? _extendedQueuePauseReason;
    private DateTimeOffset _extendedQueueNextUsageCheck;
    private readonly PromptHistory _promptHistory = new();
    private TurnRollbackCheckpoint? _activeRollback;
    private UserItem? _undoRequestInFlight;
    private bool ModelRestartHoldsDispatch => RewindHoldsDispatch;
    private bool RewindHoldsDispatch => _undoRequestInFlight is not null;
    private string? _lastLocalUserText;
    private DateTime _lastLocalUserAt;
    private readonly string _memorySessionId = AgentMemoryService.NewSessionId();
    private string? _activeMemoryTurnId;
    private string? _activeMemoryPrompt;
    private bool _activeMemoryAutomated;
    private int _startVersion;
    private bool _transcriptLoaded;
    private const int TranscriptReplayBatchSize = 24;

    public string Cwd { get; }
    /// <summary>The folder line under the chat title. A "No directory" chat runs in VibeCode's own scratch folder,
    /// whose AppData path means nothing to the user, so it says so instead of printing that path - except while
    /// the chat is still untitled, when its title already reads "No directory" and the line would only repeat it.</summary>
    public string CwdDisplay => !NoDirectoryWorkspace.IsNoDirectory(Cwd) ? Cwd
        : _title == NoDirectoryWorkspace.DisplayName ? "" : NoDirectoryWorkspace.DisplayName;
    /// <summary>Opaque per-run id this chat is addressed by over the phone bridge. Deliberately NOT the provider
    /// session id: that one is resumable and gets written into settings, and a handset should not be able to name
    /// anything that outlives the window it is looking at.</summary>
    public string BridgeId { get; } = Guid.NewGuid().ToString("n")[..12];
    public string? ResumeSessionId { get; private set; }
    public bool ForkSession { get; private set; }
    public string Provider { get; }
    public bool IsCodex => Provider == "codex";
    public bool IsGemini => Provider == "gemini";
    public bool IsRemovedProvider => IsGemini;
    public UsageService ClaudeUsage => UsageService.ForAccount(AccountId);
    public bool IsClaude => Provider == "claude";
    public bool IsGlm => Provider == Protocol.GlmPreset.ProviderId;
    public string ProviderDisplay => Provider switch
    {
        "codex" => "OpenAI Codex",
        "gemini" => "Gemini",
        Protocol.GlmPreset.ProviderId => Protocol.GlmPreset.DisplayName,
        _ => "Claude Code",
    };
    public bool CanBridge => true;
    public static bool ForksSessions(string? provider) => ProviderModelCatalog.Normalize(provider) is "claude" or "codex" or "glm";
    public static bool CompactsSessions(string? provider) => ProviderModelCatalog.Normalize(provider) is "claude" or "codex";
    public bool CanFork => ForksSessions(Provider) && SessionId is not null;

    /// <summary>Subtext for the Fork row in a bridge pane's ⋮ menu. The row is always shown — disabled with the
    /// reason spelled out — because a collapsed row reads as "this build has no fork", which is what it was doing
    /// on every fresh bridge (no agent has a session id until it has taken a turn).</summary>
    public string ForkReason => CanFork
        ? "Copy this conversation into a separate chat"
        : IsGlm || IsGemini
            ? $"{AgentDisplay} sessions cannot be forked"
            : "Available once this agent has had a turn";
    public string AgentDisplay => Provider switch
    {
        "codex" => "Codex",
        "gemini" => "Gemini",
        Protocol.GlmPreset.ProviderId => Protocol.GlmPreset.DisplayName,
        _ => "Claude",
    };

    /// <summary>CLI-mode empty-chat ASCII banner for this chat's provider. Display-only (never an Items entry).</summary>
    public string CliWelcomeArt => ProviderAsciiArt.For(Provider);
    /// <summary>One-line tag under the CLI empty-chat banner.</summary>
    public string CliWelcomeTagline => ProviderAsciiArt.TaglineFor(Provider);
    /// <summary>True only while the app is in CLI mode — drives the empty-state ASCII overlay.</summary>
    public bool ShowCliWelcome => AppSettings.IsCliMode;
    /// <summary>Normal (non-CLI) empty-state branding: logo + "What are we building…".</summary>
    public bool ShowNormalEmpty => !AppSettings.IsCliMode;
    public string BridgeMenuDescription => "Pick any provider for agent 2 (uses your Settings limit)";
    public string RemoveBridgeAgentToolTip => $"Close this {AgentDisplay} bridge agent";
    public string ExpandBridgeAgentToolTip => $"Expand this {AgentDisplay} agent (fill the bridge)";
    public string ExpandBridgeAgentAutomationName => $"Expand this {AgentDisplay} agent";
    public bool CanCompose => !IsGemini;
    public string ComposerPlaceholder => IsGemini ? "Saved chat — read-only" : $"Message {AgentDisplay}…";
    public string ArtifactsEmptyText => $"Files {AgentDisplay} creates or edits show up here.";
    public string TodosEmptyText => $"{AgentDisplay}'s task list appears here once it starts planning.";
    public bool NeedsCliInstall => CliInstallationService.Supports(Provider) && !CliInstallationService.IsReady(Provider);
    public string SignInButtonText => NeedsCliInstall ? $"Install {CliInstallationService.DisplayName(Provider)} CLI" : Provider switch
    {
        "codex" => "Sign in to Codex",
        _ => "Sign in to Claude",
    };
    public string AuthMessage => NeedsCliInstall ? "Set up the official CLI here, then sign in to start chatting." : Provider switch
    {
        "codex" => "OpenAI Codex isn't signed in on this machine. Sign in once and every Codex chat works.",
        _ => "Claude Code isn't signed in on this machine. Sign in once and every chat works.",
    };

    // ---- Bridge (multiple coding-agent providers/threads on one project) ----
    /// <summary>Extra system-prompt text applied at Start (Bridge peer-awareness).</summary>
    public string? AppendSystemPrompt { get; set; }
    /// <summary>A one-time note prepended to the next user message (tells an already-running chat about new peers).</summary>
    public string? Prelude { get; set; }
    private string _bridgeLabel = "";
    public string BridgeLabel
    {
        get => _bridgeLabel;
        set
        {
            if (!Set(ref _bridgeLabel, value)) return;
            RaiseChatMetadata();
            Raise(nameof(BridgeTerminalIdentity));
            Raise(nameof(BridgeTerminalLabel));
            Raise(nameof(AgentTeamRole));
            RefreshModelPicker();
            RaiseSubagentProperties();
        }
    }   // e.g. "Claude 1" / "Codex 1"
    public bool IsBridgeAgent => !string.IsNullOrWhiteSpace(_bridgeLabel);
    private bool _isBridgeHost;
    /// <summary>True while this chat is agent 1 of a live bridge (even one running hidden in the background),
    /// so the sidebar can show a "bridge running - click to return" cue.</summary>
    public bool IsBridgeHost
    {
        get => _isBridgeHost;
        set { if (Set(ref _isBridgeHost, value)) RaiseChatMetadata(); }
    }
    private bool _isAdvancedBridgeHost;
    /// <summary>The bridge this chat hosts is an Advanced Bridge (orchestrators with worker groups), so the sidebar
    /// cue can tell it apart from a regular bridge. Refreshed whenever the bridge is snapshotted.</summary>
    public bool IsAdvancedBridgeHost { get => _isAdvancedBridgeHost; set => Set(ref _isAdvancedBridgeHost, value); }
    private bool _isBridgeManager;
    /// <summary>True for an Advanced Bridge orchestrator. Its workers receive durable assignments through bridge_dispatch_task.</summary>
    public bool IsBridgeManager
    {
        get => _isBridgeManager;
        set { if (Set(ref _isBridgeManager, value)) { Raise(nameof(ShowManagerCrown)); Raise(nameof(ShowAgentTeamToggle)); Raise(nameof(ShowAgentSwarmToggle)); } }
    }
    public bool ShowManagerCrown => IsBridgeManager;

    private string _supervisionStatus = "";
    /// <summary>A short, human-readable supervision state for this pane's header ("working 4m", "nudged — waiting",
    /// "restarting", "done"). Empty when nothing is supervising this pane.</summary>
    public string SupervisionStatus
    {
        get => _supervisionStatus;
        set
        {
            if (!Set(ref _supervisionStatus, value)) return;
            Raise(nameof(HasSupervisionStatus));
            Raise(nameof(ShowSupervisionStatus));
        }
    }
    public bool HasSupervisionStatus => !string.IsNullOrEmpty(_supervisionStatus);

    public bool ShowSupervisionStatus => HasSupervisionStatus;

    public bool ShowWorkingText => IsWorking || HasWorkingSubagents || WaitingForBridgeRetry;
    public bool HasWorkingSubagents => _status != "closed" && ActiveSubagentCount > 0;

    private bool _supervisionAlert;
    /// <summary>True while this pane is mid-escalation (nudged, restarting, taken over), so the header can call it out
    /// instead of leaving a stalled agent looking identical to a busy one.</summary>
    public bool SupervisionAlert
    {
        get => _supervisionAlert;
        set
        {
            if (!Set(ref _supervisionAlert, value)) return;
            Raise(nameof(ShowSupervisionStatus));
        }
    }

    /// <summary>The assistant prose of the most recent turn (every text block after the last user message),
    /// concatenated in order. Advanced Bridge relays a worker's tail to its orchestrator as a report;
    /// tool output and thinking are deliberately excluded.</summary>
    internal string LastTurnReplyText()
    {
        var parts = new List<string>();
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i] is UserItem) break;
            if (Items[i] is TextItem { HasText: true } t) parts.Add(t.Text);
        }
        parts.Reverse();
        return string.Join("\n\n", parts).Trim();
    }

    private AgentMemoryChatContext MemoryContext() => new(
        _memorySessionId, Cwd, Provider, _model, _title, ExcludeFromMemory,
        AccessAllowed: () => SecondBrainActive, AccessCancellation: _memoryChatLifetime.Token);

    private static string MemoryPrompt(string text, IReadOnlyList<Attachment>? attachments)
    {
        if (attachments is not { Count: > 0 }) return text;
        var names = string.Join(", ", attachments.Select(attachment => attachment.FileName));
        return string.IsNullOrWhiteSpace(text) ? $"[Attached files: {names}]" : $"{text}\n\n[Attached files: {names}]";
    }
    private bool _bridgeHasWorkingPane;
    /// <summary>Aggregate live-bridge activity copied onto the host for its sidebar status dot.</summary>
    internal bool BridgeHasWorkingPane
    {
        get => _bridgeHasWorkingPane;
        set { if (Set(ref _bridgeHasWorkingPane, value)) Raise(nameof(ChatListIsWorking)); }
    }
    /// <summary>The sidebar row pulses for this chat itself or for any agent in the bridge it hosts.</summary>
    public bool ChatListIsWorking => ShowWorkingText || BridgeHasWorkingPane;
    private string _draft = "";
    public string Draft
    {
        get => _draft;
        set
        {
            if (!Set(ref _draft, value)) return;
            if (_agentTeamMode) Raise(nameof(ShowsStopButton));
            if (string.IsNullOrWhiteSpace(value)) MaybeScheduleGoalCheck();
            else CancelGoalCheck();
        }
    }
    public bool TryNavigatePromptHistory(int direction, string currentText, out string text) =>
        _promptHistory.TryNavigate(direction, currentText, out text);
    public bool IsBrowsingPromptHistory(string currentText) => _promptHistory.IsBrowsing(currentText);
    public void ResetPromptHistoryNavigation() => _promptHistory.ResetNavigation();
    private bool _bridgeExpanded;
    /// <summary>True when this pane is expanded to fill the whole bridge. At most one at a time.</summary>
    public bool BridgeExpanded { get => _bridgeExpanded; set => Set(ref _bridgeExpanded, value); }
    private bool _bridgeVisible = true;
    /// <summary>False when a PEER pane is expanded, so this pane's container collapses (the UniformGrid then gives the
    /// expanded pane the whole area). Defaults true so a pane is visible unless something else is focused.</summary>
    public bool BridgeVisible
    {
        get => _bridgeVisible;
        set { if (Set(ref _bridgeVisible, value)) Raise(nameof(BridgePaneShown)); }
    }
    private bool _bridgeMinimized;
    /// <summary>User hid this bridge agent temporarily (still running). Independent of <see cref="BridgeVisible"/>
    /// expand-focus collapse. Restore chips in the bridge header unminimize without killing the agent.</summary>
    public bool BridgeMinimized
    {
        get => _bridgeMinimized;
        set { if (Set(ref _bridgeMinimized, value)) Raise(nameof(BridgePaneShown)); }
    }
    /// <summary>True when this pane should occupy a grid cell: not expand-collapsed, not user-minimized, and not an agent
    /// summoned into another pane's team (that pane's terminal shows it).</summary>
    public bool BridgePaneShown => BridgeSingleTerminal ? BridgeTerminalSelected : _bridgeVisible && !_bridgeMinimized && !IsTeamPaneMember;

    private bool _onSecondMonitor;
    /// <summary>True when this agent lives on the companion (second display) Bridge surface. Ownership is per-pane and
    /// STABLE: an agent added on a display stays on that display, and adding or removing peers never migrates it.
    /// Cleared whenever the split collapses, because every agent then returns to the single window.</summary>
    public bool OnSecondMonitor { get => _onSecondMonitor; set => Set(ref _onSecondMonitor, value); }

    public TranscriptItems Items { get; } = new();
    private bool _isLoadingHistory;
    public bool IsLoadingHistory
    {
        get => _isLoadingHistory;
        private set
        {
            if (!Set(ref _isLoadingHistory, value)) return;
            if (value) _historyReplayStart = Items.Count;
            Raise(nameof(DisplayedItems));
            ItemsChanged?.Invoke();
        }
    }
    // Keep history off the visual tree while it is replayed. Binding once at the end avoids
    // realizing and scrolling through every batch on the way to the newest message.
    public TranscriptItems? DisplayedItems => IsLoadingHistory ? null : Items;

    /// <summary>A live, filtered projection of <see cref="Items"/> holding only the user's own text prompts
    /// (excludes subagent echoes). Backs the "jump to your messages" header navigator (normal chat + bridge).
    /// Separate CollectionView from the transcript ListBox's default view, so filtering never hides rows.</summary>
    public ICollectionView UserMessages { get; }
    private readonly CollectionViewSource _userMessagesSource;

    public ObservableCollection<TodoEntry> Todos { get; } = new();
    /// <summary>Provider-native Claude/Codex child workers for the shared chat and Bridge roster.</summary>
    public ObservableCollection<SubagentItem> Subagents { get; } = new();

    /// <summary>
    /// What the roster actually lists: every child except the ones that were stopped without finishing
    /// (<see cref="SubagentItem.IsAbandoned"/>). A private view, not the collection itself, so nothing is ever
    /// removed — a row can come back the moment the provider reports it running again.
    /// </summary>
    public ICollectionView VisibleSubagents { get; }
    private readonly CollectionViewSource _subagentsSource;

    private SubagentItem? _selectedSubagent;
    /// <summary>The child whose live transcript is open in the shared normal-chat/Bridge inspector.</summary>
    public SubagentItem? SelectedSubagent
    {
        get => _selectedSubagent;
        private set
        {
            if (!Set(ref _selectedSubagent, value)) return;
            Raise(nameof(HasSelectedSubagent));
        }
    }
    public bool HasSelectedSubagent => SelectedSubagent is not null;
    public bool HasSubagents => ListedSubagentCount > 0;
    public int ActiveSubagentCount => Subagents.Count(a => a.IsActive);
    /// <summary>How many rows the roster shows — everything the chat spawned minus the ones a stopped turn killed.</summary>
    private int ListedSubagentCount => Subagents.Count(a => !a.IsAbandoned);
    /// <summary>The provider has native subagents of its own, which this chat shows as they work.</summary>
    public bool SupportsSubagents => IsClaude || IsCodex;
    public bool ShowSubagentsControl => SupportsSubagents || HasSubagents;

    public string SubagentsButtonToolTip => ActiveSubagentCount switch
    {
        > 1 => $"{ActiveSubagentCount} subagents working · open the roster",
        1 => "1 subagent working · open the roster",
        _ when ListedSubagentCount > 0 =>
            $"{ListedSubagentCount} finished subagent{(ListedSubagentCount == 1 ? "" : "s")} · open the roster",
        _ => "Subagents this chat has spawned — none yet",
    };
    public string SubagentEmptyText => $"Ask {AgentDisplay} to use subagents in your message. Their activity will appear here.";
    public string SubagentPanelTitle => ActiveSubagentCount > 0
        ? $"SUBAGENTS · {ActiveSubagentCount} ACTIVE"
        : ListedSubagentCount > 0 ? $"SUBAGENTS · {ListedSubagentCount} DONE" : "SUBAGENTS";
    public string SubagentButtonToolTip => ActiveSubagentCount switch
    {
        > 1 => $"{ActiveSubagentCount} subagents working · click for details",
        1 => "1 subagent working · click for details",
        _ when ListedSubagentCount == 0 => "View subagent activity",
        _ => $"{ListedSubagentCount} completed subagent{(ListedSubagentCount == 1 ? "" : "s")} · click for details",
    };

    public void OpenSubagent(SubagentItem subagent)
    {
        if (!Subagents.Contains(subagent)) return;
        SelectedSubagent = subagent;
        // A workflow agent's conversation lives on disk, not on the session stream — start pulling it in now that
        // something is actually looking at it.
        if (subagent.FromWorkflow) PumpWorkflowTranscripts();
    }

    public void CloseSubagentInspector() => SelectedSubagent = null;

    private void RaiseSubagentProperties()
    {
        Raise(nameof(IsBridgeAgent));
        Raise(nameof(ShowSubagentsControl));
        Raise(nameof(SubagentsButtonToolTip));
        Raise(nameof(SubagentEmptyText));
        Raise(nameof(SubagentPanelTitle));
        Raise(nameof(SubagentButtonToolTip));
    }

    /// <summary>Switch existing top-level and subagent activity groups without reloading or losing live tool state.</summary>
    public void SetCompactMode(bool enabled) => SetCompactMode(Items, enabled);

    private static void SetCompactMode(IEnumerable<ItemVm> items, bool enabled)
    {
        foreach (var item in items)
        {
            if (item is CompactToolGroupItem group)
            {
                group.CompactEnabled = enabled;
                foreach (var tool in group.Tools) SetCompactMode(tool.Children, enabled);
            }
            else if (item is ToolItem tool)
            {
                SetCompactMode(tool.Children, enabled);
            }
        }
    }

    // The current CLI has no TodoWrite; it manages its checklist with the Task* tool family (TaskCreate/TaskUpdate/…).
    // We rebuild the live checklist from those incremental calls. Tasks are numbered 1,2,3… in creation order (the id
    // TaskUpdate references), so a simple counter reproduces the CLI's ids on both live turns and transcript replay.
    private readonly Dictionary<string, TodoEntry> _tasksById = new();                   // CLI taskId -> entry
    private readonly Dictionary<string, string> _taskIdByTool = new();                   // tool_use id -> taskId (idempotency)
    private readonly Dictionary<string, (string Subject, string? ActiveForm)> _taskText = new();
    // Provisional ids whose TaskCreate result ARRIVED but named no id we could parse. Only these are candidates for
    // TaskUpdate's reconcile - a provisional still waiting for its result may yet adopt a different id, and stealing
    // it would attach one task's row to another task's updates.
    private readonly HashSet<string> _adoptFailed = new();
    private int _taskSeq;
    // A workspace-wide build/copy can report hundreds of thousands of paths. Keep the panel bounded and
    // index paths instead of rescanning the whole ObservableCollection for every filesystem notification.
    private const int MaxFileArtifacts = 1_000;
    private readonly Dictionary<string, FileArtifact> _filesByPath = new(StringComparer.OrdinalIgnoreCase);
    public ObservableCollection<FileArtifact> Files { get; } = new();
    public ObservableCollection<ModelChoice> Models { get; } = new();
    /// <summary>
    /// What the model popup displays: this chat's live catalog, or its provider's fallback before initialization.
    /// The account/provider selected for new chats never changes this menu.
    /// </summary>
    public ObservableCollection<ModelPickerChoice> PickerModels { get; } = new();
    // Provider command catalogs remain available to adapters.
    // The IDE composer exposes /goal plus native context compaction on supported providers.
    public ObservableCollection<CommandChoice> Commands { get; } = new()
    {
        new CommandChoice { Name = "goal", Description = "Keep working until done", ArgumentHint = "your goal | status | pause | resume | clear" },
    };
    /// <summary>Files/images staged in the composer, sent with the next message.</summary>
    public ObservableCollection<Attachment> Attachments { get; } = new();
    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>Raised when a turn finishes; the window flashes the taskbar if it isn't focused.</summary>
    public event Action? TurnCompleted;
    /// <summary>Raised when the provider needs the user (a permission/question/plan request arrived).</summary>
    public event Action? AttentionNeeded;
    /// <summary>Raised when the user sends (or queues) a message here; floats this chat to the top of the sidebar list.</summary>
    public event Action? MessageSent;

    private string _title = "";
    private bool _pinned;
    private string _status = "starting"; // starting | preparing | running | idle | error | closed
    private string _mode = "default";
    private string? _userMode;   // the mode the user explicitly picked - re-asserted across CLI re-inits
    private string? _model;   // provider-specific default, assigned in the constructor
    private string? _sessionId;
    private double _cost;
    private long _ctxUsed;
    private long _ctxWindow = 1_000_000;   // most models are 1M; refined per-model + from usage reports
    private double _thinkingTokens;
    private double _totalTokens;      // cumulative "all tokens used" this session (prompt + cache + output, summed each turn)
    private double _totalIn;           // cumulative input side (prompt + cache creation + cache read)
    private double _totalOut;          // cumulative output side (generated tokens)
    private double _estCost;           // running estimated equivalent-API cost (USD) from ModelPricing + per-turn usage
    private LiveUsage _liveTurnUsage;  // current, uncommitted turn; visible while the provider is still working
    private FileArtifact? _selectedFile;
    private string _previewText = "";
    private bool _authNeeded;
    private string? _retryNote;   // set while the CLI is retrying after an API error/overload

    private readonly record struct LiveUsage(double Input, double CacheWrite, double CacheRead, double Output)
    {
        public double TotalIn => Input + CacheWrite + CacheRead;
        public double Total => TotalIn + Output;
        public bool HasTokens => Total > 0;
    }

    // Titles come from the first user message, which is often multi-line. TextWrapping="NoWrap" does not
    // suppress explicit newlines, so an unsanitized title renders two lines and doubles the header/sidebar row.
    public string Title
    {
        get => _title;
        set { if (Set(ref _title, OneLine(value))) Raise(nameof(CwdDisplay)); }
    }

    /// <summary>Collapses every whitespace run (newlines included) to a single space.</summary>
    private static string OneLine(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length);
        var space = false;
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c)) { space = sb.Length > 0; continue; }
            if (space) { sb.Append(' '); space = false; }
            sb.Append(c);
        }
        return sb.ToString();
    }
    /// <summary>Pinned chats appear in the dedicated top sidebar section and show a pin marker.</summary>
    public bool Pinned { get => _pinned; set { if (Set(ref _pinned, value)) { Raise(nameof(PinLabel)); Raise(nameof(PinGlyph)); Raise(nameof(SidebarSection)); } } }
    public string PinLabel => _pinned ? "Unpin" : "Pin";
    public string PinGlyph => _pinned ? "" : "";   // UnPin : Pin (Segoe MDL2)
    public string SidebarSection => _pinned ? "PINNED CHATS" : "CHATS";

    /// <summary>
    /// Keep this chat out of the Second Brain entirely: nothing it does is recorded, and nothing is recalled into
    /// it. Both directions, because a chat deliberately held back from the brain should not be quoting it either.
    /// Bridge peers started from this chat inherit the setting, and its subagents already record through this
    /// chat's context, so muting here mutes the whole tree.
    /// </summary>
    public bool ExcludeFromMemory
    {
        get => _excludeFromMemory;
        set { if (Set(ref _excludeFromMemory, value)) RefreshSecondBrainState(); }
    }
    private bool _excludeFromMemory;

    /// <summary>
    /// Flip the Second Brain for this chat and say so in the transcript, because the switch has to be trusted to be
    /// worth having. Capture, recall and durable promotion read <see cref="ExcludeFromMemory"/> per turn, so both
    /// directions stop immediately. The private MCP endpoint also reads the live setting for every request,
    /// including tools the provider already approved before this chat was muted.
    /// </summary>
    public void SetSecondBrainEnabled(bool enabled)
    {
        if (_excludeFromMemory == !enabled) return;
        ExcludeFromMemory = !enabled;
        Items.Add(new BannerItem
        {
            Level = "info",
            Text = enabled
                ? (MemoryControlsAvailable
                    ? "Second Brain enabled for this chat - it records and recalls again from the next message."
                    : "This chat is allowed to use memory when the Second Brain extension is enabled in Settings > Extensions.")
                : "Second Brain disabled for this chat: automatic capture, recall, and memory tools are blocked.",
        });
        ItemsChanged?.Invoke();
    }

    // "Don't record" undersold it: the switch also stops recall, and a user who mutes a chat is usually trying to
    // stop the brain being read into it, not just written to. The row now names the whole thing it turns off.
    public string MemoryLabel => !MemoryControlsAvailable ? "Second Brain extension is disabled" : _excludeFromMemory
        ? "Enable Second Brain for this chat"
        : "Disable Second Brain for this chat";
    // Action, not state - the same way PinGlyph shows UnPin while a chat is pinned. A lock beside "Enable Second
    // Brain for this chat" read as the row being disabled rather than as what clicking it would do.
    public string MemoryGlyph => _excludeFromMemory ? "\uE753" : "\uE72E";   // cloud : lock (Segoe MDL2)
    public string Status
    {
        get => _status;
        set
        {
            var wasActive = _status is "running" or "preparing";
            if (!Set(ref _status, value)) return;
            TrackAgentActivity(wasActive);
            if (value == "running") BeginTokenUsageTiming();
            UpdateTokenRateTimer();
            TrackWorkingElapsed();
            SyncThinkingOrb();
            SyncLivePulse();
            Raise(nameof(IsWorking));
            Raise(nameof(HasTokenRates));
            Raise(nameof(ChatListIsWorking));
            Raise(nameof(CanInterrupt));
            Raise(nameof(ShowsStopButton));
            Raise(nameof(CanSteer));
            Raise(nameof(ShowWorkingText));
            Raise(nameof(CanSendQueuedNow));
            Raise(nameof(WorkingText));
            Raise(nameof(WorkingStatus));
            Raise(nameof(BridgeAvailabilityText));
            // A waiting card reads "Pending" while the agent starts and "Queued" once it is up and busy.
            foreach (var queued in _sendQueue) queued.RefreshQueueState();
            if (value == "idle" && HasPendingDispatch) Post(FlushQueue);
            if (value == "idle") MaybeScheduleGoalCheck();
            else CancelGoalCheck();

            if (value == "error") PauseGoal();
            if (value is "error" or "closed") IsPeerNotificationTurn = false;
        }
    }
    public string Mode { get => _mode; set { if (Set(ref _mode, value)) { Raise(nameof(ModeDisplay)); Raise(nameof(ModeIcon)); Raise(nameof(ModeToolTip)); } } }
    /// <summary>The composer shows the permission mode as its icon alone, so the name lives here, worded like its menu.</summary>
    public string ModeToolTip => "Permission mode · " + _mode switch
    {
        "acceptEdits" => "Accept edits",
        "plan" => "Plan mode",
        "bypassPermissions" => "Bypass permissions",
        "dontAsk" => "Don't ask",
        "auto" => "Auto",
        _ => "Ask before acting",
    };

    // ---- reasoning effort (per-model, from the CLI's supportedEffortLevels) ----
    private string? _effort;   // provider-specific default, assigned in the constructor
    private string? _appliedEffort = "\0";                          // sentinel: nothing pushed yet
    public string? Effort { get => _effort; set { if (Set(ref _effort, value)) { Raise(nameof(EffortDisplay)); Raise(nameof(EffortFilled)); Raise(nameof(EffortEmpty)); Raise(nameof(BridgeConfigurationDisplay)); } } }
    public string EffortDisplay => _effort is null ? "effort auto" : $"effort {_effort}";
    // dot-meter for the composer pill (matches the effort popup): filled dots = current level, empty = the rest
    private int EffortRankNow => _effort is null ? 0 : EffortOptions.FirstOrDefault(o =>
        string.Equals(o.Value, _effort, StringComparison.OrdinalIgnoreCase))?.Rank ?? 0;
    private int EffortMeterSteps => EffortOptions.Count == 0 ? 0 : EffortOptions.Max(o => o.MeterSteps);
    public string EffortFilled => new('●', EffortRankNow);
    public string EffortEmpty => new('○', Math.Max(0, EffortMeterSteps - EffortRankNow));
    /// <summary>Effort options for the currently selected model. Empty when the model has no effort control (e.g. Haiku).</summary>
    public ObservableCollection<EffortChoice> EffortOptions { get; } = new();
    public bool HasEffort => EffortOptions.Count > 0;

    // ---- fast mode (faster output; per the CLI's fastMode setting, on models that support it) ----
    /// <summary>
    /// Per chat, exactly like <see cref="Model"/> and <see cref="Effort"/>. It used to read straight through to one
    /// global setting, which made a four-agent Bridge unusable: turning fast mode off on one pane turned it off on
    /// all of them, because every pane was rendering the same shared bool. <see cref="AppSettings.FastMode"/> is now
    /// only the seed for the NEXT chat created (last toggle wins), never a live channel between open chats.
    /// </summary>
    private bool _fastMode = AppSettings.Current.FastMode;
    public bool FastMode
    {
        get => _fastMode;
        set
        {
            if (!Set(ref _fastMode, value)) return;
            if (value) UltrafastMode = false;
            Raise(nameof(CanToggleFastMode));
            Raise(nameof(FastModeHint));
            PushFastMode();
        }
    }
    /// <summary>The catalog entry for the model this chat will actually run. Tolerant of the 1M-context variant
    /// suffix: the CLI's init catalog reports resolvedModel as "claude-opus-5[1m]", but a running turn's
    /// system/init (and assistant messages) report the plain "claude-opus-5" - so an exact string compare never
    /// matches once a turn has run. We strip the "[…]" variant tag before comparing, and fall back to the "default"
    /// entry when nothing matches (mirrors ModelDisplay) so a fresh chat still resolves to the CLI's real default.</summary>
    internal ModelChoice? CurrentModel => MatchSelectedModel(Models) ?? Models.FirstOrDefault(m => m.Value == "default");

    private ModelChoice? MatchSelectedModel(IReadOnlyList<ModelChoice> catalog)
    {
        if (_model is null or "" or "default") return null;
        var id = StripVariant(_model);
        // The default policy row can resolve to this same ID without carrying the model's effort tiers.
        return catalog.FirstOrDefault(m => m.Value == _model)
            ?? catalog.FirstOrDefault(m => m.Value != "default" && m.ResolvedModel == _model)
            ?? catalog.FirstOrDefault(m => m.Value != "default" && (StripVariant(m.Value) == id || StripVariant(m.ResolvedModel) == id));
    }
    private static string StripVariant(string? s) => s is null ? "" : (s.IndexOf('[') is int i and >= 0 ? s[..i] : s);
    // An explicit model missing from the catalog must not inherit the default model's speed capabilities.
    private ModelChoice? CurrentSpeedModel => _model is null or "" or "default"
        ? Models.FirstOrDefault(model => model.Value == "default")
        : CurrentModel is { } selected && (selected.Value != "default"
            || StripVariant(selected.ResolvedModel) == StripVariant(_model)) ? selected : null;
    /// <summary>Whether the selected model advertises a Fast tier in this chat's capability catalog.</summary>
    public bool CanFastMode => (IsClaude || IsCodex) && CurrentSpeedModel?.SupportsFastMode == true;

    private bool _ultrafastMode = AppSettings.Current.CodexUltrafastMode;
    public bool UltrafastMode
    {
        get => IsCodex && _ultrafastMode;
        set
        {
            value &= IsCodex;
            if (!Set(ref _ultrafastMode, value)) return;
            if (value) FastMode = false;
            RaiseUltrafastProperties();
            PushFastMode();
        }
    }
    // Model names and a generic Pro label do not prove this account has the paid tier.
    public bool ShowUltrafastMode => CanUltrafastMode;
    public bool CanUltrafastMode => IsCodex && CurrentSpeedModel?.SupportsUltrafastMode == true;
    public bool CanToggleUltrafastMode => CanUltrafastMode || UltrafastMode;
    private bool EffectiveUltrafastMode => UltrafastMode && CanUltrafastMode;
    public string UltrafastModeHint => "Ultrafast mode\n" + (CanUltrafastMode
        ? "6× credit/API cost · 8× included usage\nApplies next turn"
        : UltrafastMode ? "Unavailable here · click to turn off"
        : "Requires a supported model and eligible account");

    private void RaiseUltrafastProperties()
    {
        Raise(nameof(UltrafastMode));
        Raise(nameof(ShowUltrafastMode));
        Raise(nameof(CanUltrafastMode));
        Raise(nameof(CanToggleUltrafastMode));
        Raise(nameof(UltrafastModeHint));
    }

    public void SetUltrafastMode(bool on)
    {
        if (on && !CanUltrafastMode) return;
        UltrafastMode = on;
        AppSettings.Current.CodexUltrafastMode = on;
        if (on) AppSettings.Current.FastMode = false;
        AppSettings.Current.Save();
    }

    /// <summary>
    /// Where Claude Code's <c>/fast</c> would land if this chat's current model cannot do fast mode.
    /// Prefers the live catalog so a CLI that only has Opus 4.8 still has a real target; falls back to
    /// the preview catalog (Opus 5) before initialize so the row is never stuck grey on a cold start.
    /// </summary>
    internal ModelChoice? FastModeTarget
    {
        get
        {
            if (!IsClaude) return null;
            var fromLive = ProviderModelCatalog.FastModeSwitchTarget(Models);
            if (fromLive is not null) return fromLive;
            return IsClaude ? ProviderModelCatalog.FastModeSwitchTarget(ProviderModelCatalog.For("claude")) : null;
        }
    }

    /// <summary>
    /// Whether the row can be clicked at all. Availability is per-model, so gating the row on <see cref="CanFastMode"/>
    /// alone trapped it: turn it on under Opus, switch to Sonnet/Fable, and the row greyed out with the checkmark
    /// still lit and no way to clear it. Turning it OFF must always be allowed. Turning it ON is allowed when the
    /// current model supports it <em>or</em> a fast-capable Opus exists to switch to — greying it on Opus 4.6 with
    /// "Not available · Opus only" both blocked the click and contradicted itself.
    /// </summary>
    public bool CanToggleFastMode => CanFastMode || FastMode || FastModeTarget is not null;

    /// <summary>
    /// Show the lightning control only when the selected model advertises Fast support. A saved preference
    /// or another supported model in the catalog does not make this model eligible.
    /// </summary>
    public bool ShowFastMode => CanFastMode;

    /// <summary>Secondary line under "Fast mode": what it does, that it will switch to a fast-capable Opus
    /// (Claude Code's <c>/fast</c>), or - when it is on under a model that cannot use it - that it is doing
    /// nothing here and this row is where you switch it off.</summary>
    public string FastModeHint => "Fast mode\n" + (CanFastMode
        ? IsCodex ? "Faster output · increased usage · applies next turn" : "Faster output · this chat only"
        : FastMode
            ? $"On, but unused on {CurrentModel?.Display ?? "this model"} · click to turn off"
            : FastModeTarget is { } target
                ? $"Switches to {target.Display} · 2.5x faster output"
                : $"Not available on {CurrentModel?.Display ?? "this model"}");

    /// <summary>Toggle fast mode for THIS chat only, and remember the choice as the seed for the next new chat -
    /// the same last-one-wins rule <see cref="SetModel"/> and <see cref="SetEffort"/> already follow. Open chats and
    /// sibling Bridge panes are deliberately untouched. Enabling it on a model that cannot do fast mode switches
    /// this chat to <see cref="FastModeTarget"/> first, matching Claude Code's <c>/fast</c>.</summary>
    public void SetFastMode(bool on)
    {
        if (on && !CanToggleFastMode) return;
        if (on && !CanFastMode && FastModeTarget is { Value: { Length: > 0 } id }
            && !string.Equals(_model, id, StringComparison.OrdinalIgnoreCase))
            SetModel(id);

        FastMode = on;                       // the setter pushes it to this chat's own running CLI
        AppSettings.Current.FastMode = on;   // seed for chats created from here on, not a channel to existing ones
        if (IsCodex) AppSettings.Current.CodexUltrafastMode = UltrafastMode;
        AppSettings.Current.Save();
    }

    /// <summary>Fast mode as it may actually be sent: never for a model the catalog says cannot do it (Sonnet, Fable,
    /// Haiku). An unknown model - an empty catalog on a cold start - still counts as capable, so a first-launch Opus
    /// chat is not silently downgraded by a catalog that has not arrived yet.</summary>
    private bool EffectiveFastMode => _fastMode && (CurrentModel is null || CanFastMode);
    private bool? _appliedFastMode;   // null = nothing pushed yet (the launch flag speaks for the session)

    /// <summary>
    /// Apply this chat's preference to its existing session. Codex includes a service tier on the next turn;
    /// Claude updates its process flags through apply_flag_settings. Neither restarts the session.
    /// </summary>
    private void PushFastMode()
    {
        // Bridge role changes await the speed control before releasing the first objective.
        if (_applyingBridgeConfiguration || _bridgeLaunchConfiguration is not null || !_bridgeConfigurationApplication.IsCompleted) return;
        if (_session is CodexSession codex)
        {
            _ = codex.SetSpeedAsync(_fastMode, UltrafastMode);
            return;
        }
        if (_session is not ClaudeSession claude) return;
        var target = EffectiveFastMode;
        if (_appliedFastMode == target) return;
        _appliedFastMode = target;
        _ = claude.SetFastModeAsync(target);
    }


    public string? Model
    {
        get => _model;
        set
        {
            if (IsCodex) value = CodexSession.NormalizeModelSelection(value);
            if (!Set(ref _model, value)) return;
            Raise(nameof(ModelDisplay));
            Raise(nameof(BridgeConfigurationDisplay));
            // Denominator for the context bar: Haiku 4.5 and older are 200k, everything else (Haiku 5.5 included) 1M
            // (usage reports still override).
            var resolved = Models.FirstOrDefault(m => m.Value == value || m.ResolvedModel == value)?.ResolvedModel ?? value;
            _ctxWindow = resolved is not null && (resolved.Contains("haiku-4", StringComparison.OrdinalIgnoreCase)
                || resolved.Contains("haiku-3", StringComparison.OrdinalIgnoreCase)) ? 200_000 : 1_000_000;
            Raise(nameof(CtxText));
            Raise(nameof(CtxPercentValue));
            Raise(nameof(CtxDetailText));
            Raise(nameof(CanFastMode));   // fast-mode availability is per-model
            RaiseUltrafastProperties();
            Raise(nameof(CanToggleFastMode));
            Raise(nameof(ShowFastMode));
            Raise(nameof(FastModeHint));
            PushFastMode();               // …so switching to (or off) an Opus arms or clears it on the live session
            Raise(nameof(CostText));      // a live turn's estimate is priced using the active model
        }
    }
    public string? SessionId { get => _sessionId; set { if (Set(ref _sessionId, value)) { Raise(nameof(SessionShort)); Raise(nameof(CanFork)); Raise(nameof(ForkReason)); OnNotesSessionChanged(); } } }
    public double Cost { get => _cost; set { if (Set(ref _cost, value)) Raise(nameof(CostText)); } }
    public double ThinkingTokens { get => _thinkingTokens; set { if (Set(ref _thinkingTokens, value)) { Raise(nameof(WorkingText)); Raise(nameof(WorkingStatus)); } } }
    /// <summary>Cumulative tokens this whole conversation has burned (all turns). Session-scoped: resets to 0 when the
    /// chat is (re)opened. Split into <see cref="TotalIn"/> / <see cref="TotalOut"/>; rendered via <see cref="TokensText"/>.</summary>
    public double TotalTokens
    {
        get => _totalTokens;
        set
        {
            if (!Set(ref _totalTokens, value)) return;
            Raise(nameof(TokensText));
            Raise(nameof(HasTokens));
            Raise(nameof(HasTokenRates));
        }
    }
    /// <summary>Cumulative input-side tokens (prompt + cache creation + cache read).</summary>
    public double TotalIn { get => _totalIn; set { if (Set(ref _totalIn, value)) Raise(nameof(TokensText)); } }
    /// <summary>Cumulative output-side tokens (generated).</summary>
    public double TotalOut { get => _totalOut; set { if (Set(ref _totalOut, value)) Raise(nameof(TokensText)); } }
    /// <summary>True once completed or live turn usage exists — gates the persistent <see cref="TokensText"/> readout.</summary>
    public bool HasTokens => _totalTokens + _liveTurnUsage.Total > 0;

    public bool AuthNeeded { get => _authNeeded; set { Set(ref _authNeeded, value); Raise(nameof(NeedsCliInstall)); Raise(nameof(SignInButtonText)); Raise(nameof(AuthMessage)); } }

    /// <summary>Opt-in FIFO for long unattended runs. Unlike the lightweight send-while-busy queue, every prompt is
    /// kept as its own entry and only the configured number are handed to one provider turn.</summary>
    public bool ExtendedQueueEnabled
    {
        get => _extendedQueueEnabled;
        set
        {
            if (!Set(ref _extendedQueueEnabled, value)) return;
            if (!value) CollapseExtendedQueue();
            RaiseExtendedQueueProperties();
        }
    }

    /// <summary>Turning extended queue off has to convert what is already pending, not just change what happens next.
    /// Left alone, those entries keep <see cref="QueuedItem.Extended"/> set, so they still go out one chunk per turn
    /// and a newly typed prompt refuses to fold into an extended tail — the toggle looks ignored. Demote them and
    /// fold them into a single ordinary card under the same rules as <see cref="QueuePrompt"/>: manager-injected work
    /// orders still queue on their own. A chunk already handed to the provider is out of
    /// reach and is left alone.</summary>
    private void CollapseExtendedQueue()
    {
        if (_sendQueue.All(item => !item.Extended)) return;

        var merged = new List<QueuedItem>(_sendQueue.Count);
        foreach (var item in _sendQueue)
        {
            item.Extended = false;
            var tail = merged.Count > 0 ? merged[^1] : null;
            if (tail is not null
                && !IsSystemInjectedPrompt(tail.Text) && !IsSystemInjectedPrompt(item.Text)
                && !GoalPolicy.TryParseCommand(tail.Text, out _) && !GoalPolicy.TryParseCommand(item.Text, out _))
            {
                if (!string.IsNullOrWhiteSpace(item.Text))
                    tail.Text = string.IsNullOrWhiteSpace(tail.Text) ? item.Text : $"{tail.Text}\n\n{item.Text}";
                if (item.Attachments is { Count: > 0 } add)
                    tail.Attachments = tail.Attachments is { Count: > 0 } prev ? prev.Concat(add).ToList() : add;
                item.IsQueueHead = false;
                Items.Remove(item);
                continue;
            }
            merged.Add(item);
        }

        _sendQueue.Clear();
        foreach (var item in merged) _sendQueue.Enqueue(item);
        foreach (var item in _sendQueue) item.IsQueueHead = false;
        if (_sendQueue.TryPeek(out var head)) head.IsQueueHead = true;

        // Pausing only exists for the extended conveyor. Leaving a pause set would strand these prompts for good:
        // FlushQueue refuses to dispatch while paused, and only an extended head can offer "Resume queue".
        _extendedQueuePauseReason = null;

        PinQueuedItemsToEnd();
        RefreshQueueState();
        ItemsChanged?.Invoke();
        if (_status == "idle" && HasPendingDispatch) Post(FlushQueue);
    }

    public int ExtendedQueueChunkSize
    {
        get => _extendedQueueChunkSize;
        private set
        {
            value = Math.Clamp(value, 1, 3);
            if (!Set(ref _extendedQueueChunkSize, value)) return;
            RaiseExtendedQueueProperties();
        }
    }

    public bool ExtendedQueueChunkIs1 => ExtendedQueueChunkSize == 1;
    public bool ExtendedQueueChunkIs2 => ExtendedQueueChunkSize == 2;
    public bool ExtendedQueueChunkIs3 => ExtendedQueueChunkSize == 3;
    public bool ExtendedQueuePaused => _extendedQueuePauseReason is not null;
    public bool ExtendedQueuePausedForUsage => _extendedQueuePauseReason == "usage";
    public int ExtendedQueuedCount => _sendQueue.Count(item => item.Extended);
    public string ExtendedQueueDisplay
    {
        get
        {
            var pending = ExtendedQueuedCount;
            if (ExtendedQueuePaused) return $"queue paused{(pending > 0 ? $" · {pending}" : "")}";
            if (!ExtendedQueueEnabled) return $"extended queue{(pending > 0 ? $" · {pending}" : "")}";
            return $"queue ×{ExtendedQueueChunkSize}{(pending > 0 ? $" · {pending}" : "")}";
        }
    }
    public string ExtendedQueueToggleText => ExtendedQueueEnabled
        ? "Turn extended queue off"
        : "Turn extended queue on";
    /// <summary>The composer shows the extended queue as one icon (coloured while on, with the batch size beside it),
    /// so its state and what is waiting are spelled out here.</summary>
    public string ExtendedQueueToolTip
    {
        get
        {
            var pending = ExtendedQueuedCount;
            var state = ExtendedQueuePaused ? "paused"
                : ExtendedQueueEnabled ? $"on · {ExtendedQueueChunkSize} per turn" : "off";
            return $"Extended queue · {state}" + (pending > 0 ? $" · {pending} waiting" : "") + "\n" + ExtendedQueueDescription;
        }
    }
    public string ExtendedQueueDescription => ExtendedQueuePaused
        ? ExtendedQueuePauseText
        : ExtendedQueueEnabled
            ? $"New prompts stay separate and run in FIFO chunks of {ExtendedQueueChunkSize}."
            : "Keep many prompts in order and send only 1–3 in each turn.";
    public string ExtendedQueuePauseText
    {
        get
        {
            if (_extendedQueuePauseReason == "usage")
            {
                if (!WaitingForLimitReset) return "Extended queue · paused for usage · resume when allowance returns";
                var wait = _extendedQueueNextUsageCheck - DateTimeOffset.Now;
                var when = wait <= TimeSpan.Zero ? "checking usage now" : $"checks again {ShortWait(wait)}";
                return $"Extended queue · paused for usage · {when}";
            }
            return _extendedQueuePauseReason is { Length: > 0 } reason
                ? $"Extended queue · paused after {reason}"
                : "Extended queue";
        }
    }

    public void SetExtendedQueueEnabled(bool enabled) => ExtendedQueueEnabled = enabled;
    public void SetExtendedQueueChunkSize(int size) => ExtendedQueueChunkSize = size;

    private static string ShortWait(TimeSpan wait)
    {
        if (wait.TotalMinutes < 1) return "in under a minute";
        if (wait.TotalHours < 1) return $"in {Math.Max(1, (int)Math.Ceiling(wait.TotalMinutes))}m";
        return wait.TotalDays < 2
            ? $"in {(int)Math.Floor(wait.TotalHours)}h {wait.Minutes}m"
            : $"in {(int)Math.Floor(wait.TotalDays)}d {wait.Hours}h";
    }

    private void RaiseExtendedQueueProperties()
    {
        Raise(nameof(ExtendedQueueEnabled));
        Raise(nameof(ExtendedQueueChunkSize));
        Raise(nameof(ExtendedQueueChunkIs1));
        Raise(nameof(ExtendedQueueChunkIs2));
        Raise(nameof(ExtendedQueueChunkIs3));
        Raise(nameof(ExtendedQueuePaused));
        Raise(nameof(ExtendedQueuePausedForUsage));
        Raise(nameof(ExtendedQueuedCount));
        Raise(nameof(ExtendedQueueDisplay));
        Raise(nameof(ExtendedQueueToggleText));
        Raise(nameof(ExtendedQueueDescription));
        Raise(nameof(ExtendedQueueToolTip));
        Raise(nameof(ExtendedQueuePauseText));
        foreach (var item in _sendQueue) item.RefreshQueueState();
    }

    public bool IsWorking => _status is "running" or "starting" or "preparing";
    /// <summary>True only while an actual interruptible turn is in flight (the CLI is processing a sent message).
    /// Drives the composer's Send→Stop morph and the Esc-to-interrupt gesture. Deliberately EXCLUDES "starting"
    /// (session boot and provider configuration, before anything is sent) so the action button stays a Send button while
    /// those non-interruptible steps finish.</summary>
    public bool CanInterrupt => _status == "running" || WaitingForLimitReset || WaitingForBridgeRetry;
    /// <summary>The queue-head action can interrupt a live turn, dispatch early while the provider is starting, or
    /// retry after a failed turn (an errored pane never drains its queue on its own). Early dispatch needs the
    /// provider's process: before it exists (a teammate that just joined) FlushQueue would discard the whole queue.</summary>
    public bool CanSendQueuedNow => HasQueued && !BridgeWorkerPaused && !ModelRestartHoldsDispatch && !_interruptRequested && !_sendAllQueuedNowRequested
                                    && !_steerSubmitting && !_steerQueueHold
                                    && (_status == "running" || _status == "starting" && _session is { HasExited: false }
                                        || ExtendedQueuePaused && _sendQueue.TryPeek(out var head) && head.Extended
                                           && _status is "idle" or "error"
                                        || _status == "error" && !ExtendedQueuePaused && _session is { HasExited: false });

    // ---- "working" elapsed clock ----
    private DateTime? _workStartedAt;
    private DateTime? _workEndedAt;   // when the last working stretch ended, for bridge_agent_status "idle for"
    private System.Windows.Threading.DispatcherTimer? _workTimer;

    /// <summary>
    /// Start/stop the elapsed clock as the turn starts and ends. The stopwatch only runs while the
    /// agent is genuinely busy, so interrupting a prompt (status → idle) clears it rather than leaving
    /// a stale duration on screen, and the next turn counts from zero.
    /// </summary>
    private void TrackWorkingElapsed()
    {
        if (IsWorking)
        {
            _workStartedAt ??= DateTime.UtcNow;
            if (_workTimer is null)
            {
                _workTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(1),
                };
                // Only the label needs repainting; the tick does no other work.
                _workTimer.Tick += (_, _) => Raise(nameof(WorkingText));
            }
            _workTimer.Start();
        }
        else
        {
            if (_workStartedAt is not null) _workEndedAt = DateTime.UtcNow;
            _workStartedAt = null;
            _workTimer?.Stop();
        }
    }

    // ---- the "still thinking" orb ----

    private PendingItem? _pending;

    /// <summary>Keep the orb while the parent or any of its subagents is working. Child activity is visual only:
    /// it does not mark the parent's session busy or prevent the user from sending another message.</summary>
    private void SyncThinkingOrb()
    {
        if (ShowWorkingText)
        {
            if (_pending is not null) { RefreshOrbQuiet(); return; }
            _pending = new PendingItem();
            Items.Add(_pending);          // TranscriptItems parks it above any queued prompts
            RefreshOrbQuiet();
            ItemsChanged?.Invoke();       // a new row at the bottom: follow it down if we were stuck there
            return;
        }
        if (_pending is null) return;
        Items.Remove(_pending);
        _pending = null;
    }

    /// <summary>Decide whether the orb should be turning. It shows only when the turn has nothing else to show for
    /// itself: not while the model is writing text, and not while a tool is actually running — a Bash or Edit card
    /// is already saying "working, here is on what", and an orb spinning under it is a second, vaguer answer to a
    /// question the card has answered better. Silence is the one case with no other mark, which is exactly the gap
    /// this fills. Deliberately non-mutating — it runs from <see cref="Items"/>.CollectionChanged, where touching
    /// the collection would throw.
    ///
    /// It asks "is ANYTHING in this turn still live", not "is the newest row live": cards land on a transcript from
    /// several layers mid-stream (tool output, permission requests, and the bridge/manager notices MainViewModel
    /// posts straight onto a peer's Items), and any one of them displacing the live row as the tail used to restart
    /// the orb underneath a message that was still being typed.
    /// The scan stops at the newest <see cref="UserItem"/> because nothing older than this turn can still be live,
    /// which keeps it O(turn) rather than O(transcript) on every single append.</summary>
    private void RefreshOrbQuiet()
    {
        if (_pending is null) return;
        if (HasWorkingSubagents) { _pending.Quiet = true; return; }
        var busy = false;
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (Items[i] is UserItem) break;                       // start of this turn — nothing older can be live
            if (Items[i] is TextItem { Streaming: true }
                or ToolItem { IsRunning: true }
                or PermItem { State: "pending" }
                or CompactToolGroupItem { Status: "running" }) { busy = true; break; }
        }
        _pending.Quiet = !busy;
    }

    /// <summary>Watch the transcript AND the liveness of whatever lands on it. A row going from live to finished
    /// changes the orb just as much as a new row does — the orb has to come back the instant the last text block
    /// closes or the last command returns — and pairing every one of those state changes with a manual refresh is
    /// a rule that only has to be forgotten once to leave the spinner muted for the rest of the turn: invisible,
    /// i.e. the feature silently doing nothing.
    ///
    /// Only the row types that can BE live are subscribed, and each drops its handler when it leaves the
    /// transcript, so nothing accumulates over a long chat.</summary>
    private void OnTranscriptChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var added in e.NewItems?.OfType<ItemVm>() ?? Enumerable.Empty<ItemVm>())
            if (CanGoQuiet(added)) added.PropertyChanged += OnLiveItemChanged;
        foreach (var gone in e.OldItems?.OfType<ItemVm>() ?? Enumerable.Empty<ItemVm>())
            if (CanGoQuiet(gone)) gone.PropertyChanged -= OnLiveItemChanged;
        RefreshOrbQuiet();
    }

    private static bool CanGoQuiet(ItemVm item) =>
        item is TextItem or ToolItem or PermItem or CompactToolGroupItem;

    private void OnLiveItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(TextItem.Streaming) or nameof(ToolItem.Status)
            or nameof(ToolItem.IsRunning) or nameof(PermItem.State))
            RefreshOrbQuiet();
    }

    /// <summary>"working… 42s" / "working… 3m 07s" — how long this turn has been going.</summary>
    private string Elapsed
    {
        get
        {
            if (_workStartedAt is not { } start) return "";
            var s = DateTime.UtcNow - start;
            if (s.TotalSeconds < 1) return "";
            return s.TotalMinutes >= 60
                ? $" {(int)s.TotalHours}h {s.Minutes:00}m"
                : s.TotalSeconds >= 60 ? $" {(int)s.TotalMinutes}m {s.Seconds:00}s"
                : $" {s.Seconds}s";
        }
    }

    public string WorkingText
    {
        get
        {
            if (WaitingForBridgeRetry) return BridgeRetryText;
            var t = Elapsed;
            if (_status == "starting") return "starting session…" + t;
            if (_status == "preparing") return "preparing prompt…" + t;
            return _retryNote is not null ? _retryNote
                : ActiveSubagentCount > 1 ? $"{ActiveSubagentCount} subagents working…{t}"
                : ActiveSubagentCount == 1 ? $"1 subagent working…{t}"
                : _thinkingTokens > 0 ? $"thinking · {_thinkingTokens / 1000:0.0}k tokens{t}"
                : $"working…{t}";
        }
    }
    /// <summary>Just the state word of <see cref="WorkingText"/> ("thinking", "working…") with no counters or
    /// elapsed time. A compact bridge header shows this and leaves the rest to its info card.</summary>
    public string WorkingStatus => WaitingForBridgeRetry ? BridgeRetryText : _status switch
    {
        "starting" => "starting…",
        "preparing" => "preparing…",
        _ => _retryNote is not null ? "retrying…"
            : ActiveSubagentCount > 0 ? "subagents working…"
            : _thinkingTokens > 0 ? "thinking"
            : "working…",
    };
    /// <summary>Persistent cumulative token readout, e.g. "1.8M read · 700k write". Unlike
    /// <see cref="WorkingText"/> it stays visible when the chat is idle, so a stopped bridge agent still shows what it
    /// burned. Read includes all input/cache tokens; write is generated output. Empty until usage arrives.</summary>
    private bool _tokenUsageIncomplete;
    public string TokensToolTip => _tokenUsageIncomplete
        ? "Minimum observed tokens. Gemini has not supplied complete cached input and thinking usage for every request."
        : "Session tokens: read includes input and cached input; write is generated output, including reported thinking tokens.";
    public string TokensText
    {
        get
        {
            var input = DisplayedInputTokens;
            var output = DisplayedOutputTokens;
            var total = input + output;
            return total > 0 ? (_tokenUsageIncomplete ? "≥ " : "") + $"{FmtTokens(input)} read · {FmtTokens(output)} write" : "";
        }
    }
    internal double DisplayedInputTokens => _totalIn + _liveTurnUsage.TotalIn;
    internal double DisplayedOutputTokens => _totalOut + _liveTurnUsage.Output;
    /// <summary>Compact, label-less token count for the status line: 842 / 47.8k / 2.4M.</summary>
    internal static string FmtTokens(double t) =>
        t >= 1_000_000 ? $"{t / 1_000_000:0.0}M" : t >= 1_000 ? $"{t / 1_000:0.0}k" : $"{t:0}";
    /// <summary>Compact context count with a suffix on both sides of the used/window readout.</summary>
    internal static string FmtContextTokens(long t) =>
        t >= 1_000_000 ? $"{t / 1_000_000.0:0.#}M" : t >= 1_000 ? $"{t / 1_000.0:0.#}k" : $"{t}";
    public string ModeDisplay => _mode switch
    {
        "acceptEdits" => "accept edits",
        "plan" => "plan",
        "bypassPermissions" => "bypass",
        "dontAsk" => "don't ask",
        "auto" => "auto",
        _ => "ask",
    };
    /// <summary>Fluent glyph that matches the current permission mode (so the pill icon changes with it).</summary>
    public string ModeIcon => _mode switch
    {
        "acceptEdits" => "",       // lightning
        "plan" => "",              // document
        "bypassPermissions" => "", // warning
        "auto" => "",              // sparkle
        _ => "",                   // lock (ask)
    };
    public string ModelDisplay => CurrentModel?.ShortName ?? _model ?? "model";
    public string SessionShort => _sessionId is null ? "" : "#" + _sessionId[..8];
    // Prefer the CLI's exact completed total_cost_usd. During a live turn, add its list-price estimate and
    // prefix the combined number with "~"; once the result arrives the provider's exact total takes over.
    public string CostText
    {
        get
        {
            // A Google login runs on that account's Gemini plan. VibeCode has no Gemini price list, so an API-key
            // chat shows no figure rather than a guessed one.
            if (IsGemini) return "Saved history";
            var (amount, estimated) = DisplayedCost;
            return amount > 0 ? estimated ? $"~${amount:0.00##}" : $"${amount:0.####}" : "";
        }
    }
    internal (double Amount, bool Estimated) DisplayedCost
    {
        get
        {
            // cost and keep its account limits completely separate.
            if (IsGemini) return (0, false);
            var liveCost = _liveTurnUsage.HasTokens
                ? LiveEstimatedCost
                : 0;
            if (liveCost > 0)
            {
                var completedCost = _cost > 0 ? _cost : _estCost;
                return (completedCost + liveCost, true);
            }
            return _cost > 0 ? (_cost, false) : (_estCost > 0 ? _estCost : 0, _estCost > 0);
        }
    }
    public string CtxText => _ctxUsed > 0 ? $"{Math.Min(100.0, 100.0 * _ctxUsed / _ctxWindow):0}% context" : "";
    // context-window details for the usage panel (always shown for an active chat)
    public bool CtxHasData => true;
    public double CtxPercentValue => _ctxUsed > 0 ? Math.Min(100.0, 100.0 * _ctxUsed / _ctxWindow) : 0;
    public string CtxDetailText => _ctxUsed > 0
        ? $"{FmtContextTokens(_ctxUsed)} / {FmtContextTokens(_ctxWindow)} tokens"
        : "no messages yet";
    public FileArtifact? SelectedFile
    {
        get => _selectedFile;
        set { if (Set(ref _selectedFile, value)) LoadPreview(); }
    }
    public string PreviewText { get => _previewText; set => Set(ref _previewText, value); }

    public event Action? ItemsChanged; // scroll-to-bottom signal

    public string? AccountId { get; private set; }

    /// <summary>Display name of <see cref="AccountId"/>, shown in the chat header. Without this an already-open chat
    /// legitimately keeps running under the old account after a switch and NOTHING tells the user - which is exactly
    /// what makes a correct switch look like it "didn't register".</summary>
    public string AccountLabel
    {
        get
        {
            if (_accountLabel is null) ResolveAccountChip();
            return _accountLabel!;
        }
    }

    /// <summary>Only worth showing the "running as …" chip when more than one account is saved.</summary>
    public bool ShowAccountLabel
    {
        get
        {
            if (_showAccountLabel is null) ResolveAccountChip();
            return _showAccountLabel is true;
        }
    }

    /// <summary>False when this chat belongs to a login other than the one new chats currently use. Chats are no
    /// longer hidden on an account switch, so the sidebar row has to say which login it is still running under -
    /// otherwise an off-account thread is indistinguishable from an on-account one.
    /// Deliberately compares ids only (no disk read), so binding it on every row costs nothing.</summary>
    public bool IsOnActiveAccount
    {
        get
        {
            if (string.IsNullOrWhiteSpace(AccountId)) return true;   // shared / pre-isolation rows
            var active = ApiKeyAccountService.Instance.SelectedFor(Provider)?.Id ?? (IsCodex ? CodexAccountService.Instance.ActiveId
                : IsGlm || IsGemini ? null
                : AccountService.Instance.ActiveId);
            return active is null || string.Equals(AccountId, active, StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Show the sidebar chip when the provider has several logins OR this chat is off-account (an orphan
    /// whose account was removed still needs naming even when only one login is left). Blank-AccountId rows are
    /// excluded: <see cref="ResolveAccountChip"/> would label them "default login", asserting an account they
    /// never had.</summary>
    public bool ShowSidebarAccountBadge =>
        !string.IsNullOrWhiteSpace(AccountId) && (ShowAccountLabel || !IsOnActiveAccount);

    /// <summary>One-letter avatar for the sidebar chip - the row is far too narrow for a full account name.</summary>
    public string AccountInitial => AccountLabel is { Length: > 0 } l ? l[..1].ToUpperInvariant() : "?";

    private ApiKeyAccount? _glmAccount;
    public ApiKeyAccount? GlmAccount => _glmAccount;
    public GlmAccountUsage? GlmUsage => _glmAccount?.GlmUsage;
    public bool HasGlmPlanUsage => IsGlm && GlmUsage?.IsCodingPlan == true;

    private void AdoptGlmAccount(string? id)
    {
        if (!IsGlm || id is null || _glmAccount?.Id == id) return;
        var account = ApiKeyAccountService.Instance.For(GlmPreset.ProviderId).FirstOrDefault(a => a.Id == id);
        if (account is null) return;
        _glmAccount = account;
        AccountId = account.Id;
        _accountLabel = null;
        _showAccountLabel = null;
        Raise(nameof(GlmAccount)); Raise(nameof(GlmUsage)); Raise(nameof(HasGlmPlanUsage));
        Raise(nameof(AccountLabel)); Raise(nameof(ShowAccountLabel)); RaiseSidebarAccountBadge();
        _ = GlmUsageService.Instance.RefreshAsync(account);
    }

    private string? _accountLabel;
    private bool? _showAccountLabel;

    // Both chip properties used to call AccountService.List() on EVERY binding evaluation - two full synchronous disk
    // sweeps (every account.json + credentials.json + ~/.claude.json) on the UI thread per header bind. Resolve once
    // and hold it until the account set actually changes.
    private void ResolveAccountChip()
    {
        if (IsGemini) { _accountLabel = "Removed provider"; _showAccountLabel = false; return; }
        if (ApiKeyAccountService.Instance.For(Provider).FirstOrDefault(a => a.Id == AccountId) is { } keyAccount && !IsGlm)
        {
            _accountLabel = keyAccount.Title;
            _showAccountLabel = true;
            return;
        }
        if (IsGlm)
        {
            _accountLabel = _glmAccount?.Title ?? "GLM account";
            _showAccountLabel = ApiKeyAccountService.Instance.For(GlmPreset.ProviderId).Count() > 1;
        }
        else if (IsCodex)
        {
            var list = CodexAccountService.Instance.List();
            _accountLabel = list.FirstOrDefault(x => x.Id == AccountId)?.Label ?? "OpenAI login";
            _showAccountLabel = list.Count > 1;
        }
        else
        {
            var list = AccountService.Instance.List();
            _accountLabel = list.FirstOrDefault(x => x.Id == AccountId)?.Label ?? "default login";
            _showAccountLabel = list.Count > 1;
        }
    }

    // Without this the chip is evaluated once at bind and never again: add a second account to a one-account setup and
    // the already-open chat stays chip-less forever - the original "my switch didn't register" symptom, unfixed.
    private void OnAccountsChanged() => _ui.BeginInvoke(() =>
    {
        _accountLabel = null;
        _showAccountLabel = null;
        Raise(nameof(AccountLabel));
        Raise(nameof(ShowAccountLabel));
        RaiseSidebarAccountBadge();
    });

    private void OnApiKeyAccountChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ApiKeyAccountService.Accounts)) OnAccountsChanged();
    }

    private void OnSpeechStateChanged(object? sender, EventArgs e)
    {
        if (_ui is null) { Raise(nameof(ComposerPlaceholder)); return; }
        if (_ui.HasShutdownStarted || _ui.HasShutdownFinished) return;
        if (_ui.CheckAccess()) Raise(nameof(ComposerPlaceholder));
        else
        {
            try { _ui.BeginInvoke(new Action(() => Raise(nameof(ComposerPlaceholder)))); }
            catch (InvalidOperationException) { }
        }
    }

    /// <summary>Re-evaluate the sidebar chip. Separate from <see cref="OnAccountsChanged"/> because the chip also
    /// changes when the ACTIVE account changes without the account set changing, and when a re-login re-homes this
    /// chat onto a different id.</summary>
    private void RaiseSidebarAccountBadge()
    {
        Raise(nameof(IsOnActiveAccount));
        Raise(nameof(ShowSidebarAccountBadge));
        Raise(nameof(AccountInitial));
    }

    public void SyncCodexAccountWithActive()
    {
        // No-op by design: AccountId captured at construction / restore is authoritative.
        // Keep the method so StartCore call sites stay stable.
    }

    /// <summary>The saved model a new <paramref name="provider"/> chat is seeded from. GLM's depends on the service
    /// of the account it runs on, so the same setting can name a different model there.</summary>
    internal static string? DefaultModelSetting(string provider, string? glmBackend) => provider switch
    {
        "codex" => CodexSession.NormalizeModelSelection(AppSettings.Current.DefaultCodexModel),
        "kimi" => null,
        // Gemini CLI's own default is its Auto routing; naming it keeps the model pill meaningful before init.

        Protocol.GlmPreset.ProviderId => GlmPreset.NormalizeModel(AppSettings.Current.DefaultGlmModel, glmBackend),
        _ => AppSettings.Current.DefaultModel,
    };

    /// <summary>The model a new <paramref name="provider"/> chat actually starts on. The constructor turns a Gemini


    internal static string? NewChatModel(string provider, string? glmBackend = null)
    {
        var model = DefaultModelSetting(provider, glmBackend);

        return model;
    }

    public ChatViewModel(string cwd, string? resume = null, bool fork = false, string? title = null,
        string? accountId = null, string provider = "claude")
    {
        _ui = Application.Current.Dispatcher;
        InitializeAgentSwarmSettings();
        AppSettings.Changed += OnSecondBrainSettingsChanged;
        AppSettings.Changed += OnLimitRecoverySettingsChanged;
        SpeechService.Instance.StateChanged += OnSpeechStateChanged;
        Files.CollectionChanged += OnFilesChanged;
        // A private CollectionView (not the shared default view Items' ListBox uses) filtered to the user's own
        // prompts, so the navigator can list them without ever hiding transcript rows. Live: new prompts appear here.
        _userMessagesSource = new CollectionViewSource { Source = Items };
        _userMessagesSource.Filter += OnFilterUserMessages;
        UserMessages = _userMessagesSource.View;
        // The roster's own view, filtered to the children that are still worth showing. A CollectionView re-runs its
        // filter for added rows only, so a row that goes from running to abandoned has to say so - hence the
        // per-item subscription below rather than a periodic Refresh.
        _subagentsSource = new CollectionViewSource { Source = Subagents };
        _subagentsSource.Filter += OnFilterSubagents;
        VisibleSubagents = _subagentsSource.View;
        Subagents.CollectionChanged += OnSubagentsChanged;
        Cwd = cwd;
        ResumeSessionId = resume;
        ForkSession = fork;
        // GLM belongs in here with the rest. Without it every "glm" chat falls through to Claude, which makes the
        // GlmSession branch in StartCore unreachable: the provider would exist everywhere - key store, pricing,
        // model catalog, account manager - and still could not actually be run.
        Provider = provider?.Trim().ToLowerInvariant() switch
        {
            "codex" => "codex",
            "gemini" => "gemini",
            Protocol.GlmPreset.ProviderId => Protocol.GlmPreset.ProviderId,
            _ => "claude",
        };
        _ultrafastMode &= IsCodex;
        if (_ultrafastMode) _fastMode = false;
        if (IsClaude || IsCodex) Commands.Add(new CommandChoice { Name = "compact", Description = "Compact conversation context" });
        Commands.Add(new CommandChoice { Name = "announce", Description = "Send a message to every agent in this chat", ArgumentHint = "message" });
        if (IsGlm) _glmAccount = accountId is null ? ApiKeyAccountService.Instance.SelectedFor(GlmPreset.ProviderId)
            : ApiKeyAccountService.Instance.For(GlmPreset.ProviderId).FirstOrDefault(a => a.Id == accountId);
        _model = Provider switch
        {
            "codex" => CodexSession.NormalizeModelSelection(AppSettings.Current.DefaultCodexModel),
            "gemini" => null,
            Protocol.GlmPreset.ProviderId => GlmPreset.NormalizeModel(AppSettings.Current.DefaultGlmModel,
                _glmAccount?.GlmBackend),
            _ => AppSettings.Current.DefaultModel,
        };
        // Every provider reads its OWN effort slot. Sharing Claude's meant a chat inherited whatever level was
        // last chosen for Claude - including "ultracode", which is a VibeCode orchestration level and not a value
        // any other wire accepts.
        _effort = Provider switch
        {
            "codex" => AppSettings.Current.DefaultCodexEffort,
            "gemini" => null,
            Protocol.GlmPreset.ProviderId => GlmPreset.IsZai(_glmAccount?.GlmBackend)
                ? GlmPreset.NormalizeEffort(AppSettings.Current.DefaultGlmEffort) : null,
            _ => AppSettings.Current.DefaultEffort,
        };
        RefreshModelPicker();
        AccountId = accountId ?? ApiKeyAccountService.Instance.SelectedFor(Provider)?.Id ?? (IsClaude
            ? AccountService.Instance.ActiveId
            : IsCodex
                ? CodexAccountService.Instance.ActiveId
                : IsGlm ? _glmAccount?.Id : null);
        _title = OneLine(title ?? Path.GetFileName(cwd.TrimEnd('\\', '/')));
        if (resume is not null && !fork) _sessionId = resume;
        LoadNotes();
        if (_sessionId is null) _lastActivityAt = DateTimeOffset.UtcNow;
        if (_sessionId is { } existingSession)
            RestoreChatMetadata(AppSettings.Current.ChatMetadata.GetValueOrDefault(ChatMetadata.Key(Provider, existingSession)));
        Attachments.CollectionChanged += (_, _) =>
        {
            Raise(nameof(HasAttachments));
            if (Attachments.Count == 0) MaybeScheduleGoalCheck();
            else CancelGoalCheck();
        };
        // Anything landing in the transcript can change what the orb is sitting under, and content reaches Items
        // from a dozen call sites. One subscription here beats remembering to poke the orb at every one of them.
        Items.CollectionChanged += OnTranscriptChanged;
        Todos.CollectionChanged += OnRecoveryTodosChanged;
        ModelSpeedService.Instance.Updated += OnModelSpeedsUpdated;          // singleton event: detached in Close()
        if (IsClaude) AccountService.AccountsChanged += OnAccountsChanged;   // detached in Close() so closed chats can't leak
        if (IsCodex) CodexAccountService.AccountsChanged += OnAccountsChanged;
        ApiKeyAccountService.Instance.PropertyChanged += OnApiKeyAccountChanged;
    }

    private static void OnFilterSubagents(object sender, FilterEventArgs e)
        => e.Accepted = e.Item is not SubagentItem { IsAbandoned: true };

    /// <summary>Watch each row's status so the roster can drop it the moment it is abandoned — and pick it back up if
    /// the provider ever reports it running again.</summary>
    private void OnSubagentsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        foreach (var removed in _observedSubagents.Where(agent => !Subagents.Contains(agent)).ToArray())
        {
            removed.PropertyChanged -= OnSubagentPropertyChanged;
            _observedSubagents.Remove(removed);
        }
        foreach (var added in Subagents.Where(agent => !_observedSubagents.Contains(agent)))
        {
            _observedSubagents.Add(added);
            added.PropertyChanged += OnSubagentPropertyChanged;
        }
        RaiseSubagentRosterProperties();
    }

    private readonly HashSet<SubagentItem> _observedSubagents = new();

    private void OnSubagentPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(SubagentItem.IsAbandoned) or nameof(SubagentItem.IsActive))) return;
        if (e.PropertyName == nameof(SubagentItem.IsAbandoned)) _subagentsSource.View.Refresh();
        RaiseSubagentRosterProperties();
    }

    // Only the user's own text prompts belong in the navigator: subagent echoes, attachment-only rows, and
    // app-injected Bridge/manager traffic ([BRIDGE], manager kickoff/updates, work orders, announcements) are noise.
    private static void OnFilterUserMessages(object sender, FilterEventArgs e)
        => e.Accepted = e.Item is UserItem { HasText: true, FromSubagent: false } u
                        && !IsSystemInjectedPrompt(u.Text);

    /// <summary>True for prompts the app (not the human) stuffed into a pane as a user turn — bridge preludes,
    /// manager loop traffic, and broadcast announcements. Those stay in the transcript but must not clutter
    /// "Your messages".</summary>
    internal static bool IsSystemInjectedPrompt(string text)
    {
        var t = text.AsSpan().TrimStart();
        if (t.StartsWith(GoalPolicy.CheckHeader, StringComparison.Ordinal)) return true;
        if (t.StartsWith(ClaudeModelRestartHeader, StringComparison.Ordinal)) return true;
        if (t.StartsWith("[VIBECODE PROJECT CHATS]", StringComparison.Ordinal)) return true;
        // Join/peer notes. StripInjectedPrelude drops these before they ever reach the transcript; this stays as a
        // backstop for older saved sessions whose stored turns still have the prelude glued on front.
        if (t.StartsWith("[BRIDGE]", StringComparison.OrdinalIgnoreCase)) return true;
        if (t.StartsWith("[BRIDGE ORCHESTRATOR]", StringComparison.Ordinal)) return true;
        if (t.StartsWith("[FROM ORCHESTRATOR ", StringComparison.Ordinal)) return true;
        // Manager kickoff / updates / worker orders (with or without the leading crown glyph).
        if (t.StartsWith("👑 [MANAGER", StringComparison.Ordinal)
            || t.StartsWith("👑 [FROM MANAGER", StringComparison.Ordinal)
            || t.StartsWith("[MANAGER", StringComparison.OrdinalIgnoreCase)
            || t.StartsWith("[FROM MANAGER", StringComparison.OrdinalIgnoreCase)) return true;
        // Bridge broadcast (AnnounceToBridge).
        if (t.StartsWith("📢 ANNOUNCEMENT", StringComparison.Ordinal)
            || t.StartsWith("ANNOUNCEMENT (broadcast", StringComparison.OrdinalIgnoreCase)) return true;
        // A peer's message. Injected by the app on another agent's behalf, so it belongs on the lightweight queue
        // with the rest of the bridge traffic — and never in the human's prompt history.
        if (PeerMessagePolicy.IsPeerMessage(text)) return true;
        return false;
    }

    /// <summary>Staged on <see cref="Prelude"/> after a rewind so the next turn knows the workspace moved under it.</summary>
    internal const string RewindNote = "VibeCode restored the local workspace to before an earlier user prompt and "
                                       + "removed that prompt and everything after it from the visible transcript. "
                                       + "Treat the next user message as a fresh request and inspect the files again; "
                                       + "do not assume the reverted edits from your earlier response are still present.";

    /// <summary>
    /// A bridge turn goes on the wire as "&lt;app-injected notes&gt;\n\n&lt;what the human typed&gt;" — the model
    /// must read the notes, but the user should only ever see their own words. Return the text with those leading
    /// notes removed ("" when the whole turn was app-injected). Providers echo the wire form back, and a resumed
    /// transcript replays it, so both paths would otherwise render a peer-join notice glued onto the user's bubble.
    /// </summary>
    internal static string StripInjectedPrelude(string text)
    {
        // New pipe: app prelude then wrap(query). Old pipe: wrap(prelude + query).
        // Pull the operator query out of variable Z first so resume shows the user's words.
        const string memoryStart = "[VIBECODE SECOND BRAIN";
        const string memoryEnd = "[END VIBECODE SECOND BRAIN]";
        // The Bridge prompt, pinned cards and keyword recall each lead as their own delimited block, and the user's prompt
        // and recall can hold blank lines, so every leading one is cut at its end marker rather than block by block.
        while (true)
        {
            var normalized = text.TrimStart();
            var endMarker = normalized.StartsWith(memoryStart, StringComparison.OrdinalIgnoreCase) ? memoryEnd
                : normalized.StartsWith(BridgeUserPrompt.Header, StringComparison.Ordinal) ? BridgeUserPrompt.Footer : null;
            var end = endMarker is null ? -1 : normalized.IndexOf(endMarker, StringComparison.OrdinalIgnoreCase);
            if (end < 0) break;
            text = normalized[(end + endMarker!.Length)..].TrimStart();
        }
        // Every part of the wire form is separated by a blank line, so whole notes drop out block by block. A note
        // that spans lines (the bridge rules) is one block and goes as a unit.
        var blocks = text.Replace("\r\n", "\n").Split("\n\n");
        var i = 0;
        // An empty block is only a separator once a note has been taken - a human message may open with a blank line.
        while (i < blocks.Length && (IsInjectedBlock(blocks[i]) || (i > 0 && blocks[i].Trim().Length == 0))) i++;
        return i == 0 ? text : string.Join("\n\n", blocks.Skip(i)).Trim();
    }

    private static bool IsInjectedBlock(string block)
    {
        var t = block.AsSpan().TrimStart();
        // "[BRIDGE]" peer notes, "[BRIDGE SETTINGS]", and the "[BRIDGE MODE]" rules appendix.
        return t.StartsWith("[BRIDGE", StringComparison.OrdinalIgnoreCase)
               || t.StartsWith("[REGULAR BRIDGE]", StringComparison.Ordinal)
               || t.StartsWith("[VIBECODE CHAT TITLE]", StringComparison.Ordinal)
               || t.StartsWith("[VIBECODE PROJECT CHATS]", StringComparison.Ordinal)
               || t.StartsWith("[VIBECODE TASK RECOVERY]", StringComparison.Ordinal)
               || t.StartsWith("[VIBECODE TASK CHECKPOINTS]", StringComparison.Ordinal)
               || t.StartsWith(ContextCheckpointPolicy.Header, StringComparison.Ordinal)
               || t.StartsWith(TodoPolicy.Header, StringComparison.Ordinal)
               || t.StartsWith(ClaudeModelRestartHeader, StringComparison.Ordinal)
               || t.StartsWith("[REVIEW LEVEL:", StringComparison.Ordinal)
               // Child-agent rules that older versions added to every turn; resumed transcripts still carry them.
               || t.StartsWith("[VIBECODE SWARM REQUEST]", StringComparison.Ordinal)
               || t.StartsWith("[VIBECODE CHILD-AGENT POLICY]", StringComparison.Ordinal)
               || t.StartsWith("[VIBECODE SECOND BRAIN", StringComparison.OrdinalIgnoreCase)
               || t.StartsWith("[VIBECODE ACTIVE GOAL]", StringComparison.Ordinal)
               || t.StartsWith(GoalPolicy.CheckHeader, StringComparison.Ordinal)
               || t.StartsWith(RewindNote, StringComparison.Ordinal);
    }

    public void Start() => Start(asleep: false);

    private void Start(bool asleep)
    {
        _providerAsleep = asleep;   // any explicit start launches the provider, including one that wakes a sleeper
        _asleepAtVersion = null;
        var version = Interlocked.Increment(ref _startVersion);
        if (ResumeSessionId is not null && !ForkSession && !_sessionUsageRestored)
        {
            _ = RestoreSessionUsageAndStartAsync(version, ResumeSessionId);
            return;
        }
        StartWithTranscript(version);
    }

    private void StartWithTranscript(int version)
    {
        if (SpeechWorkPriority.IsBusy)
        {
            _ = ResumeStartAfterSpeechAsync(version, () => StartWithTranscript(version));
            return;
        }
        if (!_taskRecoveryLoaded && ResumeSessionId is not null && !ForkSession)
        {
            _ = RestoreTaskRecoveryAndStartAsync(version, ResumeSessionId);
            return;
        }
        // The other CLIs replay their own history when they resume; Claude's, GLM's and Gemini's is read back from
        // disk here (Gemini's own session file, so it shows even while signed out, and the CLI's replay is drained).
        // A deferred history replays even when a reconnect path has since marked the transcript loaded.
        if ((IsClaude || IsGlm || IsGemini) && ResumeSessionId is not null && (!_transcriptLoaded || _historyDeferred))
        {
            // Asleep and off screen: nothing to show yet, so the history waits for Wake (see ChatViewModel.Sleep.cs).
            // Gemini is the exception: opening the tab should replay the transcript without spawning Antigravity.
            if (_providerAsleep && !IsGemini)
            {
                _historyDeferred = true;
                StayAsleep(version);
                return;
            }
            _historyDeferred = false;
            _ = ReplayTranscriptAndStartAsync(version, ResumeSessionId);
            return;
        }

        ContinueStart(version);
    }

    /// <summary>
    /// Transcript discovery and JSON parsing are disk-bound and used to run on the dispatcher once for every resumed
    /// bridge pane. Replay them in small background-priority batches so opening a four-agent chat paints immediately
    /// and remains interactive while its one-time history hydration finishes.
    /// </summary>
    private async Task ReplayTranscriptAndStartAsync(int version, string sessionId)
    {
        IsLoadingHistory = true;
        // During startup only (null afterwards): this history's disk load and UI-thread replay time, for the timeline.
        var replay = StartupTimeline.BeginReplay($"{Title} ({Provider}{(IsAsleep ? ", asleep" : "")})");
        List<TranscriptMessage> transcript;
        var shownByTeammates = TeamHistoryShownBy;
        try
        {
            transcript = await Task.Run(() => IsGemini
                ? GeminiHistory.LoadTranscript(sessionId, AccountId)
                : IsGlm
                ? GlmTranscriptStore.LoadTranscript(GlmTranscriptStore.Directory, sessionId)
                : WithoutInheritedHistory(SessionCatalog.LoadTranscript(Cwd, sessionId, maxMessages: int.MaxValue),
                    shownByTeammates)).ConfigureAwait(false);
        }
        catch
        {
            transcript = new List<TranscriptMessage>();
        }
        replay?.Loaded();

        for (var offset = 0; offset < transcript.Count; offset += TranscriptReplayBatchSize)
        {
            await SpeechWorkPriority.WaitUntilIdleAsync().ConfigureAwait(false);
            if (version != Volatile.Read(ref _startVersion)) return;
            var batch = transcript.Skip(offset).Take(TranscriptReplayBatchSize).ToList();
            await _ui.InvokeAsync(() =>
            {
                if (version != Volatile.Read(ref _startVersion) || Status == "closed") return;
                var batchStarted = replay?.BatchStarted() ?? 0;
                try
                {
                    foreach (var message in batch)
                    {
                        Items.HistoryTime = message.Timestamp;
                        IngestMessagePayload(message.Type, message.Message, message.ParentToolUseId, live: false);
                    }
                }
                finally
                {
                    Items.HistoryTime = null;
                    replay?.BatchDone(batchStarted);
                }
            }, DispatcherPriority.Background);
        }

        await _ui.InvokeAsync(() =>
        {
            if (version != Volatile.Read(ref _startVersion) || Status == "closed") return;
            _transcriptLoaded = true;
            IsLoadingHistory = false;
            // The marker closes the history it follows, so it keeps that history's time in a shared terminal.
            if (transcript.Count > 0)
                Items.Add(new DividerItem { Label = "Resumed session", HistoryTime = transcript[^1].Timestamp });
            // Replayed Claude Agent cards describe a previous process. Sidechain rows are intentionally omitted by
            // SessionCatalog, so no old child can still be running even when a truncated transcript lacks its result.
            // A row still active at this point is precisely one whose tool_result never reached the transcript — it
            // did not finish, it died with the process that owned it. Recording that as "completed" was a white lie
            // that also kept every one of them in the roster of a freshly resumed chat.
            foreach (var subagent in Subagents.Where(agent => agent.IsActive))
            {
                subagent.Status = "interrupted";
                subagent.Activity = "Stopped in a previous run";
            }
            if (Subagents.Count > 0) RaiseSubagentRosterProperties();
            replay?.Done(transcript.Count);
            ContinueStart(version);
        }, DispatcherPriority.Background);
    }

    private void ContinueStart(int version)
    {
        if (version != Volatile.Read(ref _startVersion) || Status == "closed") return;
        if (StayAsleep(version)) return;
        if (SpeechWorkPriority.IsBusy)
        {
            _ = ResumeStartAfterSpeechAsync(version, () => ContinueStart(version));
            return;
        }

        // An EXPIRED per-account token makes the CLI silently fall back to the shared ~/.claude login - i.e. this chat
        // would run as a DIFFERENT account than the one it claims ("I'm on javier but it thinks I'm steve"). Refresh
        // the stored token first; only spawn once we either have a live token or have told the user loudly.
        if (IsClaude && AccountService.Instance.TokenExpiring(AccountId, TimeSpan.FromMinutes(5)))
        {
            _ = StartAfterTokenRefreshAsync(version);
            return;
        }

        StartCore();
    }

    private async Task ResumeStartAfterSpeechAsync(int version, Action resume)
    {
        await SpeechWorkPriority.WaitUntilIdleAsync().ConfigureAwait(false);
        await _ui.InvokeAsync(() =>
        {
            if (version == Volatile.Read(ref _startVersion) && Status != "closed") resume();
        }, DispatcherPriority.Background);
    }

    /// <summary>Refresh this chat's account token, then spawn. If the login is truly dead (refresh token consumed or
    /// revoked), refuse to spawn as the wrong account - show what happened and how to fix it instead.</summary>
    private async Task StartAfterTokenRefreshAsync(int version)
    {
        try { await AccountService.Instance.RefreshStoredTokenAsync(AccountId!); }
        catch { /* verdict below is based on the resulting token state */ }
        Post(() =>
        {
            if (version != Volatile.Read(ref _startVersion) || Status == "closed") return;
            if (AccountService.Instance.TokenExpiring(AccountId, TimeSpan.FromMinutes(1)))
            {
                Status = "error";
                Items.Add(new BannerItem
                {
                    Level = "error",
                    Text = $"{AccountLabel}'s saved login has expired and couldn't be refreshed. " +
                           "Check your connection and reconnect this chat. If refreshing still fails, use the account " +
                           "menu to sign in again as " + AccountLabel + ".",
                });
                return;
            }
            StartCore();   // token is live again - spawn as the right account
        });
    }

    private void StartCore(string? codexResumeSessionId = null)
    {
        if (IsGemini)
        {
            Status = "idle";
            AuthNeeded = false;
            if (!Items.OfType<BannerItem>().Any(item => item.Text == LegacyGeminiHistory.RemovalNotice))
                Items.Add(new BannerItem { Level = "info", Text = LegacyGeminiHistory.RemovalNotice });
            return;
        }
        RestoreChosenModelForLaunch();
        _bridgeSessionInitialized = false;
        _bridgeRuntimeConfigurationTask = Task.CompletedTask;
        if (_bridgeLaunchConfiguration is null) _bridgeConfigurationApplication = Task.CompletedTask;
        RefreshPeerChatAccess?.Invoke();
        SyncCodexAccountWithActive();   // must run BEFORE HomeFor(AccountId) picks this session's CODEX_HOME
        AgentMemoryService.Instance.EnsureMcpRegistration();
        var subagentsEnabled = SupportsSubagents;
        var memoryPolicy = "Second Brain access can change during this session. The IDE's per-turn CURRENT ACCESS "
            + "notice and memory tool denials describe the current state and supersede earlier access notices. "
            + MemoryAgentPolicy;
        List<McpServerDefinition> mcpServers;
        try
        {
            mcpServers = AgentStatusMcpRegistration.ForLaunch(AppSettings.Current.McpServers,
                IsCodex, false, Provider, _model);
        }
        catch (FileNotFoundException ex)
        {
            Status = "error";
            Items.Add(new BannerItem { Level = "error", Text = ex.Message });
            ItemsChanged?.Invoke();
            return;
        }
        mcpServers.RemoveAll(server => server.Id == BridgeMcpConnection.ManagedId);
        mcpServers.Add(EnsureBridgeMcp().Registration());
        // GLM launches no catalog servers, so it must not hold (or be counted on) a shared server's lease.
        if (Provider != Protocol.GlmPreset.ProviderId) EnsureBridgeMcp().ShareStdioServers(mcpServers);
        // Gating the C# capture path is not enough on its own: the memory proxy is registered for every provider,
        // so the model could call memory_save and write to the brain without VibeCode being involved at all. A
        // muted chat therefore launches without that server, and without the prompt that invites its use.
        // The master switch has to strip it as well: turning memory off left the proxy registered and enabled,
        // so the model could still call memory_save and write to a brain the user had switched off.
        ConfigureMemoryMcpForLaunch(mcpServers);
        var sessionSystemPrompt = string.Join("\n\n",
            new[] { AppendSystemPrompt, ChatNamingSessionInstructions(), PeerChatInstructions, memoryPolicy }
                .Where(value => !string.IsNullOrWhiteSpace(value)));
        RaiseSubagentProperties();
        try
        {
            _autoApprovalIntegrityWarningShown = false;
            _session = Provider switch
            {
                "codex" => new CodexSession(new CodexSessionOptions
                {
                    AccountId = AccountId ?? "",
                    Cwd = Cwd,
                    HomeDirectory = CodexAccountService.Instance.HomeFor(AccountId),
                    Resume = codexResumeSessionId ?? ResumeSessionId,
                    ForkSession = codexResumeSessionId is null && ForkSession,
                    // An agent team's newcomer does not draw the conversation it was copied from either.
                    SkipHistoryReplay = codexResumeSessionId is not null || ForkSession && _transcriptLoaded,
                    Model = string.Equals(_model, "default", StringComparison.OrdinalIgnoreCase) ? null : _model,
                    Effort = _effort,
                    FastMode = _fastMode,
                    UltrafastMode = UltrafastMode,
                    Title = _title,
                    PermissionMode = _mode,
                    AppendSystemPrompt = sessionSystemPrompt,
                    SubagentsEnabled = subagentsEnabled,
                    McpServers = mcpServers,
                    NativeMemoryDisabled = NativeMemoryMuted,
                }),
                Protocol.GlmPreset.ProviderId => CreateGlmSession(sessionSystemPrompt),
                _ => new ClaudeSession(new ClaudeSessionOptions
                {
                    AccountId = AccountId ?? "",
                    Cwd = Cwd,
                    Resume = ResumeSessionId,
                    ForkSession = ForkSession,
                    // restore the last-used model. "default" is the CLI's own default and is rejected as a --model
                    // value, so send nothing in that case (same result).
                    Model = string.Equals(_model, "default", StringComparison.OrdinalIgnoreCase) ? null : _model,
                    Effort = _effort,
                    AppendSystemPrompt = sessionSystemPrompt,
                    // A resume MUST run against the home holding the transcript - including when that account's login
                    // has since expired, where ConfigDirectory() deliberately declines. Getting this wrong doesn't
                    // degrade gracefully: the CLI reports "No conversation found", i.e. it looks like the chat is gone.
                    ConfigDirectory = ResumeSessionId is not null
                        ? AccountService.Instance.HistoryDirectory(AccountId)
                          ?? AccountService.Instance.ConfigDirectory(AccountId)
                        : AccountService.Instance.ConfigDirectory(AccountId),
                    // This chat's own setting, read at launch; a running session is retargeted with
                    // apply_flag_settings instead (see PushFastMode).
                    FastMode = EffectiveFastMode,
                    SubagentsEnabled = subagentsEnabled,
                    McpServers = mcpServers,
                    // Claude's own memory follows the project across accounts, and a muted chat has none at all.
                    NativeMemoryDirectory = NativeMemoryDirectoryForLaunch(AccountService.Instance.ConfigDirectory(AccountId)),
                    NativeMemoryDisabled = NativeMemoryMuted,
                    PreCompactHook = true,
                }),
            };
            // The launch flag above already speaks for this process: record it so a later model switch only sends
            // apply_flag_settings when the answer actually changed.
            _appliedFastMode = _session is ClaudeSession ? EffectiveFastMode : null;
            Raise(nameof(CanSendQueuedNow));   // a pending prompt can be sent early now that the process exists
        }
        catch (FileNotFoundException ex)
        {
            Status = "error";
            AuthNeeded = true;
            Items.Add(new BannerItem { Level = "error", Text = ex.Message });
            return;
        }

        var session = _session!;
        if (_bridgeRetryReconnecting) _bridgeRetrySession = session;
        // One dispatcher op per message melted down on Codex: it streams reasoning/message deltas per token, so a
        // long turn queued tens of thousands of Background ops, each appending a few characters to a huge string
        // (a fresh full copy every time — gigabytes of LOH churn on big messages). Batch instead: enqueue on the
        // reader thread and merge consecutive deltas, but yield between bounded batches so a large resumed
        // chat cannot monopolize input or transcription delivery. Control events share the same ordered queue.
        var events = new SessionEventPump(_ui, () => ReferenceEquals(_session, session) && Status != "closed",
            batch => { foreach (var merged in CoalesceStreamDeltas(batch)) IngestSdk(merged); });
        session.MessageReceived += events.Message;
        session.PermissionRequested += req => events.Action(() =>
        {
            if (ReferenceEquals(_session, session)) OnPermissionRequested(req);
        });
        session.PermissionCancelled += id => events.Action(() =>
        {
            if (!ReferenceEquals(_session, session)) return;
            if (_pendingPerms.Remove(id, out var item)) item.State = "cancelled";
        });
        // Queued with the stream, so the snapshot lands before the compact_boundary that follows it.
        if (session is ClaudeSession compacting)
            compacting.PreCompact += _ => events.Action(() =>
            {
                if (ReferenceEquals(_session, session)) OnPreCompact();
            });
        session.Initialized += () => events.Action(() =>
        {
            if (!ReferenceEquals(_session, session)) return;
            Models.Clear();
            foreach (var m in session.Models.OfType<JsonObject>())
            {
                var levels = (m["supportedEffortLevels"] as JsonArray)?
                    .Select(x => x?.GetValue<string>()).OfType<string>().ToList() ?? new List<string>();
                Models.Add(new ModelChoice
                {
                    Provider = Provider,
                    Value = m["value"]?.GetValue<string>() ?? "",
                    Display = m["displayName"]?.GetValue<string>() ?? m["value"]?.GetValue<string>() ?? "?",
                    Description = m["description"]?.GetValue<string>(),
                    ResolvedModel = m["resolvedModel"]?.GetValue<string>(),
                    EffortLevels = levels,
                    SupportsEffort = m["supportsEffort"]?.GetValue<bool>() ?? false,
                    SupportsAutoMode = m["supportsAutoMode"]?.GetValue<bool>() ?? false,
                    SupportsFastMode = m["supportsFastMode"]?.GetValue<bool>() ?? false,
                    SupportsUltrafastMode = m["supportsUltrafastMode"]?.GetValue<bool>() ?? false,
                });
            }
            // Live Claude catalogs lag new IDs (Opus 5). ClaudeSession also injects, but merge here so the
            // pane's own Models list always has the extras.
            if (IsClaude) ProviderModelCatalog.EnsureClaudeModelsVisible(Models);
            ProviderModelCatalog.Remember(Provider, Models);
            RefreshModelPicker();
            CompleteBridgeConfigurationInitialization();
            RebuildEffortOptions();
            Raise(nameof(ModelDisplay));
            Raise(nameof(BridgeConfigurationDisplay));
            ShowTaskRecovery();
            if (Status == "starting") Status = "idle";
            if (IsClaude) ClaudeUsage.Refresh();
            if (GlmAccount is { } glmAccount) _ = GlmUsageService.Instance.RefreshAsync(glmAccount);
        });
        session.Exited += (code, stderr) => events.Action(() =>
        {
            if (!ReferenceEquals(_session, session)) return;
            IsLoadingHistory = false;
            FinishTaskProgress("interrupted");
            if (Status is "closed") return;
            if (!WaitingForBridgeRetry)
                TrackBridgeErrorRecovery(new JsonObject { ["is_error"] = true, ["result"] = stderr },
                    eligible: !_interruptRequested && Status is "running" or "preparing", compactCommand: null);
            CommitUnfinishedUsage();
            if (_activeExtendedDispatch is not null) RequeueActiveExtendedDispatch();
            if (_sendQueue.Any(item => item.Extended))
                PauseExtendedQueue("the provider exiting", usage: false);
            // Every child ran inside the process that just died, including any background one.
            SettleAbandonedSubagents(turnStopped: true);
            Status = "error";
            var failure = ProviderFailure.Classify(stderr);
            AuthNeeded = failure.RequiresSignIn;
            Items.Add(new BannerItem { Level = "error", Text = $"{ProviderDisplay} exited (code {code}). " + failure.Describe(stderr) });
            ItemsChanged?.Invoke();
        });
        try { session.Start(); }
        catch (Exception ex)
        {
            session.Dispose();
            if (!ReferenceEquals(_session, session)) return;
            Status = "error";
            if (ex is FileNotFoundException || IsGemini) AuthNeeded = true;
            Items.Add(new BannerItem { Level = "error", Text = $"Could not start {ProviderDisplay}: {ex.Message}" });
            ItemsChanged?.Invoke();
        }
    }

    private void Post(Action action) => _ui.BeginPriorityInvoke(action);

    private GlmSession CreateGlmSession(string systemPrompt)
    {
        if (AccountId is null) AdoptGlmAccount(ApiKeyAccountService.Instance.SelectedFor(GlmPreset.ProviderId)?.Id);
        var credentials = ApiKeyAccountService.Instance.CredentialsFor(GlmPreset.ProviderId, AccountId);
        return new GlmSession(new GlmSessionOptions
        {
            Cwd = Cwd,
            Backend = _glmAccount?.GlmBackend ?? GlmPreset.Baseten,
            ApiKeys = credentials.Select(c => c.Key).ToList(),
            ApiKeyAccountIds = credentials.Select(c => c.AccountId).ToList(),
            Model = _model,
            Effort = _effort,
            PermissionMode = _mode,
            AppendSystemPrompt = systemPrompt,
            BridgeMcpPipe = EnsureBridgeMcp().PipeName,
            // Without these the model forgot the whole chat every time the pane was rebuilt or VibeCode restarted.
            Resume = ResumeSessionId,
            ForkSession = ForkSession,
            HistoryDirectory = GlmTranscriptStore.Directory,
        });
    }

    // ---------------- send / control ----------------

    /// <summary>Returns true if the message was actually sent (false when the session is gone or there's nothing to send).</summary>
    public bool Send(string text, IReadOnlyList<Attachment>? attachments = null)
    {
        if (IsWaitingForAgentTeamPrompt) return StartWaitingTeamPrompt(text, attachments);
        if (_providerAsleep) return SendWhileAsleep(text, attachments);
        if (_session is null || _session.HasExited) return false;
        var hasText = !string.IsNullOrWhiteSpace(text);
        var atts = attachments is { Count: > 0 } ? attachments.ToList() : null;
        if (!hasText && atts is null) return false;     // nothing to send
        if (IsCompactCommand(text)) return StartManualCompaction(text, atts);
        if (GoalPolicy.TryParseControl(text, out var goalControl)) return ApplyGoalControl(text, goalControl, atts);
        if (!ValidateGoalCommand(text)) return false;
        // Re-arm when new user input is accepted, not when an older queued prompt finally runs after Stop.
        if (!_sendingAutomaticContinuation && !IsSystemInjectedPrompt(text)
            && BridgeWork is { } work)
        {
            work.IdlePlanRemindersPaused = false;
            work.IdlePlanReminderSignatures.Clear();
            // New user input is new work for this group: its orchestrator is fact-checked again from the first question.
            work.ResetFactCheck(IsBridgeManager ? BridgeAgentId : BridgeCoordinatorAgentId);
        }
        CancelBridgeErrorRecovery();
        CancelLimitRecovery();
        // A failed turn leaves a live session in "error", and FlushQueue only drains an idle pane. Anything queued
        // before the failure (a Bridge coordination notice the shared terminal hides, a prompt typed mid-turn) then
        // held this prompt behind it forever. The user's own send is the retry: return to idle so the FIFO runs.
        if (_status == "error" && !IsSystemInjectedPrompt(text)) Status = "idle";

        // Record when the composer accepts the prompt, not when a queued turn eventually reaches the CLI. This makes
        // Up recall the text immediately after Send clears the composer and avoids a duplicate when FlushQueue runs.
        if (hasText) _promptHistory.Record(text);

        // Extended mode deliberately routes even an idle prompt through the FIFO. That makes the first request and
        // every later request follow the same retry bookkeeping, so a usage-limit failure cannot consume the head and
        // leave only the requests behind it to resume. App-injected Bridge/manager traffic keeps the lightweight queue.
        var extended = !AgentTeamMode && ExtendedQueueEnabled && !IsSystemInjectedPrompt(text)
            && !GoalPolicy.TryParseCommand(text, out _);
        if (extended)
        {
            QueuePrompt(text, atts, extended: true);
            if (!IsWorking && !ExtendedQueuePaused) Post(FlushQueue);
            MessageSent?.Invoke();
            return true;
        }

        // A turn is already running: queue this message (shown greyed at the bottom) and auto-send it when the turn
        // finishes - same feel as the Claude Code CLI. Multiple queued messages fire one per turn, in order.
        if (IsWorking || HasPendingDispatch || ModelRestartHoldsDispatch || _steerSubmitting || _steerQueueHold)
        {
            QueuePrompt(text, atts, extended: false);
            if (!IsWorking) Post(FlushQueue);
            MessageSent?.Invoke();
            return true;
        }
        if (SendNow(text, atts) is null)
            QueuePrompt(text, atts, extended: false);
        MessageSent?.Invoke();
        return true;
    }

    public bool HasQueued => _sendQueue.Count > 0;

    private void QueuePrompt(string text, IReadOnlyList<Attachment>? atts, bool extended, string? wireNote = null)
    {
        // Fold a second prompt into the one already pending instead of stacking another card. Only the queue head
        // owns "Send prompt now", so every card below it was unreachable except through its own X.
        // App-injected work orders are recognised by their text prefix, so
        // blending one with a user prompt would change how the combined request is handled.
        if (!extended && _sendQueue.Count > 0 && !IsSystemInjectedPrompt(text)
            && !GoalPolicy.TryParseCommand(text, out _))
        {
            var tail = _sendQueue.Last();
            if (!tail.Extended && !IsSystemInjectedPrompt(tail.Text)
                && !GoalPolicy.TryParseCommand(tail.Text, out _) && Items.Contains(tail))
            {
                tail.Text = string.IsNullOrWhiteSpace(tail.Text) ? text : $"{tail.Text}\n\n{text}";
                if (atts is { Count: > 0 })
                    tail.Attachments = tail.Attachments is { Count: > 0 } prev ? prev.Concat(atts).ToList() : atts;
                if (!string.IsNullOrEmpty(wireNote))
                    tail.WireNote = string.IsNullOrEmpty(tail.WireNote) ? wireNote : tail.WireNote + "\n" + wireNote;
                PinQueuedItemsToEnd();
                ItemsChanged?.Invoke();
                return;
            }
        }

        var q = new QueuedItem
        {
            Text = text,
            Owner = this,
            Attachments = atts,
            Extended = extended,
            IsQueueHead = _sendQueue.Count == 0,
            WireNote = wireNote,
        };
        _sendQueue.Enqueue(q);
        // Always land at the true end of the transcript — stream/tool cards keep
        // appending above any already-queued prompts via InsertBeforeQueued.
        Items.Add(q);
        PinQueuedItemsToEnd();
        RefreshQueueState();
        ItemsChanged?.Invoke();
    }

    /// <summary>Index of the first item of the pinned tail — the live <see cref="PendingItem"/> orb, then any
    /// still-queued prompts — or -1 when the transcript is all content.</summary>
    private int FirstPinnedIndex()
    {
        var index = Items.Count;
        while (index > 0 && TranscriptItems.TailRank(Items[index - 1]) > 0) index--;
        return index == Items.Count ? -1 : index;
    }

    /// <summary>Insert a root transcript item above the pinned tail, so the greyed "Queued · send when done"
    /// cards stay at the bottom and the "still thinking" orb stays directly under the newest thing said.</summary>
    private void InsertBeforeQueued(ItemVm item)
    {
        var i = FirstPinnedIndex();
        if (i < 0) Items.Add(item);
        else Items.Insert(i, item);
    }

    /// <summary>Re-park every QueuedItem at the end of Items, preserving FIFO order from _sendQueue.
    /// No-op when none exist or they are already a contiguous tail.</summary>
    private void PinQueuedItemsToEnd()
    {
        if (_sendQueue.Count == 0) return;
        var ordered = new List<QueuedItem>(_sendQueue.Count);
        foreach (var q in _sendQueue)
            if (Items.Contains(q)) ordered.Add(q);
        if (ordered.Count == 0) return;

        // Already a contiguous suffix in queue order?
        var start = Items.Count - ordered.Count;
        if (start >= 0)
        {
            var ok = true;
            for (var i = 0; i < ordered.Count; i++)
            {
                if (!ReferenceEquals(Items[start + i], ordered[i])) { ok = false; break; }
            }
            if (ok) return;
        }

        foreach (var q in ordered) Items.Remove(q);
        foreach (var q in ordered) Items.Add(q);
    }

    /// <summary>Re-number the visible FIFO and refresh every queue-derived binding after an enqueue, dispatch,
    /// cancellation, retry, or chunk-size change.</summary>
    private void RefreshQueueState()
    {
        var total = _sendQueue.Count;
        var position = 0;
        foreach (var item in _sendQueue) item.UpdateQueuePosition(++position, total);

        if (total == 0 && _activeExtendedDispatch is null)
        {
            _extendedQueuePauseReason = null;
        }

        Raise(nameof(HasQueued));
        Raise(nameof(CanSendQueuedNow));
        RaiseExtendedQueueProperties();
        MaybeScheduleGoalCheck();
    }

    /// <summary>Actually dispatch a message to the CLI. Null means rewind is holding dispatch.</summary>
    private UserItem? SendNow(string text, IReadOnlyList<Attachment>? atts, bool goalCheck = false)
        => SendNowCore(text, atts, goalCheck, plainText: false);

    private UserItem? SendNowCore(string text, IReadOnlyList<Attachment>? atts, bool goalCheck, bool plainText)
    {
        if (ModelRestartHoldsDispatch || BridgeWorkerPaused) return null;
        CancelBridgeErrorRecovery();
        CancelLimitRecovery();
        var wasStarting = _status == "starting";
        var session = _session!;
        var goalTurn = BeginGoalTurn(text, goalCheck);
        var hasText = !string.IsNullOrWhiteSpace(text);
        // Startup sessions already carry their requested model/effort in their launch options. A pre-init runtime
        // set-model request can race provider initialization, so only push it once the session is ready.
        if (!wasStarting) PushEffort();
        var memoryTurnId = Guid.NewGuid().ToString("N");
        var memoryPrompt = MemoryPrompt(text, atts);
        var userItem = new UserItem
        {
            Text = text,
            IsLocalSubmission = true,
            Attachments = atts,
            Owner = this,
            MemoryTurnId = memoryTurnId,
        };
        Items.Add(userItem);
        if (!IsPeerNotificationTurn) BridgeTaskState = "working";
        _activeMemoryTurnId = memoryTurnId;
        _activeMemoryPrompt = memoryPrompt;
        _activeMemoryAutomated = plainText || IsSystemInjectedPrompt(memoryPrompt);
        _lastLocalUserText = hasText ? GoalPolicy.TryParseCommand(text, out var goalEcho) ? goalEcho : text : null;
        _lastLocalUserAt = DateTime.UtcNow;
        if (hasText && !plainText && !IsSystemInjectedPrompt(text) && !_isTitleManual && !_hasGeneratedTitle &&
            (_title.Length == 0 || _title == Path.GetFileName(Cwd.TrimEnd('\\', '/'))))
        {
            var flat = OneLine(text);                       // truncate the one-line form, not the raw multi-line text
            Title = flat.Length > 60 ? flat[..60] + "…" : flat;
        }
        ResetLiveUsage();
        _interruptRequested = false;
        ClearTurnRateLimit();
        AuthNeeded = false;
        Status = "preparing";
        if (!goalCheck && !_sendingAutomaticContinuation && !IsPeerNotificationTurn && !IsSystemInjectedPrompt(text))
            ProjectChatTurnStarting?.Invoke();
        ItemsChanged?.Invoke();

        _checkpointTurnActive = !IsSystemInjectedPrompt(text);
        if (_checkpointTurnActive) SaveTaskProgress("running", text);
        _ = PrepareAndSendAsync(session, userItem, text, atts, hasText, goalTurn, plainText);
        return userItem;
    }

    private PromptSendTiming? _promptSendTiming;

    private async Task PrepareAndSendAsync(ICodingSession session, UserItem userItem, string text,
        IReadOnlyList<Attachment>? atts, bool hasText, GoalTurn? goalTurn, bool plainText)
    {
        // SendNow's caller must finish publishing its queue bookkeeping before an adapter can accept or reject
        // the prompt. Keep that asynchronous boundary before preparing the undo snapshot.
        await Task.Yield();
        var timing = new PromptSendTiming(Provider);
        var memoryPrompt = MemoryPrompt(text, atts);
        var memoryTask = AgentMemoryService.Instance.PrepareTurnAsync(
            MemoryContext(), userItem.MemoryTurnId, memoryPrompt, allowRecall: !plainText && !IsSystemInjectedPrompt(memoryPrompt));
        TurnRollbackCheckpoint checkpoint;
        try
        {
            // A role configured during startup must reach the initialized adapter
            // before its first objective. This also orders updates to reused workers.
            await _bridgeConfigurationApplication;
            timing.Stage("configuration_ready");
            checkpoint = await TurnRollbackCheckpoint.PrepareAsync(Cwd);
        }
        catch (Exception ex)
        {
            if (!ReferenceEquals(_session, session) || Status == "closed") return;
            CaptureMemoryDispatchFailure(userItem, ex.Message);
            FinishTaskProgress("interrupted");
            if (ReferenceEquals(_activeExtendedDispatch?.UserItem, userItem))
            {
                RequeueActiveExtendedDispatch();
                PauseExtendedQueue("prompt preparation failing", usage: false);
            }
            Status = "error";
            Items.Add(new BannerItem
            {
                Level = "error",
                Text = $"Could not prepare the prompt for {ProviderDisplay}: {ex.Message}",
            });
            ItemsChanged?.Invoke();
            return;
        }

        string? recalledMemory = null;
        try { recalledMemory = await memoryTask; }
        catch { /* a second-brain failure never blocks the provider */ }
        timing.Stage("context_ready");

        try
        {
            // MCP definitions are launch overrides. A mode switch must reconnect this same thread before the
            // next prompt, after preparation, so toggles during a running turn never kill that turn's tools.
            if (ReferenceEquals(_session, session) && _status == "preparing")
            {
                await _bridgeConfigurationApplication;
            }
        }
        catch (Exception ex)
        {
            checkpoint.AbandonBeforeDispatch();
            CaptureMemoryDispatchFailure(userItem, ex.Message);
            Status = "error";
            Items.Add(new BannerItem { Level = "error", Text = "Could not apply the chat configuration: " + ex.Message });
            ItemsChanged?.Invoke();
            return;
        }


        // The pane can close, reconnect, or lose its provider while configuration/context is preparing.
        // Never send a prompt into that stale session.
        if (!ReferenceEquals(_session, session) || session.HasExited || _status != "preparing")
        {
            checkpoint.AbandonBeforeDispatch();
            if (ReferenceEquals(_activeExtendedDispatch?.UserItem, userItem))
            {
                RequeueActiveExtendedDispatch();
                PauseExtendedQueue("the provider becoming unavailable", usage: false);
            }
            return;
        }

        if (StopManagedPreparation(userItem))
        {
            checkpoint.AbandonBeforeDispatch();
            return;
        }
        CompleteActiveRollback();
        checkpoint.Activate();
        userItem.AttachRollbackCheckpoint(checkpoint);
        _activeRollback = checkpoint;
        RefreshUndoStack();
        Status = "running";

        // App policies ride on the wire but aren't shown as the user's text.
        RefreshPeerChatAccess?.Invoke();
        var wireParts = new List<string>(5);
        if (!plainText)
        {
            // Put the delimited blocks first so resumed transcripts can strip them as app-owned preludes. The user's Bridge
            // prompt heads every message. Pinned cards lead keyword recall: a standing rule must arrive even when today's
            // prompt shares no words with it.
            if (BridgeUserPromptForTurn() is { } bridgePrompt) wireParts.Add(bridgePrompt);
            if (PinnedMemoryForTurn(text) is { } pinned) wireParts.Add(pinned);
            if (SecondBrainActive && !string.IsNullOrWhiteSpace(recalledMemory)) wireParts.Add(recalledMemory);
            wireParts.Add("[VIBECODE SECOND BRAIN - CURRENT ACCESS]\n" + MemoryAgentPolicy
                + "\n[END VIBECODE SECOND BRAIN]");
            wireParts.Add("[VIBECODE TASK CHECKPOINTS]\nFor substantial work, use chat_checkpoint at meaningful milestones and before compaction to save the current objective, constraints, completed and remaining work, and evidence references. Update it when the user changes scope. This is recovery for this conversation only. Do not report planned or uncertain actions as completed. Skip it for simple replies.\n[END VIBECODE TASK CHECKPOINTS]");
            if (TakeStagedContextNote() is { } contextNote) wireParts.Add(contextNote);
            wireParts.Add(KeepsTodoList ? TodoPolicy.TurnInstructions(Provider) : TodoPolicy.TeamTurnInstructions);
            if (_taskRecoveryPending && _taskRecoveryContext is { } recovery) wireParts.Add(recovery);
            if (Prelude is { Length: > 0 } pre) wireParts.Add(pre);
            if (ProjectChatContext?.Invoke() is { Length: > 0 } projectChats) wireParts.Add(projectChats);
            // Session prompts can be frozen or compacted. Keep regular peers aware of their tools on user turns,
            // including resumed sessions, without presenting this app-owned guide as the human's words.
            if (UsesBridgeTaskTitle && !IsSystemInjectedPrompt(text))
                wireParts.Add(BridgeMcpConnection.RegularBridgeToolGuideFor(Provider));
            // Resolve the user's current review choice at dispatch, after any old join
            // briefs. Queued assignments and subsequent goals cannot freeze a prior level.
            if (IsBridgeAgent)
                wireParts.Add(BridgeReviewPolicy.TurnInstructions(BridgeReviewLevel, IsBridgeManager));
            RefreshSavedChatTitle();
            if (!_isTitleManual && !_hasGeneratedTitle && !IsSystemInjectedPrompt(text))
                wireParts.Add("[VIBECODE CHAT TITLE]\nThis chat still needs its short name. After understanding the request below, " +
                    "call chat_set_title with a specific task summary of one to five words as your FIRST tool call (after any required tool discovery), before starting work. " +
                    BridgeMcpConnection.ChatTitleCallInstructions(Provider) +
                    "Summarize what you are about to do, not the opening words of the message. " +
                    "This built-in tool only updates the chat label; it does not edit files. Use your current turn, without another agent or extra research. " +
                    "You get one successful naming call. The title then stays fixed; only the user can rename it.");
            else if (_isTitleManual || _hasGeneratedTitle)
                wireParts.Add("[VIBECODE CHAT TITLE]\n" + PreserveChatTitleInstructions);
            // Regular bridges keep a live task title in each pane header, separate from the once-only chat name.
            // Peer notices and other app-injected turns never start a new overall task, so they get no reminder.
            if (UsesBridgeTaskTitle && !IsSystemInjectedPrompt(text))
            {
                BridgeTaskTitleChangesThisTurn = 0;
                wireParts.Add(BridgeTaskTitlePolicy.TurnReminder(BridgeHeaderTaskTitle, Provider));
            }
            if (goalTurn is { IsCheck: false }) wireParts.Add(GoalPolicy.TurnContext(goalTurn.Goal));
        }
        var appContext = PromptContext.Join(wireParts);
        var userQuery = hasText ? (GoalPolicy.TryParseCommand(text, out var goalText) ? goalText : text) : null;
        var wireText = string.Join("\n\n", new[] { appContext, userQuery }.Where(part => !string.IsNullOrWhiteSpace(part)));
        if (!plainText) Prelude = null;
        try
        {
            BeginTurnPricing();
            var content = BuildContent(wireText, !string.IsNullOrWhiteSpace(wireText), atts);
            _promptSendTiming = timing;
            timing.Dispatched(wireText.Length);
            if (session is CodexSession codex) codex.SendUserWithAppContext(content, appContext);
            else session.SendUser(content);
            // A plain model-restart continuation carries no app prelude. Keep its recovery
            // checkpoint staged until a subsequent prompt actually delivers that context.
            if (!plainText) _taskRecoveryPending = false;
        }
        catch (Exception ex)
        {
            FinishTaskProgress("interrupted");
            CaptureMemoryDispatchFailure(userItem, ex.Message);
            if (ReferenceEquals(_activeExtendedDispatch?.UserItem, userItem))
            {
                RequeueActiveExtendedDispatch();
                PauseExtendedQueue("a send failure", usage: false);
            }
            Status = "error";
            Items.Add(new BannerItem { Level = "error", Text = $"Could not send to {ProviderDisplay}: {ex.Message}" });
        }
        ItemsChanged?.Invoke();
    }

    private void CaptureMemoryDispatchFailure(UserItem userItem, string reason)
    {
        if (_activeMemoryTurnId != userItem.MemoryTurnId || _activeMemoryPrompt is not { } prompt) return;
        var turnId = _activeMemoryTurnId;
        var promote = !_activeMemoryAutomated;
        _activeMemoryTurnId = null;
        _activeMemoryPrompt = null;
        _activeMemoryAutomated = false;
        _ = AgentMemoryService.Instance.CaptureCompletedTurnAsync(
            MemoryContext(), turnId, prompt, "Prompt dispatch failed: " + reason, "error", promote);
    }

    /// <summary>Turn finished: if the user queued messages while it ran, dequeue the next and send it now.</summary>
    private void FlushQueue() => FlushQueue(allowStarting: false);

    private void FlushQueue(bool allowStarting)
    {
        if (_providerAsleep) return;   // nothing dispatches until the chat is woken; its start flushes the queue
        var canDispatch = _status == "idle" || (allowStarting && _status == "starting");
        if (!canDispatch || WaitingForBridgeRetry || ModelRestartHoldsDispatch || BridgeWorkerPaused || _steerSubmitting || _steerQueueHold) return;
        // A newcomer holding a copy of a full teammate compacts it before its first prompt (or anything else) goes out.
        if (StartCopyCompaction()) return;
        // A peer arrival only starts its own short control turn at a natural idle boundary. The user's
        // pending cards and pause state stay intact, including when their extended queue is paused.
        if (FlushPeerNotifications()) return;
        if (_sendQueue.Count == 0 || ExtendedQueuePaused) return;
        if (_session is null || _session.HasExited)
        {
            if (_sendQueue.Any(item => item.Extended))
            {
                PauseExtendedQueue("the provider becoming unavailable", usage: false);
                return;
            }
            foreach (var queued in _sendQueue) Items.Remove(queued);
            _sendQueue.Clear();
            _sendAllQueuedNowRequested = false;
            RefreshQueueState();
            return;
        }
        // Goal commands are independent objectives; preserve their turn boundaries even after Send queued now.
        if (_sendAllQueuedNowRequested && _sendQueue.Any(item => GoalPolicy.TryParseCommand(item.Text, out _)))
            _sendAllQueuedNowRequested = false;
        if (_sendAllQueuedNowRequested)
        {
            var batch = _sendQueue.ToList();
            var text = string.Join("\n\n", batch.Select(item => item.Text)
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            var allAttachments = batch.SelectMany(item => item.Attachments ?? Array.Empty<Attachment>()).ToList();
            IReadOnlyList<Attachment>? attachments = allAttachments.Count == 0 ? null : allAttachments;
            if (SendQueuedWithNotes(batch, text, attachments) is null) return;

            foreach (var item in batch)
            {
                item.IsQueueHead = false;
                Items.Remove(item);
            }
            _sendQueue.Clear();
            _sendAllQueuedNowRequested = false;
            RefreshQueueState();
            return;
        }

        var q = _sendQueue.Peek();
        if (q.Extended)
        {
            DispatchExtendedQueueChunk();
            return;
        }

        if (SendQueuedWithNotes([q], q.Text, q.Attachments) is null) return;
        _sendQueue.Dequeue();
        q.IsQueueHead = false;
        if (_sendQueue.TryPeek(out var next)) next.IsQueueHead = true;
        Items.Remove(q);            // drop the greyed placeholder; SendNow already re-added it as a real user message
        RefreshQueueState();
    }

    /// <summary>Send queued prompts with the app notes that belong to them (<see cref="QueuedItem.WireNote"/>). The notes
    /// join the Prelude for this one send, and stay with their prompts if it does not go out.</summary>
    private UserItem? SendQueuedWithNotes(IReadOnlyList<QueuedItem> batch, string text, IReadOnlyList<Attachment>? attachments)
    {
        var notes = string.Join("\n", batch.Select(item => item.WireNote).Where(note => !string.IsNullOrEmpty(note)));
        if (notes.Length == 0) return SendNow(text, attachments);
        var prelude = Prelude;
        Prelude = string.IsNullOrEmpty(prelude) ? notes : prelude + "\n" + notes;
        var sent = SendNow(text, attachments);
        if (sent is null) Prelude = prelude;
        return sent;
    }

    private void DispatchExtendedQueueChunk()
    {
        var batch = _sendQueue.TakeWhile(item => item.Extended).Take(ExtendedQueueChunkSize).ToList();
        if (batch.Count == 0) return;

        var text = ExtendedQueueChunkText(batch);
        var allAttachments = batch.SelectMany(item => item.Attachments ?? Array.Empty<Attachment>()).ToList();
        IReadOnlyList<Attachment>? attachments = allAttachments.Count == 0 ? null : allAttachments;
        var userItem = SendNow(text, attachments);
        if (userItem is null) return;

        foreach (var item in batch)
        {
            var removed = _sendQueue.Dequeue();
            if (!ReferenceEquals(removed, item))
                throw new InvalidOperationException("Extended queue FIFO changed while a chunk was dispatching.");
            item.IsQueueHead = false;
            Items.Remove(item);
        }
        if (_sendQueue.TryPeek(out var next)) next.IsQueueHead = true;
        _activeExtendedDispatch = new ExtendedQueueDispatch(batch, userItem);
        RefreshQueueState();
    }

    /// <summary>One request stays byte-for-byte familiar. A 2-3 request chunk is explicitly framed so the model
    /// handles each independent instruction in FIFO order instead of blending them into one ambiguous paragraph.</summary>
    private static string ExtendedQueueChunkText(IReadOnlyList<QueuedItem> batch)
    {
        if (batch.Count == 1) return batch[0].Text;

        var text = new StringBuilder();
        text.AppendLine($"[EXTENDED QUEUE CHUNK · {batch.Count} REQUESTS]");
        text.AppendLine("Handle each independent request below in order before ending this turn.");
        for (var i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            text.AppendLine().AppendLine($"--- REQUEST {i + 1} OF {batch.Count} ---");
            if (!string.IsNullOrWhiteSpace(item.Text)) text.AppendLine(item.Text.Trim());
            else text.AppendLine("(Attachment-only request.)");
            if (item.Attachments is { Count: > 0 })
                text.AppendLine($"Attachments for this request: {string.Join(", ", item.Attachments.Select(a => a.FileName))}");
        }
        return text.ToString().TrimEnd();
    }


    /// <summary>Normal queue heads preserve the historical "send everything" shortcut. Extended heads resume a
    /// paused conveyor or interrupt the current turn and dispatch only the next configured chunk.</summary>
    public bool SendQueuedNow(QueuedItem q)
    {
        if (_sendQueue.Count == 0 || !ReferenceEquals(_sendQueue.Peek(), q) || !CanSendQueuedNow) return false;
        if (q.Extended)
        {
            if (ExtendedQueuePaused)
            {
                ResumeExtendedQueue();
                return true;
            }
            if (_status == "starting") FlushQueue(allowStarting: true);
            else if (_status == "error") RetryQueueAfterError();
            else Interrupt();
            return true;
        }

        _sendAllQueuedNowRequested = true;
        Raise(nameof(CanSendQueuedNow));
        Raise(nameof(CanSteer));
        if (_status == "starting") FlushQueue(allowStarting: true);
        else if (_status == "error") RetryQueueAfterError();
        else Interrupt();
        return true;
    }

    /// <summary>Nothing is running after a failed turn, so there is nothing to interrupt: the user's explicit send
    /// replaces any automatic limit retry and returns the pane to idle, whose setter posts FlushQueue.</summary>
    private void RetryQueueAfterError()
    {
        CancelBridgeErrorRecovery();
        CancelLimitRecovery();
        Status = "idle";
    }

    /// <summary>Remove a still-queued message (its X) before it gets sent.</summary>
    public bool CancelQueued(QueuedItem q)
    {
        if (!_sendQueue.Contains(q)) return false;
        var wasHead = ReferenceEquals(_sendQueue.Peek(), q);
        // rebuild the queue without q (Queue has no remove)
        var kept = _sendQueue.Where(x => !ReferenceEquals(x, q)).ToList();
        _sendQueue.Clear();
        foreach (var x in kept) _sendQueue.Enqueue(x);
        q.IsQueueHead = false;
        if (wasHead && _sendQueue.TryPeek(out var next)) next.IsQueueHead = true;
        Items.Remove(q);
        if (_sendQueue.Count == 0) _sendAllQueuedNowRequested = false;
        RefreshQueueState();
        if (_status == "idle" && _sendQueue.Count > 0 && !ExtendedQueuePaused) Post(FlushQueue);
        return true;
    }

    private void PauseExtendedQueue(string reason, bool usage)
    {
        if (_sendQueue.All(item => !item.Extended) && _activeExtendedDispatch is null) return;
        _extendedQueuePauseReason = usage ? "usage" : reason;
        if (usage)
        {
            _extendedQueueNextUsageCheck = _limitRecoveryNextCheck;
            // Global chat recovery owns quota retries, including this queue's preserved head.
        }
        RefreshQueueState();
    }

    /// <summary>Manual resume button and automatic availability checks converge here. A provider result error leaves
    /// the session alive, so returning it to idle is enough to restart the ordinary FIFO dispatcher.</summary>
    public void ResumeExtendedQueue()
    {
        if (!ExtendedQueuePaused) return;
        CancelBridgeErrorRecovery();
        CancelLimitRecovery();
        _extendedQueuePauseReason = null;
        RefreshQueueState();
        if (_session is null || _session.HasExited || Status == "closed") return;
        if (_status == "error") Status = "idle"; // Status posts FlushQueue for us
        else if (_status == "idle") Post(FlushQueue);
    }

    private void RequeueActiveExtendedDispatch()
    {
        if (_activeExtendedDispatch is not { } dispatch) return;
        _activeExtendedDispatch = null;

        var pending = _sendQueue.ToList();
        _sendQueue.Clear();
        foreach (var item in dispatch.Items)
        {
            item.RetryCount++;
            _sendQueue.Enqueue(item);
            if (!Items.Contains(item)) Items.Add(item);
        }
        foreach (var item in pending) _sendQueue.Enqueue(item);
        foreach (var item in _sendQueue) item.IsQueueHead = false;
        if (_sendQueue.TryPeek(out var head)) head.IsQueueHead = true;
        // The toggle can go off while a chunk is in flight; entries coming back must obey the mode in force now,
        // otherwise a retry would resume chunked dispatch after the user switched the conveyor off.
        if (!ExtendedQueueEnabled) { CollapseExtendedQueue(); return; }
        PinQueuedItemsToEnd();
        RefreshQueueState();
    }

    internal static bool IsUsageLimitResult(JsonNode result)
    {
        return UsageLimitRecovery.IsLimitError(result);
    }

    /// <summary>Preflight permanent checkpoint failures before confirmation or Stop. A failed snapshot cannot be
    /// reconstructed later, and interrupting a running agent cannot make that prompt safely rewindable.</summary>
    internal string? RewindUnavailableReason(UserItem item)
    {
        if (_undoRequestInFlight is not null)
            return $"A rewind is already in progress for {AgentDisplay}.";
        if (_steerSubmitting)
            return "Wait for the current message to be accepted, then try rewinding again.";
        if (!Items.Contains(item) || item.RollbackCheckpoint is null)
            return "This prompt does not have a local file checkpoint.";
        foreach (var step in UndoChainTo(item))
        {
            if (step.RollbackCheckpoint?.UnavailableReason is not { } reason) continue;
            return ReferenceEquals(step, item) ? reason : "A newer prompt cannot be rewound.\n\n" + reason;
        }
        return null;
    }

    /// <summary>Make the rewind arrow a complete lifecycle action, and a real "go back to here": if this exact prompt
    /// is still running, Stop first reaches the provider's parent and child-agent turns; then every prompt after this
    /// one is unwound, newest first, before this one. Shared by normal chats and Bridge panes.</summary>
    public async Task<TurnRollbackResult> StopAndUndoPromptAsync(UserItem item)
    {
        if (RewindUnavailableReason(item) is { } unavailable)
            return new(false, 0, unavailable);

        RefreshUndoStack();
        // Going back to an older prompt takes every prompt after it along: the checkpoint engine can only unwind
        // newest-first, so the choice is to rewind the chain or to refuse the click. Refusing is what made the arrow
        // look broken three turns up.
        var chain = UndoChainTo(item);

        _undoRequestInFlight = item;
        Raise(nameof(CanSendQueuedNow));
        foreach (var step in chain) step.SetUndoInProgress(true);
        try
        {
            if (IsWorking)
            {
                if (!CanInterrupt)
                    return new(false, 0, $"Wait for {AgentDisplay} to finish preparing this prompt, then try again.");
                Interrupt(); // every provider's interrupt covers its parent turn; Codex also targets active child turns
            }

            var restored = 0;
            var undone = 0;
            foreach (var step in chain)
            {
                if (step.RollbackCheckpoint is not { } stepCheckpoint) continue;
                if (!stepCheckpoint.IsCompleted
                    && !await stepCheckpoint.WaitUntilCompletedAsync(TimeSpan.FromSeconds(30)))
                {
                    return Partial(undone, restored,
                        $"Stop was sent to {AgentDisplay}, including its subagents, but the turn has not finished "
                        + "shutting down. Try the arrow again after Stop completes.");
                }

                var stepResult = UndoOnePrompt(step, appendRewindNote: false);
                if (!stepResult.Success) return Partial(undone, restored, stepResult.Message);
                restored += stepResult.RestoredFiles;
                undone++;
            }

            if (undone > 0) AppendRewindNote();
            var prompts = undone == 1 ? "prompt" : "prompts";
            return new(true, restored, restored == 0
                ? $"Rewound {undone} {prompts}; no file changes were recorded."
                : $"Rewound {undone} {prompts} and restored {restored} file{(restored == 1 ? "" : "s")}.");
        }
        finally
        {
            foreach (var step in chain) step.SetUndoInProgress(false);
            if (ReferenceEquals(_undoRequestInFlight, item)) _undoRequestInFlight = null;
            Raise(nameof(CanSendQueuedNow));
            // Post so the caller can restore its composer before the next queued prompt takes its checkpoint.
            if (_status == "idle" && HasPendingDispatch) Post(FlushQueue);
        }
    }

    /// <summary>Restore one locally-sent prompt's verified file checkpoint. Refuses an out-of-order undo — callers
    /// wanting "go back to here" use <see cref="StopAndUndoPromptAsync"/>, which unwinds the chain in order. The
    /// window restores its composer only after this succeeds, so a conflict can never discard an unsent draft.</summary>
    public TurnRollbackResult UndoPrompt(UserItem item)
    {
        if (_undoRequestInFlight is not null || _steerSubmitting)
            return new(false, 0, "Wait for the current message or rewind to finish, then try again.");
        if (IsWorking)
            return new(false, 0, $"Wait for {AgentDisplay} to finish before undoing an earlier prompt.");
        if (!Items.Contains(item) || item.RollbackCheckpoint is null)
            return new(false, 0, "This prompt does not have a local file checkpoint.");
        RefreshUndoStack();
        if (item.UndoCascades)
            return new(false, 0, "Undo the newer prompt first. Rewinding in order keeps later file changes from being stranded on an older workspace state.");
        return UndoOnePrompt(item, appendRewindNote: true);
    }

    /// <summary>One link of the rewind. The note is appended by the caller so a chain of rewinds tells the model
    /// once that the workspace moved, instead of stacking the same paragraph onto the prelude N times.</summary>
    private TurnRollbackResult UndoOnePrompt(UserItem item, bool appendRewindNote)
    {
        CancelBridgeErrorRecovery();
        if (!Items.Contains(item) || item.RollbackCheckpoint is not { } checkpoint)
            return new(false, 0, "This prompt does not have a local file checkpoint.");

        var result = checkpoint.Rollback();
        if (!result.Success) return result;
        var removed = TrimTranscriptFrom(item);
        RefreshUndoStack();

        if (appendRewindNote) AppendRewindNote();

        foreach (var file in Files.Where(file => !File.Exists(AbsoluteArtifactPath(file.Path))).ToList())
            Files.Remove(file);
        if (SelectedFile is not null && !Files.Contains(SelectedFile))
            SelectedFile = Files.FirstOrDefault();
        else
            RefreshPreview();
        ItemsChanged?.Invoke();
        return removed == 0
            ? result
            : result with { Message = result.Message + $" Removed {removed} transcript item{(removed == 1 ? "" : "s")}." };
    }

    private void AppendRewindNote() =>
        Prelude = string.IsNullOrWhiteSpace(Prelude) ? RewindNote : Prelude + "\n\n" + RewindNote;

    /// <summary>A chain that stopped part-way. Says what actually came back rather than reporting a flat failure —
    /// the files from the prompts already unwound really are restored, and the user needs to know that.</summary>
    private TurnRollbackResult Partial(int undone, int restored, string message)
    {
        if (undone > 0) AppendRewindNote();
        return new(false, restored, undone == 0
            ? message
            : $"Rewound {undone} newer prompt{(undone == 1 ? "" : "s")} ({restored} file{(restored == 1 ? "" : "s")} " +
              $"restored), then stopped: {message}");
    }

    /// <summary>
    /// Drop the rewound prompt and everything the agent produced after it, so the visible transcript matches the
    /// restored workspace. Queued-but-unsent prompts are deliberately kept — they are the user's pending input, not
    /// output of the undone turn. Nested subagent/compact-group tools are unregistered as well, otherwise a stale
    /// tool_use id would let a late tool_result reattach to a card that is no longer displayed.
    /// </summary>
    private int TrimTranscriptFrom(UserItem item)
    {
        var index = Items.IndexOf(item);
        if (index < 0) return 0;

        var keptQueued = new List<QueuedItem>();
        var removed = 0;
        for (var i = Items.Count - 1; i >= index; i--)
        {
            if (Items[i] is QueuedItem queued)
            {
                keptQueued.Insert(0, queued);
                Items.RemoveAt(i);
                continue;
            }
            ForgetItem(Items[i]);
            Items.RemoveAt(i);
            removed++;
        }
        foreach (var queued in keptQueued) Items.Add(queued);

        // The streamed-block slots only map the turn that just ended; keeping them would let a trailing delta append
        // text to an item that is no longer in the transcript.
        _streams.Clear();
        _lastLocalUserText = null;
        Raise(nameof(HasQueued));
        Raise(nameof(CanSendQueuedNow));
        return removed;
    }

    private void ForgetItem(ItemVm item)
    {
        switch (item)
        {
            case ToolItem tool:
                _toolById.Remove(tool.Id);
                foreach (var child in tool.Children) ForgetItem(child);
                break;
            case CompactToolGroupItem group:
                foreach (var tool in group.Tools) ForgetItem(tool);
                break;
            case SubagentItem agent:
                foreach (var child in agent.Transcript) ForgetItem(child);
                Subagents.Remove(agent);
                if (ReferenceEquals(SelectedSubagent, agent)) SelectedSubagent = null;
                break;
            case PermItem perm:
                if (_pendingPerms.Remove(perm.RequestId)) perm.State = "cancelled";
                break;
        }
    }

    private void CompleteActiveRollback()
    {
        var checkpoint = _activeRollback;
        _activeRollback = null;
        if (checkpoint is null) { RefreshUndoStack(); return; }
        // Sealing a checkpoint rescans and hashes the whole eligible workspace. Inline on the dispatcher it froze
        // the window at every turn boundary (Stop, a queued send dispatching, closing a chat) for as long as the
        // scan took. Complete() is internally locked, and undo stays unavailable until the seal lands, so it can
        // run on a worker while the UI keeps painting.
        _ = Task.Run(() =>
        {
            try { checkpoint.Complete(); }
            finally { Post(RefreshUndoStack); }
        });
    }

    /// <summary>Tell each checkpointed prompt how many still-pending prompts sit after it. That count is what turns
    /// "your arrow is disabled" into "your arrow rewinds this and the N after it" — see UserItem.NewerPendingTurns.</summary>
    private void RefreshUndoStack()
    {
        var pending = Items.OfType<UserItem>()
            .Where(item => item.RollbackCheckpoint is { WasRolledBack: false })
            .ToList();
        foreach (var item in Items.OfType<UserItem>().Where(item => item.RollbackCheckpoint is not null))
        {
            var index = pending.IndexOf(item);
            item.SetNewerPendingTurns(index < 0 ? 0 : pending.Count - index - 1);
        }
    }

    /// <summary>The prompts a rewind of <paramref name="target"/> has to unwind, newest first and ending with the
    /// target itself. Only this chat's own pending prompts — a foreign blocker is left to the engine to refuse.</summary>
    private List<UserItem> UndoChainTo(UserItem target)
    {
        var pending = Items.OfType<UserItem>()
            .Where(item => item.RollbackCheckpoint is { WasRolledBack: false })
            .ToList();
        var index = pending.IndexOf(target);
        if (index < 0) return new List<UserItem> { target };
        var chain = pending.Skip(index).ToList();
        chain.Reverse();
        return chain;
    }

    private string AbsoluteArtifactPath(string path)
    {
        try { return Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(Cwd, path)); }
        catch { return path; }
    }

    /// <summary>
    /// Build the user-message content: a bare string when there are no attachments, otherwise an
    /// array of content blocks (images/documents first, text last) per the Messages API shape.
    /// </summary>
    private static JsonNode BuildContent(string text, bool hasText, IReadOnlyList<Attachment>? atts)
    {
        if (atts is null) return JsonValue.Create(text)!;
        var arr = new JsonArray();
        foreach (var a in atts)
        {
            switch (a.Kind)
            {
                case "image" when a.Data is not null:
                    arr.Add(new JsonObject
                    {
                        ["type"] = "image",
                        ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = a.MediaType ?? "image/png", ["data"] = a.Base64 },
                    });
                    break;
                case "document" when a.Data is not null:
                    arr.Add(new JsonObject
                    {
                        ["type"] = "document",
                        ["source"] = new JsonObject { ["type"] = "base64", ["media_type"] = a.MediaType ?? "application/pdf", ["data"] = a.Base64 },
                    });
                    break;
                case "text" when a.Text is not null:
                    arr.Add(new JsonObject { ["type"] = "text", ["text"] = $"Attached file `{a.FileName}`:\n\n{a.Text}" });
                    break;
            }
        }
        if (hasText) arr.Add(new JsonObject { ["type"] = "text", ["text"] = text });
        return arr;
    }

    /// <summary>Push the current effort to the CLI (runtime path is set_model carrying an effort field).</summary>
    private void PushEffort()
    {
        // A worker may be idle while its role controls are still awaiting ACKs. The role task
        // already pushes effort; another untracked flag control here would race its first objective.
        if (_bridgeLaunchConfiguration is not null || !_bridgeConfigurationApplication.IsCompleted) return;
        var target = HasEffort ? _effort : null;      // never send effort to a model that has no effort control
        if (_appliedEffort == target) return;
        _appliedEffort = target;
        // set_model carries an effort but has no field for the ultracode flag, so a Claude session applies the
        // level through apply_flag_settings instead. Sending it on every switch - not just when turning it on -
        // is what clears the flag again on the way back down to an ordinary level.
        if (_session is ClaudeSession claude)
        {
            var ultracode = ClaudeSession.IsUltracodeLevel(target);
            _ = claude.SetFlagSettingsAsync(ultracode ? "xhigh" : target, ultracode);
            return;
        }
        _ = _session?.SetModelAsync(string.IsNullOrEmpty(_model) ? null : _model, target);
    }

    public void SetEffort(string? level)
    {
        if (IsGemini) return; // Archived conversations cannot change live-provider defaults.
        Effort = level;
        foreach (var o in EffortOptions)
            o.IsSelected = string.Equals(o.Value, level, StringComparison.OrdinalIgnoreCase);
        if (IsCodex) AppSettings.Current.DefaultCodexEffort = level;
        else if (IsGlm) AppSettings.Current.DefaultGlmEffort = level;
        else AppSettings.Current.DefaultEffort = level;
        AppSettings.Current.Save();
        PushEffort();
    }

    /// <summary>Rebuild the effort picker from the currently-selected model's CLI-reported capabilities.</summary>
    /// <summary>
    /// The effort tiers a model offers, ready to bind. Static and free of session state so the session setup
    /// dialog — which runs before any session exists, off the remembered <see cref="ProviderModelCatalog"/> — offers
    /// exactly what a live pane's picker would. Two implementations of this would drift, and the symptom would be a
    /// team briefed at an effort its model never had.
    /// </summary>
    public static List<EffortChoice> EffortChoicesFor(ModelChoice? model, bool isClaude, string? current,
        string agentDisplay)
    {
        var choices = new List<EffortChoice>();
        if (model is not { SupportsEffort: true, EffortLevels.Count: > 0 }) return choices;

        var levels = model.EffortLevels.Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(EffortSortRank).ThenBy(lvl => lvl, StringComparer.OrdinalIgnoreCase).ToList();
        // Ultracode is an effort level in the CLI, not a switch beside them: "<low|medium|high|xhigh|max|
        // ultracode|auto>". It resolves to xhigh plus standing workflow orchestration, so offer it exactly
        // where xhigh exists - the same gate the CLI applies ("Fable 5, Opus 4.7+, Sonnet 5"). Appending it
        // as a real level is what keeps it mutually exclusive with the others, so the pill can never read
        // "low" while the session actually runs xhigh.
        if (isClaude && levels.Any(lvl => string.Equals(lvl, "xhigh", StringComparison.OrdinalIgnoreCase)))
            levels.Add("ultracode");
        var meterSteps = levels.Count;
        if (model.SupportsAutoMode)
            choices.Add(new EffortChoice { Value = null, Label = "Auto", Description = $"{agentDisplay} decides (default)", Rank = 0, MeterSteps = meterSteps, IsSelected = current is null });
        for (var i = 0; i < levels.Count; i++)
        {
            var lvl = levels[i];
            choices.Add(new EffortChoice
            {
                Value = lvl,
                Label = EffortLabel(lvl),
                Description = EffortDesc(lvl),
                Rank = i + 1,
                MeterSteps = meterSteps,
                IsSelected = string.Equals(lvl, current, StringComparison.OrdinalIgnoreCase),
            });
        }
        return choices;
    }

    private void RebuildEffortOptions()
    {
        EffortOptions.Clear();
        var m = CurrentModel;
        // system/init may precede the live model catalog. The role selection has
        // already been validated against these known capabilities; absence of the
        // catalog is not evidence that the selected model lacks effort support.
        if (Models.Count == 0)
        {
            var offline = BridgeAgentConfigurationPolicy.ModelsFor(Provider);
            var onDefault = string.IsNullOrEmpty(_model) || _model == "default";
            // The provider's default model, before a session says which model that is. Its "default" row carries no
            // levels, which left a sleeping chat with none: the phone showed "Loading…" and every level it sent was
            // refused. Offer the first model's levels until the session's own catalog replaces them.
            m = onDefault ? offline.FirstOrDefault(x => x.SupportsEffort && x.EffortLevels.Count > 0) : MatchSelectedModel(offline);
        }
        if (IsGlm && m?.SupportsEffort == true) Effort = GlmPreset.NormalizeEffort(_effort);
        var preview = EffortChoicesFor(m, IsClaude, _effort, AgentDisplay);
        if (preview.Count > 0 && _effort is not null
            && !preview.Any(o => string.Equals(o.Value, _effort, StringComparison.OrdinalIgnoreCase)))
            Effort = preview.Any(o => o.Value is null) ? null : preview.First(o => o.Value is not null).Value;
        else if (preview.Count > 0 && _effort is null && !preview.Any(o => o.Value is null))
            Effort = preview.First(o => o.Value is not null).Value;
        foreach (var choice in EffortChoicesFor(m, IsClaude, _effort, AgentDisplay)) EffortOptions.Add(choice);
        Raise(nameof(HasEffort));
        Raise(nameof(EffortFilled));
        Raise(nameof(EffortEmpty));
        Raise(nameof(CanFastMode));   // model list just (re)built - refresh fast-mode availability
        RaiseUltrafastProperties();
        Raise(nameof(CanToggleFastMode));
        Raise(nameof(ShowFastMode));
        Raise(nameof(FastModeHint));
    }

    private static int EffortSortRank(string lvl) => lvl.ToLowerInvariant() switch
    {
        "low" => 1,
        "medium" => 2,
        "high" => 3,
        "xhigh" => 4,
        "max" => 5,
        "ultracode" => 6,
        _ => 99,
    };
    private static string EffortLabel(string lvl) => lvl.ToLowerInvariant() switch
    {
        "xhigh" => "X-High",
        "ultracode" => "Ultracode",
        _ => lvl.Length == 0 ? lvl : char.ToUpper(lvl[0]) + lvl[1..],
    };
    private static string EffortDesc(string lvl) => lvl.ToLowerInvariant() switch
    {
        "low" => "Fastest - minimal thinking",
        "medium" => "Balanced",
        "high" => "More reasoning",
        "xhigh" => "Deep reasoning - coding default",
        "max" => "Maximum - slowest, most thorough",
        "ultracode" => "X-High + multi-agent workflows - far more tokens",
        _ => "",
    };

    public void Interrupt() => InterruptCore(pauseBridgePlan: true);

    private void InterruptCore(bool pauseBridgePlan)
    {
        if (pauseBridgePlan && BridgeWork is { } work) work.IdlePlanRemindersPaused = true;
        if (WaitingForBridgeRetry)
        {
            StopBridgeErrorRecovery();
            PauseGoal();
            BridgeTaskState = "failed";
            Items.Add(new BannerItem { Level = "info", Text = "Automatic retry cancelled. Send a message to resume." });
            Raise(nameof(Status)); // The failed task now needs an explicit retry instead of retaining its live claim.
            ItemsChanged?.Invoke();
            return;
        }
        if (WaitingForLimitReset) { CancelLimitRecovery(); PauseGoal(); return; }
        if (!CanInterrupt || _session is null || _session.HasExited) return;
        PauseGoal();
        _interruptRequested = true;
        Raise(nameof(CanSendQueuedNow));
        Raise(nameof(CanSteer));
        _ = _session.InterruptAsync();
    }

    /// <summary>Shift+Tab in the composer. The ring is exactly what both mode popups offer, bypass included: leaving
    /// it off did not keep anyone out of bypass (the pill is one click, flagged red) - it only meant the keyboard
    /// could never get back TO it, and, far worse, that one keystroke silently undid the app-wide seed. From bypass,
    /// <c>IndexOf</c> returned -1, the arithmetic landed on index 0 by accident, and because this is a deliberate
    /// pick it wrote Ask into <see cref="AppSettings.DefaultMode"/> - so a stray Shift+Tab put every future chat back
    /// on Ask with nothing on screen saying so.
    /// <para>A mode that is not on the ring at all ("dontAsk" or "acceptEdits") now
    /// starts the ring at the beginning deliberately, rather than falling through the same -1.</para></summary>
    public void CycleMode()
    {
        var order = new[] { "default", "auto", "plan", "bypassPermissions" };
        var index = Array.IndexOf(order, _mode);
        SetMode(index < 0 ? order[0] : order[(index + 1) % order.Length], remember: true);
    }

    /// <param name="remember">True when the USER picked this mode (the pill, a pane's ⋮ menu, the session-setup
    /// dialog, the phone). It becomes <see cref="AppSettings.DefaultMode"/>, so the next new chat starts there -
    /// the same thing <see cref="SetModel"/> does with the model picker. Left false on the inherit paths (a bridge
    /// peer copying its host, a supervised restart, a chat moved to another provider, the plan-approval hand-off):
    /// those are the app propagating a mode, and letting them write would mean a bridge peer silently redefined
    /// what every future chat starts as.</param>
    public void SetMode(string mode, bool remember = false)
    {
        _userMode = mode;   // remember the user's choice so a CLI re-init can't silently revert it
        Mode = mode;
        // Unconditional on purpose: skipping the write when this process's copy already matches assumed this process
        // was the only one that could have changed the file, and a second VibeCode window makes that false.
        if (remember) AppSettings.Current.SetDefaultMode(mode);
        _ = _session?.SetPermissionModeAsync(SessionMode(mode));
    }

    // VibeCode's "auto" is a CLIENT-side policy (allow edits+bash, prompt only on dangerous commands), so
    // the CLI stays in "default" and forwards every edit/bash to us. The CLI's own "auto" mode is different
    // (a server classifier that DENIES risky ops and bypasses our prompt), so we never send it. Other modes map 1:1.
    private static string ToCliMode(string mode) => mode == "auto" ? "default" : mode;
    private string SessionMode(string mode) => IsCodex ? mode : ToCliMode(mode);

    /// <summary>
    /// Refresh the popup from this chat's provider and account-specific live catalog. New-chat account/provider
    /// changes cannot replace its models or redirect model selections to another provider.
    /// </summary>
    public void RefreshModelPicker()
    {
        var ownProvider = ProviderModelCatalog.Normalize(Provider);
        // Live Claude catalogs lag new Anthropic IDs; re-merge before building the popup so Opus 5
        // appears even if this pane already loaded models before the extra was known.
        if (IsClaude && Models.Count > 0)
            ProviderModelCatalog.EnsureClaudeModelsVisible(Models);
        var catalog = Models.Count > 0
            ? (IReadOnlyList<ModelChoice>)Models.ToList()
            : ProviderModelCatalog.For(ownProvider);
        if (IsCodex)
            catalog = catalog.Where(model => !CodexSession.IsRetiredModel(model.Value)).ToList();

        PickerModels.Clear();
        foreach (var model in catalog)
            PickerModels.Add(new ModelPickerChoice { Model = model, CanApply = true });
        // Look the rows' live tok/s + latency up in the background; rows fill in through OnModelSpeedsUpdated.
        Raise(nameof(CanFastMode));
        Raise(nameof(CanToggleFastMode));
        Raise(nameof(ShowFastMode));
        Raise(nameof(FastModeHint));
        RaiseUltrafastProperties();
        ModelSpeedService.Instance.Prefetch(catalog);
    }

    private void OnModelSpeedsUpdated()
    {
        foreach (var choice in PickerModels) choice.RefreshSpeed();
    }

    /// <summary>Apply a popup choice only when it belongs to this pane's live provider.</summary>
    public void SetPickerModel(ModelPickerChoice choice)
    {
        if (!choice.CanApply
            || !string.Equals(ProviderModelCatalog.Normalize(choice.Model.Provider),
                ProviderModelCatalog.Normalize(Provider), StringComparison.OrdinalIgnoreCase))
            return;
        SetModel(choice.Value);
    }

    public void SetModel(string? model)
    {
        if (IsGemini) return; // Archived conversations cannot change live-provider defaults.
        // A vibecode: preset belongs to exactly one provider, and handing one to a different CLI does lasting
        // damage rather than nothing: Claude Code took another provider's preset id, cached it in its .claude.json,
        // and listed it as a custom model in the picker from then on. SetPickerModel already refuses a foreign
        // row, but this is the method every other caller reaches for, so the rule belongs here too.
        if (!ProviderModelCatalog.ModelBelongsTo(model, Provider)) return;
        CancelBridgeErrorRecovery();
        LeaveClaudeFallback();   // the user's choice replaces a refusal fallback
        Model = string.IsNullOrEmpty(model) ? null : model;
        if (IsCodex) AppSettings.Current.DefaultCodexModel = _model;
        else if (IsGlm) AppSettings.Current.DefaultGlmModel = _model;
        else AppSettings.Current.DefaultModel = _model;
        AppSettings.Current.Save();
        RebuildEffortOptions();                          // effort tiers are per-model
        var effortForModel = HasEffort ? _effort : null; // one combined set_model call carries model + effort
        _appliedEffort = effortForModel;
        _ = _session?.SetModelAsync(string.IsNullOrEmpty(_model) ? null : _model, effortForModel);
        // Switching to a model without xhigh drops the ultracode level (RebuildEffortOptions falls back), but
        // set_model cannot clear the CLI's ultracode flag - sync it or the new model keeps orchestrating workflows.
        if (_session is ClaudeSession claude)
        {
            var ultracode = ClaudeSession.IsUltracodeLevel(effortForModel);
            _ = claude.SetFlagSettingsAsync(ultracode ? "xhigh" : effortForModel, ultracode);
        }
    }

    public void Close()
    {
        FinishTaskProgress("interrupted");
        QueueMemoryReview("it was closed", MemoryReviewService.EventDelay);
        _checkpointTimer?.Stop();
        CancelBridgeErrorRecovery();
        AbandonHealthProbe();
        CloseAgentSwarmSettings();
        AppSettings.Changed -= OnSecondBrainSettingsChanged;
        AppSettings.Changed -= OnLimitRecoverySettingsChanged;
        SpeechService.Instance.StateChanged -= OnSpeechStateChanged;
        CancelLimitRecovery();
        _secondBrainMcp?.Dispose();
        _secondBrainMcp = null;
        CancelGoalCheck();
        _bridgeMcp?.Dispose();
        // A team pane's one terminal watches every teammate's transcript; a closed pane must stop watching them.
        if (TeamTerminal is { } teamTerminal) { TeamTerminal = null; teamTerminal.Dispose(); }
        _bridgeMcp = null;
        ClearPeerChatAccess();
        ClearPeerMailbox();
        Interlocked.Increment(ref _startVersion);   // cancel any background transcript replay / delayed token refresh
        StopWorkflowPump();                         // nothing is watching these files once the chat is gone
        var memoryContext = MemoryContext();
        var memoryTurnId = _activeMemoryTurnId;
        var memoryPrompt = _activeMemoryPrompt;
        var memoryResponse = LastTurnReplyText();
        var promoteMemory = !_activeMemoryAutomated;
        _activeMemoryTurnId = null;
        _activeMemoryPrompt = null;
        _activeMemoryAutomated = false;
        _ = FinishMemorySessionAsync(memoryContext, memoryTurnId, memoryPrompt, memoryResponse, promoteMemory);
        CommitUnfinishedUsage();
        Status = "closed";
        // A chat torn down mid-turn would otherwise leave its half-finished turn on the wall until it went stale.
        LiveTurnTelemetry.Instance.Clear(this);
        _tokenRateTimer?.Stop();
        ModelSpeedService.Instance.Updated -= OnModelSpeedsUpdated;
        if (IsClaude) AccountService.AccountsChanged -= OnAccountsChanged;   // static event: without this every closed chat is pinned
        if (IsCodex) CodexAccountService.AccountsChanged -= OnAccountsChanged;
        ApiKeyAccountService.Instance.PropertyChanged -= OnApiKeyAccountChanged;
        _session?.Dispose();
    }

    private static async Task FinishMemorySessionAsync(AgentMemoryChatContext context, string? turnId,
        string? prompt, string response, bool promote)
    {
        if (!string.IsNullOrWhiteSpace(turnId) && !string.IsNullOrWhiteSpace(prompt))
            await AgentMemoryService.Instance.CaptureCompletedTurnAsync(
                context, turnId, prompt, response, "closed", promote).ConfigureAwait(false);
        await AgentMemoryService.Instance.EndSessionAsync(context).ConfigureAwait(false);
    }

    /// <summary>Reconnect an auth-blocked pane after the account manager completes sign-in, preserving its cwd,
    /// resume id, model, mode, bridge identity, and visible transcript.</summary>
    public void RetryAfterSignIn()
    {
        if (!AuthNeeded) return;
        CancelBridgeErrorRecovery();
        CancelLimitRecovery();
        // Both branches move this chat onto a different account id, so the cached chip has to be dropped - otherwise
        // a pane that just re-signed-in keeps naming (and badging) the login it no longer runs under.
        if (IsCodex)
        {
            AccountId = CodexAccountService.Instance.ActiveId;
            if (IsCodex)
            {
                Models.Clear();
                RefreshModelPicker();
            }
            _accountLabel = null;
            _showAccountLabel = null;
            Raise(nameof(AccountLabel));
            Raise(nameof(ShowAccountLabel));
            RaiseSidebarAccountBadge();
        }
        // A Gemini chat that never got a session follows the credential just set up: a newly added API key, or the
        // Google login. One with a conversation stays put - its history lives in that credential's Gemini home.
        if (IsGemini && SessionId is null)
        {
            AccountId = ApiKeyAccountService.Instance.SelectedFor("gemini")?.Id ?? "";
            _accountLabel = null;
            _showAccountLabel = null;
            Raise(nameof(AccountLabel));
            Raise(nameof(ShowAccountLabel));
            Raise(nameof(CostText));
            RaiseSidebarAccountBadge();
        }
        _session?.Dispose();
        _session = null;
        AuthNeeded = false;
        Status = "starting";
        Items.Add(new DividerItem { Label = $"Signed in · reconnecting {AgentDisplay}" });
        Start();
    }

    // ---------------- permissions ----------------

    private void OnPermissionRequested(PermissionRequest req)
    {
        // A chat muted after it started is still holding the Second Brain servers it launched with, so the agent can
        // keep querying a brain the user has switched off - and reading it back in is the half that muting is usually
        // for. Refuse those calls here, above every auto-approve branch, so bypass and auto cannot wave them through.
        if (!SecondBrainActive && IsSecondBrainTool(req.ToolName))
        {
            _session?.RespondPermission(req.RequestId, new JsonObject
            {
                ["behavior"] = "deny",
                ["message"] = MemoryAgentPolicy,
                ["interrupt"] = false,
            }, req.ToolUseId);
            Items.Add(new BannerItem
            {
                Level = "warn",
                Text = $"{req.ToolName} blocked - {MemoryAgentPolicy}",
            });
            ItemsChanged?.Invoke();
            return;
        }

        // Questions/plans are interactive prompts, not tool permissions - always surface them.
        var interactive = req.ToolName is "AskUserQuestion" or "ExitPlanMode";

        // The built-in naming tool only sets this chat's label once. It must work in Plan/Ask modes too.
        // Match our exact managed server identity; a third-party tool with the same suffix is not trusted.
        if (BridgeMcpConnection.IsChatTitlePermission(Provider, req.ToolName, req.Input)) { AutoAllow(req); return; }
        if (BridgeMcpConnection.IsTaskCheckpointPermission(Provider, req.ToolName, req.Input)) { AutoAllow(req); return; }
        if (BridgeMcpConnection.IsTodoPermission(Provider, req.ToolName, req.Input)) { AutoAllow(req); return; }

        // Bypass: auto-approve everything (the CLI usually already skips prompts in bypass; this is the safety net).
        if (_mode == "bypassPermissions" && !interactive) { AutoAllow(req); return; }

        // Enforce "accept edits" for adapters that send individual permission requests;
        // approve only file mutation tools so choosing "accept edits" after a plan can never imply shell yolo.
        if (_mode == "acceptEdits" && !interactive && IsFileEditTool(req.ToolName))
        {
            AutoAllow(req);
            return;
        }

        // Auto: let Claude edit files and run bash freely - only stop for a genuinely dangerous command.
        if (_mode == "auto" && !interactive)
        {
            if (IsCodex && !req.IntegrityVerified)
            {
                if (!_autoApprovalIntegrityWarningShown)
                {
                    _autoApprovalIntegrityWarningShown = true;
                    Items.Add(new BannerItem
                    {
                        Level = "warn",
                        Text = "Auto approval paused because VibeCode could not verify this Codex runtime/request. " +
                               "Review the permission manually. " + (req.DecisionReason ?? "Integrity validation failed."),
                    });
                }
            }
            else
            {
                // Every shell tool, not just "Bash" - on Windows the CLI's shell tool is named "PowerShell", and
                // matching only "Bash" left cmd null, so Auto mode waved through PowerShell commands unchecked.
                var cmd = ToolItem.IsShellTool(req.ToolName) ? req.Input?["command"]?.GetValue<string>() : null;
                if (!IsDangerousBash(cmd)) { AutoAllow(req); return; }
                // a dangerous command falls through and shows a permission card
            }
        }

        var item = new PermItem
        {
            RequestId = req.RequestId,
            ToolName = req.ToolName,
            Input = req.Input,
            Suggestions = req.Suggestions,
            ToolUseId = req.ToolUseId,
            Owner = this,   // answer through the chat that raised it (matters for bridge panes, not just ActiveChat)
        };
        if (item.IsEdit && req.Input is JsonObject io)
            foreach (var l in Diff.Lines(io["old_string"]?.GetValue<string>() ?? "", io["new_string"]?.GetValue<string>() ?? ""))
                item.DiffLines.Add(l);
        if (item.Kind == "question" && req.Input?["questions"] is JsonArray questions)
        {
            foreach (var q in questions.OfType<JsonObject>())
            {
                var entry = new QuestionEntry
                {
                    Id = NodeString(q["id"]),
                    Question = q["question"]?.GetValue<string>() ?? "",
                    MultiSelect = q["multiSelect"]?.GetValue<bool>() ?? false,
                };
                foreach (var o in (q["options"] as JsonArray ?? new JsonArray()))
                {
                    if (o is JsonObject oo)
                        entry.Options.Add(new QuestionOption { Label = oo["label"]?.GetValue<string>() ?? "", Description = oo["description"]?.GetValue<string>() });
                    else if (o is JsonValue ov)
                        entry.Options.Add(new QuestionOption { Label = ov.GetValue<string>() });
                }
                item.Questions.Add(entry);
            }
        }
        _pendingPerms[req.RequestId] = item;
        Items.Add(item);
        AttentionNeeded?.Invoke();
        NotificationService.NotifyAwaitingUser(this, item);   // opt-in toast; silent while the chat is on screen
        ItemsChanged?.Invoke();
    }

    /// <summary>Approve a tool without showing a card (used by bypass / auto).</summary>
    private void AutoAllow(PermissionRequest req) =>
        _session?.RespondPermission(req.RequestId,
            new JsonObject { ["behavior"] = "allow", ["updatedInput"] = req.Input?.DeepClone() },
            req.ToolUseId);

    private static bool IsFileEditTool(string toolName) => toolName is
        "Edit" or "Write" or "MultiEdit" or "NotebookEdit" or "CodexEdit";

    private static bool IsSecondBrainTool(string? toolName) => AgentMemoryService.IsManagedTool(toolName);

    // Commands that "take control of the machine" - in Auto mode these still ask; everything else runs freely.
    // Seeded from Claude Code's own auto-mode "blocked by default" taxonomy; tune to taste.
    private static readonly System.Text.RegularExpressions.Regex[] DangerousBash =
        new[]
        {
            @"\brm\s+-[a-z]*[rf]",                       // rm -rf / -fr / -r (recursive/forced delete)
            @"\b(sudo|doas)\b", @"\bsu\s",               // privilege escalation
            @"\bdd\b", @"\bmkfs", @"\bfdisk\b", @"\bdiskpart\b", @"\bformat\s+[a-z]:", // disk / filesystem
            @"\b(shutdown|reboot|halt|poweroff)\b",      // power
            @"[|]\s*(sudo\s+)?(bash|sh|zsh|python[0-9.]*|node|pwsh|powershell)\b", // curl ... | sh  (pipe-to-shell)
            @"\bgit\s+push\b[^\n]*(--force\b|\s-f\b)",   // force push
            @">\s*/dev/[sh]d", @"\bof=/dev/",            // writing raw devices
            @"\bchmod\s+-R?\s*777\s+/", @"\bchown\s+-R\s+[^\s]+\s+/", // recursive perms on root
            @"\b(terraform|pulumi|cdk)\s+destroy\b",     // infra teardown
            @"\breg\s+delete\b", @"\brd\s+/s\b", @"\bdel\s+/[a-z]*[sq]", // windows destructive
            // PowerShell equivalents (the Windows shell tool). -Recurse is the "rm -rf" of PowerShell; a bare
            // -Force on one file is routine, so it is deliberately NOT enough on its own.
            @"\bRemove-Item\b[^\n]*\s-Recurse\b", @"\b(ri|rmdir)\b[^\n]*\s-Recurse\b",
            @"\b(Format-Volume|Clear-Disk|Initialize-Disk|Remove-Partition)\b",
            @"\b(Stop-Computer|Restart-Computer)\b",
            @"\bStart-Process\b[^\n]*-Verb\s+RunAs\b",   // elevation
            @"\bSet-ExecutionPolicy\b",
            @"\b(iwr|irm|Invoke-WebRequest|Invoke-RestMethod)\b[^\n]*[|][^\n]*\b(iex|Invoke-Expression)\b", // download-and-run
            @":\s*\(\s*\)\s*\{\s*:\s*\|", @"\bmkfs",      // fork bomb / mkfs
            @"\b(mv|cp)\s+[^\n]*\s+/(bin|boot|etc|usr|sys|lib)\b", // clobbering system dirs
        }
        .Select(p => new System.Text.RegularExpressions.Regex(p, System.Text.RegularExpressions.RegexOptions.IgnoreCase))
        .ToArray();

    private static bool IsDangerousBash(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return false;
        foreach (var rx in DangerousBash) if (rx.IsMatch(command)) return true;
        return false;
    }

    public void RespondPermission(PermItem item, bool allow, bool always = false, string? denyMessage = null)
    {
        if (!SecondBrainActive && IsSecondBrainTool(item.ToolName)) { allow = false; denyMessage = MemoryAgentPolicy; }
        if (!_pendingPerms.Remove(item.RequestId)) return;
        JsonObject result;
        if (allow)
        {
            result = new JsonObject { ["behavior"] = "allow", ["updatedInput"] = item.Input?.DeepClone() };
            if (always && item.Suggestions is JsonArray s && s.Count > 0)
                result["updatedPermissions"] = s.DeepClone();
            item.State = "allow";
        }
        else
        {
            result = new JsonObject
            {
                ["behavior"] = "deny",
                ["message"] = string.IsNullOrWhiteSpace(denyMessage) ? "The user declined this action." : denyMessage,
                ["interrupt"] = false,
            };
            item.State = "deny";
        }
        _session?.RespondPermission(item.RequestId, result, item.ToolUseId);
    }

    public void AnswerQuestion(PermItem item)
    {
        if (!_pendingPerms.Remove(item.RequestId)) return;
        var answers = new JsonObject();
        foreach (var q in item.Questions)
        {
            var chosen = q.Options.Where(o => o.Selected).Select(o => o.Label).ToList();
            if (!string.IsNullOrWhiteSpace(q.Custom)) chosen.Add(q.Custom.Trim());
            // Codex answers each question id with a list; Claude's AskUserQuestion takes question text -> one string.
            if (IsCodex && q.Id is { Length: > 0 } id)
                answers[id] = new JsonArray(chosen.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray());
            else
                answers[q.Question] = string.Join(", ", chosen);
        }
        var updated = item.Input?.DeepClone() as JsonObject ?? new JsonObject();
        updated["answers"] = answers;
        item.State = "allow";
        _session?.RespondPermission(item.RequestId, new JsonObject { ["behavior"] = "allow", ["updatedInput"] = updated }, item.ToolUseId);
    }

    public void DecidePlan(PermItem item, bool approve, bool autoAccept, string? feedback)
    {
        if (approve)
        {
            RespondPermission(item, allow: true);
            SetMode(autoAccept ? "acceptEdits" : "default");
        }
        else
        {
            var msg = "Stay in plan mode - the user wants to keep refining the plan.";
            if (!string.IsNullOrWhiteSpace(feedback)) msg += $"\n\nUser feedback: {feedback!.Trim()}";
            RespondPermission(item, allow: false, denyMessage: msg);
        }
    }

    // ---------------- ingest ----------------

    private IList<ItemVm> Container(string? parentToolUseId, string? subagentThreadId = null)
    {
        if (!string.IsNullOrWhiteSpace(subagentThreadId))
            return EnsureSubagent(subagentThreadId!).Transcript;
        if (parentToolUseId is not null && _toolById.TryGetValue(parentToolUseId, out var parent))
        {
            // A subagent's card stays as the user left it. Its streamed work used to force the card open, so every
            // fan-out unrolled each worker's whole transcript into the conversation; the header's live progress line
            // still shows it working, and the transcript is one click away.
            parent.IsAgent = true;
            return parent.Children;
        }
        return Items;
    }

    /// <summary>Append to a container, keeping any root-level QueuedItems pinned at the bottom.</summary>
    private void AppendToContainer(IList<ItemVm> container, ItemVm item)
    {
        if (ReferenceEquals(container, Items)) InsertBeforeQueued(item);
        else container.Add(item);
    }

    private void IngestSdk(JsonNode m)
    {
        if (Status == "closed") return;
        _promptSendTiming?.Observe(m);
        if (IsGlm) AdoptGlmAccount(m["glm_account_id"]?.GetValue<string>());
        var type = m["type"]?.GetValue<string>();
        // After an unfinished turn has been saved, queued envelopes from that turn cannot recreate its
        // live row. A new normal or compaction dispatch re-enables usage capture.
        if (_unfinishedUsageRecorded && (type is "assistant" or "stream_event" or "result"
            || (type == "system" && NodeString(m["subtype"]) is "usage_update" or "codex_usage_checkpoint" or "turn_activity"))) return;
        var subagentThreadId = NodeString(m["subagent_thread_id"]);
        switch (type)
        {
            case "system": ApplySystem(m, subagentThreadId); break;
            case "assistant":
                if (m["is_replay"]?.GetValue<bool>() != true) RecordAssistantActivity();
                if (IsClaude)
                {
                    var rootThread = subagentThreadId is null && NodeString(m["parent_tool_use_id"]) is null;
                    var liveRootThread = rootThread && m["is_replay"]?.GetValue<bool>() != true;
                    CaptureClaudeAssistantUsage(m["message"], mainThread: rootThread);
                    if (rootThread) NoteClaudeRateLimit(m);
                }
                IngestMessagePayload("assistant", m["message"]!, NodeString(m["parent_tool_use_id"]), live: m["is_replay"]?.GetValue<bool>() != true,
                    subagentThreadId);
                break;
            case "user": ApplyUser(m, live: m["is_replay"]?.GetValue<bool>() != true, subagentThreadId); break;
            case "stream_event": ApplyStreamEvent(m); break;
            case "rate_limit_event": NoteClaudeRateLimit(m); break;
            case "tool_progress":
                {
                    if (m["tool_use_id"]?.GetValue<string>() is { } id && _toolById.TryGetValue(id, out var t))
                        t.Elapsed = DoubleOrZero(m["elapsed_time_seconds"]);
                    break;
                }
            case "tool_use_summary":
                {
                    var ids = m["preceding_tool_use_ids"] as JsonArray;
                    if (ids?.LastOrDefault()?.GetValue<string>() is { } lastId && _toolById.TryGetValue(lastId, out var t))
                        t.SummaryOverride = m["summary"]?.GetValue<string>();
                    break;
                }
            // Only a ROOT result ends the turn. A result scoped to a live Agent tool_use is a subagent finishing;
            // treating it as terminal would end the root turn and release queued prompts while the agent is still
            // editing. The id must
            // name a tool we know — an unrecognized parent is treated as terminal so no envelope shape can hang a turn.
            case "result":
                if (m["parent_tool_use_id"]?.GetValue<string>() is { } resultParent
                    && _toolById.ContainsKey(resultParent)) break;
                ApplyResult(m);
                break;
        }
        // Child-thread collections notify their inspector directly. Do not yank the root conversation to the bottom
        // every time a Codex worker streams a token or tool event while the user is reading the parent transcript.
        if (subagentThreadId is null) ItemsChanged?.Invoke();
    }

    private void ApplySystem(JsonNode m, string? subagentThreadId = null)
    {
        switch (m["subtype"]?.GetValue<string>())
        {
            case "history_loading":
                if (subagentThreadId is null) IsLoadingHistory = true;
                break;
            case "history_loaded":
                if (subagentThreadId is null) IsLoadingHistory = false;
                break;
            case "model_refusal_fallback":
                if (IsClaude && subagentThreadId is null && m["parent_tool_use_id"] is null
                    && (SessionId is null || NodeString(m["session_id"]) is null
                        || NodeString(m["session_id"]) == SessionId)
                    && NodeString(m["direction"]) is "retry" or "sticky")
                {
                    var originalModel = ClaudeModelCatalog.CanonicalId(NodeString(m["original_model"]));
                    var currentModel = ClaudeModelCatalog.CanonicalId(Model);
                    if (NodeString(m["fallback_model"]) is { Length: > 0 } fallbackModel
                        && (currentModel == originalModel || currentModel is "" or "default" or "opus"
                            && originalModel == ClaudeModelCatalog.Opus))
                        ShowClaudeFallback(fallbackModel);
                }
                break;
            case "codex_late_usage":
                if (IsCodex) CommitLateCodexUsage(m);
                break;
            case "codex_usage_checkpoint":
                {
                    if (!IsCodex) break;
                    var usage = UsageOf(m["usage"]);
                    if (usage.HasTokens)
                    {
                        TrackTokenUsage(usage);
                        var model = NodeString(m["model"]);
                        TotalIn += usage.TotalIn;
                        TotalOut += usage.Output;
                        TotalTokens += usage.Total;
                        var cost = UsagePricing.Estimate(model, m["usage"], _costTierForTurn);
                        _estCost += cost;
                        LogTurnUsage(usage.Input, usage.CacheWrite, usage.CacheRead, usage.Output, cost, reported: false, model: model);
                    }
                    ResetLiveUsage();
                    Raise(nameof(CostText));
                    break;
                }
            case "codex_credits_available":
                if (IsCodex)
                    InsertBeforeQueued(new BannerItem
                    {
                        Level = "info",
                        Text = NodeString(m["message"])
                        ?? "Retrying with your available Codex credits."
                    });
                break;
            case "codex_reserve_activated":
                {
                    if (!IsCodex || NodeString(m["model"]) != CodexReserveFallback.ModelId) break;
                    if (!Models.Any(model => model.Value == CodexReserveFallback.ModelId))
                        Models.Add(new ModelChoice
                        {
                            Provider = "codex",
                            Value = CodexReserveFallback.ModelId,
                            ResolvedModel = CodexReserveFallback.ModelId,
                            Display = "GPT Reserve",
                            Description = "Fallback using this account's separate GPT Reserve allowance.",
                            EffortLevels = (m["supportedEffortLevels"] as JsonArray)?.Select(NodeString).OfType<string>().ToList() ?? [],
                            SupportsEffort = true,
                            SupportsAutoMode = true,
                        });
                    // This is a per-chat recovery, not a change to the user's default model for future chats.
                    Model = CodexReserveFallback.ModelId;
                    _costModelForTurn = CodexReserveFallback.ModelId;
                    _costTierForTurn = "standard";
                    Effort = NodeString(m["effort"]);
                    _appliedEffort = _effort;
                    RebuildEffortOptions();
                    RefreshModelPicker();
                    InsertBeforeQueued(new BannerItem { Level = "info", Text = NodeString(m["message"]) ?? "Switched to GPT Reserve." });
                    break;
                }
            case "init":
                SessionId = m["session_id"]?.GetValue<string>();
                if (_checkpointTurnActive) SaveTaskProgress("running");
                ShowTaskRecovery();
                if (_bridgeLaunchConfiguration is null)
                {
                    ObserveClaudeRunningModel(m["model"]?.GetValue<string>());
                    Model = m["model"]?.GetValue<string>();
                    if (IsGlm && m["effort"] is { } glmEffort) Effort = glmEffort.GetValue<string>();
                }
                var cliMode = m["permissionMode"]?.GetValue<string>() ?? "default";
                // The CLI re-inits (and resets the mode to default) after a set_model - e.g. when you
                // change the model or push effort. Don't let that stomp a mode the user chose: re-assert it.
                if (_userMode is not null)
                {
                    Mode = _userMode;                                    // keep the user's chosen VibeCode mode
                    var desired = SessionMode(_userMode);
                    if (desired != cliMode) _ = _session?.SetPermissionModeAsync(desired);
                }
                else
                {
                    Mode = cliMode;
                }
                RebuildEffortOptions();
                if (Status == "starting") Status = "idle";
                break;
            case "turn_activity":
                // Protocol liveness is authoritative. In particular, Codex can multiplex child threads over the
                // parent connection; a live parent/child must be able to restore Stop after any stale UI transition.
                // Claude reports only its ROOT turn here on purpose: its background (run_in_background) children
                // outlive the turn, and counting them would hold the chat at "running" until every subagent ended -
                // leaving Stop/send-now, which interrupt, as the only way back to the composer. Those children stay
                // visible through the Subagents roster while the chat is idle and accepting messages.
                if (m["active"]?.GetValue<bool>() == true && Status != "closed") Status = "running";
                Raise(nameof(CanSteer));
                break;
            case "subagent_update":
                ApplySubagentUpdate(m["agents"] as JsonArray);
                break;
            case "compact_boundary":
                if (subagentThreadId is null)
                {
                    StageTaskRecovery();
                    OnContextCompacted();
                }
                if (subagentThreadId is null && _manualCompactCommand is not null) _manualCompactSucceeded = true;
                AppendToContainer(Container(null, subagentThreadId), new DividerItem { Label = "Context compacted" });
                break;
            case "resume_boundary":
                AppendToContainer(Container(null, subagentThreadId), new DividerItem { Label = $"Resumed {AgentDisplay} thread" });
                break;
            case "permission_denied":
                // Older saved transcripts misclassified this startup notice as a denial. Hide it on replay too.
                if (m["tool_name"]?.ToString() == "Codex"
                    && CodexWarningPolicy.IsUnstableFeatureNotice((m["message"] ?? m["decision_reason"])?.ToString())) break;
                Items.Add(new BannerItem { Level = "warn", Text = $"{m["tool_name"]} auto-denied - {m["message"] ?? m["decision_reason"] ?? "permission rule"}" });
                break;
            case "provider_warning":
                Items.Add(new BannerItem { Level = "warn", Text = $"{m["tool_name"]} warning - {m["message"]}" });
                break;
            case "task_started":
                {
                    // A Workflow's tool input is its own source code, so without this the card is titled with several
                    // KB of JavaScript until the first progress event lands. The CLI names the run up front - use it.
                    if (m["tool_use_id"]?.GetValue<string>() is { } startId
                        && _toolById.TryGetValue(startId, out var started)
                        && m["task_type"]?.GetValue<string>() == "local_workflow")
                    {
                        started.TaskId = m["task_id"]?.GetValue<string>();
                        var run = started.Workflow ??= new WorkflowRun();
                        run.Name = m["workflow_name"]?.GetValue<string>() ?? run.Name;
                        run.Description = m["description"]?.GetValue<string>() ?? run.Description;
                        if (run.Title is { Length: > 0 } title && title != "Workflow") started.SummaryOverride = title;
                    }
                    break;
                }
            case "task_progress":
                {
                    if (m["tool_use_id"]?.GetValue<string>() is { } id && _toolById.TryGetValue(id, out var t))
                    {
                        var usage = m["usage"];
                        var tokens = DoubleOrZero(usage?["total_tokens"]);
                        var uses = DoubleOrZero(usage?["tool_uses"]);
                        var last = m["last_tool_name"]?.GetValue<string>();
                        // A multi-agent Workflow reports its whole phase/agent tree here. It used to be thrown away,
                        // leaving a token counter as the only sign of what a fleet of agents was doing.
                        // NOTE: the array rides on only SOME progress events, so a bare one must not clear the tree.
                        if (m["workflow_progress"] is JsonArray progress && progress.Count > 0)
                        {
                            t.TaskId ??= m["task_id"]?.GetValue<string>();
                            var run = t.Workflow ??= new WorkflowRun();
                            run.Apply(progress);
                            if (m["summary"]?.GetValue<string>() is { Length: > 0 } summary) run.Description = summary;
                            if (run.Title is { Length: > 0 } title && title != "Workflow") t.SummaryOverride = title;
                            SyncWorkflowSubagents(t);
                        }
                        // The tree already says how far along the run is; the raw counters would only repeat it worse.
                        t.ProgressText = t.Workflow is { AgentCount: > 0 } live
                            ? live.Headline
                            : $"{tokens / 1000:0.0}k tokens · {uses:0} tool uses{(last is null ? "" : $" · → {last}")}";
                    }
                    break;
                }
            case "task_updated":
                {
                    // Nothing else marks the last agent finished: the run ends without a final progress snapshot, so
                    // the tree would keep a spinner turning on an agent that stopped minutes ago.
                    if (m["patch"]?["status"]?.GetValue<string>() is "completed" or "failed"
                        && m["task_id"]?.GetValue<string>() is { } endedId)
                        foreach (var tool in _toolById.Values)
                            if (tool.Workflow is { Finished: false } finishing && tool.TaskId == endedId)
                            {
                                finishing.Complete();
                                tool.ProgressText = finishing.Headline;
                                // Same reason the tree needs Complete(): no final snapshot arrives, so without this the
                                // roster keeps counting agents as active long after the run ended.
                                SyncWorkflowSubagents(tool);
                            }
                    break;
                }
            case "thinking_tokens":
                ThinkingTokens = DoubleOrZero(m["estimated_tokens"]);
                break;
            case "usage_update":
                _liveCostEstimate = UsagePricing.Number(m["usage"]?["estimated_cost_usd"]);
                SetLiveUsage(UsageOf(m["usage"]));
                UpdateContext(m["usage"], null);
                break;
            case "artifact_update":
                if (m["paths"] is JsonArray paths)
                    foreach (var path in paths.Select(x => x?.GetValue<string>()).OfType<string>()) TrackArtifact(path);
                break;
            case "todo_update":
                if (m["todos"] is JsonArray todos) ReplaceTodos(todos);
                break;
            case "api_retry":
                {
                    // The CLI emits this while backing off after an API error/overload. Field names vary
                    // by build (retryAttempt/maxRetries/retryInMs vs attempt/max_retries/retry_delay_ms).
                    // Read defensively - never throw mid-turn if a field is a string or missing.
                    int attempt = NumOrZero(m["retryAttempt"]); if (attempt == 0) attempt = NumOrZero(m["attempt"]);
                    int max = NumOrZero(m["maxRetries"]); if (max == 0) max = NumOrZero(m["max_retries"]);
                    int status = NumOrZero(m["status"]);
                    var note = "retrying" + (attempt > 0 ? max > 0 ? $" {attempt}/{max}" : $" (attempt {attempt})" : "");
                    if (status == 429) note += " · rate limited";
                    else if (status >= 500) note += " · overloaded";
                    else if (status > 0) note += $" · HTTP {status}";
                    _retryNote = note;
                    Raise(nameof(WorkingText));
                    Raise(nameof(WorkingStatus));
                    break;
                }
        }
    }

    private void ApplySubagentUpdate(JsonArray? snapshot)
    {
        if (snapshot is null) return;
        var byId = Subagents.ToDictionary(a => a.ThreadId, StringComparer.Ordinal);
        var byParentTool = Subagents
            .Where(a => !string.IsNullOrWhiteSpace(a.ParentToolUseId))
            .GroupBy(a => a.ParentToolUseId!, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sourceOrder = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in snapshot.OfType<JsonObject>())
        {
            var threadId = NodeString(node["thread_id"]);
            if (string.IsNullOrWhiteSpace(threadId) || !seen.Add(threadId)) continue;
            var parentToolUseId = NodeString(node["parent_tool_use_id"]);
            sourceOrder[threadId] = sourceOrder.Count;
            if (!byId.TryGetValue(threadId, out var agent))
            {
                // Claude replaces its provisional tool-use id with a background task id. Reconcile by the stable
                // parent tool instead of replacing the row (which would close an inspector the user is reading).
                if (!string.IsNullOrWhiteSpace(parentToolUseId)
                    && byParentTool.TryGetValue(parentToolUseId!, out agent))
                {
                    byId.Remove(agent.ThreadId);
                    agent.ThreadId = threadId;
                }
                else
                {
                    agent = EnsureSubagent(threadId);
                }
                byId[threadId] = agent;
            }

            if (!string.IsNullOrWhiteSpace(parentToolUseId))
            {
                agent.ParentToolUseId = parentToolUseId;
                byParentTool[parentToolUseId!] = agent;
                if (_toolById.TryGetValue(parentToolUseId!, out var parentTool))
                    agent.UseTranscript(parentTool.Children);
            }
            agent.Label = node["label"]?.GetValue<string>() ?? agent.Label;
            agent.Task = node["task"]?.GetValue<string>() ?? agent.Task;
            agent.Activity = node["activity"]?.GetValue<string>() ?? agent.Activity;
            agent.Status = node["status"]?.GetValue<string>() ?? agent.Status;
            agent.ApplyReportedResult(NodeString(node["report"]));
        }
        // This snapshot is authoritative for the provider's OWN rows. Workflow agents are announced on a different
        // channel and never appear in it, so treating their absence as "gone" would delete them the instant any
        // ordinary subagent event arrived.
        foreach (var stale in Subagents.Where(a => !a.FromWorkflow && !seen.Contains(a.ThreadId)).ToList())
        {
            if (IsCodex && stale.IsActive) { stale.Status = "notFound"; stale.Activity = "No longer available"; }
            Subagents.Remove(stale);
            if (ReferenceEquals(SelectedSubagent, stale)) SelectedSubagent = null;
        }

        ReorderSubagentsLiveFirst(sourceOrder);
        RaiseSubagentRosterProperties();
    }

    /// <summary>
    /// Keep live work immediately visible while retaining a stable order within each status group.
    ///
    /// <paramref name="sourceOrder"/> is the provider's own ordering of the rows it just reported. A row it has never
    /// heard of — a workflow agent — sorts after those, keeping the relative order it already had (OrderBy is
    /// stable), which for a Workflow is the script's own phase-then-fan-out order. It must be a LOOKUP rather than an
    /// index: the map used to be total only because every row missing from the snapshot had just been pruned, and
    /// workflow rows deliberately survive that.
    /// </summary>
    private void ReorderSubagentsLiveFirst(IReadOnlyDictionary<string, int>? sourceOrder)
    {
        var ordered = Subagents
            .OrderBy(a => a.IsActive ? 0 : 1)
            .ThenBy(a => sourceOrder is not null && sourceOrder.TryGetValue(a.ThreadId, out var order)
                ? order
                : int.MaxValue)
            .ToList();
        for (var targetIndex = 0; targetIndex < ordered.Count; targetIndex++)
        {
            var currentIndex = Subagents.IndexOf(ordered[targetIndex]);
            if (currentIndex != targetIndex) Subagents.Move(currentIndex, targetIndex);
        }
    }

    /// <summary>
    /// Mirror a Workflow's agents into the Subagents roster.
    ///
    /// A Workflow fans out real child sessions — often a dozen of them — but the CLI reports them ONLY inside
    /// <c>task_progress.workflow_progress</c>, which drives the run's card in the transcript. Nothing about them ever
    /// reaches the subagent snapshot that the roster, its header count and the ⋮ Subagents menu are built from, so
    /// the one place a user goes to ask "what is running right now" answered "none" while sixteen agents worked.
    /// They belong in both: the card is the run's shape, the roster is every child this chat has going.
    ///
    /// Rows are keyed by the workflow tool plus the agent's own phase/index rather than by anything the CLI calls a
    /// thread id, because it never gives us one — and that key has to stay stable across snapshots, since every
    /// progress event re-sends the whole tree.
    /// </summary>
    private void SyncWorkflowSubagents(ToolItem tool)
    {
        if (tool.Workflow is not { } run) return;
        var added = false;
        foreach (var phase in run.Phases)
            foreach (var agent in phase.Agents)
            {
                var threadId = $"workflow:{tool.Id}:{phase.Index}:{agent.Index}";
                var row = Subagents.FirstOrDefault(a =>
                    string.Equals(a.ThreadId, threadId, StringComparison.Ordinal));
                if (row is null)
                {
                    row = new SubagentItem { ThreadId = threadId, FromWorkflow = true };
                    Subagents.Add(row);
                    added = true;
                }
                if (agent.Label is { Length: > 0 } label) row.Label = label;
                if (agent.PromptPreview is { Length: > 0 } prompt) row.Task = prompt;
                // The run names its own agents, and that name is what its transcript file on disk is called. It is the
                // ONLY sound link between this row and that file: agents do not start in the order the script lists
                // them (a six-agent parallel() on this machine started in the order 3,1,4,2,6,5), so pairing the Nth row
                // with the Nth agent in the journal put every transcript under someone else's label.
                if (agent.AgentId is { Length: > 0 } agentId) row.WorkflowAgentId = agentId;
                // The phase is what tells one of a dozen agents apart at a glance; the stats say how far it has got.
                row.Activity = string.Join(" · ", new[] { phase.Title, agent.Stats }.Where(s => s.Length > 0));
                var reported = agent.State switch
                {
                    "done" => "completed",
                    "error" => "errored",
                    _ => "running",
                };
                // Never walk a finished agent back to running. A workflow agent runs exactly once, so a snapshot that
                // still shows it in flight is simply older news than the journal that already saw it return — and
                // letting it win is what kept the header badge counting agents that had stopped.
                // An ABANDONED row is the exception, and deliberately so: it was settled because the turn that launched
                // the run was stopped, which is an inference. Only a live run emits progress, so a fresh snapshot saying
                // this agent is running is direct evidence the inference was wrong — and it wins.
                if (reported != "running" || row.IsActive || row.IsAbandoned) row.Status = reported;

                // Fallback only. With a transcript directory the row shows the agent's real conversation instead, and
                // the return value arrives at the end of it where it belongs.
                if (!_workflowStores.ContainsKey(tool.Id)
                    && agent.ResultPreview is { Length: > 0 } result && row.Transcript.Count == 0)
                    row.Transcript.Add(new TextItem { Text = result });
            }
        // Settles anything the journal says has finished, whether or not the user ever opens the inspector — the
        // badge depends on it.
        PumpWorkflowTranscripts();
        // Same rule the provider's own snapshot applies, and for the same reason — a roster whose ordering depended
        // on whether an UNRELATED subagent happened to exist was the odder half of this bug.
        ReorderSubagentsLiveFirst(null);
        if (added) RaiseSubagentRosterProperties();
    }

    // ===================================== WORKFLOW SUBAGENT TRANSCRIPTS =====================================
    // See WorkflowTranscriptStore for what the CLI does and does not stream. Two things depend on reading the
    // run's own files:
    //   * whether an agent has actually FINISHED. Until this existed, the only thing that could clear a workflow
    //     row was a workflow_progress snapshot saying "done" or a task_updated saying the whole run ended — so a
    //     run whose final events we never saw left rows marked running for the rest of the chat, and the header
    //     badge counted agents that had stopped working long before.
    //   * what the agent was thinking, which the inspector could otherwise never show.
    private readonly Dictionary<string, WorkflowTranscriptStore> _workflowStores = new(StringComparer.Ordinal);
    private System.Windows.Threading.DispatcherTimer? _workflowPump;

    /// <summary>Note where a launched Workflow keeps its subagent transcripts. Called when its tool_result lands,
    /// which is immediately — the tool returns as soon as the run is launched.</summary>
    private void NoteWorkflowTranscriptDir(ToolItem tool)
    {
        if (tool.Name != "Workflow" || _workflowStores.ContainsKey(tool.Id)) return;
        if (WorkflowTranscriptStore.DirectoryFromToolResult(tool.Result) is not { } dir) return;
        _workflowStores[tool.Id] = new WorkflowTranscriptStore(dir);
        PumpWorkflowTranscripts();
    }

    /// <summary>Read whatever the running workflows have written since the last tick, and keep ticking only while
    /// there is a reason to: an agent still unfinished, or an inspector open on one. Pull, not push, and gated on
    /// something actually needing the data.</summary>
    private void PumpWorkflowTranscripts()
    {
        if (_workflowStores.Count == 0) return;
        var live = false;

        foreach (var (toolId, store) in _workflowStores)
        {
            store.RefreshJournal();
            var rows = WorkflowRowsFor(toolId);

            for (var i = 0; i < rows.Count; i++)
            {
                // Its run was stopped, so nothing more will ever be written for it. Skipped before the check below,
                // which would otherwise hold this 1s timer open for the rest of the chat waiting on a dead run.
                if (rows[i].IsAbandoned) { SettleWorkflowSteps(toolId, rows[i]); continue; }

                // Set from the run's own progress events (see SyncWorkflowSubagents). A row without one has not
                // started yet — it is queued behind the concurrency cap — so there is nothing on disk to read and
                // nothing that could have finished. Keep ticking; it is about to.
                var agentId = rows[i].WorkflowAgentId;
                if (agentId is null) { live = true; continue; }

                // The journal is the authority on "finished" — a result row for this agent means it has returned,
                // whatever the last progress snapshot happened to say.
                if (store.IsFinished(agentId))
                {
                    if (rows[i].IsActive) rows[i].Status = "completed";
                    SettleWorkflowSteps(toolId, rows[i], store);
                }
                else
                {
                    live = true;
                    FollowWorkflowAgent(toolId, store, rows[i], agentId);
                }

                if (ReferenceEquals(SelectedSubagent, rows[i])) live |= StreamWorkflowAgent(store, rows[i], agentId);
            }
        }

        RaiseSubagentRosterProperties();
        if (live) StartWorkflowPump(); else StopWorkflowPump();
    }

    /// <summary>Feed an agent's on-disk messages through the ordinary ingest, so its thinking, tool calls and text
    /// render exactly as they do in the main transcript. Routed by <c>subagent_thread_id</c>, which
    /// <see cref="Container"/> already resolves to this row's own transcript collection.</summary>
    private bool StreamWorkflowAgent(WorkflowTranscriptStore store, SubagentItem row, string agentId)
    {
        var rows = store.ReadNewMessages(agentId);
        foreach (var node in rows)
        {
            var type = node["type"]?.GetValue<string>();
            var message = node["message"];
            if (message is null) continue;
            try
            {
                // live: false — this is a replay of another session's work. It must not be counted as this chat's
                // token usage, captured into memory, or allowed to fire notifications.
                switch (type)
                {
                    case "assistant":
                        IngestMessagePayload("assistant", message, null, live: false, row.ThreadId);
                        break;
                    case "user":
                        ApplyUser(new JsonObject { ["message"] = message.DeepClone() }, live: false, row.ThreadId);
                        break;
                }
            }
            catch { /* one malformed row must not stop the rest of the transcript */ }
        }
        if (rows.Count > 0) row.WorkflowTranscriptLoaded = true;
        return !store.IsFinished(agentId);
    }

    /// <summary>This run's rows, phase order then the script's own agent numbering. Nothing depends on the ORDER
    /// any more — each row carries its own agent id — but a stable one keeps the roster from shuffling.</summary>
    private List<SubagentItem> WorkflowRowsFor(string toolId)
    {
        var prefix = $"workflow:{toolId}:";
        return Subagents
            .Where(a => a.FromWorkflow && a.ThreadId.StartsWith(prefix, StringComparison.Ordinal))
            .OrderBy(a => WorkflowKey(a.ThreadId, prefix))
            .ToList();
    }

    /// <summary>Sorts "workflow:&lt;tool&gt;:&lt;phase&gt;:&lt;index&gt;" by phase then index, numerically — a string sort
    /// would put agent 10 before agent 2.</summary>
    private static (int Phase, int Index) WorkflowKey(string threadId, string prefix)
    {
        var parts = threadId[prefix.Length..].Split(':');
        var phase = parts.Length > 0 && int.TryParse(parts[0], out var p) ? p : 0;
        var index = parts.Length > 1 && int.TryParse(parts[1], out var i) ? i : 0;
        return (phase, index);
    }

    private void StartWorkflowPump()
    {
        _workflowPump ??= CreateWorkflowPump();
        _workflowPump.Start();
    }

    private System.Windows.Threading.DispatcherTimer CreateWorkflowPump()
    {
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        timer.Tick += (_, _) => PumpWorkflowTranscripts();
        return timer;
    }

    private void StopWorkflowPump() => _workflowPump?.Stop();

    /// <summary>What each live workflow agent is doing, for the wall and the Workflow card's hover: the step its
    /// transcript shows it on. Followed on an offset of its own (WorkflowTranscriptStore.ReadNewSteps) whether or not
    /// an inspector is open - a small read of what the file gained since the last tick.</summary>
    private readonly Dictionary<string, WorkflowAgentSteps> _workflowSteps = new(StringComparer.Ordinal);

    private void FollowWorkflowAgent(string toolId, WorkflowTranscriptStore store, SubagentItem row, string agentId)
    {
        if (!_workflowSteps.TryGetValue(row.ThreadId, out var steps)) _workflowSteps[row.ThreadId] = steps = new();
        steps.Apply(store.ReadNewSteps(agentId));
        row.LiveStep = steps.Now;
        row.LastStep = steps.Last;
        if (WorkflowAgentFor(toolId, agentId) is not { } agent) return;
        agent.Doing = steps.Now?.Text ?? "";
        agent.Did = steps.Last?.Text ?? "";
        // A row settled as stopped comes back when a fresh snapshot shows its run still going (SyncWorkflowSubagents).
        agent.Ended = false;
    }

    /// <summary>The agent has finished, or its run was stopped: it is doing nothing now, though what it did last
    /// stands. A finished agent's file is read one last time so that is its final call.</summary>
    private void SettleWorkflowSteps(string toolId, SubagentItem row, WorkflowTranscriptStore? store = null)
    {
        var followed = _workflowSteps.Remove(row.ThreadId, out var steps);
        if (followed)
        {
            if (store is not null && row.WorkflowAgentId is { } finished) steps!.Apply(store.ReadNewSteps(finished));
            row.LiveStep = null;
            row.LastStep = steps!.Last;
        }
        // Every tick, not just the first: an agent can end before this ever followed it.
        if (row.WorkflowAgentId is not { } agentId || WorkflowAgentFor(toolId, agentId) is not { } agent) return;
        agent.Doing = "";
        agent.Ended = true;
        if (followed) agent.Did = steps!.Last?.Text ?? "";
    }

    private WorkflowAgentVm? WorkflowAgentFor(string toolId, string agentId) =>
        _toolById.TryGetValue(toolId, out var tool) ? tool.Workflow?.AllAgents.FirstOrDefault(a => a.AgentId == agentId) : null;

    private SubagentItem EnsureSubagent(string threadId)
    {
        var existing = Subagents.FirstOrDefault(agent =>
            string.Equals(agent.ThreadId, threadId, StringComparison.Ordinal));
        if (existing is not null) return existing;
        var created = new SubagentItem { ThreadId = threadId };
        Subagents.Add(created);
        // Codex's native collaboration items do not produce an Agent tool card. Put the same lightweight row
        // in the conversation so workers are visible without discovering the header's swarm popup first.
        if (IsCodex) InsertBeforeQueued(created);
        RaiseSubagentRosterProperties();
        return created;
    }

    private void AttachAgentToolTranscript(ToolItem tool)
    {
        if (!ToolItem.IsSubagentSpawnTool(tool.Name)) return;
        tool.IsAgent = true;
        var agent = Subagents.FirstOrDefault(candidate =>
            string.Equals(candidate.ParentToolUseId, tool.Id, StringComparison.Ordinal)
            || string.Equals(candidate.ThreadId, tool.Id, StringComparison.Ordinal));
        if (agent is null)
        {
            var kind = tool.AgentType;
            var label = string.IsNullOrWhiteSpace(kind)
                        || string.Equals(kind, "agent", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kind, "general-purpose", StringComparison.OrdinalIgnoreCase)
                ? $"Subagent {Subagents.Count + 1}"
                : kind;
            agent = new SubagentItem
            {
                ThreadId = tool.Id,
                ParentToolUseId = tool.Id,
                Label = label,
                Task = tool.Summary,
                Activity = tool.Status == "running" ? "Working" : "Finished",
                Status = tool.Status == "running" ? "running"
                    : tool.Status == "error" ? "errored" : "completed",
            };
            Subagents.Add(agent);
            RaiseSubagentRosterProperties();
        }
        else
        {
            agent.ParentToolUseId = tool.Id;
            if (!string.IsNullOrWhiteSpace(tool.Summary)) agent.Task = tool.Summary;
            SyncSubagentStatusFromTool(agent, tool);
        }
        agent.UseTranscript(tool.Children);
    }

    /// <summary>
    /// Stop the children the turn just took down with it.
    ///
    /// A turn's terminal result is the end of everything it started — the CLI cannot still be running a tool after
    /// one, and a turn that was stopped or failed kills the fan-out underneath it. Nothing ever said so: a killed
    /// Agent card simply stopped being updated, so its roster row stayed "running" for the rest of the chat. Because
    /// the model's usual answer to an interrupted fan-out is to launch the same one again, the roster then showed
    /// both — "22 subagents working…" for the eleven that actually were.
    ///
    /// Only rows that are PROVABLY finished are settled. A background child (<c>run_in_background</c>) has already
    /// returned its tool_result, so its card reads done and this leaves it alone; the provider's own subagent
    /// snapshot stays authoritative over everything here and can put any row back to running.
    /// </summary>
    /// <param name="turnStopped">The turn was interrupted or failed, so a Workflow launched inside it went down with
    /// it. A turn that ended normally leaves its workflow rows alone — a run outlives its launching turn by design,
    /// and its own journal/<c>task_updated</c> is what settles those.</param>
    private void SettleAbandonedSubagents(bool turnStopped)
    {
        var settled = false;
        foreach (var agent in Subagents)
        {
            if (!agent.IsActive) continue;
            if (agent.FromWorkflow)
            {
                if (!turnStopped) continue;
            }
            else if (_toolById.TryGetValue(agent.ParentToolUseId ?? agent.ThreadId, out var owner))
            {
                // Its spawn card never settled, and nothing will settle it now.
                if (owner.Status is not ("running" or "starting")) continue;
            }
            else if (!turnStopped) continue;   // snapshot-owned (Codex child threads): the provider prunes its own

            agent.Status = "interrupted";
            agent.Activity = "Stopped when the turn ended";
            settled = true;
        }
        if (settled) RaiseSubagentRosterProperties();
    }

    private void SyncSubagentStatusFromTool(SubagentItem agent, ToolItem tool)
    {
        agent.Status = tool.Status switch
        {
            "running" or "starting" => agent.Status is "pendingInit" ? "pendingInit" : "running",
            "error" => "errored",
            "done" => "completed",
            _ => agent.Status,
        };
        agent.Activity = tool.Status switch
        {
            "running" or "starting" => string.IsNullOrWhiteSpace(agent.Activity) ? "Working" : agent.Activity,
            "error" => "Failed",
            "done" => "Finished",
            _ => agent.Activity,
        };
        RaiseSubagentRosterProperties();
    }

    private void RaiseSubagentRosterProperties()
    {
        Raise(nameof(HasSubagents));
        Raise(nameof(ActiveSubagentCount));
        Raise(nameof(HasWorkingSubagents));
        Raise(nameof(ShowWorkingText));
        Raise(nameof(ChatListIsWorking));
        Raise(nameof(ShowSubagentsControl));
        Raise(nameof(SubagentPanelTitle));
        Raise(nameof(SubagentButtonToolTip));
        Raise(nameof(SubagentsButtonToolTip));
        Raise(nameof(WorkingText));
        Raise(nameof(WorkingStatus));
        SyncThinkingOrb();
    }

    private void ApplyResult(JsonNode m)
    {
        // The last observed snapshot was already preserved on close/exit. A delayed terminal envelope cannot
        // record it again; a new dispatch resets the guard in BeginTurnPricing.
        if (Status == "closed" || _unfinishedUsageRecorded) return;
        if (IsGemini && m["usage_is_incomplete"]?.GetValue<bool>() == true)
        {
            _tokenUsageIncomplete = true;
            Raise(nameof(TokensText)); Raise(nameof(TokensToolTip));
        }
        if (GlmAccount is { } glmAccount) _ = GlmUsageService.Instance.RefreshAsync(glmAccount);
        // Claude labels an intentional stop between tool-use messages as error_during_execution. Classify the
        // terminal envelope once here: this path is shared by normal chats and every Bridge pane, so an expected stop
        // becomes idle without an error banner or a false "agent hit an error and stopped" Bridge announcement.
        var interruptedByUser = _interruptRequested;
        var disposition = TurnResultClassifier.Classify(Provider, m, interruptedByUser);
        _interruptRequested = false;
        var isError = disposition == TurnResultDisposition.Failed;
        FinishTaskProgress(isError || interruptedByUser ? "interrupted" : "turn_finished");
        var usageLimited = isError && (IsUsageLimitResult(m) || _turnRateLimited);
        var compactCommand = FinishManualCompaction(m, isError, interruptedByUser);
        TrackLimitRecovery(m, usageLimited, compactCommand);
        TrackBridgeErrorRecovery(m, isError && !usageLimited && !interruptedByUser, compactCommand);
        CompleteActiveRollback();
        ThinkingTokens = 0;
        _retryNote = null;

        // Do this before Status becomes idle: that setter posts the next FlushQueue. A successful chunk is committed;
        // any failed chunk is restored to the FIFO head before the queue is paused, so no request disappears. Quota
        // failures can resume automatically; other provider failures wait for an explicit retry.
        var failedExtendedChunk = isError && _activeExtendedDispatch is not null;
        if (_activeExtendedDispatch is not null)
        {
            if (isError) RequeueActiveExtendedDispatch();
            else _activeExtendedDispatch = null;
        }
        if (isError && !IsPeerNotificationTurn && _sendQueue.Any(item => item.Extended))
            PauseExtendedQueue(usageLimited ? "usage" : "a provider error", usageLimited);

        if (_activeMemoryTurnId is { } memoryTurnId && _activeMemoryPrompt is { } memoryPrompt)
        {
            var memoryContext = MemoryContext();
            var assistantResponse = LastTurnReplyText();
            var memoryStatus = isError ? "error" : interruptedByUser ? "interrupted" : "completed";
            var promoteMemory = !_activeMemoryAutomated;
            _activeMemoryTurnId = null;
            _activeMemoryPrompt = null;
            _activeMemoryAutomated = false;
            _ = AgentMemoryService.Instance.CaptureCompletedTurnAsync(
                memoryContext, memoryTurnId, memoryPrompt, assistantResponse, memoryStatus, promoteMemory);
        }
        // Before Status flips: its setter recomputes WorkingText, which is where "N subagents working…" is read from.
        if (compactCommand is null) FinishGoalTurn(interruptedByUser || isError);
        SettleAbandonedSubagents(turnStopped: interruptedByUser || isError);
        if (!IsPeerNotificationTurn && compactCommand is null)
            BridgeTaskState = WaitingForLimitReset || WaitingForBridgeRetry ? "waiting" : isError ? "failed" : interruptedByUser ? "interrupted" :
                IsBridgeManager && BridgeCoordinatesOnly && !BridgeReviewComplete ? "waiting" : "completed";
        Status = isError ? "error" : "idle";
        TurnCompleted?.Invoke();
        IsPeerNotificationTurn = false;
        if (!WaitingForBridgeRetry) NotificationService.NotifyTurnFinished(this, isError, interruptedByUser);
        if (IsClaude) ClaudeUsage.Refresh();
        // total_cost_usd is the session running total, so a provider-billed turn's own cost is the delta.
        var costBefore = _cost;
        Cost = DoubleOrNull(m["total_cost_usd"]) ?? _cost;
        // The result's usage is the whole turn added up, so it can only be trusted for the context WINDOW
        // (via modelUsage), never for how full that window is - the per-request updates above own occupancy.
        UpdateContext(m["usage"], m["modelUsage"], aggregate: true);
        // Cumulative "all tokens used" + estimated cost: fold this turn's usage into the running totals.
        // Input is split into three cache tiers (fresh / cache-write / cache-read) so cost can price each
        // correctly; the token readout just sums them as the input side.
        if (m["usage"] is JsonObject tu
            && new[] { "input_tokens", "output_tokens", "cache_creation_input_tokens", "cache_read_input_tokens" }.Any(tu.ContainsKey))
        {
            double input = DoubleOrZero(tu["input_tokens"]);
            double cacheWrite = DoubleOrZero(tu["cache_creation_input_tokens"]);
            double cacheRead = DoubleOrZero(tu["cache_read_input_tokens"]);
            double output = DoubleOrZero(tu["output_tokens"]);
            double tin = input + cacheWrite + cacheRead;
            if (tin + output > 0)
            {
                TotalIn = _totalIn + tin;
                TotalOut = _totalOut + output;
                TotalTokens = _totalTokens + tin + output;
                // Price this turn at its own model (handles mid-session model switches) and accumulate.

                var reportedCost = UsagePricing.Number(m["total_cost_usd"]);
                var reported = reportedCost is > 0 || ((IsGemini) && reportedCost is not null);
                var turnCost = reported
                    ? Math.Max(0, _cost - costBefore)
                    : IsGemini ? 0 : CompletedEstimate(tu);
                _estCost += turnCost;
                Raise(nameof(CostText));
                if (IsGemini && m["modelUsage"] is JsonObject geminiModels && geminiModels.Count > 0)
                {
                    foreach (var (actualModel, values) in geminiModels)
                        LogTurnUsage(DoubleOrZero(values?["inputTokens"]), 0, DoubleOrZero(values?["cacheReadInputTokens"]),
                            DoubleOrZero(values?["outputTokens"]), 0, reported: true, model: actualModel);
                }
                else LogTurnUsage(input, cacheWrite, cacheRead, output, turnCost, reported: reported, model: UsageModel);
            }
        }
        else
            CommitUnfinishedUsage();
        // The result usage above is authoritative and has now been committed once. Drop the live
        // snapshot so the persistent header does not count the just-finished turn a second time.
        CompleteTokenUsage(m["usage"]);
        ResetLiveUsage();
        if (isError)
        {
            // Claude ends a quota stop with subtype "success" and is_error set; an error banner must not say "success".
            var subtype = m["subtype"]?.GetValue<string>() is { Length: > 0 } reported && reported != "success" ? reported : "error";
            var detail = m["result"]?.GetValue<string>() ?? string.Join("; ", (m["errors"] as JsonArray)?.Select(e => e?.ToString()) ?? Array.Empty<string>());
            var failure = ProviderFailure.Classify(detail, m);
            AuthNeeded = failure.RequiresSignIn;
            var queueNote = WaitingForBridgeRetry
                ? " This advanced-bridge agent will continue automatically in 1 minute. Press Stop to cancel the retry."
                : WaitingForLimitReset
                ? " VibeCode will continue when this account's allowance returns. Turn off Continue after limit resets in General settings to cancel automatic recovery."
                : ExtendedQueuePausedForUsage
                    ? " The active chunk was kept at the front of the extended queue; use Resume queue when allowance returns."
                : ExtendedQueuePaused
                    ? failedExtendedChunk
                        ? " The failed chunk was kept at the front of the extended queue; use Resume queue when the provider is ready."
                        : " The remaining extended queue is paused; use Resume queue when the provider is ready."
                    : "";
            Items.Add(new BannerItem
            {
                Level = "error",
                Text = ProviderFailure.IsContentFilterWrapUp(detail, m)
                    ? $"Turn ended with {subtype}: {ToolItem.Trunc(detail, 500)}{queueNote}"
                    : failure.Describe(detail) + queueNote,
            });
        }
        _handlingManualCompactionResult = false;
        // (queued messages auto-flush from the Status setter when Status becomes "idle" - covers init + turn-end)
    }

    /// <summary>
    /// Append one committed turn to the permanent usage history behind Settings > Usage. Session counters are
    /// per-chat and reset when a chat is reopened; this file is the record that outlives them, so it is written
    /// once per turn, from the same authoritative result envelope the counters use.
    /// </summary>
    private void LogTurnUsage(double input, double cacheWrite, double cacheRead, double output,
        double costUsd, bool reported, string? model = null)
    {
        // A resumed session replays nothing here, but a snapshot delta can still come back flat or (after a
        // provider correction) negative. Never let that write a negative row into the history.
        input = Math.Max(0, input);
        cacheWrite = Math.Max(0, cacheWrite);
        cacheRead = Math.Max(0, cacheRead);
        output = Math.Max(0, output);
        if (input + cacheWrite + cacheRead + output <= 0) return;
        UsageLog.Instance.Record(Provider, model ?? UsageModel,
            input, cacheWrite, cacheRead, output, Math.Max(0, costUsd), reported, SessionId, Cwd);
    }


    /// <param name="usage">Usage for ONE model request, unless <paramref name="aggregate"/> says otherwise.</param>
    /// <param name="aggregate">True when <paramref name="usage"/> sums every model request in a turn instead of
    /// describing a single one. Context is a high-water mark, not a running total: one agentic turn routinely
    /// makes tens or hundreds of requests and every one of them re-reads the whole cached prompt, so that sum
    /// runs 50-130x the real occupancy (measured against real transcripts: 195 requests summing to 23.9M against
    /// a true 180k context). Reading it as occupancy is what pinned the bar at "3.8M / 1M tokens · 100%".</param>
    private void UpdateContext(JsonNode? usage, JsonNode? modelUsage, bool aggregate = false)
    {
        if (usage is not null)
        {
            // Codex supplies the latest request's prompt separately because a single agentic turn can make
            // several model requests; summing the whole turn would overstate current context occupancy.
            // An explicit context_input_tokens snapshot is always trusted, aggregate or not - it is already
            // "the latest request", which is exactly what we want.
            var hasContextSnapshot = usage["context_input_tokens"] is not null;
            long used = LongOrZero(usage["context_input_tokens"]);
            if (!hasContextSnapshot && !aggregate
                && usage["_vibecode_aggregate_prompt"]?.GetValue<bool>() != true)
                used = LongOrZero(usage["input_tokens"])
                    + LongOrZero(usage["cache_read_input_tokens"])
                    + LongOrZero(usage["cache_creation_input_tokens"]);
            if (hasContextSnapshot || used > 0) _ctxUsed = Math.Max(0, used);
            var directWindow = LongOrZero(usage["context_window"]);
            if (directWindow > 0) _ctxWindow = directWindow;
        }
        if (modelUsage is JsonObject mu)
        {
            // modelUsage is keyed by model id. The context bar belongs to THIS chat's model, so match on the
            // key (tolerating the "[1m]" variant tag the way CurrentModel does) rather than grabbing whichever
            // model burned the most input this turn - a subagent on a smaller-window model must never redefine
            // the chat's window. Fall back to the widest reported window when no key matches (e.g. _model is a
            // "default" alias). And only ever GROW the window: a per-turn report that comes back with the plain
            // model's base window must not shrink a 1M variant down and peg the bar at 100%.
            long widest = 0, mainWindow = 0;
            foreach (var kv in mu)
            {
                if (kv.Value is not JsonObject entry) continue;
                var w = LongOrZero(entry["contextWindow"]);
                if (w > widest) widest = w;
                if (_model is not null && StripVariant(kv.Key) == StripVariant(_model)) mainWindow = w;
            }
            var window = mainWindow > 0 ? mainWindow : widest;
            if (window > 0) _ctxWindow = Math.Max(_ctxWindow, window);
        }
        Raise(nameof(CtxText));
        Raise(nameof(CtxHasData));
        Raise(nameof(CtxPercentValue));
        Raise(nameof(CtxDetailText));
        OnContextMeterChanged();
    }

    private void ApplyUser(JsonNode m, bool live, string? subagentThreadId = null)
    {
        var parent = m["parent_tool_use_id"]?.GetValue<string>();
        var message = m["message"];
        var content = message?["content"];
        var consumed = false;
        if (content is JsonArray blocks)
        {
            foreach (var block in blocks.OfType<JsonObject>())
            {
                if (block["type"]?.GetValue<string>() != "tool_result") continue;
                consumed = true;
                var id = block["tool_use_id"]?.GetValue<string>();
                // Bridge edit log. Claude puts the hunks it applied (structuredPatch) on an envelope with one result.
                if (id is not null && (_bridgeEditCalls.Count > 0 || _bridgeShellCalls.Count > 0))
                    SettleBridgeEditCall(id, live, block["is_error"]?.GetValue<bool>() == true,
                        blocks.OfType<JsonObject>().Count(b => b["type"]?.GetValue<string>() == "tool_result") == 1 ? m["tool_use_result"] : null);
                if (id is null || !_toolById.TryGetValue(id, out var tool)) continue;
                var isErr = block["is_error"]?.GetValue<bool>() == true;
                // A coalesced edit card is targeted by several tool_use ids, so several results land on it. An error
                // must NOT be masked by a later sibling's success - keep the failure visible, and settle the card to
                // "error" if ANY edit failed, else "done" (never leave it stuck "running").
                if (isErr)
                {
                    tool.Result = NormalizeResult(block["content"]);
                    tool.IsError = true;
                    // Deliberately does NOT expand the card. Throwing it open on failure sounds helpful and is
                    // not: a rejected edit unrolls its whole diff into the transcript and shoves the rest of the
                    // turn off screen, and it fires hardest on the turns that are already going badly. The red
                    // card and its error row carry the failure; the body is one click away for anyone who wants
                    // it. Shell tools were already exempt on size grounds - that turned out to be the right rule
                    // for every tool, not a special case.
                }
                else if (!tool.IsError)   // only replace the shown result with a success if no sibling errored
                {
                    tool.Result = NormalizeResult(block["content"]);
                }
                tool.Status = tool.IsError ? "error" : "done";
                if (live && _activeMemoryTurnId is { } memoryTurnId)
                {
                    var toolInput = tool.InputPretty + $"\n_tool_use_id={id}";
                    _ = AgentMemoryService.Instance.CaptureToolAsync(MemoryContext(), memoryTurnId,
                        tool.Name, toolInput, tool.Result ?? "", tool.IsError);
                }
                // The CLI's real task id only appears in TaskCreate's result text; our provisional id is a guess.
                if (tool.Name == "TaskCreate" && !tool.IsError) AdoptTaskId(tool);
                // A Workflow returns the moment it is launched, and its result is the only place the path to its
                // subagents' transcripts is ever given to us.
                if (!tool.IsError) NoteWorkflowTranscriptDir(tool);
                if (ToolItem.IsSubagentSpawnTool(tool.Name))
                {
                    var agent = Subagents.FirstOrDefault(a =>
                        string.Equals(a.ParentToolUseId, tool.Id, StringComparison.Ordinal)
                        || string.Equals(a.ThreadId, tool.Id, StringComparison.Ordinal));
                    if (agent is not null) SyncSubagentStatusFromTool(agent, tool);
                    else AttachAgentToolTranscript(tool);
                }
                // Replayed history is shown capped and keeps no full body in memory. Runs after every settle-time reader
                // above (memory capture is live-only; the workflow dir, task id and roster were already parsed).
                if (!live) tool.TrimResultForHistory();
            }
        }
        if (consumed) return;
        if (m["isSynthetic"]?.GetValue<bool>() == true) return;

        var text = TextOfContent(content);
        if (string.IsNullOrWhiteSpace(text)) return;

        // Stopping a turn makes the CLI inject a synthetic user message, "[Request interrupted by user]"
        // (or "...for tool use"). It's noise - the stop is already obvious from the UI - so never render it
        // as a chat bubble, live or when restoring history.
        var trimmed = text.Trim();
        if (trimmed.StartsWith("[Request interrupted by user", StringComparison.Ordinal) && trimmed.EndsWith("]", StringComparison.Ordinal))
            return;

        // Slash-command echoes arrive as user messages wrapped in <local-command-*>/<command-*> tags.
        // Don't render the raw protocol text as a chat bubble; surface the command's stdout though.
        if (text.TrimStart().StartsWith('<'))
        {
            if (text.Contains("local-command-stdout"))
            {
                var mm = System.Text.RegularExpressions.Regex.Match(
                    text, "<local-command-stdout>(.*?)</local-command-stdout>",
                    System.Text.RegularExpressions.RegexOptions.Singleline);
                var inner = (mm.Success ? mm.Groups[1].Value
                    : System.Text.RegularExpressions.Regex.Replace(text, "<[^>]+>", "")).Trim();
                if (inner.Length > 0)
                {
                    // short output reads best as a compact divider; longer output (e.g. /help,
                    // /context, /release-notes) renders as a normal text block instead of vanishing.
                    if (inner.Length < 100) AppendToContainer(Container(parent, subagentThreadId), new DividerItem { Label = inner });
                    else AppendToContainer(Container(parent, subagentThreadId), new TextItem { Text = inner });
                }
            }
            return; // drop command-name/message/args/caveat noise
        }

        // What came back is the wire form, so a bridge notice or an older child-agent rule may still be glued on front. Show
        // only the human's part: the echo then matches what Send recorded, and a replayed turn renders clean too.
        var shown = StripInjectedPrelude(text);
        if (shown.Length == 0) return;   // the whole turn was an app-injected notice - never the user's own message

        if (live && _lastLocalUserText == shown && (DateTime.UtcNow - _lastLocalUserAt).TotalSeconds < 15)
        {
            _lastLocalUserText = null;
            return;
        }
        if (live && text.Contains("Not logged in", StringComparison.OrdinalIgnoreCase)) AuthNeeded = true;
        // A restored teammate's own work starts at the prompt that brought it in as a copy (see DropInheritedHistory).
        if (parent is null && subagentThreadId is null && (!live || IsLoadingHistory)) DropInheritedHistory(text, shown);
        // Local live echoes returned above because Send already recorded them. Any remaining top-level user message is
        // restored history (or came from another client), so include it for resumed Claude, Codex, and Gemini chats too.
        if (parent is null && subagentThreadId is null) _promptHistory.Record(shown);
        AppendToContainer(Container(parent, subagentThreadId), new UserItem
        {
            Text = shown,
            FromSubagent = parent is not null || subagentThreadId is not null,
            Owner = this,
        });
    }

    private void IngestMessagePayload(string type, JsonNode message, string? parent, bool live,
        string? subagentThreadId = null)
    {
        if (type == "user")
        {
            var wrapper = new JsonObject { ["message"] = message.DeepClone(), ["parent_tool_use_id"] = parent };
            ApplyUser(wrapper, live, subagentThreadId);
            return;
        }
        // assistant - the CLI may deliver one final message per content block, so match
        // streamed placeholders by type (consuming them) rather than by block index.
        var key = StreamKey(parent, subagentThreadId);
        _streams.TryGetValue(key, out var streamed);
        var blocks = message["content"] as JsonArray ?? new JsonArray();
        var container = Container(parent, subagentThreadId);
        foreach (var node in blocks)
        {
            if (node is not JsonObject block) continue;
            var bt = block["type"]?.GetValue<string>();
            switch (bt)
            {
                case "text":
                    {
                        var text = block["text"]?.GetValue<string>() ?? "";
                        if (!string.IsNullOrWhiteSpace(subagentThreadId))
                            EnsureSubagent(subagentThreadId!).ReconcileReportedResult(text);
                        if (live && text.Contains("Not logged in", StringComparison.OrdinalIgnoreCase)) AuthNeeded = true;
                        if (TakeStreamed<TextItem>(streamed) is { } ti) { ti.Text = text; ti.Streaming = false; RefreshOrbQuiet(); }
                        else if (!string.IsNullOrWhiteSpace(text)) container.Add(new TextItem { Text = text });
                        break;
                    }
                case "thinking" or "redacted_thinking":
                    {
                        // Prefer the finished block's thinking text when present. When display is "omitted" (or the
                        // harness redacts), the final block has an empty thinking field + signature only — do NOT
                        // overwrite deltas we already streamed, or every "Thought process" card goes blank.
                        var text = block["thinking"]?.GetValue<string>();
                        if (TakeStreamed<ThinkingItem>(streamed) is { } th)
                        {
                            if (!string.IsNullOrEmpty(text)) th.Text = text;
                            else if (bt == "redacted_thinking" && string.IsNullOrEmpty(th.Text))
                                th.Text = "(redacted)";
                            th.Streaming = false;
                        }
                        else if (!string.IsNullOrEmpty(text)) AddDisplayItem(container, new ThinkingItem { Text = text });
                        else if (bt == "redacted_thinking") AddDisplayItem(container, new ThinkingItem { Text = "(redacted)" });
                        // else: signature-only / restored transcript with no plaintext — skip blank cards.
                        break;
                    }
                case "tool_use" or "server_tool_use" or "mcp_tool_use":
                {
                    var id = block["id"]?.GetValue<string>();
                    var match = streamed?.OfType<ToolItem>().FirstOrDefault(t => id is null || t.Id == id);
                    if (match is not null) streamed!.Remove(match);
                    RegisterTool(container, block, match, live);
                    break;
                }
                // Server-tool results (web search/fetch) come back in the assistant turn alongside the
                // server_tool_use block; without this the tool card would spin forever.
                case "web_search_tool_result" or "web_fetch_tool_result":
                    {
                        if (block["tool_use_id"]?.GetValue<string>() is { } sid && _toolById.TryGetValue(sid, out var st))
                        {
                            var (summary, err) = SummarizeServerTool(bt, block["content"]);
                            st.Result = summary;
                            st.IsError = err;
                            st.Status = err ? "error" : "done";
                            // Same policy as the tool_result path above: a failure colours the card, it does not
                            // open it. One rule for every tool beats a table of which failures are worth unrolling.
                        }
                        break;
                    }
            }
        }
        // Only the main thread's requests describe THIS chat's context. A subagent runs its own, far smaller
        // conversation, so letting one report occupancy makes the bar collapse mid-turn and climb back after.
        if (parent is null && subagentThreadId is null) UpdateContext(message["usage"], null);
    }

    private static T? TakeStreamed<T>(List<ItemVm?>? streamed) where T : ItemVm
    {
        var match = streamed?.OfType<T>().FirstOrDefault();
        if (match is not null) streamed!.Remove(match);
        return match;
    }

    private void AddDisplayItem(IList<ItemVm> container, ItemVm item)
    {
        // The bridge task title is shown in the pane header itself. A card per call is exactly the "updating,
        // updating" noise it replaces, so like the Task* list calls it stays registered (results still settle) but unseen.
        if (item is ToolItem titleTool && BridgeMcpConnection.IsTaskTitleToolName(titleTool.Name)) return;

        // Back-to-back thinking blocks share one "Thought process" row, the way consecutive tool calls of one kind
        // share a compact group below.
        if (item is ThinkingItem thinking && LastRow(container) is ThinkingItem row)
        {
            row.Fold(thinking);
            return;
        }

        if (item is not ToolItem tool || CompactToolGroupItem.KindFor(tool.Name, tool.Input) is not { } kind)
        {
            AppendToContainer(container, item);
            return;
        }

        var pinned = ReferenceEquals(container, Items) ? FirstPinnedIndex() : -1;
        InsertGroupedTool(container, pinned < 0 ? container.Count : pinned, tool, kind);
    }

    private CompactToolGroupItem InsertGroupedTool(IList<ItemVm> container, int index, ToolItem tool, string kind)
    {
        if (container is TranscriptItems transcript) tool.HistoryTime ??= transcript.HistoryTime;
        // Fold closed thoughts into the next action. An open thought has a live text control the reader
        // may be selecting in; reparenting it would remove that control and collapse the passage under them.
        ThinkingItem? precedingThought = null;
        if (kind is CompactToolGroupItem.BashKind or CompactToolGroupItem.TaskKind
            && index > 0 && container[index - 1] is ThinkingItem { Expanded: false } thought)
        {
            precedingThought = thought;
            container.RemoveAt(--index);
        }
        var lastIdx = index - 1;
        // In an agent team, look past the rows its shared terminal leaves out - a thought between two searches (hidden
        // while several agents work), a reply that never got any text - so a model that thinks between every tool call
        // shows one "Files · 6 searches" row instead of three "Files · 2 searches" rows stacked up.
        if (_isAgentTeamMember)
            while (lastIdx >= 0 && container[lastIdx] is ThinkingItem { Expanded: false } or TextItem { Streaming: false, HasText: false })
                lastIdx--;
        if (lastIdx >= 0 && container[lastIdx] is CompactToolGroupItem previous && previous.Kind == kind
            // The second task would replace the first action's ordinary card with a collapsed dropdown.
            && !(previous.CompactEnabled && !previous.UseCompactDisplay && previous.HasExpandedThought))
        {
            previous.Add(tool, precedingThought);
            return previous;
        }

        var group = new CompactToolGroupItem(kind, AppSettings.Current.CompactMode);
        group.Add(tool, precedingThought);
        container.Insert(index, group);
        return group;
    }

    /// <summary>The newest row in <paramref name="container"/>, looking past the pinned tail (the live orb and any
    /// queued prompts).</summary>
    private static ItemVm? LastRow(IList<ItemVm> container)
    {
        for (var i = container.Count - 1; i >= 0; i--)
            if (TranscriptItems.TailRank(container[i]) == 0) return container[i];
        return null;
    }

    private ToolItem RegisterTool(IList<ItemVm> container, JsonObject block, ToolItem? existing, bool live)
    {
        var id = block["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString();
        if (existing is null) _toolById.TryGetValue(id, out existing);
        ToolItem tool;
        if (existing is not null)
        {
            tool = existing;
            var unresolvedWrapper = tool.Name == "use_tool" && !BridgeToolPresentation.IsTaskActivity(tool.Name, tool.Input);
            tool.Input = block["input"] ?? tool.Input;
            // A streamed tool wrapper can get its identity after other tools already have their cards.
            // Group it at its original position so neither parallel completions nor a later reply reorder the feed.
            if (unresolvedWrapper && BridgeToolPresentation.IsTaskActivity(tool.Name, tool.Input)
                && container.IndexOf(tool) is var index && index >= 0)
            {
                container.RemoveAt(index);
                var following = index < container.Count ? container[index] as CompactToolGroupItem : null;
                var group = InsertGroupedTool(container, index, tool, CompactToolGroupItem.TaskKind);
                if (following is { Kind: CompactToolGroupItem.TaskKind, Expanded: false, HasExpandedThought: false })
                {
                    container.Remove(following);
                    group.AppendGroup(following);
                }
            }
        }
        else
        {
            tool = new ToolItem { Id = id, Name = block["name"]?.GetValue<string>() ?? "?", Input = block["input"] };
            _toolById[id] = tool;
            AddDisplayItem(container, tool);
        }

        ApplyToolSideEffects(tool);
        if (live) NoteBridgeEditCall(block);
        AttachAgentToolTranscript(tool);
        // Coalesce a run of consecutive edits to the SAME file into one card, stacking every diff and summing the
        // +/- totals, so "edited foo.cs 4 times in a row" reads as one card whose "View full code" shows all green/red.
        if (tool.Name is "Edit" or "MultiEdit" && MergeIntoPrevEdit(container, tool) is { } merged)
        {
            _toolById[id] = merged;
            return merged;
        }
        // The Task* list-management calls (status flips, reads) are folded into the Todos panel - don't leave a chat
        // card for each one (TaskUpdate alone fires many times a turn). TaskCreate stays so the plan shows inline.
        if (tool.Name is "TaskUpdate" or "TaskList" or "TaskGet" or "TaskOutput" or "TaskStop")
        {
            container.Remove(tool);
            _toolById.Remove(tool.Id);
        }
        return tool;
    }

    private static string? NodeString(JsonNode? node)
    {
        try { return node?.GetValue<string>(); }
        catch { return null; }
    }

    /// <summary>Diff lines for an Edit (old→new) or MultiEdit (each edit, separated by a blank context line).</summary>
    private static IEnumerable<DiffLine> EditDiffLines(JsonObject input, string name)
    {
        if (name == "Edit")
        {
            foreach (var l in Diff.Lines(input["old_string"]?.GetValue<string>() ?? "", input["new_string"]?.GetValue<string>() ?? ""))
                yield return l;
        }
        else if (input["edits"] is JsonArray edits)
        {
            foreach (var e in edits.OfType<JsonObject>())
            {
                foreach (var l in Diff.Lines(e["old_string"]?.GetValue<string>() ?? "", e["new_string"]?.GetValue<string>() ?? ""))
                    yield return l;
                yield return new DiffLine { Kind = "ctx", Text = "" };
            }
        }
    }

    /// <summary>Ordered (old,new) text pairs for each edit, so the viewer can rebuild the file's pre-edit state
    /// by reverse-applying them to the on-disk (post-edit) content.</summary>
    private static IEnumerable<(string Old, string New)> EditOpsFor(JsonObject input, string name)
    {
        if (name == "Write") { yield return ("", input["content"]?.GetValue<string>() ?? ""); yield break; }
        if (name == "Edit") { yield return (input["old_string"]?.GetValue<string>() ?? "", input["new_string"]?.GetValue<string>() ?? ""); yield break; }
        if (input["edits"] is JsonArray edits)
            foreach (var e in edits.OfType<JsonObject>())
                yield return (e["old_string"]?.GetValue<string>() ?? "", e["new_string"]?.GetValue<string>() ?? "");
    }

    /// <summary>If the edit immediately before <paramref name="tool"/> targets the same file, fold this edit's diff +
    /// ops into it, drop this card, and return the survivor. Edits normally live inside a CompactToolGroupItem.Tools.</summary>
    private ToolItem? MergeIntoPrevEdit(IList<ItemVm> container, ToolItem tool)
    {
        var path = tool.FilePath;
        if (path is null) return null;
        for (int c = container.Count - 1; c >= 0; c--)
        {
            if (container[c] is CompactToolGroupItem g && g.Tools.IndexOf(tool) is var gi && gi >= 0)
            {
                if (gi <= 0 || g.Tools[gi - 1] is not { Name: "Edit" or "MultiEdit" } prev || !PathEq(prev.FilePath, path))
                    return null;
                FoldEdit(prev, tool); g.Tools.RemoveAt(gi); return prev;
            }
            if (ReferenceEquals(container[c], tool))   // ungrouped fallback (edits are usually grouped)
            {
                if (c <= 0 || container[c - 1] is not ToolItem { Name: "Edit" or "MultiEdit" } prev || !PathEq(prev.FilePath, path))
                    return null;
                FoldEdit(prev, tool); container.RemoveAt(c); return prev;
            }
        }
        return null;
    }

    private static bool PathEq(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static void FoldEdit(ToolItem prev, ToolItem tool)
    {
        if (prev.DiffLines.Count > 0) prev.DiffLines.Add(new DiffLine { Kind = "ctx", Text = "" });   // gap between edits
        foreach (var l in tool.DiffLines) prev.DiffLines.Add(l);
        prev.EditOps.AddRange(tool.EditOps);
        prev.EditCount += 1;
        prev.NotifyDiffChanged();
        if (prev.Status != "running") prev.Status = "running";   // the last edit's result re-settles the merged card
    }

    private void ApplyToolSideEffects(ToolItem tool)
    {
        if (tool.Input is JsonObject raw && raw["arguments"] is JsonObject)
        {
            BridgeMcpConnection.LiftGeminiArguments(raw);
            tool.Input = raw;
        }
        var input = tool.Input as JsonObject;
        if (input is null) return;
        if (tool.Name == "TodoWrite" && input["todos"] is JsonArray todos)
        {
            tool.Todos.Clear();
            ReplaceTodos(todos, tool.Todos);
        }
        else if (BridgeMcpConnection.TodoListOf(tool.Name, input) is { } listed)
        {
            // VibeCode's own todo_write. Live, the MCP handler applies the list once it has validated it (SetTodosFromMcp),
            // so this card only keeps its snapshot; a denied or malformed call never reaches the checklist. A replayed
            // transcript has no handler call, so there the newest card restores the checklist as a TodoWrite card does.
            tool.Todos.Clear();
            if (IsLoadingHistory) ReplaceTodos(listed, tool.Todos);
            else foreach (var entry in TodoEntries(listed)) tool.Todos.Add(entry);
        }
        else if (tool.Name is "TaskCreate" or "TaskUpdate" && !KeepsTodoList)
        {
            // An agent team keeps no checklists, so its task tools change nothing on screen.
        }
        else if (tool.Name == "TaskCreate")
        {
            var subject = input["subject"]?.GetValue<string>() ?? "";
            var activeForm = input["activeForm"]?.GetValue<string>();
            if (_taskIdByTool.TryGetValue(tool.Id, out var known) && _tasksById.TryGetValue(known, out var dup))
            {
                _taskText[known] = (subject, activeForm);   // re-ingest of the same call (streaming->final): refresh, don't duplicate
                dup.Text = TaskText(known, dup.Status);
            }
            else
            {
                // Provisional only. Real CLI task ids are workspace-persistent (they continue across sessions), so
                // they are NOT 1,2,3 per session - AdoptTaskId re-keys this entry once TaskCreate's result names it.
                var id = "new:" + (++_taskSeq);
                _taskIdByTool[tool.Id] = id;
                _taskText[id] = (subject, activeForm);
                var entry = new TodoEntry { Status = "pending", Text = subject };
                _tasksById[id] = entry;
                Todos.Add(entry);
            }
            RaiseTodoProps();
        }
        else if (tool.Name == "TaskUpdate")
        {
            if (input["taskId"]?.GetValue<string>() is { } tid)
            {
                // A task created in an earlier session (or lost to a transcript restore) has no entry here. Create one
                // on the fly rather than dropping the update, so the panel still reflects what the CLI is doing.
                if (!_tasksById.TryGetValue(tid, out var entry))
                {
                    if (input["status"]?.GetValue<string>() == "deleted") return;
                    // Adoption may have failed (the CLI reworded/localized its result, or returned structured JSON we
                    // couldn't parse). If exactly ONE provisional TaskCreate row is still unadopted, this update is
                    // almost certainly about it - reconcile onto it instead of adding a permanent duplicate row.
                    var unadopted = _tasksById.Keys.Where(k => IsProvisional(k) && _adoptFailed.Contains(k)).Take(2).ToList();
                    if (unadopted.Count == 1)
                    {
                        ReKeyTask(unadopted[0], tid);
                        foreach (var toolId in _taskIdByTool.Where(kv => kv.Value == unadopted[0]).Select(kv => kv.Key).ToList())
                            _taskIdByTool[toolId] = tid;
                    }
                    if (!_tasksById.TryGetValue(tid, out entry))
                    {
                        // Real TaskUpdate payloads are only {taskId,status} - they never carry a subject - so seed a
                        // readable placeholder. A text-less row would render as a blank bullet yet still count in "n/m".
                        if (!_taskText.ContainsKey(tid)) _taskText[tid] = ("Task #" + tid, null);
                        entry = new TodoEntry { Status = "pending", Text = TaskText(tid, "pending") };
                        _tasksById[tid] = entry;
                        Todos.Add(entry);
                    }
                }
                var (subject, activeForm) = _taskText.TryGetValue(tid, out var cur) ? cur : ("", (string?)null);
                if (input["subject"]?.GetValue<string>() is { } ns) subject = ns;
                if (input["activeForm"]?.GetValue<string>() is { } na) activeForm = na;
                // No code path may write an empty label: a blank bullet still counts in "n/m" and reads as a bug.
                if (string.IsNullOrWhiteSpace(subject)) subject = "Task #" + tid;
                _taskText[tid] = (subject, activeForm);
                if (input["status"]?.GetValue<string>() == "deleted")
                {
                    Todos.Remove(entry);
                    _tasksById.Remove(tid);
                }
                else
                {
                    if (input["status"]?.GetValue<string>() is { } st) entry.Status = st;
                    entry.Text = TaskText(tid, entry.Status);
                }
                RaiseTodoProps();
            }
        }
        if (tool.Name is "Edit" or "MultiEdit" && tool.DiffLines.Count == 0)
        {
            foreach (var l in EditDiffLines(input, tool.Name)) tool.DiffLines.Add(l);
            tool.NotifyDiffChanged();
            if (tool.EditOps.Count == 0) tool.EditOps.AddRange(EditOpsFor(input, tool.Name));
        }
        else if (tool.Name == "Write")
        {
            // Full-file write: treat every line of content as added so the card shows "+N" like Edit does.
            // Rebuild whenever input is (re)applied so late/final payloads still update the count.
            if (tool.EditOps.Count == 0) tool.EditOps.AddRange(EditOpsFor(input, "Write"));
            else
            {
                tool.EditOps.Clear();
                tool.EditOps.AddRange(EditOpsFor(input, "Write"));
            }
            tool.DiffLines.Clear();
            var content = input["content"]?.GetValue<string>() ?? "";
            if (content.Length > 0)
            {
                foreach (var line in content.Replace("\r\n", "\n").Split('\n'))
                    tool.DiffLines.Add(new DiffLine { Kind = "add", Text = line });
            }
            tool.NotifyDiffChanged();
        }
        else if (tool.Name == "CodexEdit" && input["diff"]?.GetValue<string>() is { } unified)
        {
            tool.DiffLines.Clear(); // completed/refreshed payloads replace the snapshot; they are not deltas
            foreach (var line in Diff.CodexLines(unified, input["kind"]?.GetValue<string>(),
                         input["diff_format"]?.GetValue<string>()))
                tool.DiffLines.Add(line);
            tool.NotifyDiffChanged();
        }
        if (tool.Name is "Write" or "Edit" or "MultiEdit" or "NotebookEdit" or "CodexEdit"
            && (input["file_path"] ?? input["notebook_path"])?.GetValue<string>() is { } path)
        {
            TrackArtifact(path);
        }
    }

    private void TrackArtifact(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        var full = AbsoluteArtifactPath(path);
        if (!_filesByPath.TryGetValue(full, out var existing))
        {
            // Remove before inserting so bindings never see an unbounded list. Eviction affects only the
            // preview panel; files on disk retain every change.
            while (Files.Count >= MaxFileArtifacts)
            {
                var oldest = Files[^1];
                Files.RemoveAt(Files.Count - 1);
                if (ReferenceEquals(SelectedFile, oldest)) SelectedFile = null;
            }
            Files.Insert(0, existing = new FileArtifact { Path = path, Writes = 1 });
        }
        else existing.Writes++;
        if (SelectedFile is null || SelectedFile.Path == existing.Path) SelectedFile = existing;
    }

    private void OnFilesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        // ClearFiles and rewind both mutate the collection, as do consumers of this public property.
        // Keep the index in sync through those same notifications rather than leaving stale file entries.
        if (e.Action == NotifyCollectionChangedAction.Reset) _filesByPath.Clear();
        foreach (var removed in e.OldItems?.OfType<FileArtifact>() ?? Enumerable.Empty<FileArtifact>())
            _filesByPath.Remove(AbsoluteArtifactPath(removed.Path));
        foreach (var added in e.NewItems?.OfType<FileArtifact>() ?? Enumerable.Empty<FileArtifact>())
            _filesByPath[AbsoluteArtifactPath(added.Path)] = added;
    }

    /// <summary>Replace the visible checklist from Claude's TodoWrite, Codex's turn/plan/updated or VibeCode's todo_write.</summary>
    private void ReplaceTodos(JsonArray todos, ICollection<TodoEntry>? toolTodos = null)
    {
        if (!KeepsTodoList)
        {
            // An agent team keeps no checklists; the tool card still shows what the agent sent.
            if (toolTodos is not null) foreach (var entry in TodoEntries(todos)) toolTodos.Add(entry);
            return;
        }
        Todos.Clear();
        // A full replacement supersedes Task* bookkeeping too; leaving these maps populated would let an old
        // TaskUpdate mutate a newly supplied Codex/Claude plan.
        _tasksById.Clear();
        _taskIdByTool.Clear();
        _taskText.Clear();
        _adoptFailed.Clear();
        foreach (var entry in TodoEntries(todos))
        {
            Todos.Add(entry);
            toolTodos?.Add(entry);
        }
        RaiseTodoProps();
    }

    /// <summary>Checklist rows from the shared {content, status, activeForm} shape: the present-tense activeForm while a
    /// step runs, else its content. A blank or unreadable row is skipped, not thrown, so one malformed card in a
    /// replayed transcript cannot stop the rest of the history from loading.</summary>
    private static IEnumerable<TodoEntry> TodoEntries(JsonArray todos)
    {
        foreach (var t in todos.OfType<JsonObject>())
        {
            var status = NodeString(t["status"]) ?? "pending";
            var activeForm = status == "in_progress" ? NodeString(t["activeForm"]) : null;
            var text = string.IsNullOrWhiteSpace(activeForm) ? NodeString(t["content"]) : activeForm;
            if (string.IsNullOrWhiteSpace(text)) continue;
            yield return new TodoEntry { Status = status, Text = text };
        }
    }

    /// <summary>Re-key a TaskCreate entry from its provisional id onto the real one the CLI announces in the tool
    /// result ("Task #22 created successfully: …"). Without this every later TaskUpdate misses and silently no-ops.</summary>
    private void AdoptTaskId(ToolItem tool)
    {
        if (!_taskIdByTool.TryGetValue(tool.Id, out var prov)) return;
        if (ExtractTaskId(tool.Result) is not { } real)
        {
            // The result named no id we recognise. Flag the row so a later TaskUpdate can reconcile onto it instead of
            // opening a second, permanently duplicated row for the same task.
            if (IsProvisional(prov)) _adoptFailed.Add(prov);
            return;
        }
        if (real == prov) return;
        _taskIdByTool[tool.Id] = real;
        ReKeyTask(prov, real);
    }

    // Provisional ids are minted locally by TaskCreate and replaced once the CLI names the real one.
    private static bool IsProvisional(string id) => id.StartsWith("new:", StringComparison.Ordinal);

    /// <summary>Pull the real task id out of a TaskCreate result. The CLI's prose ("Task #22 created successfully")
    /// is only one of the shapes it has used - also accept a structured result ({"taskId":"22"} / {"id":22}) and a
    /// bare number, so a wording change can't strand the row under its provisional id forever.</summary>
    private static string? ExtractTaskId(string? result)
    {
        if (string.IsNullOrWhiteSpace(result)) return null;
        var m = System.Text.RegularExpressions.Regex.Match(result, @"[Tt]ask #(\d+)");
        if (m.Success) return m.Groups[1].Value;
        m = System.Text.RegularExpressions.Regex.Match(result, @"""(?:taskId|task_id|id)""\s*:\s*""?(\d+)""?");
        if (m.Success) return m.Groups[1].Value;
        var trimmed = result.Trim();
        return trimmed.Length is > 0 and <= 18 && trimmed.All(char.IsAsciiDigit) ? trimmed : null;
    }

    private static int StatusRank(string? s) => s switch
    {
        "completed" => 3,
        "in_progress" => 2,
        "pending" => 1,
        _ => 0,
    };

    /// <summary>Move a task's row and text from one id to another, MERGING with anything already filed under the
    /// target. One CLI task must occupy exactly one row no matter what order the payloads arrive in, so the merge
    /// keeps the most advanced status seen on either row and the best known text (a real subject always beats the
    /// "Task #N" placeholder).</summary>
    private void ReKeyTask(string from, string to)
    {
        if (from == to) return;
        _adoptFailed.Remove(from);
        _taskText.Remove(from, out var fromText);
        _taskText.TryGetValue(to, out var toText);
        _taskText[to] = MergeText(fromText, toText, to);

        if (!_tasksById.Remove(from, out var entry))
        {
            if (_tasksById.TryGetValue(to, out var only)) { only.Text = TaskText(to, only.Status); RaiseTodoProps(); }
            return;
        }
        // Evict any entry already filed under the real id: overwriting the map alone would strand its row in Todos
        // forever - unreachable from any map, so no later TaskUpdate could ever advance or remove it. Its STATUS is
        // not garbage though: an update may already have moved it to in_progress/completed, so carry that across
        // rather than regressing the task to the provisional row's "pending".
        if (_tasksById.TryGetValue(to, out var stale) && !ReferenceEquals(stale, entry))
        {
            if (StatusRank(stale.Status) > StatusRank(entry.Status)) entry.Status = stale.Status;
            Todos.Remove(stale);
        }
        _tasksById[to] = entry;
        entry.Text = TaskText(to, entry.Status);
        RaiseTodoProps();
    }

    // Best-known text for a merged row: a real subject beats a "Task #N" placeholder, which beats nothing.
    private static (string Subject, string? ActiveForm) MergeText(
        (string Subject, string? ActiveForm) a, (string Subject, string? ActiveForm) b, string id)
    {
        var placeholder = "Task #" + id;
        bool Real(string? s) => !string.IsNullOrWhiteSpace(s) && s != placeholder && !IsPlaceholderOfAnyId(s);
        var subject = Real(a.Subject) ? a.Subject
            : Real(b.Subject) ? b.Subject
            : !string.IsNullOrWhiteSpace(a.Subject) ? a.Subject
            : !string.IsNullOrWhiteSpace(b.Subject) ? b.Subject
            : placeholder;
        return (subject, a.ActiveForm ?? b.ActiveForm);
    }

    private static bool IsPlaceholderOfAnyId(string s) =>
        System.Text.RegularExpressions.Regex.IsMatch(s, @"^Task #\d+$");

    // Show the present-tense activeForm while a task runs, else its subject (mirrors TodoWrite's behaviour).
    private string TaskText(string id, string status)
    {
        var (subject, activeForm) = _taskText.TryGetValue(id, out var t) ? t : ("", (string?)null);
        return status == "in_progress" && !string.IsNullOrEmpty(activeForm) ? activeForm! : subject;
    }

    private void RaiseTodoProps()
    {
        Raise(nameof(TodoSummary)); Raise(nameof(TodoDone)); Raise(nameof(TodoTotal));
        Raise(nameof(TodoRemaining)); Raise(nameof(TodoProgress)); Raise(nameof(HasTodos));
    }

    public string TodoSummary
    {
        get
        {
            if (Todos.Count == 0) return "";
            var done = Todos.Count(t => t.Status == "completed");
            return $"{done}/{Todos.Count}";
        }
    }

    public int TodoDone => Todos.Count(t => t.Status == "completed");
    public int TodoTotal => Todos.Count;
    /// <summary>Outstanding (not-yet-completed) todos. The pane badge binds THIS and hides at 0, so a finished list
    /// stops advertising a stale count (e.g. "5" when all five are already done).</summary>
    public int TodoRemaining => Todos.Count(t => t.Status != "completed");
    public double TodoProgress => Todos.Count == 0 ? 0 : (double)TodoDone / Todos.Count;
    public bool HasTodos => Todos.Count > 0;

    private static LiveUsage UsageOf(JsonNode? usage) => new(
        LongOrZero(usage?["input_tokens"]),
        LongOrZero(usage?["cache_creation_input_tokens"]),
        LongOrZero(usage?["cache_read_input_tokens"] ?? usage?["cached_input_tokens"]),
        LongOrZero(usage?["output_tokens"]));

    private void SetLiveUsage(LiveUsage usage)
    {
        if (_liveTurnUsage == usage)
        {
            Raise(nameof(CostText));
            PublishLiveTelemetry(); // Metadata can correct the price without changing the token counts.
            return;
        }
        TrackTokenUsage(usage);
        _liveTurnUsage = usage;
        Raise(nameof(TokensText));
        Raise(nameof(HasTokens));
        Raise(nameof(HasTokenRates));
        Raise(nameof(CostText));
        PublishLiveTelemetry();
    }

    /// <summary>
    /// Hand this turn's running total to the telemetry windows, so a wall being watched shows the turn while it
    /// generates rather than only once it commits. Every path that moves <see cref="_liveTurnUsage"/> comes
    /// through <see cref="SetLiveUsage"/>, including the reset at turn end, so this is the one place it needs
    /// saying - and the row is dropped by the same call that clears the snapshot.
    ///
    /// Costs one volatile read when no telemetry window is open, which is the normal case: this runs on the
    /// streaming path, several times a second during a busy turn.
    /// </summary>
    private void PublishLiveTelemetry()
    {
        if (!LiveTurnTelemetry.Instance.IsWatched) return;
        if (!_liveTurnUsage.HasTokens) { LiveTurnTelemetry.Instance.Clear(this); return; }
        LiveTurnTelemetry.Instance.Report(this, Provider, UsageModel,
            _liveTurnUsage.Input, _liveTurnUsage.CacheWrite, _liveTurnUsage.CacheRead, _liveTurnUsage.Output,
            SessionId, Cwd, estimatedCostUsd: LiveEstimatedCost);
    }

    private void ResetLiveUsage()
    {
        _liveUsageByMessage.Clear();
        _liveMessageByStream.Clear();
        _liveOutputCharsByMessage.Clear();
        _anonymousLiveMessageId = 0;
        _messagePricing.Clear();
        _liveCostEstimate = null;
        SetLiveUsage(default);
        ResetTokenUsageTurn();
    }

    /// <summary>
    /// Roughly how many characters one output token carries. Deliberately on the HIGH side, because the estimate
    /// it feeds is only ever allowed to raise a message's output count: undershooting means the real figure
    /// corrects it upward a moment later, whereas overshooting would leave the wall quoting tokens that were
    /// never generated. Prose runs near 3.8 and code and digit runs are far denser than that - the 400-line count
    /// this was measured against billed 848 output tokens for 1 492 characters - so 4 undershoots almost always.
    /// </summary>
    private const double OutputCharsPerToken = 4.0;

    /// <summary>How often a mid-message estimate is allowed to move the readouts. The wall redraws once a second,
    /// so anything faster than this is work nobody can see.</summary>
    private const long LiveEstimateIntervalMs = 250;

    /// <summary>
    /// Turn streamed characters into a provisional output-token count for the message being generated.
    ///
    /// The API reports output tokens ONCE per message, in the message_delta that closes it - message_start says
    /// out=2 and nothing moves again until the message ends. On a turn whose model thinks for minutes that makes
    /// every live figure on the telemetry wall sit at zero for the whole message and then jump, which reads as
    /// "no tokens have been used" at exactly the moment the most are being burned. The text and thinking deltas
    /// are the only thing arriving meanwhile, so the count is estimated from them and then replaced wholesale by
    /// the real figure - see <see cref="RaiseLiveOutput"/> for why the replacement can only ever be upward.
    /// </summary>
    private void EstimateLiveOutput(string streamKey, string? chunk)
    {
        EstimateStreamingTokenRate(chunk);
        if (!IsClaude || string.IsNullOrEmpty(chunk)) return;
        if (!_liveMessageByStream.TryGetValue(streamKey, out var id)) return;

        _liveOutputCharsByMessage.TryGetValue(id, out var chars);
        chars += chunk!.Length;
        _liveOutputCharsByMessage[id] = chars;
        if (!RaiseLiveOutput(id, Math.Floor(chars / OutputCharsPerToken))) return;

        // The estimate is kept on every delta but only PUBLISHED a few times a second: a busy stream can deliver
        // hundreds of deltas a second, and each publish walks every message of the turn and takes the telemetry
        // lock. Whatever this tick skips is picked up by the next one, by the pulse, or by the real usage.
        var now = Environment.TickCount64;
        if (now - _lastLiveEstimateAt < LiveEstimateIntervalMs) return;
        _lastLiveEstimateAt = now;
        RefreshClaudeLiveUsage();
    }

    /// <summary>
    /// Raise one message's output count, never lower it. Returns true when the figure actually moved.
    ///
    /// Monotonic on purpose, and it is the guard that makes estimating safe at all: a chat publishes its turn to
    /// <see cref="LiveTurnTelemetry"/> as a running TOTAL, and that service reads a total which went DOWN as a
    /// fresh turn rather than a correction, so it would re-count the whole figure. A message's real output only
    /// ever grows, so clamping upward cannot lose a real token - the worst an over-eager estimate can do is hold
    /// a slightly high figure until the turn commits, at which point the authoritative row replaces it entirely.
    /// </summary>
    private bool RaiseLiveOutput(string id, double output)
    {
        _liveUsageByMessage.TryGetValue(id, out var usage);
        if (output <= usage.Output) return false;
        _liveUsageByMessage[id] = usage with { Output = output };
        return true;
    }

    /// <summary>
    /// Run the pulse for exactly as long as this chat is working. Hung off <see cref="Status"/> so every way a
    /// turn can end - result, interrupt, error, the chat closing - stops it without needing to be listed here.
    /// </summary>
    private void SyncLivePulse()
    {
        if (!IsWorking)
        {
            _livePulse?.Stop();
            return;
        }
        if (_livePulse is null)
        {
            // Comfortably inside LiveTurnTelemetry's 45-second staleness cutoff, and slow enough that an idle
            // wait costs nothing measurable.
            _livePulse = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _livePulse.Tick += (_, _) => LivePulse();
        }
        _livePulse.Start();
    }

    /// <summary>
    /// Re-publish this turn even when nothing about it changed.
    ///
    /// Two things need that. A turn sitting in a long tool call emits no usage and no deltas, so without this its
    /// row ages out of <see cref="LiveTurnTelemetry"/> after 45 seconds and the wall stops counting a turn that
    /// is very much still running. And a telemetry window OPENED mid-turn only ever sees chats that report after
    /// it armed - publishing is skipped entirely while nothing is watching - so without this the wall would show
    /// nothing at all until the current message ended.
    /// </summary>
    private void LivePulse()
    {
        // Flush any estimate the throttle above held back, then publish regardless of whether it moved.
        if (IsClaude) RefreshClaudeLiveUsage();
        PublishLiveTelemetry();
    }

    /// <param name="mainThread">False for a subagent's request. Its tokens still count toward spend, but its
    /// context is a separate, much smaller conversation and must not redefine this chat's occupancy.</param>
    private void CaptureClaudeAssistantUsage(JsonNode? message, bool mainThread = true)
    {
        var usage = message?["usage"];
        if (usage is null) return;
        var id = message?["id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id)) id = $"assistant:{++_anonymousLiveMessageId}";
        CaptureMessagePricing(id, message, usage);
        SetLiveMessageUsage(id, UsageOf(usage));
        if (mainThread) UpdateContext(usage, null);
        RefreshClaudeLiveUsage();
    }

    /// <summary>Record a message's real usage without ever walking its output count backwards - the estimate
    /// running underneath it may already have reached a higher figure. See <see cref="RaiseLiveOutput"/>.</summary>
    private void SetLiveMessageUsage(string id, LiveUsage usage)
    {
        _liveUsageByMessage.TryGetValue(id, out var current);
        _liveUsageByMessage[id] = usage with { Output = Math.Max(current.Output, usage.Output) };
    }

    private void CaptureClaudeMessageStart(string streamKey, JsonNode ev, bool mainThread = true)
    {
        var message = ev["message"];
        var id = message?["id"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(id)) id = $"stream:{streamKey}:{++_anonymousLiveMessageId}";
        _liveMessageByStream[streamKey] = id;
        if (message?["usage"] is not { } usage) return;
        CaptureMessagePricing(id, message, usage);
        SetLiveMessageUsage(id, UsageOf(usage));
        if (mainThread) UpdateContext(usage, null);
        RefreshClaudeLiveUsage();
    }

    private void CaptureClaudeMessageDelta(string streamKey, JsonNode ev)
    {
        if (ev["usage"] is not { } usage) return;
        if (!_liveMessageByStream.TryGetValue(streamKey, out var id))
        {
            id = $"stream:{streamKey}:{++_anonymousLiveMessageId}";
            _liveMessageByStream[streamKey] = id;
        }
        _liveUsageByMessage.TryGetValue(id, out var current);
        CaptureMessagePricing(id, null, usage);
        SetLiveMessageUsage(id, new LiveUsage(
            usage["input_tokens"] is null ? current.Input : LongOrZero(usage["input_tokens"]),
            usage["cache_creation_input_tokens"] is null ? current.CacheWrite : LongOrZero(usage["cache_creation_input_tokens"]),
            usage["cache_read_input_tokens"] is null ? current.CacheRead : LongOrZero(usage["cache_read_input_tokens"]),
            usage["output_tokens"] is null ? current.Output : LongOrZero(usage["output_tokens"])));
        RefreshClaudeLiveUsage();
    }

    private void RefreshClaudeLiveUsage()
    {
        double input = 0, cacheWrite = 0, cacheRead = 0, output = 0, cost = 0;
        foreach (var (id, usage) in _liveUsageByMessage)
        {
            input += usage.Input;
            cacheWrite += usage.CacheWrite;
            cacheRead += usage.CacheRead;
            output += usage.Output;
            cost += MessageCost(id, usage);
        }
        _liveCostEstimate = cost;
        SetLiveUsage(new LiveUsage(input, cacheWrite, cacheRead, output));
    }

    /// <summary>
    /// Merge runs of consecutive text/thinking deltas addressed to the same content block into one event.
    /// Token-level streams (Codex especially) otherwise cost a full string copy of the whole message per token.
    /// Only adjacent events merge, and only within one drained batch, so ordering with every other event kind
    /// (block start/stop, tool events, results) is preserved exactly.
    /// </summary>
    private static IEnumerable<JsonNode> CoalesceStreamDeltas(List<JsonNode> batch)
    {
        for (var i = 0; i < batch.Count; i++)
        {
            var node = batch[i];
            if (!TryReadDelta(node, out var key, out var index, out var deltaType, out var field, out var text))
            {
                yield return node;
                continue;
            }
            System.Text.StringBuilder? combined = null;
            while (i + 1 < batch.Count
                   && TryReadDelta(batch[i + 1], out var nextKey, out var nextIndex, out var nextType, out _, out var nextText)
                   && nextKey == key && nextIndex == index && nextType == deltaType)
            {
                (combined ??= new System.Text.StringBuilder(text)).Append(nextText);
                i++;
            }
            if (combined is not null && node["event"]?["delta"] is JsonObject delta)
                delta[field] = combined.ToString();
            yield return node;
        }
    }

    private static string StreamKey(string? parentToolUseId, string? subagentThreadId) =>
        string.IsNullOrWhiteSpace(subagentThreadId)
            ? parentToolUseId ?? "root"
            : $"subagent:{subagentThreadId}:{parentToolUseId ?? "root"}";

    private static string StreamKey(JsonNode node) =>
        StreamKey(NodeString(node["parent_tool_use_id"]), NodeString(node["subagent_thread_id"]));

    private static bool TryReadDelta(JsonNode node, out string key, out int index, out string deltaType, out string field, out string text)
    {
        key = ""; index = -1; deltaType = ""; field = ""; text = "";
        if (node is not JsonObject o || o["type"]?.GetValue<string>() != "stream_event") return false;
        if (o["event"] is not JsonObject ev || ev["type"]?.GetValue<string>() != "content_block_delta") return false;
        if (ev["delta"] is not JsonObject delta) return false;
        deltaType = delta["type"]?.GetValue<string>() ?? "";
        field = deltaType switch { "text_delta" => "text", "thinking_delta" => "thinking", _ => "" };
        if (field.Length == 0 || delta[field] is not JsonValue value) return false;
        try { text = value.GetValue<string>(); }
        catch { return false; }
        key = StreamKey(o);
        index = ev["index"]?.GetValue<int>() ?? 0;
        return true;
    }

    private void ApplyStreamEvent(JsonNode m)
    {
        var parent = NodeString(m["parent_tool_use_id"]);
        var subagentThreadId = NodeString(m["subagent_thread_id"]);
        var key = StreamKey(parent, subagentThreadId);
        var ev = m["event"];
        if (ev is null) return;
        var eventType = ev["type"]?.GetValue<string>();
        if (IsClaude)
        {
            if (eventType == "message_start")
                CaptureClaudeMessageStart(key, ev, mainThread: parent is null && subagentThreadId is null);
            else if (eventType == "message_delta") CaptureClaudeMessageDelta(key, ev);
        }
        switch (eventType)
        {
            case "message_start":
                _streams[key] = new List<ItemVm?>();
                if (_retryNote is not null) { _retryNote = null; Raise(nameof(WorkingText)); Raise(nameof(WorkingStatus)); }
                break;
            case "content_block_start":
                {
                    if (!_streams.TryGetValue(key, out var st)) _streams[key] = st = new List<ItemVm?>();
                    var index = ev["index"]?.GetValue<int>() ?? st.Count;
                    while (st.Count <= index) st.Add(null);
                    var cb = ev["content_block"] as JsonObject;
                    var cbType = cb?["type"]?.GetValue<string>();
                    ItemVm? item = cbType switch
                    {
                        "text" => new TextItem { Text = cb?["text"]?.GetValue<string>() ?? "", Streaming = true },
                        // Seed any initial thinking text from content_block_start (mirrors text blocks). Empty is
                        // normal at start; thinking_delta then fills it when display is summarized.
                        "thinking" or "redacted_thinking" => new ThinkingItem
                        {
                            Text = cb?["thinking"]?.GetValue<string>() ?? "",
                            Streaming = true,
                        },
                        "tool_use" or "server_tool_use" or "mcp_tool_use" => new ToolItem
                        {
                            Id = cb?["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString(),
                            Name = cb?["name"]?.GetValue<string>() ?? "?",
                        },
                        _ => null,
                    };
                    if (item is ToolItem tool) _toolById[tool.Id] = tool;
                    if (item is not null) AddDisplayItem(Container(parent, subagentThreadId), item);
                    st[index] = item;
                    break;
                }
            case "content_block_delta":
                {
                    if (!_streams.TryGetValue(key, out var st)) break;
                    var index = ev["index"]?.GetValue<int>() ?? 0;
                    if (index >= st.Count) break;
                    var delta = ev["delta"] as JsonObject;
                    switch (delta?["type"]?.GetValue<string>())
                    {
                        case "text_delta" when st[index] is TextItem ti:
                            {
                                var chunk = delta["text"]?.GetValue<string>() ?? "";
                                if (chunk.Length > 0 && m["is_replay"]?.GetValue<bool>() != true) RecordAssistantActivity();
                                ti.Append(chunk);
                                if (m["is_replay"]?.GetValue<bool>() != true) EstimateLiveOutput(key, chunk);
                                break;
                            }
                        case "thinking_delta" when st[index] is ThinkingItem th:
                            {
                                // Omitted-display streams often send thinking:"" with estimated_tokens only — skip no-ops.
                                var chunk = delta["thinking"]?.GetValue<string>();
                                if (!string.IsNullOrEmpty(chunk)) th.Append(chunk);
                                // Thinking is billed as output, so it counts toward the estimate exactly like text does.
                                if (m["is_replay"]?.GetValue<bool>() != true) EstimateLiveOutput(key, chunk);
                                break;
                            }
                    }
                    break;
                }
            case "content_block_stop":
                {
                    if (!_streams.TryGetValue(key, out var st)) break;
                    var index = ev["index"]?.GetValue<int>() ?? 0;
                    if (index < st.Count)
                    {
                        if (st[index] is TextItem ti) { ti.Streaming = false; RefreshOrbQuiet(); }
                        if (st[index] is ThinkingItem th) th.Streaming = false;
                    }
                    break;
                }
        }
    }

    private static string TextOfContent(JsonNode? content)
    {
        if (content is JsonValue v) return v.GetValue<string>();
        if (content is JsonArray arr)
            return string.Join("\n", arr.OfType<JsonObject>()
                .Where(b => b["type"]?.GetValue<string>() == "text")
                .Select(b => b["text"]?.GetValue<string>()));
        return "";
    }

    /// <summary>Read a JSON number as int without throwing if it's missing or a string.</summary>
    private static int NumOrZero(JsonNode? n)
    {
        if (n is null) return 0;
        try { return (int)n.GetValue<double>(); }
        catch { return int.TryParse(n.ToString(), out var v) ? v : 0; }
    }

    /// <summary>Read a JSON number regardless of whether the parser stored it as an integer or floating point.</summary>
    private static double? DoubleOrNull(JsonNode? n)
    {
        if (n is null) return null;
        try { return n.GetValue<double>(); }
        catch
        {
            try { return n.GetValue<long>(); }
            catch
            {
                return double.TryParse(n.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : null;
            }
        }
    }

    private static double DoubleOrZero(JsonNode? n) => DoubleOrNull(n) ?? 0;

    /// <summary>Read an integral JSON value regardless of whether its runtime representation is int, long or double.</summary>
    private static long LongOrZero(JsonNode? n)
    {
        if (n is null) return 0;
        try { return n.GetValue<long>(); }
        catch
        {
            try { return checked((long)n.GetValue<double>()); }
            catch { return long.TryParse(n.ToString(), out var value) ? value : 0; }
        }
    }

    /// <summary>Turn a web_search/web_fetch tool-result block into readable markdown for the tool card.</summary>
    private static (string text, bool error) SummarizeServerTool(string blockType, JsonNode? content)
    {
        // Error shape: content is an object whose type ends in "_error".
        if (content is JsonObject eo && (eo["type"]?.GetValue<string>()?.EndsWith("_error") ?? false))
            return ($"Error: {eo["error_code"]?.GetValue<string>() ?? "request failed"}", true);

        if (blockType == "web_search_tool_result" && content is JsonArray results)
        {
            var lines = results.OfType<JsonObject>()
                .Where(r => r["type"]?.GetValue<string>() == "web_search_result")
                .Select(r =>
                {
                    var title = r["title"]?.GetValue<string>() ?? "(untitled)";
                    var url = r["url"]?.GetValue<string>() ?? "";
                    return $"- [{title}]({url})";
                }).ToList();
            var header = $"{lines.Count} result{(lines.Count == 1 ? "" : "s")}";
            return (lines.Count == 0 ? header : $"{header}\n{string.Join("\n", lines)}", false);
        }

        if (blockType == "web_fetch_tool_result" && content is JsonObject fetch)
        {
            var url = fetch["url"]?.GetValue<string>();
            var src = fetch["content"]?["source"];
            var body = src?["type"]?.GetValue<string>() == "text" ? src?["data"]?.GetValue<string>() : null;
            var head = url is null ? "Fetched page" : $"Fetched {url}";
            return (body is null ? head : $"{head}\n\n{ToolItem.Trunc(body, 2000)}", false);
        }

        return (NormalizeResult(content), false);
    }

    private static string NormalizeResult(JsonNode? content)
    {
        if (content is null) return "";
        if (content is JsonValue v) return v.GetValue<string>();
        if (content is JsonArray arr)
            return string.Join("\n", arr.Select(b =>
                b is JsonObject o && o["type"]?.GetValue<string>() == "text"
                    ? o["text"]?.GetValue<string>() ?? ""
                    : b?.ToJsonString() ?? ""));
        return content.ToJsonString();
    }

    public void RefreshPreview() => LoadPreview();

    /// <summary>Clear the artifacts panel: drop the preview and every tracked file entry.
    /// Only clears the in-app list - it never deletes the files on disk.</summary>
    public void ClearFiles()
    {
        SelectedFile = null;   // also clears the preview via LoadPreview
        Files.Clear();
    }

    private void LoadPreview()
    {
        if (_selectedFile is null) { PreviewText = ""; return; }
        try
        {
            var info = new FileInfo(_selectedFile.Path);
            if (!info.Exists) { PreviewText = "(file not found)"; return; }
            if (info.Length > 400_000) { PreviewText = "(file too large to preview - use Open)"; return; }
            PreviewText = File.ReadAllText(_selectedFile.Path);
        }
        catch (Exception ex) { PreviewText = $"(could not read file: {ex.Message})"; }
    }
}

internal static class DispatcherExtensions
{
    public static void BeginPriorityInvoke(this Dispatcher d, Action a) =>
        d.BeginInvoke(a, DispatcherPriority.Background);
}
