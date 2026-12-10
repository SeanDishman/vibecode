using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using VibeCode;
using VibeCode.Services;
using VibeCode.UI;

/// <summary>
/// Notes: one notepad per sidebar chat. They are saved as they change and come back when the conversation is reopened
/// (closing keeps them). Deleting the chat deletes them, and a chat holding notes is kept out of the 7-day history
/// cleanup. A Bridge's or team's agents share their chat's notes. The notepad saves what was typed when it closes.
/// Offline chats in the test's own data folder only.
/// </summary>
internal static partial class Program
{
    private static void VerifyNotes()
    {
        var path = Path.Combine(_root, "notes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        Check("notes are kept in the test's own data folder, never the user's",
            ChatNotesStore.DirectoryPath.StartsWith(_root, StringComparison.OrdinalIgnoreCase));

        var session = "notes-" + Guid.NewGuid().ToString("N");
        var chat = new ChatViewModel(path, session, fork: false, title: "Camera work", provider: "claude");
        Chats.Add(chat);
        Check("a chat starts with no notes", chat.Notes.Length == 0 && !chat.HasNotes && !ChatNotesStore.Exists("claude", session));
        chat.Notes = "Port 9090, not 8080.\nAsk about the wheel motor.";
        Check("typing notes saves them for this conversation", chat.HasNotes && ChatNotesStore.Exists("claude", session)
            && ChatNotesStore.Load("claude", session) == "Port 9090, not 8080.\nAsk about the wheel motor.");
        chat.Close();
        var reopened = new ChatViewModel(path, session, fork: false, title: "Camera work", provider: "claude");
        Chats.Add(reopened);
        Check("closing keeps them: the reopened chat has its notes back", reopened.Notes == chat.Notes);
        Check("they belong to that conversation only", ChatNotesStore.Load("codex", session).Length == 0
            && new ChatViewModel(path, provider: "claude").Notes.Length == 0);

        var fresh = new ChatViewModel(path, title: "Not replied yet", provider: "claude");
        Chats.Add(fresh);
        fresh.Notes = "Written before the first reply.";
        var later = "notes-" + Guid.NewGuid().ToString("N");
        Check("notes written before the chat has a conversation wait in memory", !ChatNotesStore.Exists("claude", later));
        fresh.SessionId = later;
        Check("and move into its file once it has one", ChatNotesStore.Load("claude", later) == "Written before the first reply.");
        fresh.Notes = "   ";
        Check("emptying the notes removes the file", !ChatNotesStore.Exists("claude", later) && !fresh.HasNotes);

        // A chat with notes is the user's to delete: the 7-day cleanup passes over it.
        var settings = new AppSettings();
        var old = DateTime.Now.AddDays(-9);
        var kept = new SessionEntry(session, "Camera work", path, old, null);
        var plain = new SessionEntry("notes-plain-" + Guid.NewGuid().ToString("N"), "Old chat", path, old, null);
        var expired = ChatHistoryRetention.Apply(settings, new[] { kept, plain }, DateTimeOffset.UtcNow);
        Check("the 7-day cleanup keeps a chat with notes and still removes an old one without",
            !expired.Contains(session) && expired.Contains(plain.SessionId));

        var resources = Application.Current.Resources.MergedDictionaries;
        var original = resources.ToArray();
        try
        {
            resources.Clear();
            resources.Add((ResourceDictionary)Application.LoadComponent(new Uri("/VibeCode;component/Themes/Dark.xaml", UriKind.Relative)));
            VerifyNotesWindow(path, session, reopened);
            // A Bridge or team is one chat in the sidebar: every agent in it opens the host's notes.
            var (bridgeVm, panes) = Team("notes-bridge", 3, "codex");
            Check("a Bridge agent's notes are its chat's, the host's", ReferenceEquals(bridgeVm.NotesOwner(panes[2]), panes[0])
                && ReferenceEquals(bridgeVm.NotesOwner(panes[0]), panes[0]));
            var (soloVm, solo) = BridgeHost("notes-solo", "claude", "Solo");
            Check("an ordinary chat's notes are its own", ReferenceEquals(soloVm.NotesOwner(solo), solo));
            VerifyNotesButtons(bridgeVm, panes[0]);
            foreach (var pane in panes) pane.Status = "idle";
            bridgeVm.CloseBridge();
            solo.Close();
        }
        finally { resources.Clear(); foreach (var resource in original) resources.Add(resource); }
        fresh.Close();
    }

