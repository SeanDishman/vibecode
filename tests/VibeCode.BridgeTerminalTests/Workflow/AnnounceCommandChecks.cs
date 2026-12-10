using System.Text.Json.Nodes;
using VibeCode.Services;
using VibeCode.UI;

/// <summary>
/// /announce in any composer: an agent team's message reaches every teammate, a Bridge pane's every agent on the Bridge
/// (like the header's Announce), and an ordinary chat's its own agent. Working agents are stopped and given it as their
/// next prompt - never a steer - idle ones receive it at once, an agent still starting takes it as its first turn, and
/// each gets it exactly once. Real roster, send and queue code on offline fake sessions; no CLI is started.
/// </summary>
internal static partial class Program
{
    private static void VerifyAnnounceCommand()
    {
        VerifyAnnounceParsing();
        VerifyAnnounceInTeam();
        VerifyAnnounceOnBridge();
        VerifyAnnounceInChat();
    }

    private static void VerifyAnnounceParsing()
    {
        Check("/announce takes everything after it, line breaks kept, any case and spacing",
            AnnouncePolicy.TryParse("  /ANNOUNCE\tFreeze main\nuntil 5pm. ", out var message) && message == "Freeze main\nuntil 5pm.");
        Check("/announce on its own is the command with no message", AnnouncePolicy.TryParse("/announce", out var empty) && empty.Length == 0);
        Check("text that only looks like it is not /announce", !AnnouncePolicy.TryParse("/announcement hi", out _)
            && !AnnouncePolicy.TryParse("announce hi", out _) && !AnnouncePolicy.TryParse("please /announce hi", out _));
    }

    private static int Announced(ChatViewModel agent, string notice) =>
        Session(agent).Sent.Count(wire => wire.Contains(notice));

    private static void VerifyAnnounceInTeam()
    {
        var (vm, team) = RobotTeam("announce-command-team", 3, "claude");
        foreach (var pane in team) pane.Status = "idle";
        team[0].IsBridgeHost = true;
        Property(vm, "ActiveChat", team[0]);
        vm.SetAgentTeamMode(team[0], true);
        Property(team[0], "AgentTeamName", "Atlas"); Property(team[1], "AgentTeamName", "Volt"); Property(team[2], "AgentTeamName", "Nova");
        Check("/announce is offered in every team composer's slash list", team.All(p => p.Commands.Any(c => c.Name == "announce")));

        // Atlas idle, Volt mid-turn, Nova still starting with no session yet.
        team[1].Status = "running";
        typeof(ChatViewModel).GetField("_session", Flags)!.SetValue(team[2], null);
        team[2].Status = "starting";
        const string notice = "Freeze main: no merges until 5pm.";
        Check("/announce in the team composer is handled as a command", vm.TryRunAgentTeamCommand(team[0], "/announce " + notice));
        try { PumpUntil(() => Announced(team[0], notice) == 1); } catch (TimeoutException) { }
        Check("the idle agent receives it at once, as a team announcement that says to carry on",
            Announced(team[0], notice) == 1 && Session(team[0]).Interrupts == 0
            && Session(team[0]).Sent.Single(w => w.Contains(notice)) is var wire
            && wire.Contains("ANNOUNCEMENT (broadcast to every agent in this team)") && wire.Contains("carry on with your work"));
        Check("the working agent is stopped once and holds it as its very next prompt",
            Session(team[1]).Interrupts == 1 && Announced(team[1], notice) == 0 && team[1].HasQueued);
        Check("nothing from it, nor the command itself, went out as a prompt to anyone else",
            team.All(p => Session(p) is null || Session(p).Sent.All(w => !w.Contains("/announce"))));

        Call(team[1], "ApplyResult", new JsonObject { ["type"] = "result", ["is_error"] = false });   // the stopped turn ends
        typeof(ChatViewModel).GetField("_session", Flags)!.SetValue(team[2], new FakeSession());      // Nova's session comes up
        team[2].Status = "idle";
        Call(team[2], "FlushQueue");
        try { PumpUntil(() => team.All(p => Announced(p, notice) >= 1)); } catch (TimeoutException) { }
        Check("every teammate received it exactly once: idle, stopped and starting alike", team.All(p => Announced(p, notice) == 1));
        Check("no agent was asked for anything but the announcement", team.All(p => Session(p).Sent.Count == 1));
        Check("it stays out of the user's own message list", team.All(p => p.UserMessages.Cast<UserItem>().All(u => !u.Text.Contains(notice))));

        foreach (var pane in team) pane.Status = "idle";
        var before = team.ToDictionary(p => p, p => Session(p).Sent.Count);
        Check("the next ordinary team prompt still sends", vm.SendToAgentTeam(team[0], "Write the changelog.", null));
        try { PumpUntil(() => team.Any(p => Session(p).Sent.Count > before[p])); } catch (TimeoutException) { }
        var next = team.Select(p => Session(p).Sent.Skip(before[p])).SelectMany(w => w).SingleOrDefault(w => w.Contains("Write the changelog."));
        Check("and its team update does not repeat the announcement every teammate already has", next is not null && !next.Contains(notice));

        foreach (var pane in team) pane.Status = "idle";
        var quiet = team.Sum(p => Session(p).Sent.Count);
        Check("/announce with no message explains itself and sends nothing", vm.TryRunAgentTeamCommand(team[0], "/announce")
            && team[0].Items.OfType<BannerItem>().Last().Text.Contains("write the message after it") && team.Sum(p => Session(p).Sent.Count) == quiet);
        Check("the terminal's command path runs it too", vm.TryRunTerminalTeamCommand(team[0], "/announce Terminal says hi"));
        try { PumpUntil(() => team.All(p => Announced(p, "Terminal says hi") == 1)); } catch (TimeoutException) { }
        Check("and every teammate hears it from there", team.All(p => Announced(p, "Terminal says hi") == 1));
        foreach (var pane in team) pane.Status = "idle";
        vm.CloseBridge();
    }

