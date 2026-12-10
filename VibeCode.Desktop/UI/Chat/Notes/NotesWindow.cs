using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using VibeCode.Services;
using VibeCode.Terminal;

namespace VibeCode.UI;

/// <summary>
/// Notes: a small notepad for one chat, opened from its header or a Bridge's ⋮ menus. It stays open beside the chat
/// while agents work, saves as you type (<see cref="ChatViewModel.Notes"/>), and closes when the chat closes. Nothing
/// in it is sent to an agent. The microphone dictates into it with the same speech-to-text as the chat box (Groq or
/// GPT Whisper, whichever is chosen in Settings), so a long prompt can be spoken here and edited before it is sent.
/// </summary>
internal sealed class NotesWindow : Window
{
    private readonly TextBox _notes;
    private readonly Button _mic;
    private readonly TextBlock _micGlyph;
    private readonly TextBlock _speechText;
    private readonly ITerminalSpeechSource _speech;
    private readonly DispatcherTimer _speechTimer;
    private int _micToken;
    private bool _finishing;
    private bool _closed;
    private DateTime _transcribingSince;
    /// <summary>A one-off answer (an error, "no speech heard", a note about where it was transcribed) shown until
    /// the next dictation.</summary>
    private string _message = "";
    public ChatViewModel Chat { get; }

    /// <summary>A transcription that has not answered in this long is stuck rather than slow. Far past the speech
    /// service's own deadlines (Groq, then the offline model with its own full budget), so a long dictation that is
    /// still working is never thrown away by this.</summary>
    private static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(8);

    public NotesWindow(ChatViewModel chat) : this(chat, new DesktopTerminalSpeech()) { }

