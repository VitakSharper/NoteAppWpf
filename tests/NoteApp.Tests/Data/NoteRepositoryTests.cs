using NoteApp.Data.Repositories;
using NoteApp.Domain.Models;
using NoteApp.Domain.ValueObjects;
using NoteApp.Services;

namespace NoteApp.Tests.Data;

// NoteRepository on SQL Server (see SqlServerDatabase): what a save writes, what it keeps as a
// version, and the queries the list relies on.
public class NoteRepositoryTests(SqlServerDatabase database) : IClassFixture<SqlServerDatabase>
{
    private static readonly byte[] Attachment = Enumerable.Range(0, 300_000).Select(i => (byte)(i * 7)).ToArray();

    private NoteRepository Repository(int keepVersions = 10) => new(database.Factory, () => keepVersions);

    [SqlServerFact]
    public async Task A_save_sends_only_what_changed_and_never_the_unchanged_attachment()
    {
        var repository = Repository();
        var (note, text, file) = await StoredNoteWithFile(repository);

        var mark = database.Commands.Mark();
        var edited = note with
        {
            Blocks = [text with { PlainText = "edited", RichText = "<edited/>" }, file],
            UpdatedAt = DateTime.UtcNow
        };
        (await repository.UpdateAsync(edited)).Unwrap();
        var writes = database.Commands.Since(mark).Where(IsWrite).ToList();

        Assert.NotEmpty(writes);
        Assert.DoesNotContain(writes, sql => sql.Contains("INSERT INTO [NoteBlocks]") || sql.Contains("DELETE FROM [NoteBlocks]"));
        Assert.DoesNotContain(writes, sql => sql.Contains("[FileData] ="));

        var stored = (await repository.GetByIdAsync(note.Id)).Unwrap();
        Assert.Equal("edited", Assert.IsType<NoteBlock.Text>(stored.Blocks[0]).PlainText);
        Assert.Equal(Attachment, Assert.IsType<NoteBlock.File>(stored.Blocks[1]).Data);
    }

    [SqlServerFact]
    public async Task Changing_the_title_keeps_the_replaced_state_as_a_version()
    {
        var repository = Repository();
        var (note, _, _) = await StoredNoteWithFile(repository);

        (await repository.UpdateAsync(note with { Title = Title("Renamed"), UpdatedAt = DateTime.UtcNow })).Unwrap();

        var version = Assert.Single((await repository.VersionsAsync(note.Id)).Unwrap());
        Assert.Equal("Manual", version.Title);
        var content = (await new NoteService(repository).OpenVersionAsync(version.Id, null)).Unwrap();
        Assert.Equal(note.Blocks.Select(b => b.Id), content.Blocks.Select(b => b.Id));
    }

    // Tags are not part of a version: retagging alone keeps no copy of the note.
    [SqlServerFact]
    public async Task Retagging_only_keeps_no_version()
    {
        var repository = Repository();
        var (note, _, _) = await StoredNoteWithFile(repository);
        var tag = (await new TagRepository(database.Factory).CreateAsync(Tag.Create(Name($"tag-{Guid.NewGuid():N}"[..20])))).Unwrap();

        (await repository.UpdateAsync(note with { Tags = [tag], UpdatedAt = DateTime.UtcNow })).Unwrap();

        Assert.Empty((await repository.VersionsAsync(note.Id)).Unwrap());
        Assert.Equal([tag.Id], (await repository.GetByIdAsync(note.Id)).Unwrap().Tags.Select(t => t.Id));

        (await repository.UpdateAsync(note with { Tags = [], UpdatedAt = DateTime.UtcNow })).Unwrap();
        Assert.Empty((await repository.GetByIdAsync(note.Id)).Unwrap().Tags);
    }

    [SqlServerFact]
    public async Task Blocks_are_added_removed_and_reordered()
    {
        var repository = Repository();
        var (note, text, _) = await StoredNoteWithFile(repository);
        var code = new NoteBlock.Code("select 1");

        (await repository.UpdateAsync(note with { Blocks = [code with { SortOrder = 0 }, text with { SortOrder = 1 }], UpdatedAt = DateTime.UtcNow })).Unwrap();

        var stored = (await repository.GetByIdAsync(note.Id)).Unwrap();
        Assert.Equal([code.Id, text.Id], stored.Blocks.Select(b => b.Id));
        Assert.Single((await repository.VersionsAsync(note.Id)).Unwrap());
    }