    private static void VerifyAnnounceOnBridge()
    {
        var (vm, panes) = Team("announce-command-bridge", 3, "codex");
        foreach (var pane in panes) pane.Status = "idle";
        panes[0].IsBridgeHost = true;
        vm.ActiveChat = panes[0];
        vm.ShowBridge = true;
        panes[0].Status = "running";
        // A pane that crashed: no session, nothing can take a message.
        typeof(ChatViewModel).GetField("_session", Flags)!.SetValue(panes[2], null);
        panes[2].Status = "error";
        const string notice = "Pull before you push.";
        Check("/announce in an ordinary Bridge pane is a command too", vm.TryRunAgentTeamCommand(panes[1], "/announce " + notice));
        Call(panes[0], "ApplyResult", new JsonObject { ["type"] = "result", ["is_error"] = false });
        try { PumpUntil(() => Announced(panes[0], notice) == 1 && Announced(panes[1], notice) == 1); } catch (TimeoutException) { }
        Check("it reaches the other panes on the Bridge, not only the one typed in, as the Bridge broadcast",
            Announced(panes[0], notice) == 1 && Announced(panes[1], notice) == 1 && Session(panes[0]).Interrupts == 1
            && Session(panes[1]).Sent.Single(w => w.Contains(notice)).Contains("ANNOUNCEMENT (broadcast to every agent on this bridge)"));
        Check("the pane that cannot take it is named instead of silently skipped",
            panes[1].Items.OfType<BannerItem>().Last().Text == "/announce reached 2 of 3 agents. Not reached: Codex 3 (error).");
        foreach (var pane in panes) pane.Status = "idle";
        vm.CloseBridge();
    }

    private static void VerifyAnnounceInChat()
    {
        var (vm, chat) = BridgeHost("announce-command-chat", "claude", "Plain chat");
        Check("an ordinary chat offers /announce too", chat.Commands.Any(c => c.Name == "announce"));
        chat.Status = "running";
        const string notice = "Use port 9090 from now on.";
        Check("/announce in an ordinary chat is a command, not a prompt", vm.TryRunAgentTeamCommand(chat, "/announce " + notice));
        Check("its working agent is stopped and holds it as its next prompt - never steered into the turn",
            Steerable(chat).Interrupts == 1 && Steerable(chat).Steers.Count == 0 && chat.HasQueued && Steerable(chat).Sent.Count == 0);
        Call(chat, "ApplyResult", new JsonObject { ["type"] = "result", ["is_error"] = false });
        try { PumpUntil(() => Steerable(chat).Sent.Any(w => w.Contains(notice))); } catch (TimeoutException) { }
        Check("once the turn ends it gets the announcement, told to carry on", Steerable(chat).Sent.Count(w => w.Contains(notice)) == 1
            && Steerable(chat).Sent.Single(w => w.Contains(notice)) is var wire && wire.Contains("ANNOUNCEMENT (from the user)")
            && wire.Contains("carry on with your work"));
        chat.Status = "idle";
        Check("other words that start with it still send as ordinary prompts", !vm.TryRunAgentTeamCommand(chat, "/announcements are next")
            && !vm.TryRunAgentTeamCommand(chat, "announce the release"));
        chat.Close();
    }
}
