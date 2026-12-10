using VibeCode.Services;

namespace VibeCode.UI;

/// <summary>/announce (see <see cref="AnnouncePolicy"/>): the Bridge header's Announce, typed in any composer.</summary>
public sealed partial class MainViewModel
{
    /// <summary>
    /// "/announce Stop and commit what you have." The message goes to every agent <paramref name="chat"/>'s composer
    /// belongs to: its agent team (the robot), every agent on its Bridge, or its own agent in an ordinary chat. Working
    /// agents are stopped first so it lands now, and all of them carry on afterwards. False for any other text, which
    /// then sends as usual. As with /message, a problem is reported as a note in the chat.
    /// </summary>
    public bool TryAnnounce(ChatViewModel chat, string text)
    {
        if (!AnnouncePolicy.TryParse(text, out var message)) return false;
        if (message.Length == 0)
        {
            chat.Items.Add(new BannerItem { Level = "info", Text = "/announce: write the message after it, e.g. /announce Stop and commit what you have." });
            return true;
        }
        var live = TryGetLiveBridge(chat, out var bridge);
        var target = live && !BridgePanes.Contains(chat) ? bridge : null;
        var (audience, everyone) = chat.AgentTeamMode || chat.IsAgentTeamMember ? (AnnouncePolicy.Audience.Team, TeamFor(chat))
            : live ? (AnnouncePolicy.Audience.Bridge, PanesFor(target).ToList())
            : (AnnouncePolicy.Audience.Chat, new List<ChatViewModel> { chat });
        // An empty team's waiting composer has no agent behind it: sending there would start one just to hear this.
        var agents = everyone.Where(agent => !agent.IsWaitingForAgentTeamPrompt).ToList();
        var reached = DeliverAnnouncement(agents, AnnouncePolicy.Wire(audience, message));
        if (reached.Count > 0 && live) NoteBridgeActivity(target);
        var missed = agents.Except(reached).ToList();
        if (missed.Count == 0 && agents.Count > 0) return true;
        chat.Items.Add(new BannerItem
        {
            Level = "info",
            Text = agents.Count == 0 ? "/announce: no agent is running to hear it. Send a message to start one."
                : missed.Count == 1 && reached.Count == 0 ? $"/announce: {NameOf(missed[0])} can't take a message right now ({missed[0].Status})."
                : reached.Count == 0 ? $"/announce: none of the {agents.Count} agents can take a message right now."
                : $"/announce reached {reached.Count} of {agents.Count} agents. Not reached: " +
                  string.Join(", ", missed.Select(agent => $"{NameOf(agent)} ({agent.Status})")) + ".",
        });
        return true;

        // A team member goes by its team name; a Bridge pane by its label ("Claude 2"), since two panes can share an AI.
        static string NameOf(ChatViewModel agent) =>
            agent.IsAgentTeamMember || agent.BridgeLabel.Length == 0 ? agent.BridgeTerminalIdentity : agent.BridgeLabel;
    }

    /// <summary>Hand <paramref name="wire"/> to each agent as its next turn, and return the agents that took it. A working
    /// agent is stopped first so the notice lands now: idle, it sends at once; busy, it queues behind the stop and goes
    /// the moment that turn ends. An agent still starting (a resumed or forked teammate replaying its history) has no
    /// session yet, so Send refuses it, and it takes the notice as its first turn instead.</summary>
    private static List<ChatViewModel> DeliverAnnouncement(IEnumerable<ChatViewModel> agents, string wire)
    {
        var reached = new List<ChatViewModel>();
        foreach (var agent in agents.ToList())
        {
            if (agent.CanInterrupt) agent.Interrupt();
            if (agent.Send(wire) || agent.SendAgentTeamPrompt(wire, null)) reached.Add(agent);
        }
        return reached;
    }
}
