using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace VibeCode.Services;

/// <summary>
/// A chat's Notes: the user's own notepad for it, never sent to an agent. One small file per conversation (provider
/// and session id), so closing the chat keeps them and reopening it brings them back. Deleting the chat deletes them,
/// and a chat with notes is kept out of the 7-day history cleanup (<see cref="ChatHistoryRetention"/>) like a locked
/// one: only the user removes it.
/// </summary>
public static class ChatNotesStore
{
    public const int MaxCharacters = 100_000;
    // JSON may escape every character as \uXXXX: six bytes each, plus the wrapper.
    private const int FileMaxBytes = MaxCharacters * 6 + 1024;
    private static readonly object Gate = new();

    private sealed class Saved
    {
        public string Text { get; set; } = "";
    }

    public static string DirectoryPath => Path.Combine(AppSettings.Dir, "chat-notes");

    public static string PathFor(string provider, string sessionId) => Path.Combine(DirectoryPath,
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(ChatMetadata.Key(provider, sessionId)))) + ".json");

    public static string Load(string provider, string sessionId)
    {
        lock (Gate) return MemoryContextFiles.Read<Saved>(PathFor(provider, sessionId), FileMaxBytes)?.Text ?? "";
    }

    public static bool Exists(string provider, string sessionId)
    {
        try { return File.Exists(PathFor(provider, sessionId)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    /// <summary>Blank notes remove the file.</summary>
    public static void Save(string provider, string sessionId, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            Delete(provider, sessionId);
            return;
        }
        lock (Gate) MemoryContextFiles.Write(PathFor(provider, sessionId), new Saved { Text = text }, FileMaxBytes);
    }

    public static void Delete(string provider, string sessionId)
    {
        lock (Gate)
        {
            try { if (File.Exists(PathFor(provider, sessionId))) File.Delete(PathFor(provider, sessionId)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { CrashLog.Write(ex, "ChatNotes.Delete"); }
        }
    }
}
