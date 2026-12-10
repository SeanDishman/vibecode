namespace VibeCode.Services;

/// <summary>
/// /announce, typed in any composer: one message to every agent that composer belongs to - its agent team, every agent
/// on its Bridge, or its own agent in an ordinary chat. It is the Bridge header's Announce, for every surface: each
/// working agent is stopped so the notice lands now, and each carries on with its own work after reading it.
/// </summary>
public static class AnnouncePolicy
{
    public const string Command = "/announce";

    /// <summary>Who hears it, which is also what the message says it was sent to.</summary>
    public enum Audience { Chat, Team, Bridge }

    /// <summary>The prompt's opening. <c>ChatViewModel.IsSystemInjectedPrompt</c> recognises it, so an announcement stays
    /// out of "Your messages", is never folded into a queued prompt, and never repeats in a teammate's team update: every
    /// member received it directly.</summary>
    public const string Header = "📢 ANNOUNCEMENT";

    private const string Trailer = "\n\n— Note this, then carry on with your work.";

    /// <summary>"/announce Stop and commit." gives the message after the command, its own line breaks kept; empty when
    /// nothing follows. False for anything else, including a longer word such as "/announcement".</summary>
    public static bool TryParse(string text, out string message)
    {
        message = "";
        var trimmed = (text ?? "").Trim();
        if (!trimmed.StartsWith(Command, StringComparison.OrdinalIgnoreCase)) return false;
        if (trimmed.Length > Command.Length && !char.IsWhiteSpace(trimmed[Command.Length])) return false;
        message = trimmed[Command.Length..].Trim();
        return true;
    }

    /// <summary>What each agent receives: the header naming who else got it, the message, and the note to carry on.</summary>
    public static string Wire(Audience audience, string message)
    {
        var heading = audience switch
        {
            Audience.Bridge => " (broadcast to every agent on this bridge):\n\n",
            Audience.Team => " (broadcast to every agent in this team):\n\n",
            _ => " (from the user):\n\n",
        };
        return Header + heading + message.Trim() + Trailer;
    }
}
