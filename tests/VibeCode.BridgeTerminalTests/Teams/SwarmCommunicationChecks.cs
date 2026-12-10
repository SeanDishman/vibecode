using System.Text.Json.Nodes;
using VibeCode.Services;
using VibeCode.UI;

internal static partial class Program
{
    private static void CheckSwarmCommunicationNote(string label, IReadOnlyList<string> requests) =>
        Check(label + " receive ongoing coordination and handoff instructions",
            requests.Count > 0 && requests.All(wire => wire.Contains("Active collaboration is required")
                && wire.Contains("Before editing:") && wire.Contains("While working:") && wire.Contains("Before finishing:")
                && wire.Contains("bridge_send_message") && wire.Contains("bridge_read_messages")
                && wire.Contains("ordinary-chat one-heads-up guidance do not apply")
                && wire.Contains("does not authorize waking idle peers")));

    private static void VerifySwarmCommunication()
    {
        var previousCount = AppSettings.Current.AgentTeamSwarmCount;
        var previousLimit = AppSettings.Current.BridgeAgentLimit;
        AppSettings.Current.AgentTeamSwarmCount = 3;
        AppSettings.Current.BridgeAgentLimit = 6;
        var (vm, team) = RobotTeam("swarm-communication", 6, "codex");
        var host = team[0]; host.IsBridgeHost = true; vm.ActiveChat = host;
        foreach (var agent in team) agent.Status = "idle";
        vm.SetAgentTeamMode(host, true);
        vm.SetAgentTeamSwarmMode(host, true);
        JsonObject Send(ChatViewModel from, ChatViewModel to, string body) => Tool(from, "bridge_send_message",
            new() { ["recipient"] = to.BridgeAgentId, ["message"] = body });
        try
        {
            const string prompt = "Coordinate the parser change.\n\nKeep the client compatible.";
            Check("communication fixture dispatches a shared assignment", vm.SendToAgentTeam(host, prompt, null));
            PumpUntil(() => team.Sum(a => Session(a).Sent.Count) == 3);
            var members = team.Where(a => Session(a).Sent.Count == 1).ToArray();
            var outsiders = team.Except(members).ToArray();
            var sender = members[0]; var peer = members[1]; var other = members[2];
            CheckSwarmCommunicationNote("reused desktop members", members.Select(a => Session(a).Sent[0]).ToArray());
            Check("coordination guidance stays out of visible user prompts", members.All(a =>
                a.Items.OfType<UserItem>().Single(u => u.IsUserPrompt).Text == prompt));

            Check("the first scope message is delivered", Send(sender, peer, "Plan: I will update the parser.")["delivered"]!.AsArray().Count == 1);
            Reject("swarm traffic still rejects duplicate messages", () => Send(sender, peer, "Plan: I will update the parser."));
            var hops = (Dictionary<ChatViewModel, int>)typeof(MainViewModel).GetField("_peerHop", Flags)!.GetValue(vm)!;
            hops[sender] = PeerMessageLimits.Default.MaxHops;
            Reject("swarm traffic still enforces the hop bound", () => Send(sender, peer, "This hop is too deep."));
            hops.Remove(sender);

            var delivered = 1;
            for (var i = 1; i < AgentSwarmPolicy.MaxMessagesPerTurn; i++)
                delivered += Send(sender, i % 2 == 0 ? peer : other, $"Finding {i}: parser contract and verification update.")["delivered"]!.AsArray().Count;
            Check("one swarm turn supports scope, findings and handoffs beyond three sends", delivered == 12);
            Reject("the swarm allowance remains bounded", () => Send(sender, peer, "One beyond the turn allowance."));
            Reject("swarm allowance cannot be spent on an unrelated teammate", () => Send(sender, outsiders[0], "Outside this assignment."));
            Reject("a broadcast cannot extend the allowance to unrelated Bridge members", () => Tool(sender, "bridge_broadcast", new()
            {
                ["message"] = "This would reach unrelated members too.", ["reason"] = "Fixture for mixed-roster isolation",
                ["affected_agent_ids"] = new JsonArray(peer.BridgeAgentId, other.BridgeAgentId, outsiders[0].BridgeAgentId),
            }));
            var received = new[] { peer, other }.Sum(a => Tool(a, "bridge_read_messages")["messages"]!.AsArray()
                .Count(m => m!["direction"]!.ToString() == "incoming"));
            Check("all twelve collaboration messages reach the two intended inboxes", received == 12
                && outsiders.All(a => Tool(a, "bridge_read_messages")["messages"]!.AsArray().Count == 0));
            Check("peer communication neither sends another user prompt nor wakes idle outsiders",
                team.Sum(a => Session(a).Sent.Count) == 3 && outsiders.All(a => a.Status == "idle"));

            // A provider turn ending resets its turn allowance; the rolling traffic ledger must still apply.
            FinishWork(sender);
            for (var i = 12; i < PeerMessageLimits.Default.MaxPerWindow; i++) Send(sender, peer, $"Continuation finding {i}.");
            Reject("swarm continuation still respects the rolling rate limit", () => Send(sender, peer, "One beyond the rate allowance."));

            FinishWork(peer);
            vm.SetAgentTeamSwarmMode(host, false);
            foreach (var agent in team.Where(a => a != peer)) agent.Status = "running";
            Check("a former swarm member accepts ordinary team work", vm.SendToAgentTeam(host, "A separate ordinary task", null));
            PumpUntil(() => Session(peer).Sent.Count == 2);
            for (var i = 0; i < 3; i++) Send(peer, other, $"Ordinary task heads-up {i}.");
            Reject("a new ordinary prompt restores the three-send limit", () => Send(peer, other, "Not a swarm handoff."));

            // The team toggle alone must not merge two different concurrent swarm assignments.
            foreach (var agent in team) agent.Status = "running";
            peer.Status = outsiders[0].Status = outsiders[1].Status = "idle";
            vm.SetAgentTeamSwarmMode(host, true);
            Check("another prompt creates a separate swarm inside the same team", vm.SendToAgentTeam(host, "Another shared task", null));
            PumpUntil(() => Session(peer).Sent.Count == 3 && Session(outsiders[0]).Sent.Count == 1 && Session(outsiders[1]).Sent.Count == 1);
            for (var i = 0; i < 4; i++) Send(peer, outsiders[0], $"New swarm coordination {i}.");
            Check("the new assignment gets its own communication allowance", Tool(outsiders[0], "bridge_read_messages")["messages"]!.AsArray()
                .Count(m => m!["direction"]!.ToString() == "incoming") == 4);
            for (var i = 0; i < 3; i++) Send(other, peer, $"Cross-assignment note {i}.");
            Reject("different swarm assignments retain ordinary cross-team limits", () => Send(other, peer, "Not the same assignment."));

            AppSettings.Current.BridgePeerMessaging = false;
            Reject("swarm communication still honors paused messaging", () => Send(peer, outsiders[1], "Paused messaging check."));
            AppSettings.Current.BridgePeerMessaging = true;
            Call(vm, "ForgetPeerState", peer);
            for (var i = 0; i < 3; i++) Send(peer, outsiders[0], $"Reattached peer note {i}.");
            Reject("leaving a roster clears the larger allowance", () => Send(peer, outsiders[0], "Former swarm member."));
        }
        finally
        {
            AppSettings.Current.BridgePeerMessaging = true;
            AppSettings.Current.AgentTeamSwarmCount = previousCount;
            AppSettings.Current.BridgeAgentLimit = previousLimit;
            foreach (var agent in team) agent.Close();
        }
    }
}
