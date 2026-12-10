using VibeCode.Services;
using VibeCode.UI;

internal static partial class Program
{
    private static void VerifyAnonMode()
    {
        var settings = AppSettings.Current;
        var onlyOwned = settings.ShowOnlyOwnedSessions;
        var isolateAccounts = settings.IsolateChatsByAccount;
        settings.ShowOnlyOwnedSessions = false;
        settings.IsolateChatsByAccount = false;
        var (vm, original) = BridgeHost("anon-mode", "codex", "Original conversation");
        original.Draft = "unsent text";
        var secondary = AnonFixtureChat(vm, original.Cwd, "Second window");
        vm.OpenChat(original);
        vm.SecondaryActiveChat = secondary;
        var history = new SessionEntry("earlier-chat", "Prior conversation", original.Cwd, DateTime.Now, null);
        typeof(MainViewModel).GetField("_catalogChats", Flags)!.SetValue(vm, new List<SessionEntry> { history });
        Call(vm, "RebuildHistoryLists");
        try
        {
            Check("the history fixture starts visible", vm.RecentSessions.Contains(history));
            vm.IsAnonMode = true;
            Check("Anon mode clears both visible conversations and their history",
                vm.ActiveChat is null && vm.SecondaryActiveChat is null && vm.RecentSessions.Count == 0);
            Check("existing conversations stay in the workspace with their original drafts",
                vm.Chats.Contains(original) && original.Draft == "unsent text" && !vm.IsChatVisibleInAnonMode(original));
            vm.OpenChat(original);
            Check("a hidden chat cannot reopen through normal navigation", vm.ActiveChat is null);
            var fresh = AnonFixtureChat(vm, original.Cwd, "New conversation");
            vm.OpenChat(fresh);
            Check("chats created in Anon mode can be opened normally", vm.ActiveChat == fresh && vm.IsChatVisibleInAnonMode(fresh));
            vm.IsAnonMode = false;
            Check("leaving Anon mode restores both original panes", vm.ActiveChat == original && vm.SecondaryActiveChat == secondary);
            Check("the original history is available again", vm.IsChatVisibleInAnonMode(original) && vm.RecentSessions.Contains(history));
            vm.IsAnonMode = true;
            Check("entering Anon mode again also hides the newer conversation", !vm.IsChatVisibleInAnonMode(fresh));
        }
        finally
        {
            vm.IsAnonMode = false;
            settings.ShowOnlyOwnedSessions = onlyOwned;
            settings.IsolateChatsByAccount = isolateAccounts;
        }
    }

    private static ChatViewModel AnonFixtureChat(MainViewModel vm, string cwd, string title)
    {
        var chat = new ChatViewModel(cwd, title: title, provider: "codex");
        typeof(ChatViewModel).GetField("_session", Flags)!.SetValue(chat, new SteerableSession());
        typeof(ChatViewModel).GetField("_bridgeSessionInitialized", Flags)!.SetValue(chat, true);
        Property(chat, "SessionId", Guid.NewGuid().ToString("N"));
        chat.Status = "idle";
        Chats.Add(chat); vm.Chats.Add(chat); Call(vm, "Track", chat);
        return chat;
    }

}
