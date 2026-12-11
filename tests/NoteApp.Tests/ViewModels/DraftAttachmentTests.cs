using NoteApp.Data.Repositories;
using NoteApp.Domain.Functional;
using NoteApp.Domain.Models;
using NoteApp.Services;
using NoteApp.ViewModels;

namespace NoteApp.Tests.ViewModels;

// Drafts are written every 20 s while a note is modified: an attachment the stored note already
// holds goes into them by reference, not as bytes.
public class DraftAttachmentTests
{
    private static readonly byte[] Pdf = Enumerable.Range(0, 4096).Select(i => (byte)i).ToArray();

    [Fact]
    public void A_stored_attachment_is_kept_by_reference()
    {
        var (note, file) = NoteWithFile();
        var editor = Editor(note);
        editor.Title = "edited";

        var block = editor.CaptureDraft().Blocks.Single(b => b.Type == BlockType.File);

        Assert.True(block.FileFromNote);
        Assert.Null(block.FileData);
        Assert.Equal(file.Id, block.BlockId);
        Assert.Equal("manual.pdf", block.FileName);
    }

    [Fact]
    public void A_newly_attached_or_replaced_file_carries_its_bytes()
    {
        var (note, _) = NoteWithFile();
        var editor = Editor(note);
        editor.Blocks[1].FileData = [9, 9];
        editor.Blocks.Add(new BlockViewModel { BlockType = BlockType.File, FileName = "new.txt", FileData = [1], FileSize = 1 });

        var files = editor.CaptureDraft().Blocks.Where(b => b.Type == BlockType.File).ToList();

        Assert.All(files, f => Assert.False(f.FileFromNote));
        Assert.Equal([[9, 9], [1]], files.Select(f => f.FileData));
    }

    [Fact]
    public void Restored_into_its_note_the_attachment_comes_back_with_the_same_ids()
    {
        var (note, file) = NoteWithFile();
        var draft = Editor(note).CaptureDraft() with { Title = "from the draft" };

        var restored = Editor(note);
        restored.RestoreDraft(draft);

        var block = restored.Blocks.Single(b => b.BlockType == BlockType.File);
        Assert.Equal(Pdf, block.FileData);
        Assert.Equal(Pdf.LongLength, block.FileSize);
        Assert.Equal(note.Blocks.Select(b => b.Id), restored.Blocks.Select(b => b.Id));
        Assert.Equal("from the draft", restored.Title);
        Assert.True(restored.IsDirty);
    }

    // The note was purged (or encrypted) since: the draft opens in a new note, which has no
    // stored bytes to take the attachment from — said, not silently dropped.
    [Fact]
    public void Restored_into_a_new_note_a_referenced_attachment_is_reported()
    {
        var (note, _) = NoteWithFile();
        var draft = Editor(note).CaptureDraft() with { NoteId = null, Key = Guid.NewGuid() };
        var messages = new List<string>();

        var restored = Editor(null);
        restored.ShowMessage += messages.Add;
        restored.RestoreDraft(draft);

        Assert.DoesNotContain(restored.Blocks, b => b.BlockType == BlockType.File);
        Assert.Contains(messages, m => m.Contains("manual.pdf"));
        Assert.DoesNotContain(restored.Blocks.Select(b => b.Id), note.Blocks.Select(b => b.Id).Contains);
    }

    // A draft written by 1.2 (no ids, bytes inline) still restores.
    [Fact]
    public void A_draft_from_an_older_release_still_restores()
    {
        var draft = new NoteDraft(Guid.NewGuid(), null, "old", [new DraftBlock(BlockType.File, FileName: "a.bin", FileData: [1, 2])], [], DateTime.Now);

        var restored = Editor(null);
        restored.RestoreDraft(draft);

        Assert.Equal([1, 2], Assert.Single(restored.Blocks).FileData);
    }

    private static (Note Note, NoteBlock.File File) NoteWithFile()
    {
        var file = new NoteBlock.File(Pdf, "manual.pdf", ".pdf", Pdf.LongLength) { SortOrder = 1 };
        var note = SampleNote(new NoteBlock.Text("<rich/>", "intro") { SortOrder = 0 }, file);
        return (note, file);
    }

    private static NoteEditorViewModel Editor(Note? note) =>
        new(new NoteService(new ThrowingNoteRepository()), new NoTags(), [], note);

    private sealed class NoTags : ITagRepository
    {
        public Task<Result<IReadOnlyList<Tag>, AppError>> GetAllAsync() => throw new NotSupportedException();
        public Task<Result<Tag, AppError>> CreateAsync(Tag tag) => throw new NotSupportedException();
        public Task<Result<Tag, AppError>> UpdateAsync(Tag tag) => throw new NotSupportedException();
        public Task<Result<Unit, AppError>> DeleteAsync(Guid id) => throw new NotSupportedException();
    }
}
