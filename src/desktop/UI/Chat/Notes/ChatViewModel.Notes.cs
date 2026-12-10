using System.IO;
using VibeCode.Services;

namespace VibeCode.UI;

/// <summary>Notes: the user's own notepad for this chat (<see cref="ChatNotesStore"/>). Never part of a prompt.</summary>
public sealed partial class ChatViewModel
{
    private string _notes = "";
    private bool _notesForgotten;

    /// <summary>Saved as it changes: to this conversation's notes file once it has a session id, and until then in the
    /// chat's saved state (<see cref="OpenChatState.Notes"/>), from which a first reply moves them into the file.</summary>
    public string Notes
    {
        get => _notes;
        set
        {
            value ??= "";
            if (value.Length > ChatNotesStore.MaxCharacters) value = value[..ChatNotesStore.MaxCharacters];
            if (_notesForgotten || !Set(ref _notes, value)) return;
            Raise(nameof(HasNotes));
            SaveNotes();
        }
    }

    public bool HasNotes => !string.IsNullOrWhiteSpace(_notes);

    /// <summary>The conversation now has (or changed) its id: notes written before it existed move into its file, and a
    /// chat that had none picks up the ones already kept for that conversation.</summary>
    private void OnNotesSessionChanged()
    {
        if (_notesForgotten || SessionId is not { Length: > 0 } id) return;
        if (HasNotes) SaveNotes();
        else if (ChatNotesStore.Load(Provider, id) is { Length: > 0 } saved)
        {
            _notes = saved;
            Raise(nameof(Notes));
            Raise(nameof(HasNotes));
        }
    }

    private void LoadNotes()
    {
        if (SessionId is { Length: > 0 } id) _notes = ChatNotesStore.Load(Provider, id);
    }

    private void SaveNotes()
    {
        if (SessionId is not { Length: > 0 } id) return;
        try { ChatNotesStore.Save(Provider, id, _notes); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { CrashLog.Write(ex, "ChatNotes.Save"); }
    }

    /// <summary>The chat was deleted: its notes go with it, and nothing typed in a notepad still open can bring them back.</summary>
    internal void ForgetNotes()
    {
        _notesForgotten = true;
        if (SessionId is { Length: > 0 } id) ChatNotesStore.Delete(Provider, id);
        _notes = "";
        Raise(nameof(Notes));
        Raise(nameof(HasNotes));
    }
}
