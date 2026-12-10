using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VibeCode.Services;

namespace VibeCode.UI;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        Raise(name);
        return true;
    }
}

public abstract class ItemVm : Observable
{
    private static long _nextDisplaySequence;
    // Keeps interleaved bridge activity in arrival order without copying or re-owning transcript items.
    internal long DisplaySequence { get; } = Interlocked.Increment(ref _nextDisplaySequence);
    /// <summary>When a row loaded from saved history was first written. A restored or forked team loads each agent's
    /// history on its own, so the shared terminal orders those rows by this instead of by when they finished loading.</summary>
    internal DateTimeOffset? HistoryTime { get; set; }
}

/// <summary>Backing collection for a chat transcript. A plain Add lands ABOVE the pinned tail — the live
/// <see cref="PendingItem"/> orb and then any <see cref="QueuedItem"/> — so the greyed
/// "Queued · sends when the agent finishes" cards stay parked at the very bottom where they read as "still to
/// come", with the "still thinking" orb just above them at the end of what has actually been said. Cards are
/// appended here from several layers — stream/tool output, permission requests, and the bridge/manager notices
/// MainViewModel posts straight onto a peer's transcript — and enforcing the rule inside the collection keeps all
/// of them honest instead of trusting every caller to remember.</summary>
public sealed class TranscriptItems : ObservableCollection<ItemVm>
{
    /// <summary>How far down the pinned tail an item belongs. Ordinary content is 0 and sits above everything.</summary>
    internal static int TailRank(ItemVm item) => item switch
    {
        QueuedItem => 2,
        PendingItem => 1,
        _ => 0,
    };

    /// <summary>Set while saved history is replayed: every row added meanwhile was written at this time. Stamped
    /// before the add is announced, so the shared terminal already sees it when it places the row.</summary>
    internal DateTimeOffset? HistoryTime { get; set; }

    protected override void InsertItem(int index, ItemVm item)
    {
        if (HistoryTime is { } written) item.HistoryTime ??= written;
        // Only plain appends are redirected. An explicit Insert at a known index is left alone, and each tail
        // member must still be able to reach past everything it outranks.
        if (index == Count)
        {
            var rank = TailRank(item);
            // Only the pinned suffix can outrank an append. Walking from the start made restoring
            // N ordinary rows quadratic, even with no queued prompts or thinking row at all.
            while (index > 0 && TailRank(this[index - 1]) > rank) index--;
        }
        base.InsertItem(index, item);
    }
}

/// <summary>
/// A file/image the user attached to a message. Carries both the wire payload
/// (base64 bytes or inlined text) and a thumbnail for display.
/// </summary>
public sealed class Attachment : Observable
{
    public required string Kind { get; init; }        // image | document | text
    public required string FileName { get; init; }
    public string? MediaType { get; init; }           // image/png, image/jpeg, application/pdf, ...
    public byte[]? Data { get; init; }                // image/document bytes
    public string? Text { get; init; }                // text-file contents (inlined as a text block)
    public BitmapSource? Preview { get; init; }        // thumbnail for image attachments (null => show a chip)

    public bool IsImage => Kind == "image";
    public bool HasPreview => Preview is not null;
    public string Base64 => Data is null ? "" : System.Convert.ToBase64String(Data);
    /// <summary>Segoe Fluent glyph for the chip when there's no image thumbnail.</summary>
    public string Glyph => Kind switch { "document" => "", _ => "" };   // document / generic file
    public string SizeText
    {
        get
        {
            var bytes = Data?.Length ?? (Text is null ? 0 : System.Text.Encoding.UTF8.GetByteCount(Text));
            return bytes >= 1024 * 1024 ? $"{bytes / 1024.0 / 1024.0:0.0} MB"
                 : bytes >= 1024 ? $"{bytes / 1024.0:0} KB"
                 : $"{bytes} B";
        }
    }
}

/// <summary>One Codex child thread surfaced by app-server's collabAgentToolCall/subAgentActivity lifecycle.</summary>
public sealed class SubagentItem : ItemVm
{
    private string _threadId = "";
    private string? _parentToolUseId;
    private string _label = "Subagent";
    private string _task = "";
    private string _activity = "Starting";
    private string _status = "pendingInit";
    private bool _expanded;
    private TextItem? _reportedResult;
    private string? _workflowAgentId;
    private ObservableCollection<ItemVm> _transcript = new();

    public SubagentItem() => _transcript.CollectionChanged += OnTranscriptChanged;

    public required string ThreadId { get => _threadId; set => Set(ref _threadId, value); }
    /// <summary>The Claude Agent/Task tool that owns this worker. Codex child threads do not need one.</summary>
    public string? ParentToolUseId { get => _parentToolUseId; set => Set(ref _parentToolUseId, value); }

    /// <summary>
    /// True for a row mirrored out of a running Workflow rather than reported by the provider's own subagent stream.
    ///
    /// A Workflow's agents are real child sessions, but the CLI announces them on a different channel entirely
    /// (<c>task_progress.workflow_progress</c>) and never lists them in the subagent snapshot — so the roster has to
    /// be told about them separately, and must not then treat that snapshot as evidence they have gone away.
    /// </summary>
    public bool FromWorkflow { get; init; }

    /// <summary>For a workflow row: the run's own id for this agent, which names its transcript file
    /// (<c>agent-&lt;id&gt;.jsonl</c>) inside the run's transcript directory. Reported by the run itself once the
    /// agent starts, so it is null while the agent is still queued — and the empty-state text has to move off
    /// "waiting" the moment it lands, hence the notification.</summary>
    public string? WorkflowAgentId
    {
        get => _workflowAgentId;
        set { if (Set(ref _workflowAgentId, value)) Raise(nameof(TranscriptEmptyText)); }
    }

    /// <summary>True once this row's on-disk transcript has been streamed in, so a re-open does not replay it.</summary>
    public bool WorkflowTranscriptLoaded { get; set; }

    /// <summary>For a workflow row: the step its transcript on disk shows it on, and the newest one it finished,
    /// followed while the run is live (see ChatViewModel.FollowWorkflowAgent). Any other subagent streams its tool
    /// rows into <see cref="Transcript"/>, which says the same thing directly.</summary>
    public AgentActivityStep? LiveStep { get; set; }
    public AgentActivityStep? LastStep { get; set; }

    public string Label { get => _label; set => Set(ref _label, value); }
    public string Task { get => _task; set => Set(ref _task, value); }
    public string Activity { get => _activity; set => Set(ref _activity, value); }
    /// <summary>The inline Codex card shares its transcript with the roster inspector. Its controls are deferred.</summary>
    public bool Expanded { get => _expanded; set => Set(ref _expanded, value); }
    public string Status
    {
        get => _status;
        set
        {
            if (!Set(ref _status, value)) return;
            Raise(nameof(IsActive));
            Raise(nameof(IsAbandoned));
            Raise(nameof(StatusText));
            Raise(nameof(VisualStatus));
            Raise(nameof(TranscriptEmptyText));
        }
    }

    /// <summary>
    /// Live child conversation. Claude aliases this to the existing Agent tool's Children collection; Codex writes
    /// child-thread events here directly. A shared collection keeps the inline Agent card and inspector in sync.
    /// </summary>
    public ObservableCollection<ItemVm> Transcript => _transcript;
    public bool HasTranscript => _transcript.Count > 0;
    public string TranscriptEmptyText => FromWorkflow
        // Its inner events never reach the session stream, so this is read from the run's own transcript files on
        // disk instead. Until the journal names this agent there is nothing to open yet.
        ? WorkflowAgentId is null
            ? IsActive
                ? "Waiting for this agent's transcript to appear on disk…"
                : "This run kept no transcript for this agent."
            : "Reading this agent's transcript…"
        : IsActive
            ? "Waiting for this subagent's first detailed event…"
            : "This provider did not retain detailed output for this subagent.";

    internal void UseTranscript(ObservableCollection<ItemVm> transcript)
    {
        if (ReferenceEquals(_transcript, transcript)) return;
        _transcript.CollectionChanged -= OnTranscriptChanged;
        _transcript = transcript;
        _transcript.CollectionChanged += OnTranscriptChanged;
        Raise(nameof(Transcript));
        Raise(nameof(HasTranscript));
    }

