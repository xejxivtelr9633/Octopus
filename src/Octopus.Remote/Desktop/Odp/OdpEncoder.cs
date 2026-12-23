using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// Server-side Octopus Desktop Protocol v2 (ODP v2) encoder featuring MS-RDP-inspired 64x64 persistent tile caching,
/// hybrid lossless-zlib / lossy-JPEG / H.264 / solid / copy-rect encoding, single-flush per-frame coalescing,
/// and end-to-end <see cref="OdpClientMessageType.FrameAck"/> backpressure with RTT-adaptive quality.
/// </summary>
public sealed class OdpEncoder : IDisposable
{
    private readonly int _maxInFlightFrames;
    private readonly OdpJpegEncoder? _jpegEncoder;
    private readonly OdpTileCache _cache;
    private readonly Lock _ackGate = new();
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly byte[] _tileRgba = new byte[OdpProtocol.TileSize * OdpProtocol.TileSize * 4];
    private readonly byte[] _tileRgb = new byte[OdpProtocol.TileSize * OdpProtocol.TileSize * 3];
    private readonly MemoryStream _zlibOut = new(16 * 1024);
    private readonly ZLibStream _persistentZlib;
    private readonly ArrayBufferWriter<byte> _frameBuffer = new(64 * 1024);
    private readonly HashSet<int> _seenTiles = new(256);

    // Per-tile hash of the last transmitted frame so unchanged tiles inside over-reported XDamage rects cost 0 wire bytes.
    private ulong[] _lastTileHashes = [];
    private byte[] _lastTileValid = [];
    private int _lastTilesX;
    private int _lastTilesY;

    private uint _nextFrameId;
    private uint _lastAckedFrameId;
    private int _inFlightFrames;
    private int _jpegQuality = 6;
    private long _skippedUnchangedTiles;
    private int _disposed;

    public OdpEncoder(int tileCacheCapacity = 2048, int maxInFlightFrames = 2, OdpJpegEncoder? jpegEncoder = null)
    {
        _cache = new OdpTileCache(tileCacheCapacity);
        _maxInFlightFrames = Math.Max(1, maxInFlightFrames);
        _jpegEncoder = jpegEncoder;
        _persistentZlib = new ZLibStream(_zlibOut, CompressionLevel.Fastest, leaveOpen: true);
    }

    public OdpTileCache TileCache => _cache;
    public int JpegQuality => Volatile.Read(ref _jpegQuality);
    public int InFlightFrames => Volatile.Read(ref _inFlightFrames);
    public uint LastAckedFrameId => Volatile.Read(ref _lastAckedFrameId);
    public long SkippedUnchangedTiles => Volatile.Read(ref _skippedUnchangedTiles);

    public bool ShouldThrottleFrame() => Volatile.Read(ref _inFlightFrames) >= _maxInFlightFrames;

    public void OnFrameAck(uint frameId, ushort queueDepth, uint rttMs)
    {
        lock (_ackGate)
        {
            if ((int)(frameId - _lastAckedFrameId) > 0)
            {
                _lastAckedFrameId = frameId;
            }

            var outstanding = (int)(_nextFrameId - _lastAckedFrameId);
            Volatile.Write(ref _inFlightFrames, Math.Max(0, outstanding));

            var adaptedQuality = rttMs > 180 || queueDepth >= 3
                ? 3
                : rttMs > 100 || queueDepth >= 2
                    ? 5
                    : rttMs > 40
                        ? 6
                        : 8;
            Volatile.Write(ref _jpegQuality, adaptedQuality);
        }
    }

    public void SetQualityHint(byte jpegQuality)
    {
        Volatile.Write(ref _jpegQuality, Math.Clamp((int)jpegQuality, 1, 9));
    }

    public void ResetCache()
    {
        _cache.Clear();
        Array.Clear(_lastTileValid);
    }

    public async ValueTask WriteServerHelloAsync(
        Stream output,
        int width,
        int height,
        string desktopName,
        OdpCapabilities caps,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, ushort.MaxValue);

