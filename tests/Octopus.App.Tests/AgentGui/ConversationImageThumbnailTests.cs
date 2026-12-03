using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Octopus.Acp.Protocol;
using Octopus.App.AgentGui;
using Octopus.App.Files.Images;
using Octopus.App.Tests.Files;
using Xunit;

namespace Octopus.App.Tests.AgentGui;

/// <summary>Conversation images stay thumbnails in the timeline; the full picture is decoded only for the viewer.</summary>
public sealed class ConversationImageThumbnailTests
{
    [AvaloniaFact]
    public void Thumbnail_decode_fits_the_longest_side_and_never_enlarges()
    {
        using var wide = ImageDecoders.DecodeThumbnail(TestImages.Png(2000, 1000), 640);
        Assert.Equal(new PixelSize(640, 320), wide!.PixelSize);

        using var tall = ImageDecoders.DecodeThumbnail(TestImages.Jpeg(900, 1800), 640);
        Assert.Equal(new PixelSize(320, 640), tall!.PixelSize);

        using var small = ImageDecoders.DecodeThumbnail(TestImages.Png(120, 80), 640);
        Assert.Equal(new PixelSize(120, 80), small!.PixelSize);

        Assert.Null(ImageDecoders.DecodeThumbnail([1, 2, 3, 4], 640));
        Assert.Null(ImageDecoders.DecodeThumbnail([], 640));
    }

    [AvaloniaFact]
    public async Task Timeline_keeps_a_thumbnail_and_the_viewer_gets_the_full_picture()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-thumb-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "portrait.png");
            File.WriteAllBytes(path, TestImages.Png(1000, 2000));
            using var card = new ImageGenerationItemViewModel("img-portrait", isReplay: true);
            card.ApplyDirectImage(new AcpImageContent { FilePath = path, MimeType = "image/png" });
            await WaitAsync(() => card.Source is not null);

            var thumbnail = Assert.IsType<Bitmap>(card.Source);
            Assert.Equal(ImageGenerationItemViewModel.ThumbnailMaxSidePx, thumbnail.PixelSize.Height);
            Assert.Equal(ImageGenerationItemViewModel.ThumbnailMaxSidePx / 2, thumbnail.PixelSize.Width);
            // A portrait picture is held to the thumbnail box's height, not its width.
            Assert.Equal(Math.Round(ImageGenerationItemViewModel.ThumbnailMaxHeightDip * 0.5), card.DisplayWidth);
            Assert.True(card.CanViewOriginal);
            Assert.NotNull(card.ViewOriginalTip);

            var original = await card.LoadOriginalAsync();
            Assert.NotNull(original);
            var full = Assert.IsType<Bitmap>(original!.Image);
            Assert.Equal(new PixelSize(1000, 2000), full.PixelSize);
            original.Dispose();
            // The thumbnail is untouched by the viewer's decode going away.
            Assert.Same(thumbnail, card.Source);
            Assert.Equal(ImageGenerationItemViewModel.ThumbnailMaxSidePx, thumbnail.PixelSize.Height);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task Inline_base64_image_can_still_open_full_size_after_being_spilled()
    {
        // Big enough to take the background path, which spills the bytes to a temp file and drops the Base64 string.
        var bytes = TestImages.Png(1600, 1200);
        Assert.True(Convert.ToBase64String(bytes).Length > 96 * 1024);
        using var card = new ImageGenerationItemViewModel("img-b64-" + Guid.NewGuid().ToString("N"), isReplay: true);
        card.ApplyDirectImage(new AcpImageContent { Base64Data = Convert.ToBase64String(bytes), MimeType = "image/png" });
        await WaitAsync(() => card.Source is not null);

        Assert.Equal(new PixelSize(640, 480), Assert.IsType<Bitmap>(card.Source).PixelSize);
        Assert.Equal(ImageGenerationItemViewModel.ThumbnailMaxWidthDip, card.DisplayWidth);

        using var original = await card.LoadOriginalAsync();
        Assert.Equal(new PixelSize(1600, 1200), Assert.IsType<Bitmap>(original!.Image).PixelSize);
    }

    [AvaloniaFact]
    public void Nothing_to_view_before_an_image_arrives_or_after_dispose()
    {
        var card = new ImageGenerationItemViewModel("img-empty");
        Assert.False(card.CanViewOriginal);
        Assert.Null(card.ViewOriginalTip);

        card.ApplyDirectImage(new AcpImageContent { Base64Data = Convert.ToBase64String(TestImages.Png(40, 40)), MimeType = "image/png" });
        Assert.True(card.CanViewOriginal);

        card.Dispose();
        Assert.False(card.CanViewOriginal);
    }

    [AvaloniaFact]
    public void Markdown_images_in_the_timeline_use_the_thumbnail_box()
    {
        var view = new AgentTimelineView();
        Assert.Equal(new Size(ImageGenerationItemViewModel.ThumbnailMaxWidthDip, ImageGenerationItemViewModel.ThumbnailMaxHeightDip),
            StreamMark.Avalonia.Extensions.MarkdownServices.GetImageMaxSize(view));
    }

    private static async Task WaitAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            await Task.Delay(15);
        }
        Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Condition did not become true within {timeoutMs} ms.");
    }
}