    /// <summary>Some app-server versions deliver only the child's final report on the parent collaboration item.</summary>
    internal void ApplyReportedResult(string? report)
    {
        if (string.IsNullOrWhiteSpace(report)
            || Transcript.OfType<TextItem>().Any(item => item.Text == report)) return;
        _reportedResult = new TextItem { Text = report };
        Transcript.Add(_reportedResult);
    }

    internal void ReconcileReportedResult(string? text)
    {
        // A delayed child message replaces the fallback report instead of showing it twice.
        if (_reportedResult is not { } reported || reported.Text != text) return;
        Transcript.Remove(reported);
        _reportedResult = null;
    }

    private void OnTranscriptChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Raise(nameof(HasTranscript));

    public bool IsActive => _status is "pendingInit" or "running";

    /// <summary>
    /// Stopped without ever finishing — the turn that owned it was interrupted or failed and took it down, or the
    /// provider reported the child itself interrupted. It returned no result and nothing will report on it again.
    ///
    /// The roster leaves these out entirely rather than listing dead rows beside the live ones: the model's usual
    /// response to a stopped fan-out is to launch the same one again, and a roster that keeps both showed twenty-two
    /// workers for eleven that were actually running. The evidence is not lost — the Agent card that spawned each one
    /// is still in the transcript with everything it managed to do.
    /// </summary>
    public bool IsAbandoned => _status is "interrupted" or "shutdown" or "notFound";

    public string StatusText => _status switch
    {
        "pendingInit" => "starting",
        "running" => "running",
        "completed" => "done",
        "interrupted" => "stopped",
        "errored" => "error",
        "shutdown" => "closed",
        "notFound" => "unavailable",
        _ => _status,
    };
    /// <summary>Normalized status understood by the shared status-dot brush converter.</summary>
    public string VisualStatus => _status switch
    {
        "pendingInit" => "starting",
        "running" => "running",
        "errored" => "error",
        "interrupted" or "shutdown" or "notFound" => "closed",
        _ => "done",
    };
}

public sealed class UserItem : ItemVm
{
    private TurnRollbackCheckpoint? _rollbackCheckpoint;
    private int _newerPendingTurns;
    private bool _undoInProgress;

    internal bool IsLocalSubmission { get; init; }
    public required string Text { get; init; }
    /// <summary>Stable id used by AgentMemory's deduplication and turn provenance. Never shown in the transcript.</summary>
    internal string MemoryTurnId { get; init; } = "";
    /// <summary>The chat/pane that owns this row. Kept explicitly so shared message templates never have to guess
    /// ownership from the visual tree (which differs between the normal transcript and Bridge panes).</summary>
    public ChatViewModel? Owner { get; init; }
    public bool FromSubagent { get; init; }
    public IReadOnlyList<Attachment>? Attachments { get; init; }
    public bool HasAttachments => Attachments is { Count: > 0 };
    public bool HasText => !string.IsNullOrWhiteSpace(Text);

    // ---- an app-injected message from ANOTHER AGENT (a peer message or a manager work order) ----
    //
    // These arrive as user turns because that is the only way into a session, but they are not the user's words and
    // they should not read like them: the sender is an agent, so the body is markdown, and the app's framing around
    // it (who sent it, plus a block of reply-protocol addressed to the model) is chrome rather than message. The
    // parse either recognises a wire this app built or the row falls back to the ordinary prompt bubble.

    private AgentMessageCard? _agentCard;
    private bool _agentCardParsed;

    /// <summary>UI-only mailbox presentation. Text stays the lightweight provider notification, so showing the
    /// full peer message here cannot fold it into a user prompt or re-inject the body into model context.</summary>
    internal void SetAgentDisplay(AgentMessageCard card)
    {
        if (!PeerMessagePolicy.IsPeerMessage(Text))
            throw new InvalidOperationException("Only a peer notification can carry a mailbox display card.");
        _agentCard = card;
        _agentCardParsed = true;
        Raise(nameof(IsAgentMessage)); Raise(nameof(IsUserPrompt));
        Raise(nameof(AgentGlyph)); Raise(nameof(AgentSender)); Raise(nameof(AgentKind)); Raise(nameof(AgentBody));
    }

    private AgentMessageCard? AgentCard
    {
        get
        {
            if (_agentCardParsed) return _agentCard;
            _agentCardParsed = true;
            _agentCard = AgentMessagePresentation.TryParse(Text, out var card) ? card : null;
            return _agentCard;
        }
    }

    /// <summary>True only for a message written by another agent — never for anything the human typed. This is what
    /// gates markdown rendering: the user's own prompt stays literal, so a prompt ABOUT markdown still shows its
    /// backticks instead of quietly rewriting what they asked.</summary>
    public bool IsAgentMessage => AgentCard is not null;
    public bool IsUserPrompt => AgentCard is null;
    public string AgentGlyph => AgentCard?.Glyph ?? "";
    public string AgentSender => AgentCard?.Sender ?? "";
    public string AgentKind => AgentCard?.Kind ?? "";
    /// <summary>What the sending agent actually wrote — markdown, without the app's header or reply-protocol.</summary>
    public string AgentBody => AgentCard?.Body ?? Text;

    /// <summary>Single-line snippet of the prompt for the "jump to your messages" navigator list (newlines collapsed).</summary>
    public string Preview => CompactToolPresentation.ToSingleLine(Text);
    /// <summary>Short hover text for the navigator row — full Preview can be thousands of chars (bridge/system
    /// prompts) and turns the default ToolTip into a screen-covering blob.</summary>
    public string ToolTipPreview
    {
        get
        {
            var p = Preview;
            const int max = 140;
            if (p.Length <= max) return p;
            return p[..(max - 1)] + "…";
        }
    }

    /// <summary>Only locally-sent prompts have a checkpoint. Restored/history messages deliberately do not.</summary>
    public bool ShowUndo => _rollbackCheckpoint is not null && !FromSubagent;
    public bool CanUndo => !UndoCascades && _rollbackCheckpoint?.CanRollback == true;

    /// <summary>
    /// How many later prompts in this same chat would be rewound along with this one.
    ///
    /// The checkpoint engine can only unwind newest-first — restoring an older turn under a newer one would strand
    /// the newer edits on a workspace state they were never written against. That is a real constraint, but it used
    /// to be expressed by DISABLING every arrow except the newest, which is indistinguishable from a broken button:
    /// you click the prompt you want to go back to, three turns up, and nothing happens at all. So the ordering is
    /// now satisfied by rewinding the chain instead of refusing it.
    /// </summary>
    public int NewerPendingTurns => _newerPendingTurns;
    public bool UndoCascades => _newerPendingTurns > 0;

    /// <summary>A click either rewinds the prompt or explains why it cannot be restored. Checkpoint failures and
    /// overlapping edits must not turn the visible arrow into a silent no-op. Only an in-progress rewind or an
    /// already-restored prompt disables the action; the checkpoint engine still validates every file restore.</summary>
    public bool CanRequestUndo => !_undoInProgress
                                  && _rollbackCheckpoint is { WasRolledBack: false };
    public bool HasUndoStatus => _rollbackCheckpoint?.WasRolledBack == true;
    public int UndoChangedFileCount => _rollbackCheckpoint?.ChangedFileCount ?? 0;
    public string UndoStatusText => HasUndoStatus ? "Changes undone · prompt restored" : "";
    public string UndoToolTip
    {
        get
        {
            if (_rollbackCheckpoint is null) return "Undo is unavailable for restored history";
            if (_undoInProgress) return "Stopping this turn and restoring the prompt…";
            if (_rollbackCheckpoint.WasRolledBack) return "This prompt's file changes have already been undone";
            if (_rollbackCheckpoint.UnavailableReason is { Length: > 0 } reason) return reason;
            if (UndoCascades)
                return $"Go back to this prompt — also undoes the {_newerPendingTurns} newer prompt" +
                       $"{(_newerPendingTurns == 1 ? "" : "s")} in this chat and their file changes";
            if (_rollbackCheckpoint.BlockedByNewerTurn) return "Undo the newer prompt that also edited these files first (including other Bridge panes)";
            if (!_rollbackCheckpoint.IsCompleted) return "Stop this turn and its subagents, then restore the prompt and undo its changes";
            var files = _rollbackCheckpoint.ChangedFileCount;
            return files == 0
                ? "Restore this prompt and its attachments to the message input"
                : $"Undo this prompt's changes in {files} file{(files == 1 ? "" : "s")} and restore it to the message input";
        }
    }

