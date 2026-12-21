using System.Buffers.Binary;

namespace ModHostingMcp.Tests;

/// <summary>
/// The smallest files whose headers read as real images: enough for the format and size checks, which read
/// headers only and never decode pixels.
/// </summary>
internal static class TestImages
{
    public static byte[] Png(int width, int height)
    {
        var b = new byte[33];
        new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(8), 13);
        "IHDR"u8.CopyTo(b.AsSpan(12));
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(16), (uint)width);
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(20), (uint)height);
        b[24] = 8; // bit depth
        b[25] = 2; // truecolor
        return b;
    }

    /// <summary>A JPEG with an EXIF segment before the frame header, as camera and editor exports have.</summary>
    public static byte[] Jpeg(int width, int height)
    {
        var bytes = new List<byte> { 0xFF, 0xD8 };
        var exif = new byte[300];
        "Exif\0\0"u8.CopyTo(exif);
        bytes.AddRange([0xFF, 0xE1, (byte)((exif.Length + 2) >> 8), (byte)((exif.Length + 2) & 0xFF)]);
        bytes.AddRange(exif);
        bytes.AddRange([0xFF, 0xC0, 0x00, 0x11, 0x08, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, 0x03]);
        bytes.AddRange(new byte[9]);
        bytes.AddRange([0xFF, 0xD9]);
        return [.. bytes];
    }

    public static byte[] Gif(int width, int height)
    {
        var b = new byte[14];
        "GIF89a"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(6), (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(8), (ushort)height);
        b[13] = 0x3B;
        return b;
    }

    /// <summary>A lossy WebP file header, like the screenshots that ModDB refused under .png and .jpg names.</summary>
    public static byte[] WebP()
    {
        var b = new byte[30];
        "RIFF"u8.CopyTo(b);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(4), (uint)(b.Length - 8));
        "WEBPVP8 "u8.CopyTo(b.AsSpan(8));
        return b;
    }

    /// <summary>An image whose content matches its extension: png, gif, or jpg for anything else.</summary>
    public static byte[] ForName(string name, int width = 1280, int height = 720) =>
        Path.GetExtension(name).ToLowerInvariant() switch
        {
            ".png" => Png(width, height),
            ".gif" => Gif(width, height),
            _ => Jpeg(width, height)
        };

    public static string Write(string dir, string name, byte[] bytes)
    {
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }
}
