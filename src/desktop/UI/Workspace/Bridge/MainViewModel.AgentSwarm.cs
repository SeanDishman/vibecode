using VibeCode.Services;

namespace VibeCode.UI;

public sealed partial class MainViewModel
{
    // Live assignment scope, not the team's on/off preference. A later user send or leaving the roster clears it.
    private readonly Dictionary<ChatViewModel, string> _agentSwarmAssignments = new();

    private int BridgeMessageTurnLimit(ChatViewModel sender, IReadOnlyCollection<ChatViewModel> targets, int ordinaryLimit) =>
        sender.IsAgentTeamMember && sender.ShowAgentTeamToggle
        && _agentSwarmAssignments.TryGetValue(sender, out var assignment)
        && targets.Count > 0 && targets.All(target => target.IsAgentTeamMember && target.ShowAgentTeamToggle
            && _agentSwarmAssignments.GetValueOrDefault(target) == assignment)
            ? Math.Max(ordinaryLimit, AgentSwarmPolicy.MaxMessagesPerTurn) : ordinaryLimit;

    public void SetAgentTeamSwarmMode(ChatViewModel chat, bool on)
    {
        if (on && !chat.ShowAgentSwarmToggle) return;
        foreach (var member in TeamFor(chat))
        {
            member.AgentTeamSwarmMode = on;
            member.AgentTeamSwarmChosen = true;
        }
        RequestSave();
    }

    private bool SendToAgentSwarm(ChatViewModel origin, string text, IReadOnlyList<Attachment>? attachments)
    {
        LiveBridge? target;
        if (TryGetLiveBridge(origin, out var bridge)) target = BridgePanes.Contains(origin) ? null : bridge;
        else if (!BeginAgentTeam(origin, out target)) return false;

        var roster = PanesFor(target);
        // Restoring a saved Advanced Bridge must never assign work outside its orchestrator.
        if (!roster.All(p => p.ShowAgentTeamToggle)) return origin.Send(text, attachments);
        if (IsAgentTeamRoster(roster))
        {
            MarkAgentTeam(roster, BoardFor(target));
            RevealAgentTeam(target);
            return SendSwarmPrompt(origin, target, roster, text, attachments);
        }

        var anchor = PaneTeam(origin, roster)[0];
        StartPaneTeam(anchor, roster, BoardFor(target));
        return SendSwarmPrompt(anchor, target, PaneTeam(anchor, roster), text, attachments, teamAnchor: anchor);
    }

    /// <summary>Prepare the complete roster before any prompt is sent, so even the first member knows every teammate.</summary>
    private bool SendSwarmPrompt(ChatViewModel origin, LiveBridge? target, IReadOnlyList<ChatViewModel> team,
        string text, IReadOnlyList<Attachment>? attachments, ChatViewModel? teamAnchor = null,
        BridgeAgentConfiguration? configuration = null, bool terminal = false)
    {
        var count = AppSettings.Current.AgentTeamSwarmCount;
        var limit = AppSettings.Current.BridgeAgentLimit;
        // Members run the swarm's model, and an agent cannot change AI: only teammates on the swarm's AI are reused.
        var provider = configuration?.Provider ?? origin.Provider;
        var candidates = team.Where(agent => string.Equals(agent.Provider, provider, StringComparison.OrdinalIgnoreCase)).ToList();
        var selected = new List<ChatViewModel>();
        while (selected.Count < count && ChatViewModel.NextFreeTeammate(candidates) is { } free)
        {
            selected.Add(free);
            candidates.Remove(free);
        }
        var missing = count - selected.Count;
        // Lowering the limit never prevents reuse of members who are already here.
        if (missing > Math.Max(0, limit - team.Count))
        {
            origin.Items.Add(new BannerItem
            {
                Level = "info",
                Text = $"This swarm needs {count} available agents. {selected.Count} are free and {Math.Max(0, limit - team.Count)} more can join " +
                    $"within the team limit of {limit}. Your prompt is still in the composer. Wait for agents to finish, reduce the swarm size, " +
                    "or raise the limit in Settings → Bridge & agents.",
            });
            return false;
        }

        var newcomers = new HashSet<ChatViewModel>();
        while (selected.Count < count)
        {
            var agent = PrepareTeammate(origin, target, team, BoardFor(target), teamAnchor, configuration, swarm: true);
            if (agent is null)
            {
                origin.Items.Add(new BannerItem { Level = "error", Text = "The swarm could not be prepared. No prompt was sent; your draft is kept." });
                return false;
            }
            newcomers.Add(agent);
            selected.Add(agent);
            team = teamAnchor is null ? PanesFor(target) : PaneTeam(teamAnchor, PanesFor(target));
        }

        var assignment = Guid.NewGuid().ToString("N");
        var members = selected.Select(a => new AgentSwarmPolicy.Member(a.BridgeAgentId, a.BridgeTerminalIdentity)).ToArray();
        // Capture shared history before inserting any copies of this new user prompt.
        for (var i = 0; i < selected.Count; i++)
        {
            var agent = selected[i];
            // Every member runs this prompt, so every member runs it on the settings picked for it, or on what the
            // composer shows. Agents outside the swarm keep theirs.
            if (configuration is not null) agent.ApplyBridgeConfiguration(configuration);
            else TakeComposerSettings(agent, origin);
            if (!newcomers.Contains(agent))
                StagePeerNotice(agent, AgentTeamPolicy.TeamUpdate(UnseenTeamEntries(agent.TeamSeen, team, agent)));
            if (terminal) StagePeerNotice(agent, "[BRIDGE TERMINAL]\nThe user is in Vibe Code Terminal. Keep replies readable as plain terminal text.");
            StagePeerNotice(agent, AgentSwarmPolicy.PromptNote(assignment, i, members));
            agent.AgentTeamIntroduced = true;
            MarkTeamSeen(agent, team);
        }
        var accepted = 0;
        foreach (var agent in selected)
            if (agent.SendAgentTeamPrompt(text, attachments))
            {
                // MessageSent first clears the previous assignment, including when startup queues this prompt.
                _agentSwarmAssignments[agent] = assignment;
                accepted++;
            }
        if (accepted != count)
            origin.Items.Add(new BannerItem
            {
                Level = "error", Text = accepted == 0 ? "No swarm member could accept the prompt. Your draft is kept."
                    : $"{accepted} of {count} swarm members accepted the prompt. Check the other agents' errors before retrying; the accepted copies are already running.",
            });
        if (accepted == 0) return false;
        RefreshBridgeWorkingCue(PanesFor(target));
        NoteBridgeActivity(target);
        SaveBridge(PanesFor(target), BoardFor(target));
        return true;
    }
}