    internal TurnRollbackCheckpoint? RollbackCheckpoint => _rollbackCheckpoint;
    internal bool UndoBlockedByLaterTurn => UndoCascades;

    internal void SetUndoInProgress(bool inProgress)
    {
        if (!Set(ref _undoInProgress, inProgress)) return;
        Raise(nameof(CanRequestUndo));
        Raise(nameof(UndoToolTip));
    }

    internal void AttachRollbackCheckpoint(TurnRollbackCheckpoint checkpoint)
    {
        if (_rollbackCheckpoint is not null)
            _rollbackCheckpoint.StateChanged -= OnRollbackStateChanged;
        _rollbackCheckpoint = checkpoint;
        checkpoint.StateChanged += OnRollbackStateChanged;
        OnRollbackStateChanged();
    }

    internal void SetNewerPendingTurns(int count)
    {
        if (_newerPendingTurns == count) return;
        _newerPendingTurns = count;
        Raise(nameof(NewerPendingTurns));
        Raise(nameof(UndoCascades));
        Raise(nameof(CanUndo));
        Raise(nameof(CanRequestUndo));
        Raise(nameof(UndoToolTip));
    }

    private void OnRollbackStateChanged()
    {
        Raise(nameof(ShowUndo));
        Raise(nameof(CanUndo));
        Raise(nameof(CanRequestUndo));
        Raise(nameof(HasUndoStatus));
        Raise(nameof(UndoChangedFileCount));
        Raise(nameof(UndoStatusText));
        Raise(nameof(UndoToolTip));
    }
}

/// <summary>A message accepted while an agent was still working. Normal queue entries may be folded together;
/// extended-queue entries stay independent so a long FIFO can be dispatched in controlled chunks.</summary>
public sealed class QueuedItem : ItemVm
{
    private string _text = "";
    /// <summary>Settable, not init-only: a prompt typed while this one is still pending is folded into it rather
    /// than stacking a second card (see ChatViewModel.QueuePrompt). One pending card, one "Send prompt now".</summary>
    public required string Text
    {
        get => _text;
        set { if (Set(ref _text, value)) { Raise(nameof(HasText)); Raise(nameof(IsGoalCommand)); } }
    }
    public bool IsGoalCommand => GoalPolicy.TryParseCommand(Text, out _);
    /// <summary>App-owned context that rides on the wire with exactly this prompt and is never shown in its bubble (an
    /// agent team's /message note). It is kept here rather than on the chat's Prelude so a peer notice dispatched while
    /// the prompt waits cannot carry it off.</summary>
    internal string? WireNote { get; set; }
    /// <summary>The chat or Bridge pane that owns this queue entry. Shared item templates must not infer ownership
    /// from their visual ancestors because the normal transcript and Bridge panes have different trees.</summary>
    public required ChatViewModel Owner { get; init; }
    private IReadOnlyList<Attachment>? _attachments;
    /// <summary>Grows when a folded-in prompt brings its own attachments.</summary>
    public IReadOnlyList<Attachment>? Attachments
    {
        get => _attachments;
        set { if (Set(ref _attachments, value)) Raise(nameof(HasAttachments)); }
    }
    private bool _extended;
    /// <summary>True when this entry belongs to the opt-in extended queue. Extended entries are never folded into
    /// their neighbour and are dispatched in the owner's configured 1-3 request chunks. Settable, not init-only:
    /// turning extended queue off demotes whatever is still pending back to ordinary entries so they fold together
    /// (see ChatViewModel.CollapseExtendedQueue).</summary>
    public bool Extended
    {
        get => _extended;
        internal set { if (Set(ref _extended, value)) RefreshQueueState(); }
    }
    private bool _isQueueHead;
    /// <summary>Only the oldest pending prompt owns the shared "Send prompt now" action.</summary>
    public bool IsQueueHead { get => _isQueueHead; internal set => Set(ref _isQueueHead, value); }
    private int _queuePosition;
    private int _queueTotal;
    private int _retryCount;
    public int QueuePosition { get => _queuePosition; private set => Set(ref _queuePosition, value); }
    public int QueueTotal { get => _queueTotal; private set => Set(ref _queueTotal, value); }
    public int RetryCount
    {
        get => _retryCount;
        internal set { if (Set(ref _retryCount, value)) RefreshQueueState(); }
    }
    public string QueueStatusText => Extended && Owner.ExtendedQueuePaused
            ? Owner.ExtendedQueuePauseText
            : Extended
                ? $"Extended queue · {QueuePosition}/{QueueTotal} · {Owner.ExtendedQueueChunkSize} per turn" +
                  (RetryCount > 0 ? $" · retry {RetryCount}" : "")
                // An agent that is still starting (a teammate that just joined, a pane coming back) has no turn to
                // finish: its prompt is pending until the agent is up, not queued behind work.
                : IsPending ? "Pending · sends when the agent is ready"
                : "Queued · sends when the agent finishes";
    /// <summary>The owner is still starting, so this prompt waits for it to come up rather than for a turn to end.</summary>
    public bool IsPending => Owner.Status == "starting";
    public string QueueActionText => Extended
        ? Owner.ExtendedQueuePaused ? "Resume queue" : "Send next chunk now"
        : Owner.IsCodex ? "Send message now" : "Send prompt now";
    public string QueueActionToolTip => Extended
        ? Owner.ExtendedQueuePaused
            ? "Resume the extended queue now instead of waiting for the next usage check"
            : $"Stop the active turn if needed, then send the next {Owner.ExtendedQueueChunkSize} queued request(s)"
        : IsPending ? "Send it now, without waiting for the agent to finish starting"
        : "Stop the active turn if needed, then send all queued prompts together";

    internal void UpdateQueuePosition(int position, int total)
    {
        QueuePosition = position;
        QueueTotal = total;
        RefreshQueueState();
    }

    internal void RefreshQueueState()
    {
        Raise(nameof(IsPending));
        Raise(nameof(QueueStatusText));
        Raise(nameof(QueueActionText));
        Raise(nameof(QueueActionToolTip));
    }
    public bool HasText => !string.IsNullOrWhiteSpace(Text);
    public bool HasAttachments => Attachments is { Count: > 0 };
}

public sealed class TextItem : ItemVm
{
    // A streaming message renders as markdown too, not as raw source. The template binds RenderText (not Text):
    // MdXaml rebuilds the whole FlowDocument on every parse and the CLI emits deltas far faster than that, so the
    // snapshot is published on a throttle whose interval grows with the message. Without this a long turn showed
    // literal "[file.cs:27](C:/...)" links and "1." / "- " list source for as long as the turn ran.

    // U+258C LEFT HALF BLOCK, built from its code point: a literal glyph here would be mangled the next time this
    // file is round-tripped through PowerShell (see the TodoEntry.Mark / ToolItem.Icon mojibake trap).
    private static readonly string Cursor = char.ConvertFromUtf32(0x258C);
    // Measured against MdXaml 1.27.0, which parses synchronously on the UI thread: ~0.02 ms per character
    // (~17 ms at 1k chars, ~97 ms at 4k, ~356 ms at 20k). A fixed interval would therefore peg the UI thread on a
    // long message, so the interval scales with length and holds the parse at roughly an eighth of wall time.
    private const double IntervalPerChar = 0.16;
    private const int MinIntervalMs = 120, MaxIntervalMs = 3_000;

    private string _text = "", _render = "";
    private bool _streaming;
    private DateTime _published = DateTime.MinValue;
    private DispatcherTimer? _flush;

    /// <summary>The raw message text — what Copy yields and what the final assistant message reconciles against.</summary>
    public string Text
    {
        get => _text;
        set { if (Set(ref _text, value)) { Raise(nameof(HasText)); Publish(); } }
    }

