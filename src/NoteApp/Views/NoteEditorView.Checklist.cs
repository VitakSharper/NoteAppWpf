using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NoteApp.ViewModels;

namespace NoteApp.Views;

// Checklist rows: Enter, the item note, Alt+arrow moves.
public partial class NoteEditorView
{
    // Enter in an item adds one below it and moves the caret there, the way every
    // checklist behaves; the row itself only exists after the next layout pass.
    private void OnChecklistItemKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.Tag is not ChecklistItemViewModel item || DataContext is not NoteEditorViewModel vm)
            return;

        if (ChecklistMoveOffset(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers) is { } offset)
        {
            e.Handled = true;
            MoveChecklistItem(vm, item, offset, box.CaretIndex);
            return;
        }

        if (OpensItemNote(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            OpenItemNote(item);
            return;
        }

        if (e.Key != Key.Enter)
            return;

        var block = vm.Blocks.FirstOrDefault(b => b.ChecklistItems.Contains(item));
        if (block is null)
            return;

        var added = vm.InsertChecklistItemAfter(block, item);
        e.Handled = true;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(() => FindChecklistTextBox(BlocksScrollViewer, added)?.Focus()));
    }

    // Shift+Enter in an item opens its note; Enter alone adds the next item.
    internal static bool OpensItemNote(Key key, ModifierKeys modifiers) =>
        key == Key.Enter && modifiers == ModifierKeys.Shift;

    private void OnItemNote(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChecklistItemViewModel item })
            OpenItemNote(item);
    }

    // The field only exists once the open state has been laid out: focus it a pass later,
    // caret at the end of what is already there.
    private void OpenItemNote(ChecklistItemViewModel item)
    {
        item.IsNoteOpen = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (FindTextBox(BlocksScrollViewer, box => box.Name == "ItemNote" && ReferenceEquals(box.DataContext, item)) is not { } box)
                return;

            box.Focus();
            box.CaretIndex = box.Text.Length;
        }));
    }

    // Held open while it has the focus, so emptying a note does not make its field vanish
    // under the caret; left empty, it closes.
    private void OnItemNoteGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChecklistItemViewModel item })
            item.IsNoteOpen = true;
    }

    private void OnItemNoteLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChecklistItemViewModel item } && !item.HasNote)
            item.IsNoteOpen = false;
    }

    // Alt turns the arrow keys into Key.System, with the real key in SystemKey.
    internal static int? ChecklistMoveOffset(Key key, ModifierKeys modifiers) =>
        modifiers != ModifierKeys.Alt ? null : key switch
        {
            Key.Up => -1,
            Key.Down => 1,
            _ => null
        };

    // The row is rebuilt by the move: the focus and the caret follow it to its new place.
    internal void MoveChecklistItem(NoteEditorViewModel vm, ChecklistItemViewModel item, int offset, int caretIndex)
    {
        if (!vm.MoveChecklistItem(item, offset))
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (FindChecklistTextBox(BlocksScrollViewer, item) is not { } box)
                return;

            box.Focus();
            box.CaretIndex = Math.Min(caretIndex, box.Text.Length);
        }));
    }

    private static TextBox? FindChecklistTextBox(DependencyObject root, ChecklistItemViewModel item) =>
        FindTextBox(root, box => ReferenceEquals(box.Tag, item));

    private static TextBox? FindTextBox(DependencyObject root, Func<TextBox, bool> match)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox box && match(box))
                return box;
            if (FindTextBox(child, match) is { } hit)
                return hit;
        }

        return null;
    }
}
