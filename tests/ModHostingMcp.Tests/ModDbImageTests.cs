using ModHostingMcp.Adapters.ModDb;
using Xunit;

namespace ModHostingMcp.Tests;

public sealed class ModDbImageTests
{
    [Fact]
    public void Read_Png() => Assert.Equal(new ModDbImage.Info("png", 1900, 300), ModDbImage.Read(TestImages.Png(1900, 300)));

    [Fact]
    public void Read_JpegWithMetadataBeforeTheFrame() =>
        Assert.Equal(new ModDbImage.Info("jpg", 1920, 1080), ModDbImage.Read(TestImages.Jpeg(1920, 1080)));

    [Fact]
    public void Read_Gif() => Assert.Equal(new ModDbImage.Info("gif", 64, 64), ModDbImage.Read(TestImages.Gif(64, 64)));

    [Fact]
    public void Read_WebP_IsNamedAndNotAccepted()
    {
        var info = ModDbImage.Read(TestImages.WebP());
        Assert.Equal("webp", info.Format);
        Assert.False(info.Accepted);
    }

    [Theory]
    [InlineData(new byte[] { 0x42, 0x4D, 0, 0 }, "bmp")]
    [InlineData(new byte[] { 0x49, 0x49, 0x2A, 0x00 }, "tiff")]
    [InlineData(new byte[] { 0, 0, 0, 0x1C, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66 }, "avif")]
    [InlineData(new byte[] { 0, 0, 0, 0x18, 0x66, 0x74, 0x79, 0x70, 0x68, 0x65, 0x69, 0x63 }, "heic")]
    [InlineData(new byte[] { 0x50, 0x4B, 3, 4 }, null)]
    [InlineData(new byte[0], null)]
    public void Detect_OtherFormats(byte[] head, string? format)
    {
        Assert.Equal(format, ModDbImage.Detect(head));
        Assert.False(ModDbImage.Read(head).Accepted);
    }

    [Fact]
    public void Read_TruncatedPng_HasNoSize()
    {
        var info = ModDbImage.Read(TestImages.Png(10, 10)[..12]);
        Assert.Equal("png", info.Format);
        Assert.False(info.HasSize);
    }

    [Fact]
    public void Read_JpegWithoutFrameHeader_HasNoSize()
    {
        var info = ModDbImage.Read([0xFF, 0xD8, 0xFF, 0xD9]);
        Assert.Equal("jpg", info.Format);
        Assert.False(info.HasSize);
    }

    [Theory]
    [InlineData("webp", "a WebP image")]
    [InlineData("avif", "an AVIF image")]
    [InlineData("bmp", "a BMP image")]
    public void Describe_NamesTheFormat(string format, string text) => Assert.Equal(text, ModDbImage.Describe(format));
}