    // Encrypted, a note stores no block; decrypted again, its blocks come back.
    [SqlServerFact]
    public async Task Encrypting_and_decrypting_moves_the_blocks_in_and_out_of_the_payload()
    {
        var repository = Repository();
        var (note, _, _) = await StoredNoteWithFile(repository);
        var payload = EncryptionService.EncryptBlocks(note.Blocks, "pw");

        (await repository.UpdateAsync(note with { IsEncrypted = true, UpdatedAt = DateTime.UtcNow }, payload)).Unwrap();
        var locked = (await repository.GetByIdAsync(note.Id)).Unwrap();
        Assert.True(locked.IsEncrypted);
        Assert.Empty(locked.Blocks);
        Assert.Equal(payload, (await repository.GetEncryptedContentAsync(note.Id)).Unwrap());

        (await repository.UpdateAsync(note with { IsEncrypted = false, UpdatedAt = DateTime.UtcNow })).Unwrap();
        var open = (await repository.GetByIdAsync(note.Id)).Unwrap();
        Assert.False(open.IsEncrypted);
        Assert.Equal(note.Blocks.Select(b => b.Id), open.Blocks.Select(b => b.Id));
        Assert.Null((await repository.GetEncryptedContentAsync(note.Id)).Unwrap());
    }

    [SqlServerFact]
    public async Task Versions_beyond_the_setting_are_pruned()
    {
        var repository = Repository(keepVersions: 2);
        var (note, _, _) = await StoredNoteWithFile(repository);

        for (var i = 1; i <= 4; i++)
            (await repository.UpdateAsync(note with { Title = Title($"Take {i}"), UpdatedAt = DateTime.UtcNow.AddSeconds(i) })).Unwrap();

        Assert.Equal(["Take 3", "Take 2"], (await repository.VersionsAsync(note.Id)).Unwrap().Select(v => v.Title));
    }

    [SqlServerFact]
    public async Task Search_needs_every_term_and_the_trash_keeps_its_notes_apart()
    {
        var repository = Repository();
        var marker = Guid.NewGuid().ToString("N")[..12];
        var kept = Note.Create(Title($"Groceries {marker}"), [new NoteBlock.Text("<r/>", "milk and eggs")], []).Unwrap();
        var binned = Note.Create(Title($"Old list {marker}"), [new NoteBlock.Text("<r/>", "milk")], []).Unwrap();
        (await repository.CreateAsync(kept)).Unwrap();
        (await repository.CreateAsync(binned)).Unwrap();
        (await repository.DeleteAsync(binned.Id)).Unwrap();

        var both = (await repository.SearchSummariesAsync(new NoteQuery(Terms: [marker, "eggs"]))).Unwrap();
        var trash = (await repository.SearchSummariesAsync(new NoteQuery(NoteShelf.Trash, Terms: [marker]))).Unwrap();

        Assert.Equal([kept.Id.Value], both.Select(r => r.Id));
        Assert.Equal([binned.Id.Value], trash.Select(r => r.Id));
        Assert.Equal("milk and eggs", both[0].FirstTextPlain);
    }

    private static async Task<(Note Note, NoteBlock.Text Text, NoteBlock.File File)> StoredNoteWithFile(NoteRepository repository)
    {
        var text = new NoteBlock.Text("<rich/>", "intro") { SortOrder = 0 };
        var file = new NoteBlock.File(Attachment, "manual.pdf", ".pdf", Attachment.LongLength) { SortOrder = 1 };
        var note = Note.Create(Title("Manual"), [text, file], []).Unwrap();
        (await repository.CreateAsync(note)).Unwrap();
        return (note, text, file);
    }

    private static bool IsWrite(string sql) =>
        sql.Contains("INSERT ") || sql.Contains("UPDATE ") || sql.Contains("DELETE ");
}
