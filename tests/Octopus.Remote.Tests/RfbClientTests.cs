using System.Buffers.Binary;
using System.IO.Compression;
using System.IO.Pipelines;
using System.Text;
using Octopus.Remote.Desktop;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class RfbClientTests
{
    [Fact]
    public async Task Handshake_Raw_CopyRect_Zrle_Resize_And_Clipboard_WorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();

        await using var client = new RfbClient(s2c.Reader.AsStream(), c2s.Writer.AsStream());
        var serverTask = RunFakeVncServerAsync(c2s.Reader.AsStream(), s2c.Writer.AsStream(), ct);

        string? clipboard = null;
        var frameCount = 0;
        var frameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ServerClipboardReceived += text => clipboard = text;
        client.FrameUpdated += () =>
        {
            if (Interlocked.Increment(ref frameCount) >= 3)
            {
                frameReady.TrySetResult();
            }
        };

        await client.ConnectAsync(ct);
        Assert.Equal("Octopus Cloud", client.DesktopName);

        await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(16, client.Framebuffer.Width);
        Assert.Equal(16, client.Framebuffer.Height);
        Assert.True(client.SupportsRemoteResize);

        var pixels = Array.Empty<byte>();
        Assert.True(client.Framebuffer.TryCopySnapshot(ref pixels, out var w, out var h, out _));
        Assert.Equal(16, w);
        Assert.Equal(16, h);

        // Pixel (0, 0) was written by Raw red (255, 10, 20)
        Assert.Equal(255, pixels[0]);
        Assert.Equal(10, pixels[1]);
        Assert.Equal(20, pixels[2]);
        Assert.Equal(255, pixels[3]);

        // Pixel (8, 0) was copied from (0, 0) via CopyRect
        var copyOffset = 8 * 4;
        Assert.Equal(255, pixels[copyOffset]);
        Assert.Equal(10, pixels[copyOffset + 1]);
        Assert.Equal(20, pixels[copyOffset + 2]);

        // Pixel (0, 8) was painted by ZRLE solid tile green (30, 200, 40)
        var zrleOffset = 8 * 16 * 4;
        Assert.Equal(30, pixels[zrleOffset]);
        Assert.Equal(200, pixels[zrleOffset + 1]);
        Assert.Equal(40, pixels[zrleOffset + 2]);

        var stats = client.GetStats();
        Assert.Equal(1, stats.RawRects);
        Assert.Equal(1, stats.CopyRects);
        Assert.Equal(1, stats.ZrleRects);
        Assert.True(stats.BytesReceived > 0);

        // Send pointer, key, clipboard, and desktop resize messages
        await client.SendPointerEventAsync(4, 5, 1, ct);
        await client.SendKeyEventAsync(RfbKeySyms.Return, down: true, ct);
        await client.SendTextAsync("A中", ct);
        await client.SendClientCutTextAsync("hello", ct);
        await client.RequestDesktopSizeAsync(1024, 768, ct);

        Assert.Equal("server-clip", clipboard);

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task Tight_AllSubencodings_ContinuousUpdates_Fence_And_RichCursor_WorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();

        var jpegDecoderCalls = 0;
        var options = new RfbClientOptions
        {
            JpegDecoder = (jpegBytes, expectedW, expectedH, writeRow) =>
            {
                Interlocked.Increment(ref jpegDecoderCalls);
                Assert.Equal([0xFF, 0xD8, 0xAA, 0xFF, 0xD9], jpegBytes);
                var row = new byte[expectedW * 4];
                for (var x = 0; x < expectedW; x++)
                {
                    row[x * 4] = 99;
                    row[(x * 4) + 1] = 88;
                    row[(x * 4) + 2] = 77;
                    row[(x * 4) + 3] = 255;
                }

                for (var y = 0; y < expectedH; y++)
                {
                    writeRow(y, row);
                }

                return true;
            },
            JpegQualityLevel = 7,
            CompressionLevel = 2,
            HideRemoteCursor = true,
        };

        await using var client = new RfbClient(s2c.Reader.AsStream(), c2s.Writer.AsStream(), options);
        var serverTask = RunTightContinuousVncServerAsync(c2s.Reader.AsStream(), s2c.Writer.AsStream(), ct);

        var frameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameUpdated += () => frameReady.TrySetResult();

        await client.ConnectAsync(ct);
        await frameReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var pixels = Array.Empty<byte>();
        Assert.True(client.Framebuffer.TryCopySnapshot(ref pixels, out var w, out var h, out _));
        Assert.Equal(32, w);
        Assert.Equal(16, h);

        // 1. Tight Fill at (0,0,8,4): RGB(12, 34, 56)
        AssertPixel(pixels, w, 0, 0, 12, 34, 56);
        AssertPixel(pixels, w, 7, 3, 12, 34, 56);

        // 2. Tight Copy (uncompressed <12B) at (8,0,2,1): (10,20,30), (40,50,60)
        AssertPixel(pixels, w, 8, 0, 10, 20, 30);
        AssertPixel(pixels, w, 9, 0, 40, 50, 60);

        // 3. Tight Copy (zlib-compressed) at (12,0,4,2): (100,110,120)
        AssertPixel(pixels, w, 12, 0, 100, 110, 120);
        AssertPixel(pixels, w, 15, 1, 100, 110, 120);

        // 4. Tight Palette 1-bit at (0,4,8,2): alternating c0=(1,2,3) and c1=(201,202,203)
        AssertPixel(pixels, w, 0, 4, 201, 202, 203); // bit 7 = 1 (0xAA = 1010_1010)
        AssertPixel(pixels, w, 1, 4, 1, 2, 3);       // bit 6 = 0
        AssertPixel(pixels, w, 2, 4, 201, 202, 203); // bit 5 = 1

        // 5. Tight Palette 8-bit (4 colors) at (8,4,4,4)
        AssertPixel(pixels, w, 8, 4, 11, 22, 33);
        AssertPixel(pixels, w, 9, 4, 44, 55, 66);
        AssertPixel(pixels, w, 10, 4, 77, 88, 99);
        AssertPixel(pixels, w, 11, 4, 111, 122, 133);

        // 6. Tight Gradient at (16,4,4,2): first row horizontal step +10 in R, second row constant
        AssertPixel(pixels, w, 16, 4, 10, 20, 30);
        AssertPixel(pixels, w, 17, 4, 20, 20, 30);
        AssertPixel(pixels, w, 18, 4, 30, 20, 30);
        AssertPixel(pixels, w, 16, 5, 10, 20, 30);
        AssertPixel(pixels, w, 17, 5, 20, 20, 30);

        // 7. Tight JPEG at (24,8,4,4): RGB(99, 88, 77)
        AssertPixel(pixels, w, 24, 8, 99, 88, 77);
        AssertPixel(pixels, w, 27, 11, 99, 88, 77);
        Assert.Equal(1, Volatile.Read(ref jpegDecoderCalls));

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var stats = client.GetStats();
        Assert.True(stats.ContinuousUpdatesActive);
        Assert.Equal(7, stats.TightRects);
        Assert.Equal(1, stats.JpegRects);
        Assert.Equal(1, stats.FenceResponses);
    }

    [Fact]
    public async Task ExtendedClipboard_Utf8_And_AdaptiveQuality_WorkEndToEnd()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();

        var simulatedRtt = TimeSpan.FromMilliseconds(200);
        var options = new RfbClientOptions
        {
            JpegDecoder = (_, _, _, _) => true,
            JpegQualityLevel = 6,
            CompressionLevel = 2,
            RttProvider = () => simulatedRtt,
            EnableAdaptiveQuality = true,
            EnableIdleLosslessRefinement = false,
        };

        await using var client = new RfbClient(s2c.Reader.AsStream(), c2s.Writer.AsStream(), options);
        var serverClipTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.ServerClipboardReceived += text => serverClipTcs.TrySetResult(text);

        var serverTask = RunExtendedClipAndAdaptiveServerAsync(c2s.Reader.AsStream(), s2c.Writer.AsStream(), ct);

        await client.ConnectAsync(ct);

        var received = await serverClipTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal("你好世界🚀", received);
        Assert.True(client.SupportsRichClipboard);

        // Client sends UTF-8 Chinese text back via ExtendedClipboard Provide.
        await client.SendClientCutTextAsync("云端剪贴板", ct);

        var stats = client.GetStats();
        Assert.True(stats.ExtendedClipboardActive);
        Assert.Equal(3, stats.ActiveJpegQuality);

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public void RfbKeySyms_MapsCommonKeysAndUnicode()
    {
        Assert.Equal(RfbKeySyms.Return, RfbKeySyms.FromKeyName("Enter"));
        Assert.Equal(RfbKeySyms.Escape, RfbKeySyms.FromKeyName("Escape"));
        Assert.Equal(RfbKeySyms.ControlL, RfbKeySyms.FromKeyName("ControlLeft"));
        Assert.Equal('a', RfbKeySyms.FromKeyName("KeyA"));
        Assert.Equal('5', RfbKeySyms.FromKeyName("Digit5"));
        Assert.Equal(0x0100_4E2Du, RfbKeySyms.FromRune(new Rune('中')));
    }

    [Fact]
    public void RfbFramebuffer_SubRowDirtyRect_SimdAlpha_AndOverlapCopyRectAreExact()
    {
        var fb = new RfbFramebuffer();
        fb.Resize(37, 100);
        fb.CommitFrame();

        var consumerVer = -1L;
        var consumerSizeVer = -1L;
        var copiedSpans = new List<(int Y, int XOff, int Len)>();

        // Initial sync copies full width (37*4 = 148 bytes) for all 100 rows.
        Assert.True(fb.TryCopyDirtyRect(
            ref consumerVer,
            ref consumerSizeVer,
            (_, _) => { },
            (y, xOff, span) => copiedSpans.Add((y, xOff, span.Length)),
            out var w,
            out var h));
        Assert.Equal(37, w);
        Assert.Equal(100, h);
        Assert.Equal(100, copiedSpans.Count);
        Assert.All(copiedSpans, s =>
        {
            Assert.Equal(0, s.XOff);
            Assert.Equal(37 * 4, s.Len);
        });

        // No-op when nothing changed.
        copiedSpans.Clear();
        Assert.False(fb.TryCopyDirtyRect(
            ref consumerVer,
            ref consumerSizeVer,
            (_, _) => { },
            (y, xOff, span) => copiedSpans.Add((y, xOff, span.Length)),
            out _,
            out _));
        Assert.Empty(copiedSpans);

        // Small 5x3 fill at x=10..14, y=40..42 only copies 3 rows and ONLY 20 bytes per row (xOff=40)!
        fb.FillRect(10, 40, 5, 3, 10, 20, 30);
        fb.CommitFrame();
        Assert.True(fb.TryCopyDirtyRect(
            ref consumerVer,
            ref consumerSizeVer,
            (_, _) => { },
            (y, xOff, span) => copiedSpans.Add((y, xOff, span.Length)),
            out _,
            out _));
        Assert.Equal([(40, 40, 20), (41, 40, 20), (42, 40, 20)], copiedSpans);

        // SIMD ForceOpaqueAlpha across non-multiple-of-8 width (37 pixels) sets alpha=0xFF on every pixel.
        var rawRow = new byte[37 * 4];
        for (var i = 0; i < 37; i++)
        {
            rawRow[i * 4] = (byte)(i * 3);
            rawRow[(i * 4) + 1] = (byte)(i * 5);
            rawRow[(i * 4) + 2] = (byte)(i * 7);
            rawRow[(i * 4) + 3] = 0x00;
        }

        fb.WriteRawRect(0, 10, 37, 1, rawRow);
        var snap = Array.Empty<byte>();
        Assert.True(fb.TryCopySnapshot(ref snap, out _, out _, out _));
        for (var i = 0; i < 37; i++)
        {
            var off = ((10 * 37) + i) * 4;
            Assert.Equal((byte)(i * 3), snap[off]);
            Assert.Equal((byte)(i * 5), snap[off + 1]);
            Assert.Equal((byte)(i * 7), snap[off + 2]);
            Assert.Equal(255, snap[off + 3]);
        }

        // Overlapping downward CopyRect (y=40..42 -> y=41..43) must not overwrite source rows before reading.
        fb.FillRect(0, 40, 2, 1, 111, 0, 0);
        fb.FillRect(0, 41, 2, 1, 222, 0, 0);
        fb.CopyRect(0, 41, 2, 2, 0, 40);
        Assert.True(fb.TryCopySnapshot(ref snap, out _, out _, out _));
        Assert.Equal(111, snap[41 * 37 * 4]);
        Assert.Equal(222, snap[42 * 37 * 4]);
    }

    private static void AssertPixel(byte[] pixels, int stridePixels, int x, int y, byte r, byte g, byte b)
    {
        var off = ((y * stridePixels) + x) * 4;
        Assert.Equal(r, pixels[off]);
        Assert.Equal(g, pixels[off + 1]);
        Assert.Equal(b, pixels[off + 2]);
        Assert.Equal(255, pixels[off + 3]);
    }

    private static async Task<int[]> ReadSetEncodingsAsync(Stream fromClient, CancellationToken ct)
    {
        var hdr = new byte[4];
        await fromClient.ReadExactlyAsync(hdr, ct);
        Assert.Equal(2, hdr[0]);
        var count = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(2, 2));
        var payload = new byte[count * 4];
        await fromClient.ReadExactlyAsync(payload, ct);
        var encodings = new int[count];
        for (var i = 0; i < count; i++)
        {
            encodings[i] = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(i * 4, 4));
        }

        return encodings;
    }

    private static async Task RunFakeVncServerAsync(Stream fromClient, Stream toClient, CancellationToken ct)
    {
        // 1. Banner
        await toClient.WriteAsync("RFB 003.008\n"u8.ToArray(), ct);
        var ver = new byte[12];
        await fromClient.ReadExactlyAsync(ver, ct);

        // 2. SecurityType None (1) + OK
        await toClient.WriteAsync(new byte[] { 1, 1 }, ct);
        var chosen = new byte[1];
        await fromClient.ReadExactlyAsync(chosen, ct);
        Assert.Equal(1, chosen[0]);
        await toClient.WriteAsync(new byte[4], ct); // SecurityResult = OK

        // 3. ClientInit
        var shared = new byte[1];
        await fromClient.ReadExactlyAsync(shared, ct);

        // 4. ServerInit (8x8 initially, name "Octopus Cloud")
        var nameBytes = Encoding.UTF8.GetBytes("Octopus Cloud");
        var init = new byte[24 + nameBytes.Length];
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(0, 2), 8);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2, 2), 8);
        BinaryPrimitives.WriteUInt32BigEndian(init.AsSpan(20, 4), (uint)nameBytes.Length);
        nameBytes.CopyTo(init.AsSpan(24));
        await toClient.WriteAsync(init, ct);

        // 5. Read SetPixelFormat (20 bytes) + SetEncodings (dynamic) + initial FBUpdateReq (10 bytes)
        await fromClient.ReadExactlyAsync(new byte[20], ct);
        var encodings = await ReadSetEncodingsAsync(fromClient, ct);
        Assert.Contains(16, encodings);   // ZRLE
        Assert.Contains(-313, encodings); // ContinuousUpdates
        Assert.Contains(-312, encodings); // Fence
        await fromClient.ReadExactlyAsync(new byte[10], ct);

        // Frame 1: ExtendedDesktopSize resize to 16x16
        var ext = new byte[4 + 12 + 4 + 16];
        ext[0] = 0; // FramebufferUpdate
        BinaryPrimitives.WriteUInt16BigEndian(ext.AsSpan(2, 2), 1); // 1 rect
        BinaryPrimitives.WriteUInt16BigEndian(ext.AsSpan(8, 2), 16); // w
        BinaryPrimitives.WriteUInt16BigEndian(ext.AsSpan(10, 2), 16); // h
        BinaryPrimitives.WriteInt32BigEndian(ext.AsSpan(12, 4), -308); // ExtendedDesktopSize
        ext[16] = 1; // 1 screen
        BinaryPrimitives.WriteUInt32BigEndian(ext.AsSpan(20, 4), 7); // screen id
        await toClient.WriteAsync(ext, ct);

        await fromClient.ReadExactlyAsync(new byte[10], ct); // next FBUpdateReq

        // Frame 2: Raw 4x4 red at (0,0) + CopyRect to (8,0) + ServerCutText
        var rawPixels = new byte[4 * 4 * 4];
        for (var i = 0; i < rawPixels.Length; i += 4)
        {
            rawPixels[i] = 255;
            rawPixels[i + 1] = 10;
            rawPixels[i + 2] = 20;
            rawPixels[i + 3] = 0;
        }

        using (var ms = new MemoryStream())
        {
            ms.Write([0, 0, 0, 2]); // FBUpdate, 2 rects
            // Rect 1: Raw (0,0,4,4)
            WriteRectHeader(ms, 0, 0, 4, 4, 0);
            ms.Write(rawPixels);
            // Rect 2: CopyRect (8,0,4,4) from (0,0)
            WriteRectHeader(ms, 8, 0, 4, 4, 1);
            ms.Write([0, 0, 0, 0]);
            await toClient.WriteAsync(ms.ToArray(), ct);
        }

        // Send ServerCutText "server-clip"
        var clipBytes = Encoding.UTF8.GetBytes("server-clip");
        var cut = new byte[8 + clipBytes.Length];
        cut[0] = 3;
        BinaryPrimitives.WriteUInt32BigEndian(cut.AsSpan(4, 4), (uint)clipBytes.Length);
        clipBytes.CopyTo(cut.AsSpan(8));
        await toClient.WriteAsync(cut, ct);

        await fromClient.ReadExactlyAsync(new byte[10], ct); // next FBUpdateReq

        // Frame 3: ZRLE solid green 8x8 tile at (0,8)
        byte[] zrlePayload;
        using (var zms = new MemoryStream())
        {
            using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zs.Write([1, 30, 200, 40]); // subencoding 1 (solid) + RGB
                zs.Flush();
            }

            zrlePayload = zms.ToArray();
        }

        using (var ms = new MemoryStream())
        {
            ms.Write([0, 0, 0, 1]);
            WriteRectHeader(ms, 0, 8, 8, 8, 16);
            var lenBuf = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(lenBuf, zrlePayload.Length);
            ms.Write(lenBuf);
            ms.Write(zrlePayload);
            await toClient.WriteAsync(ms.ToArray(), ct);
        }

        // Drain remaining client messages until EOF
        var sink = new byte[256];
        while (await fromClient.ReadAsync(sink, ct) > 0)
        {
        }
    }

    private static async Task RunTightContinuousVncServerAsync(Stream fromClient, Stream toClient, CancellationToken ct)
    {
        // Handshake
        await toClient.WriteAsync("RFB 003.008\n"u8.ToArray(), ct);
        await fromClient.ReadExactlyAsync(new byte[12], ct);
        await toClient.WriteAsync(new byte[] { 1, 1 }, ct);
        await fromClient.ReadExactlyAsync(new byte[1], ct);
        await toClient.WriteAsync(new byte[4], ct);
        await fromClient.ReadExactlyAsync(new byte[1], ct);

        // ServerInit: 32x16
        var init = new byte[24];
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(0, 2), 32);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2, 2), 16);
        await toClient.WriteAsync(init, ct);

        // SetPixelFormat + SetEncodings + initial FBUpdateReq
        await fromClient.ReadExactlyAsync(new byte[20], ct);
        var encodings = await ReadSetEncodingsAsync(fromClient, ct);
        Assert.Equal(7, encodings[0]);    // Tight preferred first when JpegDecoder is provided
        Assert.Contains(-25, encodings);  // JpegQualityLevel 7 (-32 + 7)
        Assert.Contains(-254, encodings); // CompressionLevel 2 (-256 + 2)
        Assert.Contains(-239, encodings); // RichCursor
        Assert.Contains(-313, encodings); // ContinuousUpdates
        Assert.Contains(-312, encodings); // Fence
        await fromClient.ReadExactlyAsync(new byte[10], ct);

        // 1. Signal ContinuousUpdates support with EndOfContinuousUpdates (150)
        await toClient.WriteAsync(new byte[] { 150 }, ct);
        var enableCu = new byte[10];
        await fromClient.ReadExactlyAsync(enableCu, ct);
        Assert.Equal(150, enableCu[0]);
        Assert.Equal(1, enableCu[1]);
        Assert.Equal(32, BinaryPrimitives.ReadUInt16BigEndian(enableCu.AsSpan(6, 2)));
        Assert.Equal(16, BinaryPrimitives.ReadUInt16BigEndian(enableCu.AsSpan(8, 2)));

        // 2. Send Fence request (248) with payload "ping"
        var fenceReq = new byte[9 + 4];
        fenceReq[0] = 248;
        BinaryPrimitives.WriteUInt32BigEndian(fenceReq.AsSpan(4, 4), 0x8000_0001u); // Request | BlockBefore
        fenceReq[8] = 4;
        "ping"u8.CopyTo(fenceReq.AsSpan(9));
        await toClient.WriteAsync(fenceReq, ct);

        var fenceReply = new byte[9 + 4];
        await fromClient.ReadExactlyAsync(fenceReply, ct);
        Assert.Equal(248, fenceReply[0]);
        Assert.Equal(0x0000_0001u, BinaryPrimitives.ReadUInt32BigEndian(fenceReply.AsSpan(4, 4)));
        Assert.Equal(4, fenceReply[8]);
        Assert.Equal("ping", Encoding.ASCII.GetString(fenceReply, 9, 4));

        // 3. Send FramebufferUpdate with 8 rects: RichCursor + 7 Tight subencodings
        using var ms = new MemoryStream();
        ms.Write([0, 0, 0, 8]); // 8 rects

        // Rect 1: RichCursor 4x4 (pixels = 4*4*4 = 64B, mask = 1*4 = 4B)
        WriteRectHeader(ms, 1, 1, 4, 4, -239);
        ms.Write(new byte[64 + 4]);

        // Rect 2: Tight Fill (0,0,8,4) -> RGB(12, 34, 56)
        WriteRectHeader(ms, 0, 0, 8, 4, 7);
        ms.Write([0x80, 12, 34, 56]);

        // Rect 3: Tight Basic CopyFilter uncompressed (<12B) at (8,0,2,1) -> 6 bytes
        WriteRectHeader(ms, 8, 0, 2, 1, 7);
        ms.Write([0x00, 10, 20, 30, 40, 50, 60]);

        // Rect 4: Tight Basic CopyFilter zlib-compressed (stream 0) at (12,0,4,2) -> 24 bytes
        var copyRgb = new byte[4 * 2 * 3];
        for (var i = 0; i < copyRgb.Length; i += 3)
        {
            copyRgb[i] = 100;
            copyRgb[i + 1] = 110;
            copyRgb[i + 2] = 120;
        }

        WriteRectHeader(ms, 12, 0, 4, 2, 7);
        ms.WriteByte(0x00); // Basic stream 0, no filter byte (CopyFilter)
        WriteCompactBytes(ms, ZlibCompress(copyRgb));

        // Rect 5: Tight Basic PaletteFilter 1-bit (2 colors, uncompressed 2 bytes) at (0,4,8,2)
        WriteRectHeader(ms, 0, 4, 8, 2, 7);
        ms.Write([0x40, 0x01, 0x01]); // Basic stream 0 + readFilterId, filterId=1 (Palette), paletteSize-1 = 1 (2 colors)
        ms.Write([1, 2, 3, 201, 202, 203]); // c0, c1
        ms.Write([0xAA, 0xAA]); // 2 rows of 1010_1010

        // Rect 6: Tight Basic PaletteFilter 8-bit (4 colors, zlib stream 1) at (8,4,4,4) -> 16 bytes
        var palIdx = new byte[16];
        for (var r = 0; r < 4; r++)
        {
            palIdx[(r * 4) + 0] = 0;
            palIdx[(r * 4) + 1] = 1;
            palIdx[(r * 4) + 2] = 2;
            palIdx[(r * 4) + 3] = 3;
        }

        WriteRectHeader(ms, 8, 4, 4, 4, 7);
        ms.Write([0x50, 0x01, 0x03]); // Basic stream 1 (0x10) + readFilterId (0x40), filterId=1, paletteSize-1=3 (4 colors)
        ms.Write([11, 22, 33, 44, 55, 66, 77, 88, 99, 111, 122, 133]);
        WriteCompactBytes(ms, ZlibCompress(palIdx));

        // Rect 7: Tight Basic GradientFilter (stream 2) at (16,4,4,2) -> 24 bytes
        // Row 0 target: (10,20,30), (20,20,30), (30,20,30), (40,20,30) -> diffs: (10,20,30), (10,0,0), (10,0,0), (10,0,0)
        // Row 1 target: same as row 0 -> est = left + above - aboveLeft = target, so all diffs = 0!
        var gradDiffs = new byte[4 * 2 * 3];
        gradDiffs[0] = 10;
        gradDiffs[1] = 20;
        gradDiffs[2] = 30;
        gradDiffs[3] = 10;
        gradDiffs[6] = 10;
        gradDiffs[9] = 10;
        WriteRectHeader(ms, 16, 4, 4, 2, 7);
        ms.Write([0x60, 0x02]); // Basic stream 2 (0x20) + readFilterId (0x40), filterId=2 (Gradient)
        WriteCompactBytes(ms, ZlibCompress(gradDiffs));

        // Rect 8: Tight JPEG (0x90) at (24,8,4,4)
        WriteRectHeader(ms, 24, 8, 4, 4, 7);
        ms.WriteByte(0x90);
        WriteCompactBytes(ms, [0xFF, 0xD8, 0xAA, 0xFF, 0xD9]);

        await toClient.WriteAsync(ms.ToArray(), ct);

        // Drain any trailing bytes until client closes.
        var sink = new byte[64];
        while (await fromClient.ReadAsync(sink, ct) > 0)
        {
        }
    }

    private static async Task RunExtendedClipAndAdaptiveServerAsync(Stream fromClient, Stream toClient, CancellationToken ct)
    {
        // Handshake
        await toClient.WriteAsync("RFB 003.008\n"u8.ToArray(), ct);
        await fromClient.ReadExactlyAsync(new byte[12], ct);
        await toClient.WriteAsync(new byte[] { 1, 1 }, ct);
        await fromClient.ReadExactlyAsync(new byte[1], ct);
        await toClient.WriteAsync(new byte[4], ct);
        await fromClient.ReadExactlyAsync(new byte[1], ct);

        var init = new byte[24];
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(0, 2), 16);
        BinaryPrimitives.WriteUInt16BigEndian(init.AsSpan(2, 2), 16);
        await toClient.WriteAsync(init, ct);

        // SetPixelFormat + SetEncodings + initial FBUpdateReq
        await fromClient.ReadExactlyAsync(new byte[20], ct);
        var initialEncodings = await ReadSetEncodingsAsync(fromClient, ct);
        Assert.Contains(-1063131698, initialEncodings); // ExtendedClipboard
        await fromClient.ReadExactlyAsync(new byte[10], ct);

        // 1. Send ServerCutText ExtendedClipboard Caps (UTF-8 supported)
        var serverCaps = new byte[8 + 8];
        serverCaps[0] = 3; // ServerCutText
        BinaryPrimitives.WriteInt32BigEndian(serverCaps.AsSpan(4, 4), -8);
        BinaryPrimitives.WriteUInt32BigEndian(serverCaps.AsSpan(8, 4), (1u << 24) | (1u << 25) | (1u << 27) | (1u << 28) | 1u);
        BinaryPrimitives.WriteUInt32BigEndian(serverCaps.AsSpan(12, 4), 1024 * 1024);
        await toClient.WriteAsync(serverCaps, ct);

        // Expect client ExtendedClipboard Caps reply
        var clientCaps = new byte[16];
        await fromClient.ReadExactlyAsync(clientCaps, ct);
        Assert.Equal(6, clientCaps[0]);
        Assert.Equal(-8, BinaryPrimitives.ReadInt32BigEndian(clientCaps.AsSpan(4, 4)));

        // 2. Send a Tight Fill frame -> triggers AdaptiveQuality (RTT=200ms -> JpegQuality=3, Compression=4)
        using (var ms = new MemoryStream())
        {
            ms.Write([0, 0, 0, 1]);
            WriteRectHeader(ms, 0, 0, 16, 16, 7);
            ms.Write([0x80, 10, 20, 30]);
            await toClient.WriteAsync(ms.ToArray(), ct);
        }

        // Expect adapted SetEncodings with JpegQuality=3 (-29) and Compression=4 (-252)
        var adaptedEncodings = await ReadSetEncodingsAsync(fromClient, ct);
        Assert.Contains(-29, adaptedEncodings);
        Assert.Contains(-252, adaptedEncodings);
        await fromClient.ReadExactlyAsync(new byte[10], ct); // next FBUpdateReq

        // 3. Send ExtendedClipboard Notify -> expect Request -> send Provide with UTF-8 "你好世界🚀"
        var notify = new byte[12];
        notify[0] = 3;
        BinaryPrimitives.WriteInt32BigEndian(notify.AsSpan(4, 4), -4);
        BinaryPrimitives.WriteUInt32BigEndian(notify.AsSpan(8, 4), (1u << 27) | 1u); // Notify | UTF-8
        await toClient.WriteAsync(notify, ct);

        var req = new byte[12];
        await fromClient.ReadExactlyAsync(req, ct);
        Assert.Equal(6, req[0]);
        Assert.Equal(-4, BinaryPrimitives.ReadInt32BigEndian(req.AsSpan(4, 4)));
        Assert.Equal((1u << 25) | 1u, BinaryPrimitives.ReadUInt32BigEndian(req.AsSpan(8, 4)));

        var utf8 = Encoding.UTF8.GetBytes("你好世界🚀");
        var rawProvide = new byte[4 + utf8.Length + 1];
        BinaryPrimitives.WriteUInt32BigEndian(rawProvide.AsSpan(0, 4), (uint)(utf8.Length + 1));
        utf8.CopyTo(rawProvide.AsSpan(4));
        var compressed = ZlibCompress(rawProvide);
        var provide = new byte[8 + 4 + compressed.Length];
        provide[0] = 3;
        BinaryPrimitives.WriteInt32BigEndian(provide.AsSpan(4, 4), -(4 + compressed.Length));
        BinaryPrimitives.WriteUInt32BigEndian(provide.AsSpan(8, 4), (1u << 28) | 1u); // Provide | UTF-8
        compressed.CopyTo(provide.AsSpan(12));
        await toClient.WriteAsync(provide, ct);

        // 4. Read client ExtendedClipboard Provide ("云端剪贴板")
        var clientHdr = new byte[8];
        await fromClient.ReadExactlyAsync(clientHdr, ct);
        Assert.Equal(6, clientHdr[0]);
        var negLen = BinaryPrimitives.ReadInt32BigEndian(clientHdr.AsSpan(4, 4));
        Assert.True(negLen < -4);
        var extBody = new byte[-negLen];
        await fromClient.ReadExactlyAsync(extBody, ct);
        Assert.Equal((1u << 28) | 1u, BinaryPrimitives.ReadUInt32BigEndian(extBody.AsSpan(0, 4)));

        using var zms = new MemoryStream(extBody, 4, extBody.Length - 4);
        using var zs = new ZLibStream(zms, CompressionMode.Decompress);
        using var outMs = new MemoryStream();
        await zs.CopyToAsync(outMs, ct);
        var decodedBuf = outMs.ToArray();
        var strLen = (int)BinaryPrimitives.ReadUInt32BigEndian(decodedBuf.AsSpan(0, 4));
        var decodedStr = Encoding.UTF8.GetString(decodedBuf, 4, strLen - 1);
        Assert.Equal("云端剪贴板", decodedStr);

        var sink = new byte[64];
        while (await fromClient.ReadAsync(sink, ct) > 0)
        {
        }
    }

    private static byte[] ZlibCompress(byte[] raw)
    {
        using var zms = new MemoryStream();
        using (var zs = new ZLibStream(zms, CompressionLevel.Fastest, leaveOpen: true))
        {
            zs.Write(raw);
            zs.Flush();
        }

        return zms.ToArray();
    }

    private static void WriteCompactBytes(Stream s, byte[] data)
    {
        var len = data.Length;
        if (len < 0x80)
        {
            s.WriteByte((byte)len);
        }
        else if (len < 0x4000)
        {
            s.WriteByte((byte)((len & 0x7F) | 0x80));
            s.WriteByte((byte)((len >> 7) & 0x7F));
        }
        else
        {
            s.WriteByte((byte)((len & 0x7F) | 0x80));
            s.WriteByte((byte)(((len >> 7) & 0x7F) | 0x80));
            s.WriteByte((byte)((len >> 14) & 0xFF));
        }

        s.Write(data);
    }

    private static void WriteRectHeader(Stream s, int x, int y, int w, int h, int encoding)
    {
        var hdr = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(0, 2), (ushort)x);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(2, 2), (ushort)y);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(4, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(hdr.AsSpan(6, 2), (ushort)h);
        BinaryPrimitives.WriteInt32BigEndian(hdr.AsSpan(8, 4), encoding);
        s.Write(hdr);
    }
}
