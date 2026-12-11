using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using NoteApp.Domain.Models;

namespace NoteApp.Services;

// Two flags rather than the state: a draft left behind by a release that knew only "done"
// still reads as it was written.
public sealed record DraftChecklistItem(string Text, bool IsDone, DateTime? Due = null, bool InProgress = false, string? Note = null)
{
    public static DraftChecklistItem From(string text, ChecklistItemState state, DateTime? due, string note) =>
        new(text, state == ChecklistItemState.Done, due, state == ChecklistItemState.InProgress, note.Length > 0 ? note : null);

    [JsonIgnore]
    public ChecklistItemState State =>
        IsDone ? ChecklistItemState.Done : InProgress ? ChecklistItemState.InProgress : ChecklistItemState.Todo;
}

// One block as the editor holds it, valid or not: a draft keeps a half-typed link too.
public sealed record DraftBlock(
    BlockType Type,
    string? RichText = null,
    string? PlainText = null,
    string? LinkUrl = null,
    string? LinkDescription = null,
    string? FileName = null,
    string? FileExtension = null,
    byte[]? FileData = null,
    IReadOnlyList<DraftChecklistItem>? Items = null,
    // A secret never reaches a draft (NoteEditorViewModel.CanKeepDraft); should it, its
    // password stays out.
    string? SecretLabel = null,
    string? SecretUserName = null,
    string? SecretUrl = null,
    // The block's id, so a draft restored into its own note keeps its blocks' identities.
    Guid? BlockId = null,
    // A file block whose bytes are the stored note's (same block, same bytes): written without
    // FileData, taken back from the note on restore. A draft is written every 20 s while the note
    // is modified — re-encoding a large attachment each time froze the editor.
    bool FileFromNote = false);

// The unsaved state of the open editor. Key is the note's id, or an id of its own for a
// note never saved; NoteId is null for the latter.
public sealed record NoteDraft(
    Guid Key,
    Guid? NoteId,
    string Title,
    IReadOnlyList<DraftBlock> Blocks,
    IReadOnlyList<Guid> TagIds,
    DateTime SavedAt);

// Drafts\<key>.json in the data folder: written while a note has unsaved changes, deleted
// when they are saved or discarded, so a file still there at startup is work a crash (or a
// power cut) would otherwise have lost. Encrypted notes never get one — see MainViewModel.
public sealed class DraftStore(string folder)
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public DraftStore() : this(AppPaths.DraftsFolder)
    {
    }

    public string Folder { get; } = folder;

    // Through a temporary file: a crash in the middle of a write must not destroy the
    // previous draft, which is the whole point of having one.
    public void Save(NoteDraft draft)
    {
        Directory.CreateDirectory(Folder);
        var path = PathOf(draft.Key);
        var temporary = path + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(draft, Options));
        File.Move(temporary, path, overwrite: true);
    }

    public void Delete(Guid key)
    {
        try
        {
            File.Delete(PathOf(key));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the next startup, which offers it again.
        }
    }

    // Newest first. A file that cannot be read is skipped, not deleted: it may still be
    // someone's text, and a person can open it by hand.
    public IReadOnlyList<NoteDraft> LoadAll()
    {
        if (!Directory.Exists(Folder))
            return [];

        var drafts = new List<NoteDraft>();
        foreach (var path in Directory.GetFiles(Folder, "*.json"))
        {
            try
            {
                if (JsonSerializer.Deserialize<NoteDraft>(File.ReadAllText(path), Options) is { } draft)
                    drafts.Add(draft);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        return drafts.OrderByDescending(d => d.SavedAt).ToList();
    }

    private string PathOf(Guid key) => Path.Combine(Folder, $"{key}.json");
}