    public bool Streaming
    {
        get => _streaming;
        // Both edges publish immediately: the first delta shouldn't wait for a tick, and the finished text must
        // land exactly (no cursor, no synthetic fence) the moment the block stops.
        set { if (Set(ref _streaming, value)) Publish(force: true); }
    }

    /// <summary>Markdown handed to the viewer: the finished text once idle, otherwise a throttled snapshot.</summary>
    public string RenderText => _render;

    /// <summary>
    /// Set once the app has ROUTED this reply's <c>@@</c> directives, which drops them from what is rendered.
    ///
    /// A directive is an instruction to the app, and once it has been carried out the pane already says so with a
    /// "messaged agent #3" divider while the recipient holds the message itself. Leaving the block on screen shows
    /// the same text twice and buries the agent's actual report under protocol source ending in a bare "@@END".
    /// Display only: <see cref="Text"/> keeps the reply verbatim, so Copy, the manager relay and anything that
    /// re-reads the turn still see exactly what the model wrote.
    /// </summary>
    /// <param name="verb">Only the verb the app actually routed, so a block nobody acted on stays on screen.</param>
    public void HideRoutedDirective(string verb)
    {
        if (!_hiddenVerbs.Add(verb)) return;
        Publish(force: true);
    }

    private readonly HashSet<string> _hiddenVerbs = new(StringComparer.Ordinal);
    private string? _hiddenGoalStatus;

    public void HideGoalStatus(string marker)
    {
        _hiddenGoalStatus = marker;
        Publish(force: true);
    }

    public bool HasText => !string.IsNullOrWhiteSpace(_text);

    public void Append(string delta) { _text += delta; Raise(nameof(Text)); Raise(nameof(HasText)); Publish(); }

    private void Publish(bool force = false)
    {
        var interval = (int)Math.Clamp(_text.Length * IntervalPerChar, MinIntervalMs, MaxIntervalMs);
        if (!force && _streaming && (DateTime.UtcNow - _published).TotalMilliseconds < interval)
        {
            ScheduleFlush(interval);   // a stream that stalls mid-throttle still lands its last delta
            return;
        }
        StopFlush();
        _published = DateTime.UtcNow;
        var next = Snapshot(out var visualizations);
        if (!visualizations.SequenceEqual(_visualizations))
        {
            _visualizations = visualizations;
            Raise(nameof(Visualizations));
            Raise(nameof(HasVisualizations));
        }
        if (next == _render) return;
        _render = next;
        Raise(nameof(RenderText));
    }

    private IReadOnlyList<VisualizationReference> _visualizations = [];

    /// <summary>Visualizations this reply pointed at with Codex's <c>visualize</c> content reference. The reference is
    /// lifted out of <see cref="RenderText"/> (it is private-use delimiters around JSON, meant for the host) and shown
    /// as a card that opens the visualization; <see cref="Text"/> keeps it.</summary>
    public IReadOnlyList<VisualizationReference> Visualizations => _visualizations;
    public bool HasVisualizations => _visualizations.Count > 0;

    // Closing an unterminated fence keeps a half-streamed code block rendering as code instead of leaking its
    // source into the prose; it is dropped again as soon as the model writes the real closing fence.
    private string Snapshot(out IReadOnlyList<VisualizationReference> visualizations)
    {
        // First, so a goal marker behind the reference is still the text's last line when it is stripped below.
        var text = _streaming
            ? VisualizationContent.ExtractStreaming(_text, out visualizations)
            : VisualizationContent.Extract(_text, out visualizations);
        // Never while streaming: a half-written block does not parse, so the text would reflow the moment its
        // terminator arrived. The flag is only set once the turn has ended anyway.
        text = _hiddenVerbs.Count > 0 && !_streaming ? AgentDirectiveParser.Strip(text, _hiddenVerbs) : text;
        if (!_streaming && _hiddenGoalStatus is { } marker)
            text = GoalPolicy.StripTrailingMarker(text, marker);
        return !_streaming ? text : IsFenceOpen(text) ? text + Cursor + "\n```" : text + Cursor;
    }

    private static bool IsFenceOpen(string s)
    {
        var open = false;
        for (var i = 0; i < s.Length;)
        {
            var end = s.IndexOf('\n', i);
            if (end < 0) end = s.Length;
            if (s.AsSpan(i, end - i).TrimStart().StartsWith("```")) open = !open;
            i = end + 1;
        }
        return open;
    }

    private void ScheduleFlush(int interval)
    {
        if (_flush is not null) return;
        _flush = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(interval) };
        _flush.Tick += (_, _) => Publish(force: true);
        _flush.Start();
    }

    private void StopFlush()
    {
        if (_flush is null) return;
        _flush.Stop();
        _flush = null;
    }
}

public sealed class ThinkingItem : ItemVm
{
    private string _text = "";
    private bool _streaming;
    private bool _expanded;
    private List<ThinkingItem>? _folded;   // later blocks shown in this row, oldest first
    private ThinkingItem? _row;            // on a folded block: the row that shows it

    public bool Expanded { get => _expanded; set => Set(ref _expanded, value); }

    /// <summary>What the row shows: this block, then each block folded into it, a blank line apart. Setting it -
    /// like <see cref="Append"/> and setting <see cref="Streaming"/> - changes this block alone, so the ingest code
    /// keeps finishing every block through the item it streamed into, folded or not.</summary>
    public string Text
    {
        get => _folded is null ? _text
            : string.Join("\n\n", _folded.Prepend(this).Select(block => block._text).Where(text => text.Length > 0));
        set
        {
            if (_text == value) return;
            _text = value;
            RowTextChanged();
        }
    }

    /// <summary>True while any block in the row is still arriving.</summary>
    public bool Streaming
    {
        get => _streaming || _folded?.Any(block => block._streaming) == true;
        set
        {
            if (_streaming == value) return;
            _streaming = value;
            RowStreamingChanged();
        }
    }

    public string Header => Streaming ? "Thinking…" : "Thought process";
    // HasText gates the expander in the template: real reasoning text -> clickable card that expands to the
    // body; no text -> a static "Thought process" marker (never a dead expander that opens an empty box).
    // Claude: newer models default thinking.display to "omitted" (empty thinking + signature only). We launch
    // with --thinking-display summarized so thinking_delta carries plaintext summaries like interactive

    public bool HasText => Text.Length > 0;
    public void Append(string delta)
    {
        if (string.IsNullOrEmpty(delta)) return;
        _text += delta;
        RowTextChanged();
    }

    /// <summary>Show <paramref name="next"/> in this row rather than a row of its own. Models often think in two or
    /// three blocks before acting, which stacked identical "Thought process" rows. The block stays its own object,
    /// so it streams and finishes exactly as before; this row only displays it.</summary>
    public void Fold(ThinkingItem next)
    {
        next._row = this;
        (_folded ??= []).Add(next);
        RowTextChanged();
        RowStreamingChanged();
    }

    private void RowTextChanged()
    {
        var row = _row ?? this;
        row.Raise(nameof(Text));
        row.Raise(nameof(HasText));
    }

    private void RowStreamingChanged()
    {
        var row = _row ?? this;
        row.Raise(nameof(Streaming));
        row.Raise(nameof(Header));
    }
}

/// <summary>
/// The "still going" mark parked at the end of the transcript for as long as a turn is in flight.
///
/// It exists for the stretch this app used to have no answer for: the model is thinking, or a tool has been
/// running for a minute, and the conversation just sits there. The status strip says "working…" but the place
/// the reader is actually looking — the bottom of the transcript — is frozen.
///
/// It is a transcript item rather than an overlay for two reasons. The message list is a virtualizing ListBox
/// whose ScrollViewer lives inside its own template, so anything wedged in below the items would cost pixel
/// virtualization; and both the main window and every Bridge pane bind the same collection to the same implicit
/// templates, so as an item it lands on both surfaces with no second copy of the XAML.
///
/// <see cref="Quiet"/> is the "and nothing is being said" half. It goes false while a text block is actually
/// streaming, because the words arriving are already the proof of life and a spinner under them is just noise.
/// The item itself stays put across that — the template fades the orb instead of collapsing it, so text
/// starting and stopping never shunts the transcript up and down under someone mid-read.
/// </summary>
public sealed class PendingItem : ItemVm
{
    private bool _quiet = true;
    public bool Quiet { get => _quiet; set => Set(ref _quiet, value); }
}

