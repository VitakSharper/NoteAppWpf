using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NoteApp.Services;
using NoteApp.Views;
using static NoteApp.UiTests.Notes;

namespace NoteApp.UiTests;

// Pasting images into a text block, through the editor — from an in-memory DataObject,
// since the real clipboard is the user's: where they land, what is stored, how it undoes.
public class ImagePasteUiTests
{
    // The shape Clipboard.GetImage used to hand over for a screenshot: every alpha byte zero.
    [Fact]
    public void A_screenshot_pasted_at_the_caret_shows_and_is_stored_with_the_block() => Wpf.Run(() =>
    {
        using var editor = new OpenEditor(With(Text("before")));
        var box = editor.RichText();
        box.Focus();
        box.CaretPosition = box.Document.ContentEnd;

        Assert.True(NoteEditorView.PasteImages(box, ClipboardImages.From(new DataObject(DataFormats.Bitmap, Solid(Colors.Red, alpha: 0)))));
        Wpf.Pump();

        var image = Assert.Single(Images(box.Document));
        Assert.Equal((Colors.Red, (byte)255), Center((BitmapSource)image.Source));
        Assert.True(editor.ViewModel.IsDirty);

        EditorLinkUiTests.SyncAll(editor.View);
        Assert.Single(Images(Load(editor.ViewModel.Blocks[0].RichTextContent)));
    });

    [Fact]
    public void Images_pasted_over_a_selection_replace_it_and_go_away_in_one_undo() => Wpf.Run(() =>
    {
        using var editor = new OpenEditor(With(Text("keep", "replace")));
        var box = editor.RichText();
        box.Focus();
        var second = (Paragraph)box.Document.Blocks.LastBlock;
        box.Selection.Select(second.ContentStart, second.ContentEnd);

        NoteEditorView.PasteImages(box, [Solid(Colors.Red, alpha: 255), Solid(Colors.Blue, alpha: 255)]);
        Wpf.Pump();

        Assert.Equal([Colors.Red, Colors.Blue], Images(box.Document).Select(i => Center((BitmapSource)i.Source).Color));
        Assert.DoesNotContain("replace", new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text);

        box.Undo();
        Wpf.Pump();

        Assert.Empty(Images(box.Document));
        Assert.Equal(["keep", "replace"], box.Document.Blocks.Select(TextOf));
    });

    [Fact]
    public void A_clipboard_without_an_image_leaves_the_paste_to_the_text_box() => Wpf.Run(() =>
    {
        using var editor = new OpenEditor(With(Text("before")));
        var box = editor.RichText();

        Assert.False(NoteEditorView.PasteImages(box, ClipboardImages.From(new DataObject(DataFormats.UnicodeText, "plain"))));
        Assert.False(editor.ViewModel.IsDirty);
    });

    private static List<Image> Images(FlowDocument document) =>
        Inlines(document.Blocks).OfType<InlineUIContainer>().Select(c => c.Child).OfType<Image>().ToList();

    private static BitmapSource Solid(Color color, byte alpha)
    {
        const int size = 8;
        var pixels = new byte[size * size * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = alpha;
        }
        return BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, pixels, size * 4);
    }

    private static (Color Color, byte Alpha) Center(BitmapSource image)
    {
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var px = new byte[4];
        bgra.CopyPixels(new Int32Rect(bgra.PixelWidth / 2, bgra.PixelHeight / 2, 1, 1), px, 4, 0);
        return (Color.FromRgb(px[2], px[1], px[0]), px[3]);
    }
}
