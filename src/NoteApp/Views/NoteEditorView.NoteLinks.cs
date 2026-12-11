using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using NoteApp.Domain.Models;
using NoteApp.Services;
using NoteApp.ViewModels;

namespace NoteApp.Views;

// "[[" in a text block: the picker that links the note to another one.
public partial class NoteEditorView
{
    // --- "[[": link to another note ---

    private RichTextBox? _notePickerBox;
    private IReadOnlyList<NoteRef> _linkableNotes = [];

    internal async void OpenNotePicker(RichTextBox rtb)
    {
        if (DataContext is not NoteEditorViewModel vm)
            return;

        _notePickerBox = rtb;
        _linkableNotes = await vm.LinkableNotesAsync();

        var caret = rtb.CaretPosition.GetCharacterRect(LogicalDirection.Forward);
        NotePicker.PlacementTarget = rtb;
        NotePicker.HorizontalOffset = caret.Left;
        NotePicker.VerticalOffset = caret.Bottom + 4;
        NotePickerFilter.Text = string.Empty;
        FilterNotePicker();
        NotePicker.IsOpen = true;
        NotePickerFilter.Focus();
    }

    private void OnNotePickerFilterChanged(object sender, TextChangedEventArgs e) => FilterNotePicker();

    private void FilterNotePicker()
    {
        var term = NotePickerFilter.Text.Trim();
        var matches = _linkableNotes
            .Where(n => term.Length == 0 || n.Title.Value.Contains(term, StringComparison.CurrentCultureIgnoreCase))
            .Take(50)
            .ToList();
        NotePickerList.ItemsSource = matches;
        NotePickerList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        NotePickerEmpty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Handled here, in the preview: Escape must not reach the window, which would close the editor.
    private void OnNotePickerKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up when NotePickerList.Items.Count > 0:
                var next = NotePickerList.SelectedIndex + (e.Key == Key.Down ? 1 : -1);
                NotePickerList.SelectedIndex = Math.Clamp(next, 0, NotePickerList.Items.Count - 1);
                NotePickerList.ScrollIntoView(NotePickerList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter or Key.Tab:
                PickNote(NotePickerList.SelectedItem as NoteRef);
                e.Handled = true;
                break;
            case Key.Escape:
                NotePicker.IsOpen = false;
                e.Handled = true;
                break;
        }
    }

    private void OnNotePickerClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(NotePickerList, source) is ListBoxItem { DataContext: NoteRef note })
            PickNote(note);
    }

    private void OnNotePickerClosed(object? sender, EventArgs e)
    {
        if (_notePickerBox is { } rtb)
            rtb.Focus();
    }

    // The typed "[[" gives way to the link, and typing goes on after it.
    internal void PickNote(NoteRef? note)
    {
        var rtb = _notePickerBox;
        NotePicker.IsOpen = false;
        if (rtb is null || note is null)
            return;

        rtb.BeginChange();
        try
        {
            var caret = rtb.CaretPosition;
            var start = caret;
            for (var i = 0; i < 2 && start.GetNextInsertionPosition(LogicalDirection.Backward) is { } previous; i++)
                start = previous;
            if (new TextRange(start, caret).Text == "[[")
                new TextRange(start, caret).Text = string.Empty;

            rtb.CaretPosition = RichTextLinks.InsertNoteLink(rtb.CaretPosition, note.Id, note.Title.Value);
        }
        finally
        {
            rtb.EndChange();
        }

        rtb.Focus();
    }
}