public sealed class DiffLine : Observable
{
    public required string Kind { get; init; } // add | del | ctx
    public required string Text { get; init; }
}

public sealed class TodoEntry : Observable
{
    private string _status = "pending";
    private string _text = "";
    public required string Status { get => _status; set { if (Set(ref _status, value)) { Raise(nameof(Mark)); Raise(nameof(Done)); } } }  // pending | in_progress | completed
    public required string Text { get => _text; set => Set(ref _text, value); }
    /// <summary>Segoe Fluent Icons glyph: checked box / dash box / empty box.</summary>
    public string Mark => Status switch { "completed" => "", "in_progress" => "", _ => "" };
    public bool Done => Status == "completed";
}

public sealed partial class ToolItem : ItemVm
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string DisplayName => BridgeToolPresentation.CardDisplayName(Name, Input) ?? (Name == "CodexEdit" ? Str(Input?["kind"]) switch
    {
        "add" => "Create",
        "delete" => "Delete",
        _ => "Edit",
    } : Name);

    private JsonNode? _input;
    private string _status = "running";  // running | done | error
    private string? _result;
    private bool _isError;
    private bool _expanded;
    private bool _isAgent;
    private string? _progressText;
    private double _elapsed;
    private string? _summaryOverride;

    // JsonNode children reference their parents. A retained tool row must own only its arguments,
    // not the full provider envelope (including sibling text, images and the parser's backing buffer).
    // DeepClone alone can share the immutable JsonElement document, so reparse just the input payload.
    public JsonNode? Input
    {
        get => _input;
        set { _input = value?.Parent is null ? value : JsonNode.Parse(value.ToJsonString()); RaiseAll(); }
    }
    public string Status { get => _status; set { if (Set(ref _status, value)) { Raise(nameof(IsRunning)); Raise(nameof(LookupStatus)); Raise(nameof(LookupAccessibleName)); } } }
    public string? Result { get => _result; set { if (Set(ref _result, value)) Raise(nameof(ResultCapped)); } }
    public bool IsError { get => _isError; set { if (Set(ref _isError, value)) { Raise(nameof(ResultCapped)); Raise(nameof(LookupStatus)); Raise(nameof(LookupAccessibleName)); } } }
    public bool Expanded { get => _expanded; set => Set(ref _expanded, value); }
    public bool IsAgent { get => _isAgent; set { if (Set(ref _isAgent, value)) Raise(nameof(Icon)); } }
    /// <summary>VibeCode's own todo_write, from any provider. Its card shows the checklist it set.</summary>
    public bool IsTodoTool => BridgeMcpConnection.IsTodoToolCall(Name, _input);
    public string? ProgressText { get => _progressText; set => Set(ref _progressText, value); }
    public double Elapsed { get => _elapsed; set { if (Set(ref _elapsed, value)) Raise(nameof(ElapsedText)); } }
    public string? SummaryOverride
    {
        get => _summaryOverride;
        set
        {
            if (!Set(ref _summaryOverride, value)) return;
            Raise(nameof(Summary));
            Raise(nameof(HeaderSummary));
        }
    }

    public ObservableCollection<ItemVm> Children { get; } = new();
    public ObservableCollection<DiffLine> DiffLines { get; } = new();
    public ObservableCollection<TodoEntry> Todos { get; } = new();

    public bool IsRunning => _status == "running";
    public string ElapsedText => _elapsed > 0 && IsRunning ? $"{_elapsed:0}s" : "";

    // ---- edit coalescing + line stats (Edit/MultiEdit) ----
    private int _editCount = 1;
    /// <summary>How many consecutive edits to the same file this one card represents (coalesced display).</summary>
    public int EditCount { get => _editCount; set { if (Set(ref _editCount, value)) { Raise(nameof(EditCountText)); Raise(nameof(IsMultiEdit)); } } }
    public bool IsMultiEdit => _editCount > 1;
    public string EditCountText => _editCount > 1 ? $"{_editCount} edits" : "";
    public int Added => DiffLines.Count(d => d.Kind == "add");
    public int Removed => DiffLines.Count(d => d.Kind == "del");
    /// <summary>True when the header should show a green/red line count (edits + full-file Write).</summary>
    public bool HasDiffStat => (Added > 0 || Removed > 0) && Name is "Edit" or "MultiEdit" or "CodexEdit" or "Write";
    /// <summary>"+12  −3" (uses the real minus sign so it lines up). Write is all adds, so − stays 0.</summary>
    public string DiffStat => $"+{Added}  −{Removed}";
    /// <summary>Call after DiffLines change so the +/- stat + count refresh.</summary>
    public void NotifyDiffChanged() { Raise(nameof(Added)); Raise(nameof(Removed)); Raise(nameof(DiffStat)); Raise(nameof(HasDiffStat)); }

    /// <summary>Ordered (old,new) string pairs for every edit this card represents - accumulates across coalesced
    /// same-file edits so the code viewer can reconstruct the pre-edit file and show cumulative green/red.</summary>
    public List<(string Old, string New)> EditOps { get; } = new();
    /// <summary>Absolute path of the file this tool targets (Edit/Write/MultiEdit/NotebookEdit), if any.</summary>
    public string? FilePath => ToolFileRange.PathFromInput(Input as JsonObject);

    /// <summary>
    /// Best guess at the line this edit landed on, so "Open in editor" can put the caret there. Located by
    /// searching the file on disk for the edit's first replaced line rather than by tracking offsets: the
    /// file has usually moved on by the time the user clicks, and a stale offset would jump somewhere wrong.
    /// Null when it cannot be pinned down, which simply means the editor opens at the top.
    /// </summary>
    public int? FirstEditedLine
    {
        get
        {
            var path = FilePath;
            if (string.IsNullOrWhiteSpace(path)) return null;
            var needle = Str(Input?["new_string"]) ?? Str(Input?["old_string"]) ?? Str(Input?["content"]);
            if (!string.IsNullOrWhiteSpace(needle))
            {
                try
                {
                    var probe = needle.Split('\n')[0].TrimEnd('\r').Trim();
                    if (probe.Length >= 4)
                    {
                        var lines = System.IO.File.ReadAllLines(path);
                        for (var i = 0; i < lines.Length; i++)
                            if (lines[i].Contains(probe, StringComparison.Ordinal)) return i + 1;
                    }
                }
                catch { /* unreadable file just means fall through to the named range */ }
            }
            return _input as JsonObject is { } args && ToolFileRange.FromInput(args) is { } range ? range.Start : null;
        }
    }
    /// <summary>Whether the "View full code" affordance applies (file-editing tools).</summary>
    public bool CanViewCode => Name is "Edit" or "MultiEdit" or "CodexEdit" or "Write" or "NotebookEdit";
    private static string? Str(JsonNode? n) { try { return n?.GetValue<string>(); } catch { return null; } }

    /// <summary>
    /// The shell tools - "Bash" on POSIX, "PowerShell" on Windows - share one display policy: a single call can
    /// return pages of compiler/test output, so a failure must never auto-open the card, and they group together
    /// in compact mode. Anything that special-cases "Bash" almost certainly means "any shell".
    /// </summary>
    public static bool IsShellTool(string name) => name is "Bash" or "PowerShell" or "BashOutput" or "KillShell";

    /// <summary>Segoe Fluent Icons glyph for the tool.</summary>
    public string Icon => Name switch
    {
        "Workflow" => "",                               // hierarchy - a fan-out of agents
        "Bash" or "PowerShell" or "BashOutput" or "KillShell" => "",    // command prompt
        "Read" => "",                                   // page
        "Write" => "",                                  // document
        "CodexEdit" when Str(Input?["kind"]) == "add" => "",
        "Edit" or "MultiEdit" or "NotebookEdit" or "CodexEdit" => "",  // pencil
        "Grep" or "Glob" or "LS" => "",                 // search
        "WebSearch" or "WebFetch" => "",                // globe
        "Task" or "Agent" or "spawn_subagent" => "",
        "TodoWrite" => "",                              // checked box
        _ when IsTodoTool => "",                    // checked box: VibeCode's todo_write, from any provider
        "AskUserQuestion" => "",                        // help
        "ExitPlanMode" or "EnterPlanMode" => "",        // document
        "Skill" or "SlashCommand" => "",                // lightning
        _ when Name.StartsWith("mcp__", StringComparison.Ordinal) || Name.StartsWith("mcp_", StringComparison.Ordinal) => "",          // plug (Claude mcp__ / Gemini mcp_)
        _ => "",                                        // gear
    };

    public string Summary
    {
        get
        {
            if (_summaryOverride is not null) return _summaryOverride;
            if (BridgeToolPresentation.Summary(Name, _input) is { } bridgeSummary) return Trunc(bridgeSummary, 90);
            var i = _input;
            if (i is null) return "";
            return Name switch
            {
                "Bash" or "PowerShell" => S(i["command"]) ?? S(i["description"]) ?? "",
                "Read" or "Write" => ToolFileRange.FileSummary(i as JsonObject, S(i["file_path"])),
                "Edit" or "MultiEdit" or "CodexEdit" => ToolFileRange.FileSummary(i as JsonObject, S(i["file_path"])),
                "NotebookEdit" => S(i["notebook_path"]) ?? "",
                "Grep" => $"{S(i["pattern"])}{(S(i["path"]) is { } p ? $"  in {p}" : "")}",
                "Glob" => S(i["pattern"]) ?? "",
                "WebFetch" => S(i["url"]) ?? "",
                "WebSearch" => WebSearchSummary(i),
                "Task" or "Agent" or "spawn_subagent" =>
                    S(i["description"]) ?? Trunc(S(i["prompt"]) ?? "", 90),
                "TaskCreate" => S(i["subject"]) ?? "",
                "TaskUpdate" => S(i["subject"]) ?? (S(i["status"]) is { } us ? $"#{S(i["taskId"])}: {us}" : $"#{S(i["taskId"])}"),
                "TodoWrite" => $"{(i["todos"] as JsonArray)?.Count ?? 0} items",
                // A Workflow's whole script is its input, so the generic JSON fallback below rendered several KB of
                // JavaScript as the card title. meta.description is what the run is actually FOR.
                "Workflow" => WorkflowSummary(i),
                "ExitPlanMode" => "proposed a plan",
                "Skill" or "SlashCommand" => S(i["command"]) ?? S(i["skill"]) ?? "",
                _ => Trunc(i.ToJsonString(), 90),
            };
            static string? S(JsonNode? n) => n?.GetValue<string>();
        }
    }

    /// <summary>Name a Workflow from its own <c>meta</c>, or from the saved script / registered name when it was
    /// re-invoked by path instead of by value.</summary>
    private static string WorkflowSummary(JsonNode input)
    {
        var (name, description) = WorkflowRun.ReadMeta(input["script"]?.GetValue<string>());
        if (description.Length > 0) return description;
        if (name.Length > 0) return name;
        if (input["name"]?.GetValue<string>() is { Length: > 0 } registered) return registered;
        if (input["scriptPath"]?.GetValue<string>() is { Length: > 0 } path)
            return System.IO.Path.GetFileNameWithoutExtension(path);
        return "workflow";
    }

    /// <summary>Live phase/agent tree for a Workflow tool call, filled from the CLI's progress snapshots.
    /// Null for every other tool.</summary>
    public WorkflowRun? Workflow
    {
        get => _workflow;
        set { if (Set(ref _workflow, value)) Raise(nameof(HasWorkflow)); }
    }
    public bool HasWorkflow => _workflow is not null;
    private WorkflowRun? _workflow;

    /// <summary>The CLI's background-task id for this tool call, when it launched one. Needed because the
    /// completion event (<c>task_updated</c>) is keyed by task id, not by tool_use_id.</summary>
    public string? TaskId { get; set; }

    /// <summary>
    /// A genuinely single-line form for collapsed headers. TextWrapping="NoWrap" does not suppress explicit CR/LF
    /// characters, which previously let multiline PowerShell commands expand a supposedly collapsed tool row.
    /// </summary>
    public string HeaderSummary => CompactToolPresentation.ToSingleLine(Summary);

    /// <summary>Just the line numbers, docked on the right of a compact file row so a long Gemini path cannot
    /// ellipsis <c>: 19-26</c> off the end of HeaderSummary.</summary>
    public string LineRangeText => ToolFileRange.Describe(_input as JsonObject) ?? "";
    public bool HasLineRange => LineRangeText.Length > 0;

    public string AgentType => (Input?["subagent_type"]?.GetValue<string>())
        ?? (Input?["agent_type"]?.GetValue<string>())
        ?? "agent";

    public static bool IsSubagentSpawnTool(string? name) =>
    name is "Agent" or "Task" or "spawn_subagent"
    || string.Equals(name, "SpawnSubagent", StringComparison.OrdinalIgnoreCase)
    || string.Equals(name, "spawn_agent", StringComparison.OrdinalIgnoreCase);
    public string BodyKind => Name switch
    {
        "Edit" or "MultiEdit" or "CodexEdit" => "diff",
        "TodoWrite" => "todos",
        "Write" => "write",
        "ExitPlanMode" => "markdown",
        _ => "generic",
    };
    public string InputPretty => Input?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "";
    public string WriteContent => Trunc(Input?["content"]?.GetValue<string>() ?? "", 6000);
    public string PlanMarkdown => Input?["plan"]?.GetValue<string>() ?? "";
    // A successful todo_write receipt is counts and a reminder written for the model; the checklist above it is the output.
    public string ResultCapped => IsTodoTool && !_isError ? "" : Trunc(LaunchNotice(Name, _result) ?? _result ?? "", 6000);

    /// <summary>
    /// Collapse a background-launch tool result down to the one line that is addressed to the USER.
    ///
    /// Both launches hand back a block of text written for the MODEL. Verbatim, from a real run: the async Agent
    /// one opens "Async agent launched successfully. (This tool result is internal metadata - never quote or paste
    /// any part of it, including the agentId below, into a user-facing reply.)" and then lists that agent id, an
    /// internal output_file path, and a paragraph telling the model not to read it - and the card pasted the lot
    /// into the transcript the user is reading, which is the one place it was never meant to appear. The Workflow
    /// launch is the same shape: a transcript dir, a script path, and a {scriptPath: ...} resume fragment.
    ///
    /// Returns null for every other tool, so no other output is touched, and <see cref="Result"/> itself is left
    /// exactly as it arrived - the workflow transcript directory is parsed back out of it
    /// (see <see cref="VibeCode.Services.WorkflowTranscriptStore.DirectoryFromToolResult"/>), so rewriting the
    /// stored text would break the inspector.
    /// </summary>
    internal static string? LaunchNotice(string name, string? result)
    {
        // Gate on the tool NAME first. The phrase below is a real string that shows up in ordinary output - a Bash
        // run that greps a transcript, say - and collapsing that to a launch notice would eat the user's output.
        // Only these three tools can ever return a launch block.
        if (name is not ("Agent" or "Task" or "Workflow")) return null;
        if (string.IsNullOrWhiteSpace(result)) return null;
        var text = result.TrimStart();

        // Two readings, most specific first, so a reworded launch message degrades to showing the raw text
        // rather than silently letting the internal block back onto the screen.
        if (text.StartsWith("Async agent launched", StringComparison.OrdinalIgnoreCase)
            || text.Contains("This tool result is internal metadata", StringComparison.OrdinalIgnoreCase))
            return "Running in the background. Open it from the subagent roster to watch it work.";

        if (text.StartsWith("Workflow launched", StringComparison.OrdinalIgnoreCase))
            return LabelledLine(text, "Run ID:") is { } run
                ? $"Running in the background as {run}. Its agents are listed above."
                : "Running in the background. Its agents are listed above.";

        return null;
    }

    /// <summary>The value of a "Label: value" line in a plain-text tool result, or null if it has none.</summary>
    private static string? LabelledLine(string text, string label)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith(label, StringComparison.OrdinalIgnoreCase)) continue;
            return line[label.Length..].Trim() is { Length: > 0 } value ? value : null;
        }
        return null;
    }
    public string BashCommand => Input?["command"]?.GetValue<string>() ?? "";
    /// <summary>Raw request details needed by compact rows whose dedicated body would otherwise be empty.</summary>
    public string CompactFallbackInput => IsFileLookup || Name == "NotebookEdit" || Name == "WebFetch"
        || Name.StartsWith("mcp__", StringComparison.Ordinal) || Name.StartsWith("mcp_", StringComparison.Ordinal)
        || BridgeToolPresentation.IsTaskActivity(Name, Input)
        ? Trunc(InputPretty, 6000)
        : "";
    /// <summary>Caption for the exact Codex web action shown inside the expanded tool card.</summary>
    public string WebSearchDetailLabel
    {
        get
        {
            if (Name != "WebSearch") return "";
            var action = (Input as JsonObject)?["action"] as JsonObject;
            return NodeString(action?["type"]) switch
            {
                "openPage" => "OPENED PAGE",
                "findInPage" => "FOUND IN PAGE",
                _ => WebSearchQueries(Input).Count > 1 ? "SEARCH QUERIES" : "SEARCH QUERY",
            };
        }
    }
    /// <summary>
    /// Human-readable, lossless details for Codex's search/open/find action. Action-level query fields take
    /// precedence because they describe the actual operation; the required legacy top-level query is the fallback.
    /// </summary>
    public string WebSearchDetails
    {
        get
        {
            if (Name != "WebSearch") return "";
            var input = Input as JsonObject;
            var action = input?["action"] as JsonObject;
            return NodeString(action?["type"]) switch
            {
                "openPage" => NodeString(action?["url"]) ?? NodeString(input?["query"]) ?? "",
                "findInPage" => JoinNonEmpty(NodeString(action?["pattern"]), NodeString(action?["url"])),
                _ => string.Join(Environment.NewLine, WebSearchQueries(input)),
            };
        }
    }

    private void RaiseAll()
    {
        _lookup = null;
        Raise(nameof(Lookup)); Raise(nameof(LookupAccessibleName));
        Raise(nameof(DisplayName)); Raise(nameof(Icon));
        Raise(nameof(Input)); Raise(nameof(Summary)); Raise(nameof(HeaderSummary)); Raise(nameof(InputPretty));
        Raise(nameof(LineRangeText)); Raise(nameof(HasLineRange)); Raise(nameof(FilePath));
        Raise(nameof(WriteContent)); Raise(nameof(PlanMarkdown)); Raise(nameof(BashCommand));
        Raise(nameof(CompactFallbackInput)); Raise(nameof(AgentType));
        Raise(nameof(WebSearchDetailLabel)); Raise(nameof(WebSearchDetails));
    }

    private static string WebSearchSummary(JsonNode? input)
    {
        var obj = input as JsonObject;
        var topLevel = NodeString(obj?["query"]);
        if (!string.IsNullOrWhiteSpace(topLevel)) return topLevel;

        var action = obj?["action"] as JsonObject;
        return NodeString(action?["type"]) switch
        {
            "openPage" => NodeString(action?["url"]) ?? "",
            "findInPage" => JoinNonEmpty(NodeString(action?["pattern"]), NodeString(action?["url"]), "  in  "),
            _ => string.Join("  ·  ", WebSearchQueries(obj)),
        };
    }

    private static List<string> WebSearchQueries(JsonNode? input)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var obj = input as JsonObject;
        var action = obj?["action"] as JsonObject;

        Add(NodeString(action?["query"]));
        if (action?["queries"] is JsonArray queries)
            foreach (var query in queries) Add(NodeString(query));
        if (result.Count == 0) Add(NodeString(obj?["query"]));
        return result;

        void Add(string? value)
        {
            if (!string.IsNullOrWhiteSpace(value) && seen.Add(value)) result.Add(value);
        }
    }

    private static string? NodeString(JsonNode? node)
    {
        try { return node?.GetValue<string>(); }
        catch { return null; }
    }

    private static string JoinNonEmpty(string? first, string? second, string separator = "\n")
    {
        if (string.IsNullOrWhiteSpace(first)) return second ?? "";
        if (string.IsNullOrWhiteSpace(second)) return first;
        return first + separator + second;
    }

    internal static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + $"\n… (+{s.Length - max} chars)";

    /// <summary>A replayed tool output is only ever shown capped (see <see cref="ResultCapped"/>), so once its card is
    /// built there is no need to keep the whole body: a long chat's thousands of outputs cost ~151 MB of strings. Keep a
    /// bounded head - well above every display cap - and note how much was dropped; the full output stays in the session
    /// transcript on disk. Live results are left whole (memory capture, copy, and the settle-time parsers read them).</summary>
    internal const int RetainedHistoryResultCap = 8 * 1024;
    public void TrimResultForHistory()
    {
        if (_result is not { } result || result.Length <= RetainedHistoryResultCap) return;
        _result = result[..RetainedHistoryResultCap]
            + $"\n… [{result.Length - RetainedHistoryResultCap:N0} more characters hidden to save memory; the full output is in the session transcript]";
        Raise(nameof(ResultCapped));
    }
}

