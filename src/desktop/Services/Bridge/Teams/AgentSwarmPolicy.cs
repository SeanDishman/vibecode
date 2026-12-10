namespace VibeCode.Services;

/// <summary>A selected group receives one user assignment, with stable identities and complementary starting roles.</summary>
public static class AgentSwarmPolicy
{
    public const int MinimumCount = 2;
    public const int DefaultCount = 3;
    public const int MaximumCount = BridgeAgentPolicy.MaximumAgentLimit;
    public const string Header = "[BRIDGE SWARM]";
    // Enough for scope, findings, questions and handoffs without removing the Bridge's traffic bounds.
    public const int MaxMessagesPerTurn = 12;

    public static int ClampCount(int count) => Math.Clamp(count, MinimumCount, MaximumCount);

    public sealed record Member(string AgentId, string Identity);

    public static string Role(int index) => index switch
    {
        0 => "Implementation and integration: drive the main change and keep the shared result coherent.",
        1 => "Investigation and supporting changes: trace the issue and take a complementary part of the solution.",
        2 => "Validation and edge cases: check the changed behavior with relevant tests and report concrete defects.",
        _ => $"Supporting work {index - 2}: take an unclaimed component or validation case that advances this same request.",
    };

    public static string PromptNote(string assignment, int index, IReadOnlyList<Member> members)
    {
        var self = members[index];
        var roster = string.Join("\n", members.Select((member, i) =>
            $"- Member {i + 1}: {member.Identity}; agent_id={member.AgentId}. {Role(i)}"));
        return Header + $"\nAssignment {assignment}: the user sent the SAME prompt below to all {members.Count} members of this swarm. " +
            $"You are member {index + 1} of {members.Count}, {self.Identity} (agent_id={self.AgentId}). " +
            "Active collaboration is required throughout this shared assignment. The normal independent-work description and " +
            "ordinary-chat one-heads-up guidance do not apply between these swarm members. " +
            "Only the members listed here share this assignment; other Bridge agents may be working on unrelated requests.\n" +
            roster + "\nYour starting role: " + Role(index) +
            "\nRead bridge_list_agents for current names and activity. Keep your existing name, or choose one with bridge_set_name if unnamed. " +
            "Set a task title and announce your contribution and teammates. " +
            $"The integration member is {members[0].Identity} (agent_id={members[0].AgentId}); this is a coordination role, not a manager with dispatch authority.\n" +
            "- Before editing: read bridge_read_messages, then use bridge_send_message to share your proposed scope, approach, files and dependencies " +
            "with the integration member (unless that is you) and any other member whose work intersects yours. The integration member shares the proposed division of work " +
            "with affected members. These roles are starting points: agree complementary contributions and adjust when findings change the plan. " +
            "Check bridge_file_edits before overlapping edits; resolve conflicting changes with the peer. Do not each implement the entire request.\n" +
            "- While working: actively send useful discoveries, interface decisions, changed assumptions, blockers and concrete questions as they arise; " +
            "do not save them all for your final reply. Answer substantive teammate questions. Check your inbox at meaningful milestones, before touching " +
            "a shared area and before finishing; handle messages and mark them with bridge_mark_message. Work on independent pieces while awaiting a " +
            "needed answer, and state unresolved dependencies instead of silently guessing. Do not wait for routine acknowledgments or repeatedly poll.\n" +
            "- Before finishing: send the other affected peers, including the integration member when that is not you, a concise handoff with changed files, behavior, verification results " +
            "and remaining risks or dependencies. The integration member checks the shared result against the whole request, reconciles the handoffs " +
            "and reports any missing work. Each member distinguishes its completed contribution from completion of the entire assignment.\n" +
            "Use actual bridge_send_message calls; the shared transcript and bridge_report_activity do not replace a direct handoff. " +
            "Prefer the integration member and affected peers over all-to-all chatter. Broadcast reaches the whole Bridge, so use it only when " +
            "the whole Bridge shares this assignment and at least three other members need that information. " +
            $"Same-assignment communication allows up to {MaxMessagesPerTurn} sends per turn, with the existing rate, duplicate and hop limits still enforced. " +
            "Batch related facts, skip greetings and acknowledgment loops, and respect disabled messaging and recipient restrictions. " +
            "Swarm membership does not authorize waking idle peers. " +
            "Do not spawn additional agents just because this is a swarm. Respect the selected review budget; validation does not authorize extra review passes. " +
            "Finish with what you changed, verified, and what remains for the shared request. The original user prompt and attachments follow unchanged.";
    }
}
