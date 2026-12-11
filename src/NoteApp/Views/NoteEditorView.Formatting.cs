using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NoteApp.Services;
using NoteApp.ViewModels;

namespace NoteApp.Views;

// Pasted and inserted images, the formatting buttons, headings and the editor's keys.
public partial class NoteEditorView
{
    // --- Image paste & insert ---

    private void OnPreviewPasteExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste || sender is not RichTextBox rtb)
            return;

        ScheduleLinkify(rtb);

        if (ClipboardData() is { } data && PasteImages(rtb, ClipboardImages.From(data)))
            e.Handled = true;
    }

    // Another program holding the clipboard open: no images, the RichTextBox's own paste goes on.
    private static IDataObject? ClipboardData()
    {
        try
        {
            return Clipboard.GetDataObject();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    // In order at the caret, over the selection, as one undo step. false when there are none.
    internal static bool PasteImages(RichTextBox rtb, IReadOnlyList<BitmapSource> images)
    {
        if (images.Count == 0)
            return false;

        rtb.BeginChange();
        try
        {
            if (!rtb.Selection.IsEmpty)
                rtb.Selection.Text = string.Empty;

            foreach (var image in images)
                InsertImageAtCaret(rtb, image);
        }
        finally
        {
            rtb.EndChange();
        }

        return true;
    }

    private void OnInsertImage(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|All files|*.*",
            Title = "Select an image"
        };

        if (dialog.ShowDialog() != true) return;

        var bitmapImage = new BitmapImage();
        bitmapImage.BeginInit();
        bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
        bitmapImage.UriSource = new Uri(dialog.FileName);
        bitmapImage.EndInit();
        bitmapImage.Freeze();

        InsertImageAtCaret(rtb, bitmapImage);
    }

    private static void InsertImageAtCaret(RichTextBox rtb, BitmapSource source)
    {
        var pngImage = EncodeToPngBitmapImage(source);
        var image = new Image
        {
            Source = pngImage,
            MaxWidth = 600,
            Stretch = Stretch.Uniform
        };

        var insertionPoint = rtb.CaretPosition.GetInsertionPosition(LogicalDirection.Forward);
        var container = new InlineUIContainer(image, insertionPoint);
        rtb.CaretPosition = container.ElementEnd;
    }

    private static BitmapImage EncodeToPngBitmapImage(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        ms.Position = 0;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private RichTextBox? FindRichTextBox(object sender)
    {
        if (sender is Button btn && btn.Tag is BlockViewModel block && _richTextBoxes.TryGetValue(block.Id, out var rtb))
            return rtb;
        return null;
    }

    private void OnBold(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;
        var selection = rtb.Selection;
        var current = selection.GetPropertyValue(TextElement.FontWeightProperty);
        selection.ApplyPropertyValue(TextElement.FontWeightProperty,
            current is FontWeight w && w == FontWeights.Bold ? FontWeights.Normal : FontWeights.Bold);
    }

    private void OnItalic(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;
        var selection = rtb.Selection;
        var current = selection.GetPropertyValue(TextElement.FontStyleProperty);
        selection.ApplyPropertyValue(TextElement.FontStyleProperty,
            current is FontStyle s && s == FontStyles.Italic ? FontStyles.Normal : FontStyles.Italic);
    }

    private void OnUnderline(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;
        var selection = rtb.Selection;
        var current = selection.GetPropertyValue(Inline.TextDecorationsProperty);
        selection.ApplyPropertyValue(Inline.TextDecorationsProperty,
            current == TextDecorations.Underline ? null : TextDecorations.Underline);
    }

    private void OnStrikethrough(object sender, RoutedEventArgs e)
    {
        if (FindRichTextBox(sender) is { } rtb)
            ToggleStrikethrough(rtb);
    }

    private void OnHighlight(object sender, RoutedEventArgs e)
    {
        if (FindRichTextBox(sender) is { } rtb)
            WithSearchPaused(rtb, () => ToggleHighlight(rtb));
    }

    // The find bar paints with the highlighter's property: its colours come off first, and go
    // back on over the new marks, which it then remembers as the ones to restore.
    private void WithSearchPaused(RichTextBox rtb, Action change)
    {
        if (rtb.Tag is not BlockViewModel block || !ClearHighlights(block.Id))
        {
            change();
            return;
        }

        change();
        if (_searchMatches.TryGetValue(block.Id, out var matches))
            _marksUnderMatches[block.Id] = matches.SelectMany(MarksUnder).ToList();
        ReapplyHighlights(block.Id);
    }

    private void OnInlineCode(object sender, RoutedEventArgs e)
    {
        if (FindRichTextBox(sender) is { } rtb)
            ToggleInlineCode(rtb);
    }

    internal static void ToggleStrikethrough(RichTextBox rtb) =>
        RichTextFormat.ToggleDecoration(rtb.Selection, TextDecorationLocation.Strikethrough);

    // On when the selection starts in unmarked text, off when it starts in marked text: a
    // highlighter mark can sit on a span as well as on its runs, so the runs' own value
    // alone would not tell.
    internal static void ToggleHighlight(RichTextBox rtb)
    {
        var selection = rtb.Selection;
        var marked = selection.Start.GetInsertionPosition(LogicalDirection.Forward).Parent is TextElement element
            && RichTextFormat.IsHighlighted(element);
        if (!marked)
        {
            selection.ApplyPropertyValue(TextElement.BackgroundProperty, RichTextFormat.Highlighter);
            return;
        }

        rtb.BeginChange();
        try
        {
            selection.ApplyPropertyValue(TextElement.BackgroundProperty, null);
            foreach (var span in SpansWithin(rtb.Document, selection))
                span.ClearValue(TextElement.BackgroundProperty);
        }
        finally
        {
            rtb.EndChange();
        }
    }

    // Spans whose text lies within the selection, whatever part of the tree they are in.
    private static IEnumerable<Span> SpansWithin(FlowDocument document, TextRange range) =>
        RichTextFormat.InlinesOf(document)
            .OfType<Span>()
            .Where(s => s.ContentStart.CompareTo(range.Start) >= 0 && s.ContentEnd.CompareTo(range.End) <= 0)
            .ToList();

    internal static void ToggleInlineCode(RichTextBox rtb)
    {
        var selection = rtb.Selection;
        var isCode = selection.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily family
            && family.Source.Equals(RichTextFormat.CodeFont.Source, StringComparison.OrdinalIgnoreCase);
        selection.ApplyPropertyValue(TextElement.FontFamilyProperty, isCode ? rtb.Document.FontFamily : RichTextFormat.CodeFont);
    }

    private void OnHeadingMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || FindRichTextBox(sender) is not { } rtb)
            return;

        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var (label, level) in new[] { ("Heading 1", 1), ("Heading 2", 2), ("Heading 3", 3), ("Normal text", 0) })
        {
            var item = new MenuItem { Header = label, InputGestureText = level == 0 ? "" : new string('#', level) + " + space" };
            item.Click += (_, _) =>
            {
                ApplyHeading(rtb, level);
                rtb.Focus();
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    // Every top-level paragraph the selection touches; list items keep their own look.
    internal static void ApplyHeading(RichTextBox rtb, int level)
    {
        var start = rtb.Selection.Start.Paragraph;
        var end = rtb.Selection.End.Paragraph;
        if (start is null || end is null)
            return;

        rtb.BeginChange();
        try
        {
            var inRange = false;
            foreach (var paragraph in rtb.Document.Blocks.OfType<Paragraph>().ToList())
            {
                inRange |= ReferenceEquals(paragraph, start);
                if (inRange)
                    RichTextFormat.SetHeading(paragraph, level);
                if (ReferenceEquals(paragraph, end))
                    break;
            }
        }
        finally
        {
            rtb.EndChange();
        }
    }

    private void OnRichTextPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not RichTextBox rtb)
            return;

        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            Action<RichTextBox>? toggle = e.Key switch
            {
                Key.X => ToggleStrikethrough,
                Key.H => box => WithSearchPaused(box, () => ToggleHighlight(box)),
                Key.C => ToggleInlineCode,
                _ => null
            };
            if (toggle is not null)
            {
                toggle(rtb);
                e.Handled = true;
            }
            return;
        }

        // Enter at the end of a heading: the new line is body text, as in any word processor
        // (WPF would copy the heading's size and weight onto it).
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None
            && rtb.CaretPosition.Paragraph is { } heading && RichTextFormat.HeadingLevel(heading) > 0
            && string.IsNullOrWhiteSpace(new TextRange(rtb.CaretPosition, heading.ContentEnd).Text))
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (rtb.CaretPosition.Paragraph is { } line && !ReferenceEquals(line, heading)
                    && new TextRange(line.ContentStart, line.ContentEnd).Text.Length == 0)
                    RichTextFormat.SetHeading(line, 0);
            }));
        }
    }
}
