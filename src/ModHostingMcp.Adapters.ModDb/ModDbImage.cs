using System.Buffers.Binary;

namespace ModHostingMcp.Adapters.ModDb;

/// <summary>
/// Reads an image file's real format from its first bytes, and its width and height from its header, without
/// decoding it. ModDB accepts gif, jpg and png only and checks the content, not the name: a WebP file named
/// .png passes a check by extension and is then refused by ModDB as "not a valid image".
/// </summary>
public static class ModDbImage
{
    /// <param name="Format">gif, jpg or png when ModDB takes it; otherwise the name of what was found (webp, bmp...) or null when unknown.</param>
    /// <param name="Width">Pixel width, or 0 when the header could not be read.</param>
    public sealed record Info(string? Format, int Width, int Height)
    {
        public bool Accepted => Format is "gif" or "jpg" or "png";
        public bool HasSize => Width > 0 && Height > 0;
        public string MediaType => Format switch
        {
            "png" => "image/png",
            "jpg" => "image/jpeg",
            "gif" => "image/gif",
            _ => "application/octet-stream"
        };
    }

    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static ReadOnlySpan<byte> IcoSignature => [0x00, 0x00, 0x01, 0x00];
    private static ReadOnlySpan<byte> JxlCodestream => [0xFF, 0x0A];
    private static ReadOnlySpan<byte> JxlContainer => [0x00, 0x00, 0x00, 0x0C, 0x4A, 0x58, 0x4C, 0x20];

    /// <summary>More than any image ModDB takes (8 MB); enough to reach a JPEG frame header behind large metadata.</summary>
    private const int MaxBytesRead = 16 * 1024 * 1024;

    public static Info Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var buffer = new byte[(int)Math.Min(stream.Length, MaxBytesRead)];
        stream.ReadExactly(buffer);
        return Read(buffer);
    }

    /// <summary>The format named by the first bytes of the file, or null when unknown or unreadable.</summary>
    public static string? DetectFile(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> head = stackalloc byte[16];
            var n = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            return Detect(head[..n]);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>How a refusal names what the file really is.</summary>
    public static string Describe(string? format) => format switch
    {
        null => "not a gif, jpg or png image (its first bytes match no image format ModDB takes)",
        "webp" => "a WebP image",
        "jxl" => "a JPEG XL image",
        _ => $"a{(format[0] is 'a' or 'i' ? "n" : string.Empty)} {format.ToUpperInvariant()} image"
    };

    public static Info Read(ReadOnlySpan<byte> b)
    {
        var format = Detect(b);
        var (w, h) = format switch
        {
            "png" => PngSize(b),
            "gif" => GifSize(b),
            "jpg" => JpegSize(b),
            _ => (0, 0)
        };
        return new Info(format, w, h);
    }

    /// <summary>The format named by the file's signature, or null when it matches none known here.</summary>
    public static string? Detect(ReadOnlySpan<byte> b)
    {
        if (b.StartsWith(PngSignature)) return "png";
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "jpg";
        if (b.StartsWith("GIF87a"u8) || b.StartsWith("GIF89a"u8)) return "gif";
        if (b.Length >= 12 && b.StartsWith("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8)) return "webp";
        if (b.StartsWith("BM"u8)) return "bmp";
        if (b.StartsWith("II*\0"u8) || b.StartsWith("MM\0*"u8)) return "tiff";
        if (b.StartsWith(IcoSignature)) return "ico";
        if (b.Length >= 12 && b[4..8].SequenceEqual("ftyp"u8))
        {
            var brand = b[8..12];
            if (brand.SequenceEqual("avif"u8) || brand.SequenceEqual("avis"u8)) return "avif";
            if (brand.SequenceEqual("heic"u8) || brand.SequenceEqual("heix"u8) || brand.SequenceEqual("mif1"u8)) return "heic";
        }

        if (b.StartsWith(JxlCodestream) || b.StartsWith(JxlContainer)) return "jxl";
        return null;
    }

    private static (int, int) PngSize(ReadOnlySpan<byte> b)
    {
        // Signature, then the IHDR chunk: length (4), "IHDR" (4), width (4), height (4), big-endian.
        if (b.Length < 24 || !b[12..16].SequenceEqual("IHDR"u8)) return (0, 0);
        return (ToInt(BinaryPrimitives.ReadUInt32BigEndian(b[16..])), ToInt(BinaryPrimitives.ReadUInt32BigEndian(b[20..])));
    }

    private static (int, int) GifSize(ReadOnlySpan<byte> b) =>
        b.Length < 10 ? (0, 0) : (BinaryPrimitives.ReadUInt16LittleEndian(b[6..]), BinaryPrimitives.ReadUInt16LittleEndian(b[8..]));

    /// <summary>Walks the JPEG segments to the first start-of-frame; EXIF and ICC data can put it far into the file.</summary>
    private static (int, int) JpegSize(ReadOnlySpan<byte> b)
    {
        var i = 2;
        while (i + 3 < b.Length)
        {
            if (b[i] != 0xFF) return (0, 0);
            var marker = b[i + 1];
            if (marker == 0xFF)
            {
                i++; // fill byte
                continue;
            }

            if (marker is 0x01 or (>= 0xD0 and <= 0xD7))
            {
                i += 2; // markers without a length
                continue;
            }

            if (marker is 0xD9 or 0xDA) return (0, 0); // end of image or start of scan before any frame header

            var length = BinaryPrimitives.ReadUInt16BigEndian(b[(i + 2)..]);
            if (length < 2) return (0, 0);
            if (marker is >= 0xC0 and <= 0xCF and not 0xC4 and not 0xC8 and not 0xCC)
            {
                // SOFn: length (2), precision (1), height (2), width (2).
                if (i + 9 > b.Length) return (0, 0);
                return (BinaryPrimitives.ReadUInt16BigEndian(b[(i + 7)..]), BinaryPrimitives.ReadUInt16BigEndian(b[(i + 5)..]));
            }

            i += 2 + length;
        }

        return (0, 0);
    }

    private static int ToInt(uint value) => value > int.MaxValue ? 0 : (int)value;
}
