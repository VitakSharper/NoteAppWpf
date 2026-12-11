using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using NoteApp.Services;
using NoteApp.ViewModels;

namespace NoteApp.Views;

// Markdown line starters typed at the start of a paragraph, and the list buttons.
public partial class NoteEditorView
{
    // --- Markdown line starters (LineShortcuts): "# " … "### ", "- ", "1. ", "[] " ---

    private readonly HashSet<RichTextBox> _lineShortcutPending = [];

    // Same deferral as the linkify: the space has to have landed.
    private void ScheduleLineShortcut(RichTextBox rtb)
    {
        if (!_lineShortcutPending.Add(rtb))
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _lineShortcutPending.Remove(rtb);
            ApplyLineShortcut(rtb);
        }));
    }

    // Only a top-level paragraph whose text up to the caret is exactly a starter: a starter
    // typed inside a list, or after other text, stays text.
    internal void ApplyLineShortcut(RichTextBox rtb)
    {
        var caret = rtb.CaretPosition;
        if (!rtb.Selection.IsEmpty || caret.Paragraph is not { Parent: FlowDocument } paragraph)
            return;

        var shortcut = LineShortcuts.For(new TextRange(paragraph.ContentStart, caret).Text);
        if (shortcut == LineShortcut.None)
            return;

        if (shortcut == LineShortcut.Checklist)
        {
            if (rtb.Tag is BlockViewModel block)
                SplitIntoChecklist(rtb, block, paragraph, caret);
            return;
        }

        // One undo step: Ctrl+Z gives the typed "# " back.
        rtb.BeginChange();
        try
        {
            new TextRange(paragraph.ContentStart, caret).Text = string.Empty;
            switch (shortcut)
            {
                case LineShortcut.Bullets:
                    EditingCommands.ToggleBullets.Execute(null, rtb);
                    break;
                case LineShortcut.Numbering:
                    EditingCommands.ToggleNumbering.Execute(null, rtb);
                    break;
                default:
                    RichTextFormat.SetHeading(paragraph, LineShortcuts.HeadingLevel(shortcut));
                    break;
            }
        }
        finally
        {
            rtb.EndChange();
        }
    }

    // "[] " starts a checklist: the rest of the line becomes its first item, right below this
    // block, and the lines after it move into a text block of their own below the checklist.
    private void SplitIntoChecklist(RichTextBox rtb, BlockViewModel block, Paragraph paragraph, TextPointer caret)
    {
        if (DataContext is not NoteEditorViewModel vm)
            return;

        var document = rtb.Document;
        var itemText = new TextRange(caret, paragraph.ContentEnd).Text.Trim();
        var following = document.Blocks.SkipWhile(b => !ReferenceEquals(b, paragraph)).Skip(1).ToList();
        var tail = following.Count > 0 && HoldsContent(new TextRange(following[0].ContentStart, document.ContentEnd))
            ? SerializeRange(new TextRange(following[0].ElementStart, document.ContentEnd))
            : null;

        foreach (var gone in following.Prepend(paragraph))
            document.Blocks.Remove(gone);
        var nothingLeft = !HoldsContent(new TextRange(document.ContentStart, document.ContentEnd));
        if (document.Blocks.Count == 0)
            document.Blocks.Add(new Paragraph());

        SyncBlock(block, rtb);
        var item = vm.SplitIntoChecklist(block, itemText, tail, dropTextBlock: nothingLeft);

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (FindChecklistTextBox(BlocksScrollViewer, item) is not { } box)
                return;

            box.Focus();
            box.CaretIndex = box.Text.Length;
        }));
    }

    // Text that is not blank, or an image.
    private static bool HoldsContent(TextRange range)
    {
        if (!string.IsNullOrWhiteSpace(range.Text))
            return true;

        for (var position = range.Start; position is not null && position.CompareTo(range.End) < 0;
             position = position.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (position.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.EmbeddedElement)
                return true;
        }

        return false;
    }

    private static string SerializeRange(TextRange range)
    {
        using var ms = new MemoryStream();
        range.Save(ms, DataFormats.XamlPackage);
        return Convert.ToBase64String(ms.ToArray());
    }

    private void OnBulletList(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;

        // Toggle bullets on the current selection: building a fresh List and
        // appending it moved the text to the bottom of the document instead.
        rtb.Focus();
        EditingCommands.ToggleBullets.Execute(null, rtb);
    }

    // Same toggle, "1." markers: both exporters already render Decimal lists.
    private void OnNumberedList(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;

        rtb.Focus();
        EditingCommands.ToggleNumbering.Execute(null, rtb);
    }
}
