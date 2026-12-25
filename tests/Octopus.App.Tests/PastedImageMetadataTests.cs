using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using Octopus.App.AgentGui;
using Xunit;

namespace Octopus.App.Tests;

public sealed class PastedImageMetadataTests
{
    // Synthetic 1 x 1 PNG with a valid tEXt ancillary chunk (Description).
    private static byte[] Png() => Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAALXRFWHREZXNjcmlwdGlvbgBzeW50aGV0aWMgbWV0YWRhdGEgcmV0ZW50aW9uIHRlc3R8rCa/AAAADUlEQVR4nGP4z8DwHwAFAAH/iZk9HQAAAABJRU5ErkJggg==");

    [Theory]
    [InlineData("image/png")]
    [InlineData("public.png")]
    public async Task Original_png_with_metadata_is_kept_byte_for_byte(string format)
    {
        var png = Png();
        var clipboard = new ImageClipboard(format, png, fallback: false);
        using var image = await AwPastedImages.ReadAsync(clipboard);
        Assert.NotNull(image);
        Assert.Equal(png, image.GetPngBytes());
        Assert.Null(image.Bitmap);
        Assert.Equal(0, clipboard.FallbackReads);
    }

    [Fact]
    public async Task Malformed_png_falls_back_to_existing_bitmap_encoding()
    {
        var png = Png();
        var malformed = png[..^1];
        var clipboard = new ImageClipboard("image/png", malformed, fallback: true);
        using var image = await AwPastedImages.ReadAsync(clipboard);
        Assert.NotNull(image);
        Assert.Null(image.Png);
        Assert.Equal(1, clipboard.FallbackReads);
        var fallback = image.GetPngBytes();
        Assert.True(AwPastedImages.IsSupportedPng(fallback));
        Assert.False(fallback.AsSpan().SequenceEqual(png));
    }

    [Fact]
    public async Task No_supported_png_or_bitmap_returns_no_attachment()
    {
        var clipboard = new ImageClipboard("image/png", [1, 2, 3], fallback: false);
        Assert.Null(await AwPastedImages.ReadAsync(clipboard));
        Assert.Equal(1, clipboard.FallbackReads);
    }

    [Fact]
    public void Truncated_trailing_or_crc_corrupt_png_is_not_preserved()
    {
        var png = Png();
        Assert.True(AwPastedImages.IsSupportedPng(png));
        Assert.False(AwPastedImages.IsSupportedPng(png[..^1]));
        Assert.False(AwPastedImages.IsSupportedPng([.. png, 1]));
        png[50] ^= 1; // corrupt ancillary bytes without updating their CRC
        Assert.False(AwPastedImages.IsSupportedPng(png));
    }

    private sealed class ImageClipboard(string format, byte[] data, bool fallback) : Clipboard
    {
        public int FallbackReads { get; private set; }

        public override Task<string?> GetTextAsync() => Task.FromResult<string?>(null);

        public override Task<bool> SetTextAsync(string text) => Task.FromResult(false);

        public override Task<byte[]?> GetDataAsync(string requestedFormat) =>
            Task.FromResult<byte[]?>(requestedFormat == format ? data : null);

        public override Task<Bitmap?> GetImageAsync()
        {
            FallbackReads++;
            return Task.FromResult<Bitmap?>(fallback ? PngCodec.Decode(Png()) : null);
        }
    }
}
