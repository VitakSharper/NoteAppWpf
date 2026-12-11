using NoteApp.Data.Repositories;
using NoteApp.Domain.Functional;
using NoteApp.Domain.Models;
using NoteApp.Services;
using NoteApp.ViewModels;

namespace NoteApp.Tests.ViewModels;

// What a save does while the user goes on working: the database answers later than the
// keyboard, and the Save button, Ctrl+S and the leave guard can all ask at once.
public class EditorSaveTests
{
    [Fact]
    public async Task An_edit_made_while_the_save_runs_keeps_the_note_modified()
    {
        var note = TestHelpers.SampleNote(new NoteBlock.Text("<rich/>", "plain") { SortOrder = 0 });
        var repository = new SlowRepository();
        var editor = Editor(repository, note);

        editor.Title = "edited";
        var save = editor.SaveCommand.ExecuteAsync(null);
        editor.MarkDirty(); // typing on while the note travels to the database
        repository.Open(note);
        await save;

        Assert.True(editor.IsDirty);
        Assert.Equal(1, repository.Updates);
    }

    [Fact]
    public async Task A_save_with_no_edit_on_the_way_clears_the_modified_state()
    {
        var note = TestHelpers.SampleNote(new NoteBlock.Text("<rich/>", "plain") { SortOrder = 0 });
        var repository = new SlowRepository();
        var editor = Editor(repository, note);

        editor.Title = "edited";
        var save = editor.SaveCommand.ExecuteAsync(null);
        repository.Open(note);
        await save;

        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task Two_save_requests_on_a_new_note_create_it_once()
    {
        var repository = new SlowRepository();
        var editor = Editor(repository, existing: null);
        editor.Title = "new";
        editor.AddCodeBlockCommand.Execute(null);
        editor.Blocks[0].CodeText = "x";

        var button = editor.SaveCommand.ExecuteAsync(null);
        var ctrlS = editor.SaveCommand.ExecuteAsync(null);
        repository.Open(TestHelpers.SampleNote(new NoteBlock.Code("x")));
        await Task.WhenAll(button, ctrlS);

        Assert.Equal(1, repository.Creates);
        Assert.Equal(0, repository.Updates);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task A_second_request_saves_what_changed_during_the_first()
    {
        var note = TestHelpers.SampleNote(new NoteBlock.Text("<rich/>", "plain") { SortOrder = 0 });
        var repository = new SlowRepository();
        var editor = Editor(repository, note);

        editor.Title = "first";
        var first = editor.SaveCommand.ExecuteAsync(null);
        editor.Title = "second";
        var second = editor.SaveCommand.ExecuteAsync(null);
        repository.Open(note);
        await Task.WhenAll(first, second);

        Assert.Equal(["first", "second"], repository.SavedTitles);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public async Task Saving_an_unchanged_note_writes_nothing_and_says_so()
    {
        var note = TestHelpers.SampleNote(new NoteBlock.Text("<rich/>", "plain") { SortOrder = 0 });
        var repository = new SlowRepository();
        var editor = Editor(repository, note);
        var messages = new List<string>();
        editor.ShowMessage += messages.Add;

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(0, repository.Updates);
        Assert.Equal(["No changes to save."], messages);
    }

    [Fact]
    public async Task A_pristine_new_note_still_reports_why_it_cannot_be_saved()
    {
        var editor = Editor(new SlowRepository(), existing: null);

        await editor.SaveCommand.ExecuteAsync(null);

        Assert.NotEmpty(editor.ErrorMessage);
    }

    private static NoteEditorViewModel Editor(SlowRepository repository, Note? existing)
    {
        var editor = new NoteEditorViewModel(new NoteService(repository), new NoTags(), [], existing);
        // What MainViewModel.OnNoteSaved does.
        editor.SaveCompleted += (saved, _) => editor.RefreshAfterSave(saved);
        return editor;
    }

    // Every write waits for the gate; once it is open, later writes go straight through.
    private sealed class SlowRepository : ThrowingNoteRepository
    {
        private readonly TaskCompletionSource _gate = new();
        private Note? _stored;

        public int Creates { get; private set; }
        public int Updates { get; private set; }
        public List<string> SavedTitles { get; } = [];

        public void Open(Note stored)
        {
            _stored = stored;
            _gate.TrySetResult();
        }

        private async Task<Result<Note, AppError>> Write(Note note)
        {
            SavedTitles.Add(note.Title.Value);
            await _gate.Task;
            return Result<Note, AppError>.Ok(_stored!);
        }

        public override Task<Result<Note, AppError>> CreateAsync(Note note, byte[]? encryptedContent = null)
        {
            Creates++;
            return Write(note);
        }

        public override Task<Result<Note, AppError>> UpdateAsync(Note note, byte[]? encryptedContent = null)
        {
            Updates++;
            return Write(note);
        }
    }

    private sealed class NoTags : ITagRepository
    {
        public Task<Result<IReadOnlyList<Tag>, AppError>> GetAllAsync() => Task.FromResult(Result<IReadOnlyList<Tag>, AppError>.Ok([]));
        public Task<Result<Tag, AppError>> CreateAsync(Tag tag) => throw new NotSupportedException();
        public Task<Result<Tag, AppError>> UpdateAsync(Tag tag) => throw new NotSupportedException();
        public Task<Result<Unit, AppError>> DeleteAsync(Guid id) => throw new NotSupportedException();
    }
}
