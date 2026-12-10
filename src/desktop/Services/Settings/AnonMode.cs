namespace VibeCode.Services;

/// <summary>Hides existing chats for the session. Never persisted, and never touches accounts, credentials,
/// provider routing or settings.</summary>
public static class AnonMode
{
    public static bool IsEnabled { get; internal set; }
}