/// <summary>
/// A presentation-only run of related tools. The real <see cref="ToolItem"/> instances stay
/// separate so each id still receives its own result/error and compact mode can expose a second-level detail row.
/// With compact mode off the template renders <see cref="Rows"/> in their original order.
/// </summary>
public sealed class CompactToolGroupItem : ItemVm
{
    public const string BashKind = "bash";
    public const string BrowseKind = "browse";
    public const string EditKind = "edit";
    public const string WebKind = "web";
    public const string TaskKind = "task";

    private bool _expanded;
    private bool _compactEnabled;
    private ObservableCollection<ItemVm>? _rowsWithThoughts;

    public CompactToolGroupItem(string kind, bool compactEnabled)
    {
        Kind = kind;
        _compactEnabled = compactEnabled;
    }

    public string Kind { get; }
    public ObservableCollection<ToolItem> Tools { get; } = new();
    public IEnumerable<ItemVm> Rows => _rowsWithThoughts is null ? Tools : _rowsWithThoughts;
    internal bool HasStreamingThought => _rowsWithThoughts?.Any(row => row is ThinkingItem { Streaming: true }) == true;
    internal bool HasExpandedThought => _rowsWithThoughts?.Any(row => row is ThinkingItem { Expanded: true }) == true;
    public bool Expanded { get => _expanded; set => Set(ref _expanded, value); }
    public bool CompactEnabled
    {
        get => _compactEnabled;
        set
        {
            if (Set(ref _compactEnabled, value)) Raise(nameof(UseCompactDisplay));
        }
    }

