using System.IO.Compression;
using System.Text;
using Octopus.Terminal.Avalonia.InlineImages;
using Xunit;

namespace Octopus.Terminal.Tests;

/// <summary>Regression tests for Issue #69 (Kitty graphics & iTerm2 OSC 1337 inline terminal images, chunking, zlib, delete, LRU cap) and Issue #119 (encoded-format memory accounting).</summary>
public sealed class TerminalInlineImageTests
{
    // Valid 1x1 red PNG
    private static readonly byte[] OneByOnePng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    // Minimal JPEG: SOI + JFIF APP0 + SOF0 carrying the dimensions (the reader stops at SOF).
    private static byte[] MakeJpeg(int width, int height, int totalLength = 0)
    {
        var jpeg = new byte[Math.Max(totalLength, 40)];
        jpeg[0] = 0xFF; jpeg[1] = 0xD8;                            // SOI
        jpeg[2] = 0xFF; jpeg[3] = 0xE0; jpeg[4] = 0x00; jpeg[5] = 0x10; // APP0, 16 bytes
        jpeg[6] = (byte)'J'; jpeg[7] = (byte)'F'; jpeg[8] = (byte)'I'; jpeg[9] = (byte)'F';
        jpeg[20] = 0xFF; jpeg[21] = 0xC0;                          // SOF0
        jpeg[22] = 0x00; jpeg[23] = 0x11;                          // segment length 17
        jpeg[24] = 0x08;                                           // precision
        jpeg[25] = (byte)(height >> 8); jpeg[26] = (byte)height;
        jpeg[27] = (byte)(width >> 8); jpeg[28] = (byte)width;
        jpeg[29] = 0x03;                                           // components
        return jpeg;
    }

    private static byte[] MakeWebpVp8Lossy(int w, int h)
    {
        var b = new byte[30];
        CopyAscii(b, 0, "RIFF"); CopyAscii(b, 8, "WEBP"); CopyAscii(b, 12, "VP8 ");
        b[16] = 10;                                                // chunk payload length
        b[23] = 0x9D; b[24] = 0x01; b[25] = 0x2A;                  // start code
        b[26] = (byte)w; b[27] = (byte)((w >> 8) & 0x3F);
        b[28] = (byte)h; b[29] = (byte)((h >> 8) & 0x3F);
        return b;
    }

    private static byte[] MakeWebpVp8Lossless(int w, int h)
    {
        var b = new byte[25];
        CopyAscii(b, 0, "RIFF"); CopyAscii(b, 8, "WEBP"); CopyAscii(b, 12, "VP8L");
        b[16] = 5;
        b[20] = 0x2F;                                              // lossless signature
        var bits = (w - 1) | ((h - 1) << 14);
        b[21] = (byte)bits; b[22] = (byte)(bits >> 8); b[23] = (byte)(bits >> 16); b[24] = (byte)(bits >> 24);
        return b;
    }

    private static byte[] MakeWebpVp8Extended(int w, int h)
    {
        var b = new byte[30];
        CopyAscii(b, 0, "RIFF"); CopyAscii(b, 8, "WEBP"); CopyAscii(b, 12, "VP8X");
        b[16] = 10;
        var cw = w - 1;
        var ch = h - 1;
        b[24] = (byte)cw; b[25] = (byte)(cw >> 8); b[26] = (byte)(cw >> 16);
        b[27] = (byte)ch; b[28] = (byte)(ch >> 8); b[29] = (byte)(ch >> 16);
        return b;
    }

    private static byte[] MakeBmp(int w, int h, bool topDown = false)
    {
        var b = new byte[54];
        b[0] = (byte)'B'; b[1] = (byte)'M';
        b[10] = 54;                                                // pixel data offset
        b[14] = 40;                                                // BITMAPINFOHEADER
        WriteLe32(b, 18, w);
        WriteLe32(b, 22, topDown ? -h : h);
        return b;
    }

    private static void CopyAscii(byte[] dst, int offset, string text)
    {
        for (var i = 0; i < text.Length; i++) dst[offset + i] = (byte)text[i];
    }

