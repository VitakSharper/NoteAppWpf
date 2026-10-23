using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NoteApp.Services;

namespace NoteApp.Tests.Services;

// The clipboard shapes real programs write, built in memory: the real clipboard is the user's.
public class ClipboardImagesTests
{
    private const int Width = 4, Height = 3;

    [Fact]
    public void A_screenshot_pastes_its_png_transparency_and_all()
    {
        var png = Png(Pixels(Colors.Red, alpha: 255, transparentFirstPixel: true));
        var data = Data(("PNG", new MemoryStream(png)), (DataFormats.Dib, new MemoryStream(Dib32(Colors.Blue, alpha: 0))));

        var image = Assert.Single(ClipboardImages.From(data));

        Assert.Equal((Colors.Red, (byte)255), Pixel(image, 1, 1));
        Assert.Equal(0, Pixel(image, 0, 0).Alpha);
    }

    // What came back fully transparent through Clipboard.GetImage.
    [Fact]
    public void A_32_bit_dib_whose_fourth_byte_is_zero_pastes_opaque() =>
        AllOpaque(Colors.Red, Assert.Single(ClipboardImages.From(Data((DataFormats.Dib, new MemoryStream(Dib32(Colors.Red, alpha: 0)))))));

    [Fact]
    public void A_24_bit_dib_pastes_opaque() =>
        AllOpaque(Colors.Red, Assert.Single(ClipboardImages.From(Data((DataFormats.Dib, new MemoryStream(Dib24(Colors.Red)))))));

    // The pixels come after the three colour masks: the file header has to point there, not further.
    [Fact]
    public void A_dib_with_colour_masks_finds_its_pixels_after_them() =>
        AllOpaque(Colors.Red, Assert.Single(ClipboardImages.From(Data((DataFormats.Dib, new MemoryStream(Dib32(Colors.Red, alpha: 0, bitFields: true)))))));

    [Fact]
    public void An_unreadable_png_falls_back_to_the_dib()
    {
        var data = Data(("PNG", new MemoryStream([1, 2, 3])), (DataFormats.Dib, new MemoryStream(Dib24(Colors.Blue))));

        Assert.Equal((Colors.Blue, (byte)255), Pixel(Assert.Single(ClipboardImages.From(data)), 0, 0));
    }

    [Fact]
    public void Image_files_copied_in_explorer_paste_in_order_and_other_files_are_left_out()
    {
        var folder = Directory.CreateTempSubdirectory("noteapp-paste-");
        try
        {
            var red = Path.Combine(folder.FullName, "red.png");
            var blue = Path.Combine(folder.FullName, "blue.PNG");
            var text = Path.Combine(folder.FullName, "notes.txt");
            File.WriteAllBytes(red, Png(Pixels(Colors.Red, alpha: 255)));
            File.WriteAllBytes(blue, Png(Pixels(Colors.Blue, alpha: 255)));
            File.WriteAllText(text, "not an image");

            var images = ClipboardImages.From(Data((DataFormats.FileDrop, new[] { red, text, blue })));

            Assert.Equal([Colors.Red, Colors.Blue], images.Select(i => Pixel(i, 0, 0).Color));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void A_bitmap_with_no_visible_pixel_is_shown_opaque() =>
        AllOpaque(Colors.Red, Assert.Single(ClipboardImages.From(Data((DataFormats.Bitmap, Pixels(Colors.Red, alpha: 0))))));

    [Fact]
    public void Text_or_non_image_files_paste_no_image()
    {
        Assert.Empty(ClipboardImages.From(Data((DataFormats.UnicodeText, "hello"))));
        Assert.Empty(ClipboardImages.From(Data((DataFormats.FileDrop, new[] { @"C:\nowhere\report.pdf" }))));
    }

    [Theory]
    [InlineData(10)]
    [InlineData(-1)]
    public void A_header_this_cannot_read_gives_no_bmp(int headerSize)
    {
        var dib = Dib24(Colors.Red);
        BitConverter.TryWriteBytes(dib.AsSpan(0), headerSize);

        Assert.Null(ClipboardImages.BmpFromDib(dib));
    }

    private static DataObject Data(params (string Format, object Value)[] entries)
    {
        var data = new DataObject();
        foreach (var (format, value) in entries)
            data.SetData(format, value);
        return data;
    }

    private static void AllOpaque(Color color, BitmapSource image)
    {
        Assert.Equal((Width, Height), (image.PixelWidth, image.PixelHeight));
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
                Assert.Equal((color, (byte)255), Pixel(image, x, y));
        }
    }

    private static (Color Color, byte Alpha) Pixel(BitmapSource image, int x, int y)
    {
        var bgra = new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var px = new byte[4];
        bgra.CopyPixels(new Int32Rect(x, y, 1, 1), px, 4, 0);
        return (Color.FromRgb(px[2], px[1], px[0]), px[3]);
    }

    private static BitmapSource Pixels(Color color, byte alpha, bool transparentFirstPixel = false)
    {
        var pixels = new byte[Width * Height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = color.B;
            pixels[i + 1] = color.G;
            pixels[i + 2] = color.R;
            pixels[i + 3] = alpha;
        }
        if (transparentFirstPixel)
            pixels[3] = 0;

        return BitmapSource.Create(Width, Height, 96, 96, PixelFormats.Bgra32, null, pixels, Width * 4);
    }

    private static byte[] Png(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }

    // BITMAPINFOHEADER, then the colour masks for BI_BITFIELDS, then bottom-up pixels.
    private static byte[] Dib32(Color color, byte alpha, bool bitFields = false)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteInfoHeader(writer, bitCount: 32, compression: bitFields ? 3 : 0, imageSize: Width * Height * 4);
        if (bitFields)
        {
            writer.Write(0x00FF0000);
            writer.Write(0x0000FF00);
            writer.Write(0x000000FF);
        }
        for (var i = 0; i < Width * Height; i++)
        {
            writer.Write(color.B);
            writer.Write(color.G);
            writer.Write(color.R);
            writer.Write(alpha);
        }
        return stream.ToArray();
    }

    private static byte[] Dib24(Color color)
    {
        var stride = (Width * 3 + 3) & ~3;
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        WriteInfoHeader(writer, bitCount: 24, compression: 0, imageSize: stride * Height);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                writer.Write(color.B);
                writer.Write(color.G);
                writer.Write(color.R);
            }
            for (var padding = Width * 3; padding < stride; padding++)
                writer.Write((byte)0);
        }
        return stream.ToArray();
    }

    private static void WriteInfoHeader(BinaryWriter writer, short bitCount, int compression, int imageSize)
    {
        writer.Write(40);
        writer.Write(Width);
        writer.Write(Height);
        writer.Write((short)1);
        writer.Write(bitCount);
        writer.Write(compression);
        writer.Write(imageSize);
        writer.Write(3780);
        writer.Write(3780);
        writer.Write(0);
        writer.Write(0);
    }
}