    /// <summary>The notepad itself, off-screen: it shows and saves the chat's notes, and deleting the chat closes it
    /// and deletes them for good.</summary>
    private static void VerifyNotesWindow(string path, string session, ChatViewModel chat)
    {
        var vm = new MainViewModel();
        vm.Chats.Add(chat);
        Call(vm, "Track", chat);
        var window = new NotesWindow(chat)
        { WindowStartupLocation = WindowStartupLocation.Manual, Left = -32000, Top = -32000, ShowActivated = false };
        window.Show();
        try
        {
            var box = ((DockPanel)window.Content).Children.OfType<TextBox>().Single();
            Check("the notepad shows the chat's notes under its name", box.Text == chat.Notes && window.Title == "Notes · Camera work");
            box.Text = chat.Notes + "\nCall the supplier.";
            Check("typing waits a moment before saving", !chat.Notes.EndsWith("Call the supplier."));
            PumpUntil(() => chat.Notes.EndsWith("Call the supplier."), 5000);
            Check("then saves what was typed", ChatNotesStore.Load("claude", session).EndsWith("Call the supplier."));
            box.Text += "\nLast line, closed straight away.";
            window.Flush();
            Check("closing saves even what was typed a moment before", ChatNotesStore.Load("claude", session).EndsWith("closed straight away."));
            CaptureShell(window, 420, 460, "notes-window.png");
            vm.DeleteChat(chat);
            PumpUntil(() => !window.IsVisible, 5000);
            Check("deleting the chat closes its notepad and deletes its notes", !window.IsVisible
                && !ChatNotesStore.Exists("claude", session) && !chat.HasNotes);
            chat.Notes = "typed after the delete";
            Check("nothing typed afterwards brings them back", !ChatNotesStore.Exists("claude", session)
                && new ChatViewModel(path, session, fork: false, provider: "claude").Notes.Length == 0);
        }
        finally { if (window.IsVisible) window.Close(); }
    }

    /// <summary>The real shell offers Notes in the chat header and in the Bridge header's ⋮ menu.</summary>
    private static void VerifyNotesButtons(MainViewModel vm, ChatViewModel host)
    {
        {
            Property(host, "IsBridgeHost", true);
            Property(vm, "ActiveChat", host);
            var shell = (MainWindow)typeof(MainWindow).GetConstructors(Flags).Single(c => c.GetParameters().Length == 3).Invoke([vm, null, true]);
            try
            {
                var button = (Button)shell.FindName("ChatNotesButton");
                Check("the chat header has a Notes button", button is not null && AutomationProperties.GetName(button) == "Notes");
                var popup = (Popup)shell.FindName("BridgeMorePopup");
                var card = (FrameworkElement)popup.Child;
                popup.Child = null;   // render the menu card on its own; an unshown shell opens no popup window
                card.DataContext = host;
                Capture(card, 360, 330, "notes-bridge-menu.png");
                Check("the Bridge's ⋮ menu offers Notes, saying agents don't see them",
                    Descendants<Button>(card).Any(b => AutomationProperties.GetName(b) == "Notes")
                    && Descendants<TextBlock>(card).Any(t => t.Text == "Your notepad for this chat; agents don't see it"));
                card.ClearValue(FrameworkElement.DataContextProperty);
                popup.Child = card;
            }
            finally { shell.Close(); }
        }
    }
}