    /// <summary>Shell activity compacts immediately; other activity uses compact chrome once it forms a real group.</summary>
    public bool UseCompactDisplay => CompactToolPresentation.ShouldUseCompactDisplay(_compactEnabled, Kind, Tools.Count);
    public string Name => Kind switch
    {
        // Bash and PowerShell share this group; only label it PowerShell when every call in it is one.
        BashKind => Tools.Count > 0 && Tools.All(t => t.Name == "PowerShell") ? "PowerShell" : "Bash",
        BrowseKind => Tools.Count > 0 && Tools.All(t => t.Name == "Read") ? "Read" : "Files",
        EditKind => "Edit",
        TaskKind => "Task activity",
        WebKind => "Web / MCP",
        _ => "Activity",
    };
    public string Icon => Kind switch
    {
        BashKind => "",
        BrowseKind => "",
        EditKind => "",
        WebKind => "",
        _ => "",
    };
    public string CountText => Kind switch
    {
        BashKind => $"{Tools.Count} command{(Tools.Count == 1 ? "" : "s")}",
        BrowseKind => string.Join(" · ", new[] { ("Read", "read"), ("Grep", "search"), ("Glob", "file search"), ("LS", "listing") }
            .Select(kind => (Count: Tools.Count(t => t.Name == kind.Item1), Label: kind.Item2))
            .Where(kind => kind.Count > 0).Select(kind => $"{kind.Count} {kind.Label}{(kind.Count == 1 ? "" : kind.Label.EndsWith("search") ? "es" : "s")}")),
        EditKind => $"{Tools.Count} edit{(Tools.Count == 1 ? "" : "s")}",
        WebKind or TaskKind => $"{Tools.Count} action{(Tools.Count == 1 ? "" : "s")}",
        _ => $"{Tools.Count} item{(Tools.Count == 1 ? "" : "s")}",
    };
    public int SuccessCount => Tools.Count(t => t.Status == "done" && !t.IsError);
    public int FailureCount => Tools.Count(t => t.Status == "error" || t.IsError);
    public string SuccessText => SuccessCount == 0 ? "" : $"{SuccessCount} success{(SuccessCount == 1 ? "" : "es")}";
    public string FailureText => FailureCount == 0 ? "" : $"{FailureCount} failure{(FailureCount == 1 ? "" : "s")}";
    public bool HasMixedShellOutcomes => SuccessCount > 0 && FailureCount > 0;
    public bool HasShellOutcomeCounts => Kind == BashKind && SuccessCount + FailureCount > 0;
    public string Status => Tools.Any(t => t.IsRunning) ? "running"
        : Kind == BashKind ? FailureCount > SuccessCount ? "error" : "done"
        : FailureCount > 0 ? "error"
        : "done";
    public bool IsError => Kind == BashKind ? FailureCount > SuccessCount : FailureCount > 0;
    public int Added => Tools.Sum(t => t.Added);
    public int Removed => Tools.Sum(t => t.Removed);
    public bool HasDiffStat => Kind == EditKind && (Added > 0 || Removed > 0);

