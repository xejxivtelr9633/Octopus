using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Text;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class OdpProtocolTests
{
    private const OdpCapabilities AllServerCaps =
        OdpCapabilities.TileCache
        | OdpCapabilities.ZlibTile
        | OdpCapabilities.JpegTile
        | OdpCapabilities.H264Stream
        | OdpCapabilities.FrameAck
        | OdpCapabilities.RichClipboard
        | OdpCapabilities.Audio
        | OdpCapabilities.DynamicResize;

    [Fact]
    public void XxHash64_IsDeterministic_AndSensitiveToInputAndSeed()
    {
        // Standard xxHash64 empty-input vector with seed 0.
        Assert.Equal(0xEF46_DB37_51D8_E999UL, XxHash64.Compute([]));
        Assert.NotEqual(XxHash64.Compute([]), XxHash64.Compute([], seed: 1));

        // Verify all tail lengths (<4, 4..7, 8..31, >=32, full 64x64 RGBA tile).
        int[] lengths = [1, 3, 4, 7, 8, 15, 31, 32, 33, 64, 127, 64 * 64 * 4];
        foreach (var len in lengths)
        {
            var data = new byte[len];
            for (var i = 0; i < len; i++)
            {
                data[i] = (byte)((i * 31) + 7);
            }

            var h1 = XxHash64.Compute(data);
            var h2 = XxHash64.Compute(data);
            Assert.Equal(h1, h2);

            // Flip a single bit in the last byte and verify avalanche.
            data[^1] ^= 0x01;
            var hFlipped = XxHash64.Compute(data);
            Assert.NotEqual(h1, hFlipped);

            // Different seed produces a different hash.
            Assert.NotEqual(hFlipped, XxHash64.Compute(data, seed: 0x1234_5678_9ABC_DEF0UL));
        }
    }

    [Fact]
    public void OdpTileCache_HitMissEvictionAndCollisionSafety()
    {
        Assert.Equal(OdpTileCache.MinCapacity, new OdpTileCache(1).Capacity);
        Assert.Equal(OdpTileCache.MaxCapacity, new OdpTileCache(999_999).Capacity);
        Assert.Equal(OdpTileCache.DefaultCapacity, new OdpTileCache().Capacity);

        var encoderCache = new OdpTileCache(64);
        var tileA = CreatePatternTile(8, 8, seed: 1);

        // First lookup misses and assigns slot 0.
        Assert.False(encoderCache.TryLookupOrInsert(tileA, 8, 8, out var slotA));
        Assert.Equal(0, slotA);
        Assert.Equal(1, encoderCache.Misses);
        Assert.Equal(0, encoderCache.Hits);

        // Exact same content + dimensions hits slot 0.
        Assert.True(encoderCache.TryLookupOrInsert(tileA, 8, 8, out var slotAHit));
        Assert.Equal(slotA, slotAHit);
        Assert.Equal(1, encoderCache.Hits);

        // Identical bytes (identical XxHash64!) with different dimensions (4x16 vs 8x8) MUST NOT collide!
        Assert.False(encoderCache.TryLookupOrInsert(tileA, 4, 16, out var slotDifferentDims));
        Assert.NotEqual(slotA, slotDifferentDims);

        // Same dimensions with 1-byte difference MUST NOT collide.
        var tileAModified = (byte[])tileA.Clone();
        tileAModified[0] ^= 0x01;
        Assert.False(encoderCache.TryLookupOrInsert(tileAModified, 8, 8, out var slotMod));
        Assert.NotEqual(slotA, slotMod);

        // LRU eviction test with capacity 64.
        encoderCache.Clear();
        Assert.Equal(0, encoderCache.Hits);
        Assert.Equal(0, encoderCache.Misses);

        var tiles = new byte[65][];
        for (var i = 0; i < 65; i++)
        {
            tiles[i] = CreatePatternTile(4, 4, seed: i + 100);
        }

        for (var i = 0; i < 64; i++)
        {
            Assert.False(encoderCache.TryLookupOrInsert(tiles[i], 4, 4, out var s));
            Assert.Equal(i, s);
        }

        // Touch tile 0 so it becomes MRU; tile 1 is now the LRU eviction victim.
        Assert.True(encoderCache.TryLookupOrInsert(tiles[0], 4, 4, out var touchedSlot));
        Assert.Equal(0, touchedSlot);

        // Insert 65th tile: must evict slot 1 (LRU), preserving slot 0!
        Assert.False(encoderCache.TryLookupOrInsert(tiles[64], 4, 4, out var evictedSlot));
        Assert.Equal(1, evictedSlot);
        Assert.True(encoderCache.TryLookup(tiles[0], 4, 4, out var stillSlot0));
        Assert.Equal(0, stillSlot0);
        Assert.False(encoderCache.TryLookup(tiles[1], 4, 4, out _));

        // Decoder mode: Store + TryGet + Clear.
        var decoderCache = new OdpTileCache(64);
        decoderCache.Store(5, tileA, 8, 8);
        Assert.True(decoderCache.TryGet(5, out var fetched, out var fw, out var fh));
        Assert.Equal(8, fw);
        Assert.Equal(8, fh);
        Assert.True(tileA.AsSpan().SequenceEqual(fetched));
        Assert.False(decoderCache.TryGet(6, out _, out _, out _));

        decoderCache.Clear();
        Assert.False(decoderCache.TryGet(5, out _, out _, out _));
    }

    [Fact]
    public async Task EndToEnd_Handshake_Solid_Lossless_And_CacheHit_ReduceWireSize()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();

        using var encoder = new OdpEncoder(tileCacheCapacity: 256, maxInFlightFrames: 4);
        await using var countingS2c = new CountingStream(s2c.Writer.AsStream());
        await using var client = new OdpClient(s2c.Reader.AsStream(), c2s.Writer.AsStream(), new OdpClientOptions
        {
            TileCacheCapacity = 256,
        });

        var frameCount = 0;
        var frame1Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frame2Ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameUpdated += () =>
        {
            var n = Interlocked.Increment(ref frameCount);
            if (n == 1) frame1Ready.TrySetResult();
            if (n == 2) frame2Ready.TrySetResult();
        };

        // Start client ConnectAsync concurrently with server handshake.
        var connectTask = client.ConnectAsync(ct);
        var clientHello = await OdpProtocol.ReadClientHelloAsync(c2s.Reader.AsStream(), ct);
        Assert.Equal(OdpProtocol.Version, clientHello.Version);
        Assert.Equal(256, clientHello.TileCacheCapacity);
        Assert.True((clientHello.Capabilities & OdpCapabilities.TileCache) != 0);

        await encoder.WriteServerHelloAsync(countingS2c, 128, 64, "Octopus ODP Desktop", AllServerCaps, ct);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Equal("odp2", client.ProtocolName);
        Assert.Equal("Octopus ODP Desktop", client.DesktopName);
        Assert.Equal(128, client.Framebuffer.Width);
        Assert.Equal(64, client.Framebuffer.Height);
        Assert.True(client.SupportsRemoteResize);
        Assert.True(client.SupportsRichClipboard);

        // Build a 128x64 framebuffer: left 64x64 solid (10,20,30), right 64x64 non-solid crisp UI stripes.
        var fb = new byte[128 * 64 * 4];
        FillRectRgba(fb, 128, 0, 0, 64, 64, 10, 20, 30);
        for (var y = 0; y < 64; y++)
        {
            for (var x = 64; x < 128; x++)
            {
                var off = ((y * 128) + x) * 4;
                var stripe = ((x + y) & 3) == 0;
                fb[off] = (byte)(stripe ? 240 : 15);
                fb[off + 1] = (byte)(stripe ? 245 : 25);
                fb[off + 2] = (byte)(stripe ? 250 : 35);
                fb[off + 3] = 255;
            }
        }

        // Frame 1: encodes 1 solid tile + 1 lossless zlib tile (cached).
        var beforeFrame1 = countingS2c.BytesWritten;
        var f1 = await encoder.EncodeFrameAsync(countingS2c, fb, 128, 64, default, cancellationToken: ct);
        var frame1Bytes = countingS2c.BytesWritten - beforeFrame1;
        Assert.Equal(1u, f1);

        await frame1Ready.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var snap = Array.Empty<byte>();
        Assert.True(client.Framebuffer.TryCopySnapshot(ref snap, out var w, out var h, out _));
        Assert.Equal(128, w);
        Assert.Equal(64, h);
        AssertPixel(snap, 128, 0, 0, 10, 20, 30);
        AssertPixel(snap, 128, 63, 63, 10, 20, 30);
        AssertPixel(snap, 128, 64, 0, 240, 245, 250);
        AssertPixel(snap, 128, 65, 0, 15, 25, 35);

        var stats1 = client.GetStats();
        Assert.Equal(1, stats1.SolidTiles);
        Assert.Equal(1, stats1.LosslessTiles);
        Assert.Equal(0, stats1.CacheHitTiles);

        // Frame 2: identical framebuffer -> right tile MUST hit the tile cache with tiny wire footprint!
        var beforeFrame2 = countingS2c.BytesWritten;
        var f2 = await encoder.EncodeFrameAsync(countingS2c, fb, 128, 64, default, cancellationToken: ct);
        var frame2Bytes = countingS2c.BytesWritten - beforeFrame2;
        Assert.Equal(2u, f2);

        await frame2Ready.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var stats2 = client.GetStats();
        Assert.Equal(2, stats2.SolidTiles);
        Assert.Equal(1, stats2.LosslessTiles);
        Assert.Equal(1, stats2.CacheHitTiles);
        Assert.True(frame2Bytes < frame1Bytes, $"Expected cache-hit frame ({frame2Bytes}B) to be smaller than initial frame ({frame1Bytes}B).");
        Assert.True(frame2Bytes <= 40, $"Expected tiny wire frame for solid+cache-hit, got {frame2Bytes}B.");

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
    }

    [Fact]
    public async Task EndToEnd_CopyRect_LossyJpeg_And_H264_WorkCorrectly()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();

        var jpegEncodeCalls = 0;
        var jpegDecodeCalls = 0;
        var mockVideoDecoder = new MockH264Decoder();

        using var encoder = new OdpEncoder(
            tileCacheCapacity: 128,
            maxInFlightFrames: 4,
            jpegEncoder: (_, _, _, quality) =>
            {
                Interlocked.Increment(ref jpegEncodeCalls);
                Assert.InRange(quality, 1, 100);
                return [0xFF, 0xD8, 0x42, 0x99, 0xFF, 0xD9];
            });

        await using var client = new OdpClient(s2c.Reader.AsStream(), c2s.Writer.AsStream(), new OdpClientOptions
        {
            JpegDecoder = (jpegBytes, expectedW, expectedH, writeRow) =>
            {
                Interlocked.Increment(ref jpegDecodeCalls);
                Assert.Equal([0xFF, 0xD8, 0x42, 0x99, 0xFF, 0xD9], jpegBytes);
                var row = new byte[expectedW * 4];
                for (var x = 0; x < expectedW; x++)
                {
                    row[x * 4] = 123;
                    row[(x * 4) + 1] = 45;
                    row[(x * 4) + 2] = 67;
                    row[(x * 4) + 3] = 255;
                }

                for (var y = 0; y < expectedH; y++)
                {
                    writeRow(y, row);
                }

                return true;
            },
            VideoDecoder = mockVideoDecoder,
        });

        var frameCount = 0;
        var allFramesDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameUpdated += () =>
        {
            if (Interlocked.Increment(ref frameCount) >= 3)
            {
                allFramesDone.TrySetResult();
            }
        };

        var toClient = s2c.Writer.AsStream();
        var connectTask = client.ConnectAsync(ct);
        _ = await OdpProtocol.ReadClientHelloAsync(c2s.Reader.AsStream(), ct);
        await encoder.WriteServerHelloAsync(toClient, 128, 64, "Hybrid Codec", AllServerCaps, ct);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // Frame 1: high-entropy 64x64 tile at (0,0) triggers LossyJpeg.
        var fb = new byte[128 * 64 * 4];
        for (var y = 0; y < 64; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                var off = ((y * 128) + x) * 4;
                fb[off] = (byte)((x * 4) & 0xFF);
                fb[off + 1] = (byte)((y * 4) & 0xFF);
                fb[off + 2] = (byte)(((x * 7) ^ (y * 13)) & 0xFF);
                fb[off + 3] = 255;
            }
        }

        (int X, int Y, int W, int H)[] dirty = [(0, 0, 64, 64)];
        await encoder.EncodeFrameAsync(toClient, fb, 128, 64, dirty, forceLossless: false, cancellationToken: ct);

        // Frame 2: CopyRect from (0,0,64,64) to (64,0).
        await encoder.WriteCopyRectFrameAsync(toClient, dstX: 64, dstY: 0, width: 64, height: 64, srcX: 0, srcY: 0, cancellationToken: ct);

        // Frame 3: H.264 Annex-B access unit at (0,0,32,32).
        byte[] annexB = [0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84];
        await encoder.WriteH264FrameAsync(toClient, 0, 0, 32, 32, annexB, isKeyFrame: true, cancellationToken: ct);

        await allFramesDone.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var snap = Array.Empty<byte>();
        Assert.True(client.Framebuffer.TryCopySnapshot(ref snap, out _, out _, out _));

        // (0,0) painted by H.264 mock decoder -> RGB(200, 150, 100)
        AssertPixel(snap, 128, 0, 0, 200, 150, 100);
        AssertPixel(snap, 128, 31, 31, 200, 150, 100);

        // (40,40) untouched by 32x32 H.264, still JPEG decoded -> RGB(123, 45, 67)
        AssertPixel(snap, 128, 40, 40, 123, 45, 67);

        // (64,0) copied from JPEG tile via CopyRect -> RGB(123, 45, 67)
        AssertPixel(snap, 128, 64, 0, 123, 45, 67);
        AssertPixel(snap, 128, 127, 63, 123, 45, 67);

        Assert.Equal(1, Volatile.Read(ref jpegEncodeCalls));
        Assert.Equal(1, Volatile.Read(ref jpegDecodeCalls));
        Assert.Equal(1, mockVideoDecoder.DecodeCalls);
        Assert.Equal(annexB, mockVideoDecoder.LastAnnexB);

        var stats = client.GetStats();
        Assert.Equal(1, stats.JpegTiles);
        Assert.Equal(1, stats.CopyRects);
        Assert.Equal(1, stats.H264Frames);

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
    }

    [Fact]
    public void RfbPixelUtils_SimdBgrxToRgba_And_UnrolledPackRgbaToRgb24_AreExactAcrossOddWidths()
    {
        const int pixelCount = 37; // exercises AVX2/NEON vector loops + scalar tail
        var bgrx = new byte[pixelCount * 4];
        for (var i = 0; i < pixelCount; i++)
        {
            bgrx[i * 4] = (byte)(i * 7);          // B
            bgrx[(i * 4) + 1] = (byte)(i * 5);    // G
            bgrx[(i * 4) + 2] = (byte)(i * 3);    // R
            bgrx[(i * 4) + 3] = 0x11;             // X (ignored)
        }

        var rgba = new byte[pixelCount * 4];
        RfbPixelUtils.ConvertBgrxToRgba(bgrx, rgba);
        for (var i = 0; i < pixelCount; i++)
        {
            Assert.Equal((byte)(i * 3), rgba[i * 4]);
            Assert.Equal((byte)(i * 5), rgba[(i * 4) + 1]);
            Assert.Equal((byte)(i * 7), rgba[(i * 4) + 2]);
            Assert.Equal(0xFF, rgba[(i * 4) + 3]);
        }

        var rgb = new byte[pixelCount * 3];
        RfbPixelUtils.PackRgba32ToRgb24(rgba, rgb, pixelCount);
        for (var i = 0; i < pixelCount; i++)
        {
            Assert.Equal((byte)(i * 3), rgb[i * 3]);
            Assert.Equal((byte)(i * 5), rgb[(i * 3) + 1]);
            Assert.Equal((byte)(i * 7), rgb[(i * 3) + 2]);
        }
    }

    [Fact]
    public async Task OdpEncoder_PersistentZlib_SkipsUnchangedDirtyTiles_AndMaintainsMultiTileFidelity()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();

        const int width = 320;
        const int height = 192; // 5x3 = 15 tiles
        var fb = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var off = ((y * width) + x) * 4;
                fb[off] = (byte)(((x * 3) + y) & 0xFF);
                fb[off + 1] = (byte)((y * 5) & 0xFF);
                fb[off + 2] = (byte)((x ^ y) & 0xFF);
                fb[off + 3] = 0xFF;
            }
        }

        using var encoder = new OdpEncoder(tileCacheCapacity: 512, maxInFlightFrames: 4);
        await using var client = new OdpClient(s2c.Reader.AsStream(), c2s.Writer.AsStream());

        var framesReceived = 0;
        var secondFrameReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.FrameUpdated += () =>
        {
            if (Interlocked.Increment(ref framesReceived) >= 2)
            {
                secondFrameReady.TrySetResult();
            }
        };

        var serverStream = s2c.Writer.AsStream();
        var clientInput = c2s.Reader.AsStream();
        var connectTask = client.ConnectAsync(ct);
        _ = await OdpProtocol.ReadClientHelloAsync(clientInput, ct);
        await encoder.WriteServerHelloAsync(serverStream, width, height, "Perf Test", OdpCapabilities.TileCache | OdpCapabilities.ZlibTile | OdpCapabilities.FrameAck, ct);
        await connectTask;

        // Frame 1: full 15-tile lossless encode using persistent ZLibStream
        var f1 = await encoder.EncodeFrameAsync(serverStream, fb, width, height, default, forceLossless: false, ct);
        Assert.True(f1 > 0);

        // Frame 2: over-reported full-screen damage with ZERO changed pixels -> completely suppressed (returns 0, 0 wire bytes!)
        var f2 = await encoder.EncodeFrameAsync(serverStream, fb, width, height, new[] { (0, 0, width, height) }, forceLossless: false, ct);
        Assert.Equal(0u, f2);
        Assert.Equal(15, encoder.SkippedUnchangedTiles);

        // Frame 3: mutate ONLY 1 pixel in tile (0,0) with over-reported full-screen damage -> skips 14 unchanged tiles, encodes only 1!
        fb[0] ^= 0xFF;
        var f3 = await encoder.EncodeFrameAsync(serverStream, fb, width, height, new[] { (0, 0, width, height) }, forceLossless: false, ct);
        Assert.True(f3 > 0);
        Assert.Equal(29, encoder.SkippedUnchangedTiles);

        await secondFrameReady.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var snap = Array.Empty<byte>();
        Assert.True(client.Framebuffer.TryCopySnapshot(ref snap, out var sw, out var sh, out _));
        Assert.Equal(width, sw);
        Assert.Equal(height, sh);
        Assert.Equal(fb[0], snap[0]);
        Assert.Equal(fb[^4], snap[^4]);

        var stats = client.GetStats();
        // Column x=256..319 is periodic with x=0..63 (mod 256), so 3 of the 15 initial tiles hit TileCache intra-frame!
        Assert.Equal(13, stats.LosslessTiles);
        Assert.Equal(3, stats.CacheHitTiles);
        Assert.Equal(16, stats.LosslessTiles + stats.CacheHitTiles);

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
    }

    [Fact]
    public void H264AnnexBParser_And_YuvToRgba_WorkAccurately()
    {
        // Build a synthetic 2-picture Annex-B stream: [SPS][PPS][IDR] followed by [Non-IDR slice]
        byte[] stream =
        [
            0x00, 0x00, 0x00, 0x01, 0x67, 0x42, 0x00, 0x1E,             // SPS (type 7)
            0x00, 0x00, 0x00, 0x01, 0x68, 0xCE, 0x38, 0x80,             // PPS (type 8)
            0x00, 0x00, 0x00, 0x01, 0x65, 0x88, 0x84, 0x21, 0xA0,       // IDR (type 5, first_mb=0 -> 0x88)
            0x00, 0x00, 0x01, 0x41, 0x9A, 0x22, 0x33,                   // Non-IDR (type 1, first_mb=0 -> 0x9A)
        ];

        var splitter = new H264AnnexBAccessUnitSplitter();
        var units = new List<(byte[] Data, bool IsKeyFrame)>();
        splitter.Append(stream.AsSpan(0, 14), (u, k) => units.Add((u.ToArray(), k)));
        splitter.Append(stream.AsSpan(14), (u, k) => units.Add((u.ToArray(), k)));
        splitter.Flush((u, k) => units.Add((u.ToArray(), k)));

        Assert.Equal(2, units.Count);
        Assert.True(units[0].IsKeyFrame);
        Assert.False(units[1].IsKeyFrame);

        // Convert picture 0 to AVCC and extract SPS/PPS
        var avcc = new byte[64];
        var nals = new List<H264NalUnit>();
        var avccLen = H264AnnexBParser.ConvertToAvcc(units[0].Data, avcc, nals, out var sps, out var pps, out var isKey);
        Assert.True(isKey);
        Assert.Equal([0x67, 0x42, 0x00, 0x1E], sps.ToArray());
        Assert.Equal([0x68, 0xCE, 0x38, 0x80], pps.ToArray());
        Assert.Equal(4 + 5, avccLen); // 4B length prefix + 5B IDR NAL
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32BigEndian(avcc.AsSpan(0, 4)));
        Assert.Equal(0x65, avcc[4]);

        // Verify NV12 & YUV420p -> RGBA conversion on pure white (Y=235, U=128, V=128) -> ~(255,255,255,255)
        var yPlane = new byte[4 * 4];
        Array.Fill(yPlane, (byte)235);
        var uvPlane = new byte[4 * 2];
        Array.Fill(uvPlane, (byte)128);

        var nv12Rows = 0;
        RfbPixelUtils.ConvertNv12ToRgba(yPlane, 4, uvPlane, 4, 4, 4, (_, row) =>
        {
            Assert.Equal(16, row.Length);
            Assert.True(row[0] >= 250);
            Assert.True(row[1] >= 250);
            Assert.True(row[2] >= 250);
            Assert.Equal(255, row[3]);
            nv12Rows++;
        });
        Assert.Equal(4, nv12Rows);

        var uPlane = new byte[2 * 2];
        var vPlane = new byte[2 * 2];
        Array.Fill(uPlane, (byte)128);
        Array.Fill(vPlane, (byte)128);
        var yuvRows = 0;
        RfbPixelUtils.ConvertYuv420pToRgba(yPlane, 4, uPlane, 2, vPlane, 2, 4, 4, (_, row) =>
        {
            Assert.True(row[0] >= 250);
            Assert.Equal(255, row[3]);
            yuvRows++;
        });
        Assert.Equal(4, yuvRows);
    }

    [Fact]
    public async Task EndToEnd_FrameAck_Backpressure_ThrottlesAndClears()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();
        var fromClient = c2s.Reader.AsStream();
        var toClient = s2c.Writer.AsStream();

        using var encoder = new OdpEncoder(tileCacheCapacity: 64, maxInFlightFrames: 2);
        await using var client = new OdpClient(s2c.Reader.AsStream(), c2s.Writer.AsStream(), new OdpClientOptions
        {
            RttProvider = () => TimeSpan.FromMilliseconds(220),
        });

        var connectTask = client.ConnectAsync(ct);
        _ = await OdpProtocol.ReadClientHelloAsync(fromClient, ct);
        await encoder.WriteServerHelloAsync(toClient, 64, 64, "Backpressure", AllServerCaps, ct);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var fb = new byte[64 * 64 * 4];
        FillRectRgba(fb, 64, 0, 0, 64, 64, 5, 10, 15);

        Assert.False(encoder.ShouldThrottleFrame());

        var f1 = await encoder.EncodeFrameAsync(toClient, fb, 64, 64, default, cancellationToken: ct);
        Assert.Equal(1u, f1);
        Assert.False(encoder.ShouldThrottleFrame());

        var f2 = await encoder.EncodeFrameAsync(toClient, fb, 64, 64, default, cancellationToken: ct);
        Assert.Equal(2u, f2);
        Assert.True(encoder.ShouldThrottleFrame());

        // Read the two FrameAck messages emitted by OdpClient and feed them to OdpEncoder.
        var ackBuf = new byte[11];
        await fromClient.ReadExactlyAsync(ackBuf, ct);
        Assert.Equal((byte)OdpClientMessageType.FrameAck, ackBuf[0]);
        var ack1Id = BinaryPrimitives.ReadUInt32LittleEndian(ackBuf.AsSpan(1, 4));
        var ack1Queue = BinaryPrimitives.ReadUInt16LittleEndian(ackBuf.AsSpan(5, 2));
        var ack1Rtt = BinaryPrimitives.ReadUInt32LittleEndian(ackBuf.AsSpan(7, 4));
        Assert.Equal(1u, ack1Id);
        Assert.Equal(220u, ack1Rtt);

        encoder.OnFrameAck(ack1Id, ack1Queue, ack1Rtt);
        Assert.False(encoder.ShouldThrottleFrame());
        Assert.Equal(3, encoder.JpegQuality);

        await fromClient.ReadExactlyAsync(ackBuf, ct);
        Assert.Equal((byte)OdpClientMessageType.FrameAck, ackBuf[0]);
        var ack2Id = BinaryPrimitives.ReadUInt32LittleEndian(ackBuf.AsSpan(1, 4));
        Assert.Equal(2u, ack2Id);

        encoder.OnFrameAck(ack2Id, queueDepth: 0, rttMs: 12);
        Assert.Equal(0, encoder.InFlightFrames);
        Assert.Equal(8, encoder.JpegQuality);
        Assert.True(client.GetStats().FramesAcked >= 2);

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
    }

    [Fact]
    public async Task EndToEnd_Resize_RichClipboard_Audio_And_ClientInputMessages()
    {
        var ct = TestContext.Current.CancellationToken;
        var s2c = new Pipe();
        var c2s = new Pipe();
        var fromClient = c2s.Reader.AsStream();
        var toClient = s2c.Writer.AsStream();

        var mockVideo = new MockH264Decoder();
        using var encoder = new OdpEncoder(tileCacheCapacity: 64);
        await using var client = new OdpClient(s2c.Reader.AsStream(), c2s.Writer.AsStream(), new OdpClientOptions
        {
            VideoDecoder = mockVideo,
            EnableAudio = true,
        });

        var resizeTcs = new TaskCompletionSource<(int W, int H)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipTextTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clipImageTcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var audioTcs = new TaskCompletionSource<DesktopAudioPacket>(TaskCreationOptions.RunContinuationsAsynchronously);

        client.DesktopResized += (w, h) => resizeTcs.TrySetResult((w, h));
        client.ServerClipboardReceived += text => clipTextTcs.TrySetResult(text);
        client.ServerClipboardImageReceived += png => clipImageTcs.TrySetResult(png);
        client.AudioPacketReceived += pkt => audioTcs.TrySetResult(pkt);

        var connectTask = client.ConnectAsync(ct);
        _ = await OdpProtocol.ReadClientHelloAsync(fromClient, ct);
        await encoder.WriteServerHelloAsync(toClient, 64, 64, "Rich Channels", AllServerCaps, ct);
        await connectTask.WaitAsync(TimeSpan.FromSeconds(5), ct);

        // 1. Dynamic Resize (also resets video decoder).
        await encoder.WriteResizeAsync(toClient, 320, 240, ct);
        var resized = await resizeTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal((320, 240), resized);
        Assert.Equal(320, client.Framebuffer.Width);
        Assert.Equal(240, client.Framebuffer.Height);
        Assert.Equal(1, mockVideo.ResetCalls);

        // 2. UTF-8 Chinese + emoji clipboard text.
        const string expectedClipText = "你好，Octopus ODP v2 剪贴板 🚀";
        await encoder.WriteClipboardTextAsync(toClient, expectedClipText, ct);
        Assert.Equal(expectedClipText, await clipTextTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // 3. PNG clipboard image.
        byte[] expectedPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03];
        await encoder.WriteClipboardImageAsync(toClient, expectedPng, ct);
        Assert.Equal(expectedPng, await clipImageTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct));

        // 4. Opus audio packet.
        byte[] opusPayload = [0xFC, 0x01, 0x02, 0x03, 0x04, 0x05];
        await encoder.WriteAudioPacketAsync(toClient, DesktopAudioCodec.Opus, 48000, 2, opusPayload, ct);
        var audioPacket = await audioTcs.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(DesktopAudioCodec.Opus, audioPacket.Codec);
        Assert.Equal(48000, audioPacket.SampleRate);
        Assert.Equal(2, audioPacket.Channels);
        Assert.Equal(opusPayload, audioPacket.Payload);

        // 5. Client -> Server messages: Pointer, Key, Text, ClipboardText, ClipboardImage, RequestResize, QualityHint.
        await client.SendPointerEventAsync(100, 50, 0x01, ct);
        await client.SendKeyEventAsync(0xFF0D, down: true, ct);
        await client.SendTextAsync("测试Text", ct);
        await client.SendClientCutTextAsync("客户端剪贴板", ct);
        await client.SendClientClipboardImageAsync(expectedPng, ct);
        await client.RequestDesktopSizeAsync(1280, 720, ct);
        await client.SendQualityHintAsync(7, 60, ct);

        var ptrMsg = new byte[6];
        await fromClient.ReadExactlyAsync(ptrMsg, ct);
        Assert.Equal((byte)OdpClientMessageType.PointerEvent, ptrMsg[0]);
        Assert.Equal(100, BinaryPrimitives.ReadUInt16LittleEndian(ptrMsg.AsSpan(1, 2)));
        Assert.Equal(50, BinaryPrimitives.ReadUInt16LittleEndian(ptrMsg.AsSpan(3, 2)));
        Assert.Equal(0x01, ptrMsg[5]);

        var keyMsg = new byte[6];
        await fromClient.ReadExactlyAsync(keyMsg, ct);
        Assert.Equal((byte)OdpClientMessageType.KeyEvent, keyMsg[0]);
        Assert.Equal(0xFF0Du, BinaryPrimitives.ReadUInt32LittleEndian(keyMsg.AsSpan(1, 4)));
        Assert.Equal(1, keyMsg[5]);

        var textReceived = await ReadLengthPrefixedUtf8Async(fromClient, OdpClientMessageType.TextEvent, ct);
        Assert.Equal("测试Text", textReceived);

        var clientClipReceived = await ReadLengthPrefixedUtf8Async(fromClient, OdpClientMessageType.ClipboardText, ct);
        Assert.Equal("客户端剪贴板", clientClipReceived);

        var clientImgReceived = await ReadLengthPrefixedBytesAsync(fromClient, OdpClientMessageType.ClipboardImage, ct);
        Assert.Equal(expectedPng, clientImgReceived);

        var resizeReq = new byte[5];
        await fromClient.ReadExactlyAsync(resizeReq, ct);
        Assert.Equal((byte)OdpClientMessageType.RequestResize, resizeReq[0]);
        Assert.Equal(1280, BinaryPrimitives.ReadUInt16LittleEndian(resizeReq.AsSpan(1, 2)));
        Assert.Equal(720, BinaryPrimitives.ReadUInt16LittleEndian(resizeReq.AsSpan(3, 2)));

        var hintMsg = new byte[4];
        await fromClient.ReadExactlyAsync(hintMsg, ct);
        Assert.Equal((byte)OdpClientMessageType.QualityHint, hintMsg[0]);
        Assert.Equal(7, hintMsg[1]);
        Assert.Equal(60, BinaryPrimitives.ReadUInt16LittleEndian(hintMsg.AsSpan(2, 2)));

        await s2c.Writer.CompleteAsync();
        await c2s.Writer.CompleteAsync();
    }

    private static byte[] CreatePatternTile(int w, int h, int seed)
    {
        var bytes = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var off = i * 4;
            bytes[off] = (byte)((i + seed) & 0xFF);
            bytes[off + 1] = (byte)(((i * 3) + (seed * 7)) & 0xFF);
            bytes[off + 2] = (byte)(((i * 5) ^ seed) & 0xFF);
            bytes[off + 3] = 255;
        }

        return bytes;
    }

    private static void FillRectRgba(byte[] fb, int fbWidth, int x, int y, int w, int h, byte r, byte g, byte b)
    {
        for (var row = y; row < y + h; row++)
        {
            for (var col = x; col < x + w; col++)
            {
                var off = ((row * fbWidth) + col) * 4;
                fb[off] = r;
                fb[off + 1] = g;
                fb[off + 2] = b;
                fb[off + 3] = 255;
            }
        }
    }

    private static void AssertPixel(byte[] pixels, int stridePixels, int x, int y, byte r, byte g, byte b)
    {
        var off = ((y * stridePixels) + x) * 4;
        Assert.Equal(r, pixels[off]);
        Assert.Equal(g, pixels[off + 1]);
        Assert.Equal(b, pixels[off + 2]);
        Assert.Equal(255, pixels[off + 3]);
    }

    private static async Task<string> ReadLengthPrefixedUtf8Async(Stream stream, OdpClientMessageType expectedType, CancellationToken ct)
    {
        var bytes = await ReadLengthPrefixedBytesAsync(stream, expectedType, ct);
        return Encoding.UTF8.GetString(bytes);
    }

    private static async Task<byte[]> ReadLengthPrefixedBytesAsync(Stream stream, OdpClientMessageType expectedType, CancellationToken ct)
    {
        var hdr = new byte[5];
        await stream.ReadExactlyAsync(hdr, ct);
        Assert.Equal((byte)expectedType, hdr[0]);
        var len = BinaryPrimitives.ReadInt32LittleEndian(hdr.AsSpan(1, 4));
        var payload = new byte[len];
        if (len > 0)
        {
            await stream.ReadExactlyAsync(payload, ct);
        }

        return payload;
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        private long _bytesWritten;

        public long BytesWritten => Volatile.Read(ref _bytesWritten);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            Interlocked.Add(ref _bytesWritten, count);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _bytesWritten, buffer.Length);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                inner.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            await inner.DisposeAsync().ConfigureAwait(false);
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    private sealed class MockH264Decoder : IOdpVideoDecoder
    {
        public int DecodeCalls { get; private set; }
        public int ResetCalls { get; private set; }
        public byte[] LastAnnexB { get; private set; } = [];

        public bool DecodeAccessUnit(ReadOnlySpan<byte> annexB, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
        {
            DecodeCalls++;
            LastAnnexB = annexB.ToArray();
            var row = new byte[expectedWidth * 4];
            for (var x = 0; x < expectedWidth; x++)
            {
                row[x * 4] = 200;
                row[(x * 4) + 1] = 150;
                row[(x * 4) + 2] = 100;
                row[(x * 4) + 3] = 255;
            }

            for (var y = 0; y < expectedHeight; y++)
            {
                writeRow(y, row);
            }

            return true;
        }

        public void Reset() => ResetCalls++;
        public void Dispose() { }
    }
}
