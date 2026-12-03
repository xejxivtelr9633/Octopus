using Octopus.Mobile.Workspace;
using Xunit;

namespace Octopus.Mobile.Tests;

/// <summary>Tool-returned images (product photos, payment QR codes) on the phone: Markdown form and QR detection.</summary>
public sealed class ConversationImageSegmentTests
{
    [Theory]
    [InlineData("微信支付二维码", "https://pay.example/a.png", true)]
    [InlineData("Pay QR", "https://pay.example/a.png", true)]
    [InlineData("生椰拿铁", "https://cdn.example/qr/LK1.png", true)]
    [InlineData("生椰拿铁", "https://cdn.example/coconut.png", false)]
    public void Qr_codes_are_recognised_from_alt_text_or_url(string alt, string uri, bool expected)
    {
        var seg = new ConversationImageSegment("i") { AltText = alt, Uri = uri };

        Assert.True(seg.HasUri);
        Assert.Equal(expected, seg.IsQrCode);
    }

    [Fact]
    public void Uri_becomes_a_markdown_image_with_unsafe_characters_escaped()
    {
        var seg = new ConversationImageSegment("i")
        {
            AltText = "a [b]\nc",
            Uri = "https://cdn.example/p (1).png?x=1",
        };

        Assert.Equal("![a (b) c](https://cdn.example/p%20(1%29.png?x=1)", seg.UriMarkdown);
    }

    [Fact]
    public void Segment_without_uri_keeps_the_file_chip()
    {
        var seg = new ConversationImageSegment("i") { FilePath = "out.png" };

        Assert.False(seg.HasUri);
        Assert.True(seg.HasNoUri);
        Assert.Equal("", seg.UriMarkdown);
        Assert.Equal("out.png", seg.DisplayLabel);
    }

    [Fact]
    public void Url_image_shows_as_a_thumbnail()
    {
        var seg = new ConversationImageSegment("i") { AltText = "cup", Uri = "https://cdn.example/cup.png" };

        Assert.True(seg.HasThumbnail);
        Assert.Equal(seg.UriMarkdown, seg.ThumbnailMarkdown);
    }

    [Fact]
    public void Saved_picture_shows_as_a_thumbnail_once_generation_is_done()
    {
        var seg = new ConversationImageSegment("i") { Prompt = "a [red] fox", FilePath = "/Users/me/gen images/fox<1>.png", Status = "generating" };
        Assert.False(seg.HasThumbnail);
        Assert.Equal("", seg.ThumbnailMarkdown);

        seg.Status = "done";

        Assert.True(seg.HasThumbnail);
        Assert.Equal("![a (red) fox](</Users/me/gen images/fox%3C1%3E.png>)", seg.ThumbnailMarkdown);
        // The file chip stays alongside the thumbnail.
        Assert.True(seg.HasNoUri);
    }

    [Theory]
    [InlineData("out.txt", "done", null)]
    [InlineData("out.png", "error", null)]
    [InlineData("out.png", "done", "boom")]
    public void No_thumbnail_for_non_pictures_or_failures(string path, string status, string? error)
    {
        var seg = new ConversationImageSegment("i") { FilePath = path, Status = status, ErrorMessage = error };

        Assert.False(seg.HasThumbnail);
        Assert.Equal("", seg.ThumbnailMarkdown);
    }
}