        var nameBytes = Encoding.UTF8.GetBytes(desktopName ?? string.Empty);
        var nameLen = Math.Min(nameBytes.Length, OdpProtocol.MaxDesktopNameBytes);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _frameBuffer.ResetWrittenCount();

            var hdr = _frameBuffer.GetSpan(17 + nameLen);
            hdr[0] = (byte)OdpServerMessageType.ServerHello;
            OdpProtocol.Magic.CopyTo(hdr.Slice(1, 4));
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(5, 2), OdpProtocol.Version);
            BinaryPrimitives.WriteUInt32LittleEndian(hdr.Slice(7, 4), (uint)caps);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(11, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(13, 2), (ushort)height);
            BinaryPrimitives.WriteUInt16LittleEndian(hdr.Slice(15, 2), (ushort)nameLen);
            if (nameLen > 0)
            {
                nameBytes.AsSpan(0, nameLen).CopyTo(hdr.Slice(17, nameLen));
            }

            _frameBuffer.Advance(17 + nameLen);
            await FlushFrameBufferAsync(output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask<uint> EncodeFrameAsync(
        Stream output,
        ReadOnlyMemory<byte> framebufferRgba,
        int fbWidth,
        int fbHeight,
        ReadOnlyMemory<(int X, int Y, int W, int H)> dirtyRects,
        bool forceLossless = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(fbWidth, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fbWidth, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(fbHeight, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(fbHeight, ushort.MaxValue);

        var requiredBytes = fbWidth * fbHeight * 4;
        if (framebufferRgba.Length < requiredBytes)
        {
            throw new ArgumentException(
                $"Framebuffer length {framebufferRgba.Length} is smaller than required {requiredBytes} bytes.",
                nameof(framebufferRgba));
        }

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            EnsureTileHashGrid(fbWidth, fbHeight);
            _frameBuffer.ResetWrittenCount();
            _seenTiles.Clear();

            var isFullFrame = dirtyRects.IsEmpty;
            var frameId = AllocateFrameId();
            WriteFrameBegin(_frameBuffer, frameId, flags: isFullFrame ? (ushort)1 : (ushort)0);
            var headerBytes = _frameBuffer.WrittenCount;

            var fbSpan = framebufferRgba.Span;
            var fbStrideBytes = fbWidth * 4;
            var allowSkipUnchanged = !isFullFrame && !forceLossless;

            if (isFullFrame)
            {
                EncodeDirtyRect(fbSpan, fbWidth, fbHeight, fbStrideBytes, 0, 0, fbWidth, fbHeight, forceLossless, allowSkipUnchanged: false);
            }
            else
            {
                var rects = dirtyRects.Span;
                for (var i = 0; i < rects.Length; i++)
                {
                    var rect = rects[i];
                    EncodeDirtyRect(fbSpan, fbWidth, fbHeight, fbStrideBytes, rect.X, rect.Y, rect.W, rect.H, forceLossless, allowSkipUnchanged);
                }
            }

            // If every tile inside over-reported dirty rects was unchanged, suppress the empty frame completely!
            if (allowSkipUnchanged && _frameBuffer.WrittenCount == headerBytes)
            {
                ReclaimUnusedFrameId();
                return 0;
            }

            WriteFrameEnd(_frameBuffer, frameId);
            await FlushFrameBufferAsync(output, cancellationToken).ConfigureAwait(false);
            return frameId;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask<uint> WriteCopyRectFrameAsync(
        Stream output,
        int dstX,
        int dstY,
        int width,
        int height,
        int srcX,
        int srcY,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var frameId = AllocateFrameId();
            _frameBuffer.ResetWrittenCount();

            WriteFrameBegin(_frameBuffer, frameId, flags: 0);

            var span = _frameBuffer.GetSpan(13);
            span[0] = (byte)OdpServerMessageType.TileCopyRect;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(1, 2), (ushort)Math.Clamp(dstX, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(3, 2), (ushort)Math.Clamp(dstY, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(5, 2), (ushort)Math.Clamp(width, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(7, 2), (ushort)Math.Clamp(height, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(9, 2), (ushort)Math.Clamp(srcX, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(11, 2), (ushort)Math.Clamp(srcY, 0, ushort.MaxValue));
            _frameBuffer.Advance(13);

            WriteFrameEnd(_frameBuffer, frameId);
            await FlushFrameBufferAsync(output, cancellationToken).ConfigureAwait(false);
            return frameId;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask<uint> WriteH264FrameAsync(
        Stream output,
        int x,
        int y,
        int width,
        int height,
        ReadOnlyMemory<byte> annexB,
        bool isKeyFrame = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(annexB.Length, 0, nameof(annexB));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(annexB.Length, OdpProtocol.MaxPayloadBytes, nameof(annexB));

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            var frameId = AllocateFrameId();
            _frameBuffer.ResetWrittenCount();

            WriteFrameBegin(_frameBuffer, frameId, flags: isKeyFrame ? (ushort)1 : (ushort)0);

            var total = 14 + annexB.Length;
            var span = _frameBuffer.GetSpan(total);
            span[0] = (byte)OdpServerMessageType.TileH264;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(1, 2), (ushort)Math.Clamp(x, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(3, 2), (ushort)Math.Clamp(y, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(5, 2), (ushort)Math.Clamp(width, 0, ushort.MaxValue));
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(7, 2), (ushort)Math.Clamp(height, 0, ushort.MaxValue));
            span[9] = (byte)(isKeyFrame ? 1 : 0);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(10, 4), annexB.Length);
            annexB.Span.CopyTo(span.Slice(14, annexB.Length));
            _frameBuffer.Advance(total);

            WriteFrameEnd(_frameBuffer, frameId);
            await FlushFrameBufferAsync(output, cancellationToken).ConfigureAwait(false);
            return frameId;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask WriteResizeAsync(Stream output, int width, int height, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(width, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(width, ushort.MaxValue);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(height, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(height, ushort.MaxValue);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _frameBuffer.ResetWrittenCount();

            Array.Clear(_lastTileValid);
            var span = _frameBuffer.GetSpan(5);
            span[0] = (byte)OdpServerMessageType.Resize;
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(1, 2), (ushort)width);
            BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(3, 2), (ushort)height);
            _frameBuffer.Advance(5);

            await FlushFrameBufferAsync(output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask WriteClipboardTextAsync(Stream output, string text, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        var utf8 = Encoding.UTF8.GetBytes(text ?? string.Empty);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(utf8.Length, OdpProtocol.MaxPayloadBytes, nameof(text));

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _frameBuffer.ResetWrittenCount();

            var span = _frameBuffer.GetSpan(5 + utf8.Length);
            span[0] = (byte)OdpServerMessageType.ClipboardText;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(1, 4), utf8.Length);
            if (utf8.Length > 0)
            {
                utf8.CopyTo(span.Slice(5, utf8.Length));
            }

            _frameBuffer.Advance(5 + utf8.Length);
            await FlushFrameBufferAsync(output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask WriteClipboardImageAsync(Stream output, ReadOnlyMemory<byte> pngBytes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pngBytes.Length, 0, nameof(pngBytes));
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pngBytes.Length, OdpProtocol.MaxPayloadBytes, nameof(pngBytes));

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _frameBuffer.ResetWrittenCount();

            var span = _frameBuffer.GetSpan(5 + pngBytes.Length);
            span[0] = (byte)OdpServerMessageType.ClipboardImage;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(1, 4), pngBytes.Length);
            pngBytes.Span.CopyTo(span.Slice(5, pngBytes.Length));
            _frameBuffer.Advance(5 + pngBytes.Length);

            await FlushFrameBufferAsync(output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async ValueTask WriteAudioPacketAsync(
        Stream output,
        DesktopAudioCodec codec,
        int sampleRate,
        int channels,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sampleRate, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(channels, 0);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(channels, byte.MaxValue);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payload.Length, OdpProtocol.MaxPayloadBytes, nameof(payload));

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            _frameBuffer.ResetWrittenCount();

            var span = _frameBuffer.GetSpan(11 + payload.Length);
            span[0] = (byte)OdpServerMessageType.AudioPacket;
            span[1] = (byte)codec;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(2, 4), sampleRate);
            span[6] = (byte)channels;
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(7, 4), payload.Length);
            if (!payload.IsEmpty)
            {
                payload.Span.CopyTo(span.Slice(11, payload.Length));
            }

            _frameBuffer.Advance(11 + payload.Length);
            await FlushFrameBufferAsync(output, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private void EnsureTileHashGrid(int fbWidth, int fbHeight)
    {
        var tilesX = (fbWidth + OdpProtocol.TileSize - 1) / OdpProtocol.TileSize;
        var tilesY = (fbHeight + OdpProtocol.TileSize - 1) / OdpProtocol.TileSize;
        if (tilesX == _lastTilesX && tilesY == _lastTilesY) return;

        _lastTilesX = tilesX;
        _lastTilesY = tilesY;
        var total = tilesX * tilesY;
        _lastTileHashes = new ulong[total];
        _lastTileValid = new byte[total];
    }

    private void ReclaimUnusedFrameId()
    {
        lock (_ackGate)
        {
            _nextFrameId--;
            var outstanding = (int)(_nextFrameId - _lastAckedFrameId);
            Volatile.Write(ref _inFlightFrames, Math.Max(0, outstanding));
        }
    }

    private void EncodeDirtyRect(
        ReadOnlySpan<byte> fbRgba,
        int fbWidth,
        int fbHeight,
        int fbStrideBytes,
        int rx,
        int ry,
        int rw,
        int rh,
        bool forceLossless,
        bool allowSkipUnchanged)
    {
        var x0 = Math.Max(0, rx);
        var y0 = Math.Max(0, ry);
        var x1 = Math.Min(fbWidth, rx + rw);
        var y1 = Math.Min(fbHeight, ry + rh);
        if (x0 >= x1 || y0 >= y1) return;

        var tx0 = x0 / OdpProtocol.TileSize;
        var ty0 = y0 / OdpProtocol.TileSize;
        var tx1 = (x1 - 1) / OdpProtocol.TileSize;
        var ty1 = (y1 - 1) / OdpProtocol.TileSize;

        for (var ty = ty0; ty <= ty1; ty++)
        {
            var tileY = ty * OdpProtocol.TileSize;
            var tileH = Math.Min(OdpProtocol.TileSize, fbHeight - tileY);
            var rowBase = ty * _lastTilesX;

            for (var tx = tx0; tx <= tx1; tx++)
            {
                var tileKey = (ty << 16) | tx;
                if (!_seenTiles.Add(tileKey)) continue;

                var tileX = tx * OdpProtocol.TileSize;
                var tileW = Math.Min(OdpProtocol.TileSize, fbWidth - tileX);
                EncodeTile(fbRgba, fbStrideBytes, tileX, tileY, tileW, tileH, rowBase + tx, forceLossless, allowSkipUnchanged);
            }
        }
    }

    private void EncodeTile(
        ReadOnlySpan<byte> fbRgba,
        int fbStrideBytes,
        int tileX,
        int tileY,
        int tileW,
        int tileH,
        int tileGridIndex,
        bool forceLossless,
        bool allowSkipUnchanged)
    {
        var pixelCount = tileW * tileH;
        var rgbaBytes = pixelCount * 4;
        var tileSpan = _tileRgba.AsSpan(0, rgbaBytes);
        ExtractTileRgba(fbRgba, fbStrideBytes, tileX, tileY, tileW, tileH, tileSpan);

        // Single-pass XxHash64: skip unchanged tiles inside over-reported XDamage regions (0 wire bytes!) AND reuse hash in cache.
        var hash = XxHash64.Compute(tileSpan);
        if (allowSkipUnchanged && _lastTileValid[tileGridIndex] != 0 && _lastTileHashes[tileGridIndex] == hash)
        {
            Interlocked.Increment(ref _skippedUnchangedTiles);
            return;
        }

        _lastTileHashes[tileGridIndex] = hash;
        _lastTileValid[tileGridIndex] = 1;

        if (IsSolidTile(tileSpan, out var r, out var g, out var b))
        {
            WriteTileSolid(_frameBuffer, tileX, tileY, tileW, tileH, r, g, b);
            return;
        }

        if (_cache.TryLookupWithHash(tileSpan, tileW, tileH, hash, out var hitSlot))
        {
            WriteTileCacheHit(_frameBuffer, tileX, tileY, hitSlot);
            return;
        }

        var rawRgbLen = pixelCount * 3;
        if (!forceLossless && _jpegEncoder is not null && IsHighEntropyTile(tileSpan, tileW, tileH))
        {
            var jpegQuality = MapQualityTierToPercent(Volatile.Read(ref _jpegQuality));
            var jpegBytes = _jpegEncoder(tileSpan, tileW, tileH, jpegQuality);
            if (jpegBytes is { Length: > 0 } && jpegBytes.Length < rawRgbLen)
            {
                WriteTileLossyJpeg(_frameBuffer, tileX, tileY, tileW, tileH, jpegBytes);
                return;
            }
        }

        var storeSlot = _cache.InsertWithHash(tileSpan, tileW, tileH, hash);
        RfbPixelUtils.PackRgba32ToRgb24(tileSpan, _tileRgb.AsSpan(0, rawRgbLen), pixelCount);

        // Persistent ZLibStream with Z_SYNC_FLUSH: zero per-tile deflateInit/malloc churn AND cross-tile LZ77 dictionary reuse!
        _zlibOut.SetLength(0);
        _persistentZlib.Write(_tileRgb.AsSpan(0, rawRgbLen));
        _persistentZlib.Flush();

        var compressedLen = (int)_zlibOut.Length;
        WriteTileLosslessZlib(_frameBuffer, tileX, tileY, tileW, tileH, storeSlot, _zlibOut.GetBuffer().AsSpan(0, compressedLen));
    }

    private uint AllocateFrameId()
    {
        lock (_ackGate)
        {
            var frameId = ++_nextFrameId;
            var outstanding = (int)(_nextFrameId - _lastAckedFrameId);
            Volatile.Write(ref _inFlightFrames, Math.Max(0, outstanding));
            return frameId;
        }
    }

    private async ValueTask FlushFrameBufferAsync(Stream output, CancellationToken cancellationToken)
    {
        await output.WriteAsync(_frameBuffer.WrittenMemory, cancellationToken).ConfigureAwait(false);
        await output.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    private static void ExtractTileRgba(
        ReadOnlySpan<byte> fbRgba,
        int fbStrideBytes,
        int tileX,
        int tileY,
        int tileW,
        int tileH,
        Span<byte> dstTileRgba)
    {
        var rowBytes = tileW * 4;
        var srcXByte = tileX * 4;
        for (var row = 0; row < tileH; row++)
        {
            var srcOff = ((tileY + row) * fbStrideBytes) + srcXByte;
            fbRgba.Slice(srcOff, rowBytes).CopyTo(dstTileRgba.Slice(row * rowBytes, rowBytes));
        }

        RfbPixelUtils.ForceOpaqueAlphaInPlace(dstTileRgba);
    }

    private static bool IsSolidTile(ReadOnlySpan<byte> rgbaTile, out byte r, out byte g, out byte b)
    {
        if (rgbaTile.Length < 4)
        {
            r = 0;
            g = 0;
            b = 0;
            return false;
        }

        var pixels = MemoryMarshal.Cast<byte, uint>(rgbaTile);
        var first = pixels[0];
        if (pixels.IndexOfAnyExcept(first) < 0)
        {
            r = rgbaTile[0];
            g = rgbaTile[1];
            b = rgbaTile[2];
            return true;
        }

        r = 0;
        g = 0;
        b = 0;
        return false;
    }

    private static bool IsHighEntropyTile(ReadOnlySpan<byte> rgbaTile, int tileW, int tileH)
    {
        var pixelCount = tileW * tileH;
        if (pixelCount < 64) return false;

        var step = Math.Max(1, pixelCount / 64);
        Span<ushort> distinctColors = stackalloc ushort[24];
        var uniqueCount = 0;

        for (var i = 0; i < pixelCount; i += step)
        {
            var off = i * 4;
            var quantized = (ushort)(((rgbaTile[off] >> 3) << 10)
                | ((rgbaTile[off + 1] >> 3) << 5)
                | (rgbaTile[off + 2] >> 3));

            var seen = false;
            for (var j = 0; j < uniqueCount; j++)
            {
                if (distinctColors[j] == quantized)
                {
                    seen = true;
                    break;
                }
            }

            if (!seen)
            {
                if (uniqueCount >= distinctColors.Length)
                {
                    return true;
                }

                distinctColors[uniqueCount++] = quantized;
            }
        }

        return uniqueCount >= distinctColors.Length;
    }

    private static int MapQualityTierToPercent(int tier) => tier switch
    {
        <= 1 => 30,
        2 => 40,
        3 => 50,
        4 => 60,
        5 => 70,
        6 => 78,
        7 => 85,
        8 => 90,
        _ => 95,
    };

    private static void WriteFrameBegin(ArrayBufferWriter<byte> writer, uint frameId, ushort flags)
    {
        var span = writer.GetSpan(7);
        span[0] = (byte)OdpServerMessageType.FrameBegin;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(1, 4), frameId);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(5, 2), flags);
        writer.Advance(7);
    }

    private static void WriteFrameEnd(ArrayBufferWriter<byte> writer, uint frameId)
    {
        var span = writer.GetSpan(5);
        span[0] = (byte)OdpServerMessageType.FrameEnd;
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(1, 4), frameId);
        writer.Advance(5);
    }

    private static void WriteTileSolid(ArrayBufferWriter<byte> writer, int x, int y, int w, int h, byte r, byte g, byte b)
    {
        var span = writer.GetSpan(12);
        span[0] = (byte)OdpServerMessageType.TileSolid;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(1, 2), (ushort)x);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(3, 2), (ushort)y);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(5, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(7, 2), (ushort)h);
        span[9] = r;
        span[10] = g;
        span[11] = b;
        writer.Advance(12);
    }

    private static void WriteTileCacheHit(ArrayBufferWriter<byte> writer, int x, int y, ushort slotId)
    {
        var span = writer.GetSpan(7);
        span[0] = (byte)OdpServerMessageType.TileCacheHit;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(1, 2), (ushort)x);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(3, 2), (ushort)y);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(5, 2), slotId);
        writer.Advance(7);
    }

    private static void WriteTileLosslessZlib(
        ArrayBufferWriter<byte> writer,
        int x,
        int y,
        int w,
        int h,
        ushort storeSlot,
        ReadOnlySpan<byte> compressed)
    {
        var total = 15 + compressed.Length;
        var span = writer.GetSpan(total);
        span[0] = (byte)OdpServerMessageType.TileLosslessZlib;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(1, 2), (ushort)x);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(3, 2), (ushort)y);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(5, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(7, 2), (ushort)h);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(9, 2), storeSlot);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(11, 4), compressed.Length);
        compressed.CopyTo(span.Slice(15, compressed.Length));
        writer.Advance(total);
    }

    private static void WriteTileLossyJpeg(
        ArrayBufferWriter<byte> writer,
        int x,
        int y,
        int w,
        int h,
        ReadOnlySpan<byte> jpegBytes)
    {
        var total = 13 + jpegBytes.Length;
        var span = writer.GetSpan(total);
        span[0] = (byte)OdpServerMessageType.TileLossyJpeg;
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(1, 2), (ushort)x);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(3, 2), (ushort)y);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(5, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(7, 2), (ushort)h);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(9, 4), jpegBytes.Length);
        jpegBytes.CopyTo(span.Slice(13, jpegBytes.Length));
        writer.Advance(total);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cache.Clear();
        _persistentZlib.Dispose();
        _zlibOut.Dispose();
        _writeGate.Dispose();
    }
}