    private static void WriteLe32(byte[] dst, int offset, int value)
    {
        dst[offset] = (byte)value;
        dst[offset + 1] = (byte)(value >> 8);
        dst[offset + 2] = (byte)(value >> 16);
        dst[offset + 3] = (byte)(value >> 24);
    }

    private static TerminalInlineImageData SnapshotImage(TerminalInlineImageStore store, uint imageId)
    {
        store.AddPlacement(imageId, 0, 0, 0, 1, 1, 1, false, TerminalImageDimension.Auto, TerminalImageDimension.Auto);
        var item = Assert.Single(store.SnapshotForLayer(belowText: false), i => i.Image.ImageId == imageId);
        return item.Image;
    }

    [Fact]
    public void Issue69_KittyGraphics_SupportsQueryPngDirectChunkedZlibAndDelete()
    {
        var store = new TerminalInlineImageStore();
        var replies = new List<string>();
        var cursor = (Row: 5L, Col: 2);
        var parser = new TerminalInlineImageParser(
            store,
            () => cursor,
            bytes => replies.Add(Encoding.ASCII.GetString(bytes)));

        // 1) Capability query responds OK.
        parser.Feed("\x1b_Gi=31,s=1,v=1,a=q,t=d,f=24;AAAA\x1b\\"u8);
        Assert.Contains("\x1b_Gi=31;OK\x1b\\", replies);
        Assert.Equal(0, store.ImageCount);

        // 2) Direct PNG transmit+display (a=T, f=100) split across arbitrary byte chunks.
        var b64 = Convert.ToBase64String(OneByOnePng);
        var half = b64.Length / 2;
        var seq1 = Encoding.ASCII.GetBytes($"\x1b_Ga=T,f=100,i=42,c=10,r=4,z=-1,m=1;{b64[..half]}\x1b\\");
        var seq2 = Encoding.ASCII.GetBytes($"\x1b_Gm=0;{b64[half..]}\x1b\\");
        parser.Feed(seq1.AsSpan(0, 12));
        parser.Feed(seq1.AsSpan(12));
        Assert.Equal(0, store.PlacementCount);
        parser.Feed(seq2);

        Assert.Equal(1, store.ImageCount);
        Assert.Equal(1, store.PlacementCount);
        var below = store.SnapshotForLayer(belowText: true);
        var item = Assert.Single(below);
        Assert.Equal(42u, item.Placement.ImageId);
        Assert.Equal(5L, item.Placement.AnchorRow);
        Assert.Equal(2, item.Placement.AnchorCol);
        Assert.Equal(10, item.Placement.Cols);
        Assert.Equal(4, item.Placement.Rows);
        Assert.Equal(1, item.Image.PixelWidth);
        Assert.Equal(1, item.Image.PixelHeight);

        // 3) Zlib-compressed RGBA32 image (f=32, o=z).
        byte[] rgba = [255, 0, 0, 255, 0, 255, 0, 255];
        using var ms = new MemoryStream();
        using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(rgba, 0, rgba.Length);
        }
        var zSeq = Encoding.ASCII.GetBytes($"\x1b_Ga=T,f=32,o=z,s=2,v=1,i=43;{Convert.ToBase64String(ms.ToArray())}\x1b\\");
        parser.Feed(zSeq);
        Assert.Equal(2, store.ImageCount);
        Assert.Single(store.SnapshotForLayer(belowText: false));

