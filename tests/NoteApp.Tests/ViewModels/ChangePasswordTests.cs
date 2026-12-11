using System.Security.Cryptography;
using NoteApp.Data.Queries;
using NoteApp.Data.Repositories;
using NoteApp.Domain.Functional;
using NoteApp.Domain.Models;
using NoteApp.Domain.ValueObjects;
using NoteApp.Services;
using NoteApp.ViewModels;

namespace NoteApp.Tests.ViewModels;

// ⋮ › Change password…: the note is saved at once under the new password; the old one keeps
// opening the versions saved with it.
public class ChangePasswordTests
{
    [Fact]
    public async Task The_note_is_saved_at_once_under_the_new_password()
    {
        var (editor, repository) = OpenEncrypted("old");
        editor.NewPasswordRequested += () => "new";
        var messages = new List<string>();
        editor.ShowMessage += messages.Add;

        await editor.ChangePasswordCommand.ExecuteAsync(null);

        var stored = Assert.Single(repository.Written);
        Assert.Equal(2, EncryptionService.DecryptBlocks(stored, "new").Count);
        Assert.ThrowsAny<CryptographicException>(() => EncryptionService.DecryptBlocks(stored, "old"));
        Assert.False(editor.IsDirty);
        Assert.Contains(messages, m => m.StartsWith("Password changed"));
    }

    [Fact]
    public async Task Cancelling_the_dialog_changes_nothing()
    {
        var (editor, repository) = OpenEncrypted("old");
        editor.NewPasswordRequested += () => null;

        await editor.ChangePasswordCommand.ExecuteAsync(null);

        Assert.Empty(repository.Written);
        Assert.False(editor.IsDirty);
    }

    // A save refused by validation: the note in the database still has the old password, and
    // so does the editor — the next save must not quietly switch to the new one.
    [Fact]
    public async Task A_save_that_fails_keeps_the_old_password()
    {
        var (editor, repository) = OpenEncrypted("old");
        editor.Blocks.Add(new BlockViewModel { BlockType = BlockType.Link, LinkUrlText = "not an address" });
        editor.NewPasswordRequested += () => "new";

        await editor.ChangePasswordCommand.ExecuteAsync(null);

        Assert.Empty(repository.Written);
        Assert.StartsWith("The password was not changed", editor.ErrorMessage);

        editor.Blocks.RemoveAt(editor.Blocks.Count - 1);
        await editor.SaveCommand.ExecuteAsync(null);
        Assert.Equal(2, EncryptionService.DecryptBlocks(Assert.Single(repository.Written), "old").Count);
    }

    [Fact]
    public async Task A_version_saved_before_the_change_still_opens()
    {
        var (editor, repository) = OpenEncrypted("old");
        var versionId = repository.AddVersion(EncryptionService.EncryptBlocks([new NoteBlock.Code("before") { SortOrder = 0 }], "old"));
        editor.NewPasswordRequested += () => "new";

        await editor.ChangePasswordCommand.ExecuteAsync(null);
        var version = await editor.OpenVersionAsync(versionId);

        Assert.True(version.IsSuccess);
    }

    // After a restart the old password is no longer known: the version window asks for it.
    [Fact]
    public async Task A_version_under_an_unknown_password_opens_with_that_password()
    {
        var (editor, repository) = OpenEncrypted("current");
        var versionId = repository.AddVersion(EncryptionService.EncryptBlocks([new NoteBlock.Code("before") { SortOrder = 0 }], "earlier"));

        Assert.False((await editor.OpenVersionAsync(versionId)).IsSuccess);
        Assert.True((await editor.OpenVersionAsync(versionId, "earlier")).IsSuccess);
        Assert.True((await editor.OpenVersionAsync(versionId)).IsSuccess); // remembered for the session
    }

    [Fact]
    public void Only_a_stored_encrypted_note_offers_it()
    {
        var plain = new NoteEditorViewModel(new NoteService(new Repository()), new NoTags(), [], TestHelpers.SampleNote(new NoteBlock.Code("x")));
        var fresh = new NoteEditorViewModel(new NoteService(new Repository()), new NoTags(), []) { IsEncrypted = true };

        Assert.False(plain.CanChangePassword);
        Assert.False(fresh.CanChangePassword);
        Assert.True(OpenEncrypted("pw").Editor.CanChangePassword);
    }

    private static (NoteEditorViewModel Editor, Repository Repository) OpenEncrypted(string password)
    {
        IReadOnlyList<NoteBlock> blocks = [new NoteBlock.Code("select 1") { SortOrder = 0 }, new NoteBlock.Text("<rich/>", "plain") { SortOrder = 1 }];
        var note = Note.Create(TestHelpers.Title("Vault"), blocks, [], isEncrypted: true).Unwrap();
        var repository = new Repository { Stored = note };
        var editor = new NoteEditorViewModel(new NoteService(repository), new NoTags(), [], note, password);
        editor.SaveCompleted += (saved, _) => editor.RefreshAfterSave(saved);
        return (editor, repository);
    }

    private sealed class Repository : ThrowingNoteRepository
    {
        private readonly Dictionary<Guid, byte[]> _versions = [];
        public Note? Stored { get; init; }
        public List<byte[]> Written { get; } = [];

        public Guid AddVersion(byte[] content)
        {
            var id = Guid.NewGuid();
            _versions[id] = content;
            return id;
        }

        public override Task<Result<Note, AppError>> UpdateAsync(Note note, byte[]? encryptedContent = null)
        {
            Written.Add(encryptedContent ?? throw new InvalidOperationException("An encrypted note was saved in clear."));
            return Task.FromResult(Result<Note, AppError>.Ok(note));
        }

        public override Task<Result<NoteVersionRow, AppError>> GetVersionAsync(Guid versionId) =>
            Task.FromResult(Result<NoteVersionRow, AppError>.Ok(new NoteVersionRow
            {
                Id = versionId,
                SavedAt = DateTime.UtcNow,
                Title = "Vault",
                IsEncrypted = true,
                Content = _versions[versionId]
            }));
    }

    private sealed class NoTags : ITagRepository
    {
        public Task<Result<IReadOnlyList<Tag>, AppError>> GetAllAsync() => Task.FromResult(Result<IReadOnlyList<Tag>, AppError>.Ok([]));
        public Task<Result<Tag, AppError>> CreateAsync(Tag tag) => throw new NotSupportedException();
        public Task<Result<Tag, AppError>> UpdateAsync(Tag tag) => throw new NotSupportedException();
        public Task<Result<Unit, AppError>> DeleteAsync(Guid id) => throw new NotSupportedException();
    }
}
