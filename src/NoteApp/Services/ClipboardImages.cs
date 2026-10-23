using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace NoteApp.Services;

// The images a paste carries, read the way the programs that copy them write them. WPF's own
// Clipboard.GetImage goes through the GDI bitmap Windows synthesizes and reads its fourth byte
// as alpha: a screenshot or a browser's "Copy image" (a 32-bit DIB whose fourth byte is zero)
// and any 24-bit DIB came back fully transparent — pasted, but invisible — and a clipboard
// holding only a PNG or a copied image file pasted nothing. So: the PNG those programs also
// write, then the DIB decoded as a BMP (whose decoder ignores that byte), then image files
// copied in Explorer, and WPF's bitmap last. An image with no visible pixel at all is shown
// opaque: it is a producer that left the alpha at zero, never a picture of nothing.
public static class ClipboardImages
{
    private static readonly string[] PngFormats = ["PNG", "image/png"];

    // The image files the editor's own "Insert image" offers, and TIFF.
    internal static readonly IReadOnlySet<string> ImageExtensions =
        new HashSet<string>([".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".tif", ".tiff"], StringComparer.OrdinalIgnoreCase);

    // Empty when the data holds no image this can read: the paste then goes on as usual.
    public static IReadOnlyList<BitmapSource> From(IDataObject data)
    {
        if ((FromPng(data) ?? FromDib(data)) is { } image)
            return [Visible(image)];

        var files = FromFiles(data);
        if (files.Count > 0)
            return files;

        return Get(data, DataFormats.Bitmap) is BitmapSource bitmap ? [Visible(bitmap)] : [];
    }

    private static BitmapSource? FromPng(IDataObject data) =>
        PngFormats.Select(format => Bytes(Get(data, format))).OfType<byte[]>().Select(Decode).FirstOrDefault(image => image is not null);

    private static BitmapSource? FromDib(IDataObject data) =>
        Bytes(Get(data, DataFormats.Dib)) is { } dib && BmpFromDib(dib) is { } bmp ? Decode(bmp) : null;

    private static List<BitmapSource> FromFiles(IDataObject data) =>
        Get(data, DataFormats.FileDrop) is string[] paths
            ? paths.Where(path => ImageExtensions.Contains(Path.GetExtension(path))).Select(FromFile).OfType<BitmapSource>().Select(Visible).ToList()
            : [];

    private static BitmapSource? FromFile(string path)
    {
        try
        {
            return Decode(File.ReadAllBytes(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    // A program that copied with delayed rendering may be gone, or the format unreadable: no data then.
    private static object? Get(IDataObject data, string format)
    {
        try
        {
            return data.GetDataPresent(format) ? data.GetData(format) : null;
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException or OutOfMemoryException)
        {
            return null;
        }
    }

    private static byte[]? Bytes(object? data) => data switch
    {
        MemoryStream memory => memory.ToArray(),
        Stream stream => ReadAll(stream),
        byte[] bytes => bytes,
        _ => null
    };

    private static byte[] ReadAll(Stream stream)
    {
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    private static BitmapSource? Decode(byte[] bytes)
    {
        try
        {
            using var stream = new MemoryStream(bytes);
            return BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
        }
        catch (Exception ex) when (ex is NotSupportedException or FormatException or IOException or ArgumentException or ExternalException or InvalidOperationException)
        {
            return null;
        }
    }

    private const int FileHeaderSize = 14;
    private const int InfoHeaderSize = 40;
    private const int BiBitFields = 3;
    private const int BiAlphaBitFields = 6;

    // CF_DIB is a BMP file without its 14-byte file header: put one in front, pointing at the
    // pixels, which come after the header, the colour masks of a BITMAPINFOHEADER that has
    // them, and the palette. Null when the header is not one this reads.
    internal static byte[]? BmpFromDib(byte[] dib)
    {
        if (dib.Length < InfoHeaderSize)
            return null;

        var headerSize = BitConverter.ToInt32(dib, 0);
        var bitCount = BitConverter.ToInt16(dib, 14);
        var compression = BitConverter.ToInt32(dib, 16);
        var colorsUsed = BitConverter.ToInt32(dib, 32);
        if (headerSize < InfoHeaderSize || headerSize > dib.Length || colorsUsed is < 0 or > 256)
            return null;

        var masks = headerSize != InfoHeaderSize ? 0 : compression switch
        {
            BiBitFields => 12,
            BiAlphaBitFields => 16,
            _ => 0
        };
        var palette = (colorsUsed != 0 ? colorsUsed : bitCount <= 8 ? 1 << bitCount : 0) * 4;

        var bmp = new byte[FileHeaderSize + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2), bmp.Length);
        BitConverter.TryWriteBytes(bmp.AsSpan(10), FileHeaderSize + headerSize + masks + palette);
        dib.CopyTo(bmp, FileHeaderSize);
        return bmp;
    }

    // Row by row, so an opaque image is settled by its first row.
    internal static BitmapSource Visible(BitmapSource image)
    {
        var bgra = image.Format == PixelFormats.Bgra32 ? image : new FormatConvertedBitmap(image, PixelFormats.Bgra32, null, 0);
        var row = new byte[bgra.PixelWidth * 4];
        for (var y = 0; y < bgra.PixelHeight; y++)
        {
            bgra.CopyPixels(new Int32Rect(0, y, bgra.PixelWidth, 1), row, row.Length, 0);
            for (var alpha = 3; alpha < row.Length; alpha += 4)
            {
                if (row[alpha] != 0)
                    return image;
            }
        }

        return new FormatConvertedBitmap(image, PixelFormats.Bgr32, null, 0);
    }
}