    /// <summary><paramref name="speech"/> is the desktop's shared microphone; tests pass a fake so no audio is recorded.</summary>
    internal NotesWindow(ChatViewModel chat, ITerminalSpeechSource speech)
    {
        Chat = chat;
        _speech = speech;
        Title = TitleFor(chat);
        Width = 420;
        Height = 460;
        MinWidth = 280;
        MinHeight = 200;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SetResourceReference(BackgroundProperty, "Bg1");
        SetResourceReference(FontFamilyProperty, "Ui");
        var hint = new TextBlock
        {
            Text = "Kept with this chat until you delete it. Only you see these; agents don't.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 8),
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        _notes = new TextBox
        {
            AcceptsReturn = true, AcceptsTab = true, TextWrapping = TextWrapping.Wrap, FontSize = 13,
            VerticalContentAlignment = VerticalAlignment.Top, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxLength = ChatNotesStore.MaxCharacters, DataContext = chat,
        };
        // Saved a moment after typing pauses rather than on every key; closing saves whatever is still waiting.
        _notes.SetBinding(TextBox.TextProperty, new Binding(nameof(ChatViewModel.Notes))
        { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged, Delay = 400 });
        AutomationProperties.SetName(_notes, "Notes");

        _micGlyph = new TextBlock { Text = "\uE720", FontSize = 15, VerticalAlignment = VerticalAlignment.Center };
        _micGlyph.SetResourceReference(TextBlock.FontFamilyProperty, "Icons");
        _micGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Text");
        _mic = new Button { Width = 32, Height = 32, Padding = new Thickness(0), Content = _micGlyph };
        _mic.SetResourceReference(StyleProperty, "GhostButton");
        // Opens the microphone as the button goes down, so the first word is not lost to device start-up.
        _mic.PreviewMouseLeftButtonDown += (_, _) => { if (_speech is DesktopTerminalSpeech) SpeechService.Instance.ArmMic(); };
        _mic.Click += (_, _) => ToggleDictation();
        // Wraps rather than trims: a failure says what to do about it, and that has to be readable.
        _speechText = new TextBlock
        {
            FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        _speechText.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        AutomationProperties.SetLiveSetting(_speechText, AutomationLiveSetting.Polite);
        // The live audio and its running time, on a row of its own above the mic while this notepad records (it
        // collapses otherwise), so the status line keeps the full width even in a narrow notepad.
        var meter = new MicLevelMeter { RecordingOwner = this, Margin = new Thickness(4, 8, 4, 0) };
        var micRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0), LastChildFill = true };
        DockPanel.SetDock(_mic, Dock.Left);
        micRow.Children.Add(_mic);
        micRow.Children.Add(_speechText);
        var bar = new StackPanel();
        bar.Children.Add(meter);
        bar.Children.Add(micRow);

        var layout = new DockPanel { Margin = new Thickness(14, 12, 14, 14) };
        DockPanel.SetDock(hint, Dock.Top);
        DockPanel.SetDock(bar, Dock.Bottom);
        layout.Children.Add(hint);
        layout.Children.Add(bar);
        layout.Children.Add(_notes);
        Content = layout;

        _speechTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
        _speechTimer.Tick += (_, _) => RefreshDictation();
        _speech.StateChanged += OnSpeechChanged;
        RefreshDictation();

        Loaded += (_, _) =>
        {
            // Only a notepad that was actually activated takes the keyboard (Activated comes before Loaded), so one
            // shown in the background never catches typing meant for another window.
            if (IsActive) _notes.Focus();
            _notes.CaretIndex = _notes.Text.Length;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F5)
            {
                e.Handled = true;
                ToggleDictation();
                return;
            }
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };
        Closing += (_, _) => Flush();
        chat.PropertyChanged += OnChatChanged;
        Closed += (_, _) => OnClosed();
    }

    /// <summary>Hand the chat whatever was typed in the last moment, before the binding's pause would have.</summary>
    internal void Flush() => BindingOperations.GetBindingExpression(_notes, TextBox.TextProperty)?.UpdateSource();

    /// <summary>The line under the notepad: what the microphone is doing, or the last dictation's answer.</summary>
    internal string DictationStatus => _speechText.Text;

    private bool Dictating => _micToken != 0 && _speech.Owns(_micToken);

    /// <summary>The mic button and F5: start listening, or stop and put the words where the cursor is.</summary>
    internal void ToggleDictation()
    {
        if (Dictating)
        {
            if (_speech.State == SpeechState.Recording && !_finishing) _ = FinishAsync(_micToken);
            // Already stopped: the words are on their way. A click never cancels them, or a long dictation is lost.
            else _message = "Still transcribing. Your words will appear here.";
            RefreshDictation();
            return;
        }
        _micToken = 0;
        _finishing = false;
        _message = "";
        if (_speech.State != SpeechState.Idle)
        {
            _message = "The microphone is in use in another box. Finish that dictation, then try here.";
            RefreshDictation();
            return;
        }
        try
        {
            if (!_speech.StartRecording(out var error, out var token, this))
            {
                _message = error ?? "The microphone is unavailable. Check your Windows microphone settings.";
                RefreshDictation();
                return;
            }
            _micToken = token;
        }
        catch (Exception ex)
        {
            _message = "Could not start the microphone: " + ex.Message;
            RefreshDictation();
            return;
        }
        _speechTimer.Start();
        RefreshDictation();
        // Typing goes on in the notepad while the microphone listens.
        if (IsActive) _notes.Focus();
    }

    private async Task FinishAsync(int token)
    {
        _finishing = true;
        _transcribingSince = DateTime.UtcNow;
        string text;
        try
        {
            var transcription = _speech.StopAndTranscribeAsync(token);
            RefreshDictation();
            text = await transcription;
        }
        catch (Exception ex)
        {
            if (_micToken != token) return;
            if (_speech.Owns(token)) _speech.ForceReset();
            Release();
            _message = "Speech-to-text failed: " + ex.Message;
            RefreshDictation();
            return;
        }
        if (_micToken != token) return;   // a newer dictation here has taken over
        if (!_speech.Owns(token))
        {
            // Reset from outside while transcribing: whatever comes back belongs to nobody.
            Release();
            _message = "Dictation stopped before it finished. Try the microphone again.";
            RefreshDictation();
            return;
        }
        var note = _speech.TakeTranscriptionNote();
        Release();
        if (string.IsNullOrWhiteSpace(text)) _message = "No speech heard. Try again a little closer to the microphone.";
        else
        {
            Insert(text.Trim());
            _message = note ?? "";
        }
        RefreshDictation();
    }

    /// <summary>Puts dictated words where the cursor is, spaced from the words around them, and saves at once. After
    /// the window has closed they go at the end of the chat's notes instead, so nothing that was said is lost.</summary>
    private void Insert(string text)
    {
        if (_closed)
        {
            Chat.Notes = AppendDictation(Chat.Notes, text);
            return;
        }
        var current = _notes.Text;
        var at = Math.Min(_notes.SelectionStart, current.Length);
        var end = Math.Min(at + _notes.SelectionLength, current.Length);
        var lead = at > 0 && !char.IsWhiteSpace(current[at - 1]) ? " " : "";
        var trail = end < current.Length && !char.IsWhiteSpace(current[end]) ? " " : "";
        _notes.Select(at, end - at);
        _notes.SelectedText = lead + text + trail;
        _notes.Select(at + lead.Length + text.Length + trail.Length, 0);
        // A long dictation may finish while the user types somewhere else: the words arrive, the keyboard stays put.
        if (IsActive) _notes.Focus();
        Flush();
    }

    internal static string AppendDictation(string notes, string text) =>
        notes.Length == 0 ? text : notes + (char.IsWhiteSpace(notes[^1]) ? "" : "\n") + text;

    private void Release()
    {
        _micToken = 0;
        _finishing = false;
        _speechTimer.Stop();
        if (_closed) _speech.StateChanged -= OnSpeechChanged;
    }

    private void OnSpeechChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess()) RefreshDictation();
        else Dispatcher.BeginInvoke(new Action(RefreshDictation));
    }

    private void RefreshDictation()
    {
        if (_micToken != 0 && !_speech.Owns(_micToken) && !_finishing)
        {
            // Reset from outside while listening: nothing is coming back for this dictation.
            Release();
            _message = "Dictation stopped before it finished. Try the microphone again.";
        }
        if (_closed) return;
        string status, button, glyph = "Text";
        if (Dictating && _speech.State == SpeechState.Recording && !_finishing)
        {
            // The meter above shows the running time.
            status = "Listening · click the mic or press F5 to insert";
            button = "Stop dictating and insert the text";
            glyph = "WeatherBlue";
        }
        else if (Dictating && _speech.State == SpeechState.Downloading)
        {
            _transcribingSince = DateTime.UtcNow;   // a first-time download is policed by its own stall clock
            status = "Downloading the speech model " + (_speech.DownloadProgressText ?? "") + " · your words are kept";
            button = "Transcribing your dictation";
            glyph = "Accent";
        }
        else if (Dictating)
        {
            if (_finishing && DateTime.UtcNow - _transcribingSince > StuckAfter)
            {
                _speech.ForceReset();
                Release();
                _message = "Speech-to-text stopped responding. Try the microphone again.";
                RefreshDictation();
                return;
            }
            status = _message.Length > 0 ? _message
                : SpeechService.UsesGroq ? "Transcribing with Groq…" : "Transcribing… your words will appear here.";
            button = "Transcribing your dictation";
            glyph = "Accent";
        }
        else
        {
            status = _message.Length > 0 ? _message : "Click the mic or press F5 to dictate into your notes.";
            button = SpeechService.UsesGroq ? "Dictate into notes with Groq" : "Dictate into notes";
        }
        _speechText.Text = status;
        _speechText.ToolTip = status;
        _mic.ToolTip = button + " (F5)";
        AutomationProperties.SetName(_mic, Dictating ? button : "Dictate into notes");
        _micGlyph.SetResourceReference(TextBlock.ForegroundProperty, glyph);
    }

    private void OnClosed()
    {
        _closed = true;
        Chat.PropertyChanged -= OnChatChanged;
        _speechTimer.Stop();
        // Closing (Esc, ×, or the chat closing) never throws away a dictation: it is stopped here, transcribed, and
        // added to the end of the chat's notes. A deleted chat's notes ignore it, as they ignore any later typing.
        if (Dictating && _speech.State == SpeechState.Recording && !_finishing) _ = FinishAsync(_micToken);
        if (!Dictating) _speech.StateChanged -= OnSpeechChanged;
    }

    private void OnChatChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ChatViewModel.Title)) Title = TitleFor(Chat);
        else if (e.PropertyName == nameof(ChatViewModel.Status) && Chat.Status == "closed") Dispatcher.BeginInvoke(new Action(Close));
    }

    private static string TitleFor(ChatViewModel chat) =>
        "Notes · " + (string.IsNullOrWhiteSpace(chat.Title) ? chat.AgentDisplay : chat.Title);
}