        // 4) Delete by image id (a=d, d=I frees image + placement).
        parser.Feed("\x1b_Ga=d,d=I,i=42\x1b\\"u8);
        Assert.Equal(1, store.ImageCount);
        Assert.Empty(store.SnapshotForLayer(belowText: true));
    }

    [Fact]
    public void Issue69_ITerm2Osc1337_ParsesInlineImageWithDimensionsAndBelOrStTerminator()
    {
        var store = new TerminalInlineImageStore();
        var parser = new TerminalInlineImageParser(store, () => (12L, 0));

        var b64 = Convert.ToBase64String(OneByOnePng);
        var osc = Encoding.ASCII.GetBytes($"\x1b]1337;File=inline=1;width=20;height=10px;preserveAspectRatio=1:{b64}\x07");
        parser.Feed(osc);

        Assert.Equal(1, store.ImageCount);
        var placed = Assert.Single(store.SnapshotForLayer(belowText: false));
        Assert.Equal(12L, placed.Placement.AnchorRow);
        Assert.Equal(20, placed.Placement.Cols);
        Assert.Equal(TerminalImageDimensionUnit.Pixels, placed.Placement.HeightSpec.Unit);
        Assert.Equal(10, placed.Placement.HeightSpec.Value);
        Assert.True(placed.Placement.PreserveAspectRatio);
    }

    [Fact]
    public void Issue69_Store_EnforcesSingleImageLimitAndLruMemoryEviction()
    {
        var store = new TerminalInlineImageStore
        {
            MaxMemoryBytes = 1L * 1024 * 1024,      // 1 MB total
            MaxSingleImageBytes = 512L * 1024,      // 512 KB per image
        };

        // Oversized single image (> 512 KB) is rejected safely.
        var tooBig = new byte[600 * 1024];
        Assert.Equal(0u, store.StoreKittyImage(1, 32, 400, 400, false, tooBig));
        Assert.Equal(0, store.ImageCount);

        // Three 400 KB images exceed 1 MB budget -> oldest is evicted via LRU.
        var imgBytes = new byte[400 * 1024]; // 256x400 RGBA = 409,600 bytes
        var id1 = store.StoreKittyImage(10, 32, 256, 400, false, imgBytes);
        var id2 = store.StoreKittyImage(11, 32, 256, 400, false, imgBytes);
        Assert.Equal(2, store.ImageCount);
        Assert.True(store.TotalMemoryBytes <= store.MaxMemoryBytes);

        var id3 = store.StoreKittyImage(12, 32, 256, 400, false, imgBytes);
        Assert.NotEqual(0u, id1);
        Assert.NotEqual(0u, id2);
        Assert.NotEqual(0u, id3);
        Assert.Equal(2, store.ImageCount);
        Assert.True(store.TotalMemoryBytes <= store.MaxMemoryBytes);
    }

    [Fact]
    public void Issue119_Jpeg_SofDimensionsReadAndOversizedDecodedBitmapRejected()
    {
        var store = new TerminalInlineImageStore();

        // A ~515 KB JPEG declaring 2000x2000 decodes to 16 MB and must be rejected by the
        // 8 MB single-image cap (previously estimated as encoded*4 ~= 2 MB and admitted).
        Assert.Equal(0u, store.StoreEncodedImage(MakeJpeg(2000, 2000, totalLength: 514_692)));
        Assert.Equal(0, store.ImageCount);

        // A small JPEG is admitted with its real SOF dimensions.
        var jpeg = MakeJpeg(320, 200);
        var id = store.StoreEncodedImage(jpeg);
        Assert.NotEqual(0u, id);
        var img = SnapshotImage(store, id);
        Assert.Equal(320, img.PixelWidth);
        Assert.Equal(200, img.PixelHeight);
        Assert.Equal(320L * 200 * 4, img.EstimatedMemoryBytes);
    }

    [Fact]
    public void Issue119_WebpLossyLosslessExtendedAndBmpDimensionsRead()
    {
        var store = new TerminalInlineImageStore();

        var vp8 = SnapshotImage(store, store.StoreEncodedImage(MakeWebpVp8Lossy(640, 480)));
        Assert.Equal(640, vp8.PixelWidth);
        Assert.Equal(480, vp8.PixelHeight);

        var vp8l = SnapshotImage(store, store.StoreEncodedImage(MakeWebpVp8Lossless(300, 200)));
        Assert.Equal(300, vp8l.PixelWidth);
        Assert.Equal(200, vp8l.PixelHeight);

        var vp8x = SnapshotImage(store, store.StoreEncodedImage(MakeWebpVp8Extended(1024, 768)));
        Assert.Equal(1024, vp8x.PixelWidth);
        Assert.Equal(768, vp8x.PixelHeight);

        var bmp = SnapshotImage(store, store.StoreEncodedImage(MakeBmp(160, 120)));
        Assert.Equal(160, bmp.PixelWidth);
        Assert.Equal(120, bmp.PixelHeight);

        var topDown = SnapshotImage(store, store.StoreEncodedImage(MakeBmp(80, 60, topDown: true)));
        Assert.Equal(80, topDown.PixelWidth);
        Assert.Equal(60, topDown.PixelHeight);
    }

    [Fact]
    public void Issue119_UnknownFormat_UsesConservativeEstimate()
    {
        var store = new TerminalInlineImageStore();

        // Unparseable payload is admitted at encoded*16 so a small but highly compressed
        // image cannot hide a large decoded bitmap.
        var id = store.StoreEncodedImage(new byte[300 * 1024]);
        Assert.NotEqual(0u, id);
        Assert.Equal(300L * 1024 * 16, store.TotalMemoryBytes);

        // 600 KB unknown bytes estimate to 9.6 MB -> over the 8 MB single-image cap.
        Assert.Equal(0u, store.StoreEncodedImage(new byte[600 * 1024]));
        Assert.Equal(1, store.ImageCount);
    }

    [Fact]
    public void Issue119_SingleImageCannotExceedTotalBudget()
    {
        var store = new TerminalInlineImageStore
        {
            MaxMemoryBytes = 2L * 1024 * 1024,
            MaxSingleImageBytes = 8L * 1024 * 1024,
        };

        // 1000x1000 decodes to 4 MB which can never fit the 2 MB total budget -> rejected.
        Assert.Equal(0u, store.StoreEncodedImage(MakeJpeg(1000, 1000)));
        Assert.Equal(0, store.ImageCount);
    }

    [Fact]
    public void Issue119_ReportDecodedSize_ReconcilesAccountingAndEvictsOverBudget()
    {
        var store = new TerminalInlineImageStore
        {
            MaxMemoryBytes = 4L * 1024 * 1024,
            MaxSingleImageBytes = 8L * 1024 * 1024,
        };

        var idA = store.StoreEncodedImage(new byte[100 * 1024]); // admitted at x16 = 1.6 MB
        var idB = store.StoreEncodedImage(new byte[100 * 1024]);
        Assert.Equal(2, store.ImageCount);
        Assert.Equal(2L * 100 * 1024 * 16, store.TotalMemoryBytes);

        var imgA = SnapshotImage(store, idA);
        var imgB = SnapshotImage(store, idB);

        // B reports a real 900x900 decode (3.24 MB): the store now accounts the true bitmap
        // size, the 4 MB budget is exceeded, and the oldest image (A) is evicted.
        Assert.True(store.ReportDecodedImageSize(imgB, 900, 900));
        Assert.Equal(1, store.ImageCount);
        Assert.Equal(900L * 900 * 4, store.TotalMemoryBytes);
        Assert.Equal(900, imgB.PixelWidth);
        Assert.Equal(900, imgB.PixelHeight);
        Assert.False(store.ReportDecodedImageSize(imgA, 100, 100));
    }

    [Fact]
    public void Issue119_ReportDecodedSize_DropsImageOverSingleImageCap()
    {
        var store = new TerminalInlineImageStore();
        var id = store.StoreEncodedImage(new byte[100 * 1024]); // admitted at 1.6 MB estimate
        var img = SnapshotImage(store, id);
        Assert.Equal(1, store.PlacementCount);

        // The decoder produces a 2000x2000 bitmap (16 MB): over the cap, the image and its
        // placement are dropped instead of silently holding the oversized bitmap.
        Assert.False(store.ReportDecodedImageSize(img, 2000, 2000));
        Assert.Equal(0, store.ImageCount);
        Assert.Equal(0, store.PlacementCount);
        Assert.Equal(0, store.TotalMemoryBytes);
    }
}
