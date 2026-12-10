using VibeCode.Services;

namespace VibeCode.UI;

public sealed partial class MainViewModel
{
    private bool _isAnonMode;
    private readonly HashSet<ChatViewModel> _anonHiddenChats = new();
    private readonly HashSet<string> _anonHiddenSessions = new(StringComparer.OrdinalIgnoreCase);
    private ChatViewModel? _beforeAnonChat, _beforeAnonSecondaryChat;
    private bool _beforeAnonBridge, _beforeAnonSecondaryBridge;

    public bool IsAnonMode
    {
        get => _isAnonMode;
        set
        {
            if (_isAnonMode == value) return;
            if (value)
            {
                _beforeAnonChat = ActiveChat;
                _beforeAnonSecondaryChat = SecondaryActiveChat;
                _beforeAnonBridge = ShowBridge;
                _beforeAnonSecondaryBridge = SecondaryShowBridge;
                _anonHiddenChats.UnionWith(Chats.Concat(AllLivePanes()));
                foreach (var chat in _anonHiddenChats)
                    if (chat.SessionId is { } id) _anonHiddenSessions.Add(ChatMetadata.Key(chat.Provider, id));
            }
            _isAnonMode = value;
            AnonMode.IsEnabled = value;
            if (value)
            {
                HideBridge();
                SecondaryShowBridge = false;
                ActiveChat = null;
                SecondaryActiveChat = null;
                NotificationService.DismissForAnonMode();
            }
            else
            {
                _anonHiddenChats.Clear();
                _anonHiddenSessions.Clear();
                if (_beforeAnonChat is { } primary && Chats.Contains(primary))
                {
                    if (_beforeAnonBridge) OpenChat(primary);
                    else { HideBridge(); ActiveChat = primary; }
                }
                if (_beforeAnonSecondaryChat is { } secondary && Chats.Contains(secondary))
                {
                    if (_beforeAnonSecondaryBridge) OpenSecondaryChat(secondary);
                    else { SecondaryShowBridge = false; SecondaryActiveChat = secondary; }
                }
                _beforeAnonChat = _beforeAnonSecondaryChat = null;
            }
            // Only chats are hidden. Accounts, usage and Settings stay exactly as they are.
            RebuildHistoryLists();
            RefreshResumableBridges();
            Raise(nameof(IsAnonMode));
            Raise(nameof(IsStandardMode));
            Raise(nameof(AnonModeLabel));
            Raise(nameof(PreferredNewChatCwd));
            Raise(nameof(HiddenCount));
        }
    }

    public bool IsStandardMode => !IsAnonMode;
    public string AnonModeLabel => IsAnonMode ? "Anon mode on" : "Anon mode";

    /// <summary>Keep session objects alive; only their presentation and navigation are hidden.</summary>
    public bool IsChatVisibleInAnonMode(ChatViewModel? chat)
    {
        if (chat is null || !IsAnonMode) return true;
        // A reconnect/account move can replace the view model without creating a new conversation. Also keep
        // peers summoned by a hidden team hidden, including after one becomes that team's replacement host.
        var hidden = _anonHiddenChats.Contains(chat)
            || chat.SessionId is { } id && (_anonHiddenSessions.Contains(ChatMetadata.Key(chat.Provider, id))
                || _anonHiddenChats.Any(old => old.Provider == chat.Provider && old.SessionId == id))
            || TryGetLiveBridge(chat, out var bridge) && bridge.Panes.Any(_anonHiddenChats.Contains);
        if (!hidden) return true;
        _anonHiddenChats.Add(chat);
        if (chat.SessionId is { } sessionId) _anonHiddenSessions.Add(ChatMetadata.Key(chat.Provider, sessionId));
        return false;
    }
}