    public void Add(ToolItem tool) => Add(tool, null);

    internal void Add(ToolItem tool, ThinkingItem? precedingThought)
    {
        if (precedingThought is not null)
        {
            if (_rowsWithThoughts is null)
            {
                _rowsWithThoughts = new(Tools);
                Raise(nameof(Rows));
            }
            _rowsWithThoughts.Add(precedingThought);
        }
        _rowsWithThoughts?.Add(tool);
        Tools.Add(tool);
        tool.PropertyChanged += OnToolChanged;
        RaiseGroupState();
        Raise(nameof(UseCompactDisplay));
        Raise(nameof(CountText));
        Raise(nameof(Name));
    }

    internal void AppendGroup(CompactToolGroupItem following)
    {
        ThinkingItem? precedingThought = null;
        foreach (var row in following.Rows)
        {
            if (row is ThinkingItem thought) precedingThought = thought;
            else if (row is ToolItem tool)
            {
                tool.PropertyChanged -= following.OnToolChanged;
                Add(tool, precedingThought);
                precedingThought = null;
            }
        }
        if (following.Expanded) Expanded = true;
    }

    private void OnToolChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ToolItem.Status) or nameof(ToolItem.IsRunning) or nameof(ToolItem.IsError)
            or nameof(ToolItem.Added) or nameof(ToolItem.Removed) or nameof(ToolItem.HasDiffStat))
        {
            RaiseGroupState();
            // A failing child does NOT open the group - see the tool_result handler in ChatViewModel for why.
            // A group is the worst case for it: one rejected edit used to unroll every diff in the group, so the
            // more work the turn had done, the more the failure buried it.
        }
    }

    private void RaiseGroupState()
    {
        Raise(nameof(Status));
        Raise(nameof(IsError));
        Raise(nameof(SuccessCount));
        Raise(nameof(FailureCount));
        Raise(nameof(SuccessText));
        Raise(nameof(FailureText));
        Raise(nameof(HasMixedShellOutcomes));
        Raise(nameof(HasShellOutcomeCounts));
        Raise(nameof(Added));
        Raise(nameof(Removed));
        Raise(nameof(HasDiffStat));
    }

    /// <summary>The group a tool call folds into, or null for a card of its own.
    /// Web searches, page fetches and unrelated MCP calls each keep their own card.</summary>
    public static string? KindFor(string toolName) => KindFor(toolName, null);

    internal static string? KindFor(string toolName, JsonNode? input) => toolName switch
    {
        "Bash" or "PowerShell" => BashKind,
        "Read" or "Grep" or "Glob" or "LS" => BrowseKind,
        "Write" or "Edit" or "MultiEdit" or "NotebookEdit" or "CodexEdit" => EditKind,
        _ when BridgeToolPresentation.IsTaskActivity(toolName, input) => TaskKind,
        "WebSearch" or "WebFetch" => WebKind,
        // A checklist update stands alone, as TodoWrite does, so its progress line is not folded into "Web / MCP".
        _ when BridgeMcpConnection.IsTodoToolCall(toolName, null) => null,
        _ when BridgeMcpConnection.IsChatTitleMcpName(toolName) => null,
        _ when toolName.StartsWith("mcp__", StringComparison.Ordinal) => WebKind,
        _ => null,
    };
}

public sealed class DividerItem : ItemVm
{
    public required string Label { get; init; }
}

public sealed class BannerItem : ItemVm
{
    public required string Level { get; init; } // error | warn | info | auth
    public required string Text { get; init; }
    public bool IsAuth => Level == "auth";
    /// <summary>Segoe Fluent Icons glyph per level.</summary>
    public string Glyph => Level switch { "error" or "auth" => "", "warn" => "", _ => "" };
}

public sealed class QuestionOption : Observable
{
    private bool _selected;
    public required string Label { get; init; }
    public string? Description { get; init; }
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
}

public sealed class QuestionEntry
{
    /// <summary>Codex's request_user_input question id; its answers are keyed by this rather than by the text.</summary>
    public string? Id { get; init; }
    public required string Question { get; init; }
    public bool MultiSelect { get; init; }
    public ObservableCollection<QuestionOption> Options { get; } = new();
    public string Custom { get; set; } = "";
}

public sealed class PermItem : ItemVm
{
    public required string RequestId { get; init; }
    public required string ToolName { get; init; }
    public JsonNode? Input { get; init; }
    public JsonNode? Suggestions { get; init; }
    public string? ToolUseId { get; init; }

    /// <summary>The chat that raised this request. Respond through THIS, never the globally-active chat: a permission
    /// card living in a bridge pane must answer the pane that owns it, or the reply no-ops against the wrong VM's
    /// pending-request table and the buttons appear dead.</summary>
    public ChatViewModel? Owner { get; init; }

    private string _state = "pending"; // pending | allow | deny | cancelled
    public string State { get => _state; set { if (Set(ref _state, value)) { Raise(nameof(IsPending)); Raise(nameof(DecisionText)); } } }
    public bool IsPending => _state == "pending";
    public string DecisionText => _state switch { "allow" => "allowed", "deny" => "denied", "cancelled" => "cancelled", _ => "" };

    public string DenyNote { get; set; } = "";
    public string Kind => ToolName switch { "AskUserQuestion" => "question", "ExitPlanMode" => "plan", _ => "perm" };

    // perm body
    public string BodyText => ToolName switch
    {
        "Bash" or "PowerShell" => Input?["command"]?.GetValue<string>() ?? "",
        "Write" => ToolItem.Trunc(Input?["content"]?.GetValue<string>() ?? "", 2500),
        _ => ToolItem.Trunc(Input?.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }) ?? "", 2500),
    };
    public bool IsEdit => ToolName is "Edit" or "MultiEdit";
    public ObservableCollection<DiffLine> DiffLines { get; } = new();
    public string Summary
    {
        get
        {
            var i = Input;
            return ToolName switch
            {
                "Bash" or "PowerShell" => i?["description"]?.GetValue<string>() ?? "",
                "Edit" or "MultiEdit" or "Write" or "Read" => ToolFileRange.FileSummary(i as JsonObject, i?["file_path"]?.GetValue<string>()),
                _ => "",
            };
        }
    }

    // question body
    public List<QuestionEntry> Questions { get; } = new();
    // plan body
    public string PlanMarkdown => Input?["plan"]?.GetValue<string>() ?? "";
}
