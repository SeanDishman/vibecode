using System.Windows;
using VibeCode.UI;

namespace VibeCode;

/// <summary>Notes: one notepad per sidebar chat, opened from the chat header, a Bridge pane's ⋮ or the Bridge header's ⋮.</summary>
public partial class MainWindow
{
    private readonly Dictionary<ChatViewModel, NotesWindow> _notesWindows = new();

    /// <summary>Open <paramref name="chat"/>'s notes, or bring forward the notepad already open for them. A Bridge or
    /// team agent opens its chat's notes (<see cref="MainViewModel.NotesOwner"/>).</summary>
    internal void OpenNotes(ChatViewModel chat)
    {
        var owner = _vm.NotesOwner(chat);
        if (_notesWindows.TryGetValue(owner, out var open))
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var window = new NotesWindow(owner) { Owner = this };
        _notesWindows[owner] = window;
        window.Closed += (_, _) => _notesWindows.Remove(owner);
        window.Show();
    }

    private void OnOpenChatNotes(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if ((Ctx<ChatViewModel>(sender) ?? ActiveChatForWindow) is { } chat) OpenNotes(chat);
    }

    /// <summary>A Bridge pane's ⋮ menu. It closes first, so the notepad is not opened under its dismiss click.</summary>
    private void OnPaneMenuNotes(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        ClosePaneMoreMenu(sender);
        if (Ctx<ChatViewModel>(sender) is { } pane)
            Dispatcher.BeginInvoke(new Action(() => OpenNotes(pane)), System.Windows.Threading.DispatcherPriority.Input);
    }

    /// <summary>The Bridge header's ⋮ menu: the notes of the chat this Bridge or agent team is.</summary>
    private void OnBridgeMenuNotes(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        BridgeMoreToggle.IsChecked = false;
        BridgeMorePopup.IsOpen = false;
        if (BridgeRosterForWindow.FirstOrDefault() is { } host) OpenNotes(host);
    }
}
