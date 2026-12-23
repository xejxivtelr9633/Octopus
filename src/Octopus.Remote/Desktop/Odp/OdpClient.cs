using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Octopus.Remote.Desktop.Odp;

/// <summary>Configuration for <see cref="OdpClient"/> codecs, tile cache capacity, RTT reporting, and audio.</summary>
public sealed class OdpClientOptions
{
    public RfbJpegDecoder? JpegDecoder { get; init; }
    public IOdpVideoDecoder? VideoDecoder { get; init; }
    public int TileCacheCapacity { get; init; } = OdpTileCache.DefaultCapacity;
    public Func<TimeSpan?>? RttProvider { get; init; }
    public bool EnableAudio { get; init; } = true;
}

/// <summary>
/// Pure-C#, NativeAOT-compatible Octopus Desktop Protocol v2 (ODP v2) client operating over any full-duplex
/// stream pair. Supports persistent 64x64 tile caching, hybrid lossless-zlib / lossy-JPEG / H.264 / CopyRect /
/// Solid tiles, <see cref="OdpClientMessageType.FrameAck"/> backpressure, dynamic resize, UTF-8 + PNG rich
/// clipboard, and audio streaming.
/// </summary>
public sealed class OdpClient : IDesktopClient
{
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly OdpClientOptions _options;
    private readonly OdpTileCache _tileCache;
    private readonly ZeroCopyFeedStream _feedStream = new();
    private ZLibStream? _persistentZlib;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly byte[] _readBuf = new byte[64 * 1024];
    private readonly byte[] _msgScratch = new byte[32];
    private readonly byte[] _writeScratch = new byte[32];
    private readonly byte[] _tileRgbScratch = new byte[OdpProtocol.TileSize * OdpProtocol.TileSize * 3];
    private readonly byte[] _tileRgbaScratch = new byte[OdpProtocol.TileSize * OdpProtocol.TileSize * 4];

    private int _readBufPos;
    private int _readBufLen;
    private OdpCapabilities _serverCaps;
    private Task? _readLoop;
    private int _disposed;

    private long _framesReceived;
    private long _bytesReceived;
    private long _solidTiles;
    private long _cacheHitTiles;
    private long _losslessTiles;
    private long _jpegTiles;
    private long _h264Frames;
    private long _copyRects;
    private long _framesAcked;

    public OdpClient(Stream input, Stream output, OdpClientOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        _input = input;
        _output = output;
        _options = options ?? new OdpClientOptions();
        _tileCache = new OdpTileCache(_options.TileCacheCapacity);
    }

    public RfbFramebuffer Framebuffer { get; } = new();
    public string DesktopName { get; private set; } = string.Empty;
    public string ProtocolName => "odp2";
    public bool SupportsRemoteResize => (_serverCaps & OdpCapabilities.DynamicResize) != 0;
    public bool SupportsRichClipboard => true;

    public event Action? FrameUpdated;
    public event Action<int, int>? DesktopResized;
    public event Action<string>? ServerClipboardReceived;
    public event Action<byte[]>? ServerClipboardImageReceived;
    public event Action<DesktopAudioPacket>? AudioPacketReceived;
    public event Action<string?>? Disconnected;

    public OdpStats GetStats() => new(
        Volatile.Read(ref _framesReceived),
        Volatile.Read(ref _bytesReceived),
        Volatile.Read(ref _solidTiles),
        Volatile.Read(ref _cacheHitTiles),
        Volatile.Read(ref _losslessTiles),
        Volatile.Read(ref _jpegTiles),
        Volatile.Read(ref _h264Frames),
        Volatile.Read(ref _copyRects),
        Volatile.Read(ref _framesAcked));

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var ct = linked.Token;

        var clientCaps = OdpCapabilities.TileCache
            | OdpCapabilities.ZlibTile
            | OdpCapabilities.FrameAck
            | OdpCapabilities.RichClipboard
            | OdpCapabilities.DynamicResize;
        if (_options.JpegDecoder is not null)
        {
            clientCaps |= OdpCapabilities.JpegTile;
        }

        if (_options.VideoDecoder is not null)
        {
            clientCaps |= OdpCapabilities.H264Stream;
        }

        if (_options.EnableAudio)
        {
            clientCaps |= OdpCapabilities.Audio;
        }

        var hello = new byte[13];
        hello[0] = (byte)OdpClientMessageType.ClientHello;
        OdpProtocol.Magic.CopyTo(hello.AsSpan(1, 4));
        BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(5, 2), OdpProtocol.Version);
        BinaryPrimitives.WriteUInt32LittleEndian(hello.AsSpan(7, 4), (uint)clientCaps);
        BinaryPrimitives.WriteUInt16LittleEndian(hello.AsSpan(11, 2), (ushort)_tileCache.Capacity);
        await WriteRawAsync(hello, ct).ConfigureAwait(false);

        var serverHello = new byte[17];
        await ReadExactAsync(serverHello, ct).ConfigureAwait(false);

        var msgType = (OdpServerMessageType)serverHello[0];
        if (msgType != OdpServerMessageType.ServerHello)
        {
            throw new IOException($"Expected ODP ServerHello (1), got {serverHello[0]}.");
        }

        if (!serverHello.AsSpan(1, 4).SequenceEqual(OdpProtocol.Magic))
        {
            throw new IOException("Invalid ODP ServerHello magic.");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(serverHello.AsSpan(5, 2));
        if (version != OdpProtocol.Version)
        {
            throw new IOException($"Unsupported ODP server version {version}; expected {OdpProtocol.Version}.");
        }

        _serverCaps = (OdpCapabilities)BinaryPrimitives.ReadUInt32LittleEndian(serverHello.AsSpan(7, 4));
        var width = BinaryPrimitives.ReadUInt16LittleEndian(serverHello.AsSpan(11, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(serverHello.AsSpan(13, 2));
        var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(serverHello.AsSpan(15, 2));
        if (nameLen > OdpProtocol.MaxDesktopNameBytes)
        {
            throw new InvalidDataException($"ODP ServerHello desktop name length {nameLen} exceeds maximum.");
        }

        if (nameLen > 0)
        {
            var nameBuf = new byte[nameLen];
            await ReadExactAsync(nameBuf, ct).ConfigureAwait(false);
            DesktopName = Encoding.UTF8.GetString(nameBuf);
        }
        else
        {
            DesktopName = string.Empty;
        }

        if (width > 0 && height > 0)
        {
            Framebuffer.Resize(width, height);
        }

        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token), CancellationToken.None);
    }

    public async Task SendPointerEventAsync(int x, int y, byte buttonMask, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var w = Math.Max(1, Framebuffer.Width);
        var h = Math.Max(1, Framebuffer.Height);
        var cx = (ushort)Math.Clamp(x, 0, w - 1);
        var cy = (ushort)Math.Clamp(y, 0, h - 1);

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = (byte)OdpClientMessageType.PointerEvent;
            BinaryPrimitives.WriteUInt16LittleEndian(_writeScratch.AsSpan(1, 2), cx);
            BinaryPrimitives.WriteUInt16LittleEndian(_writeScratch.AsSpan(3, 2), cy);
            _writeScratch[5] = buttonMask;
            await _output.WriteAsync(_writeScratch.AsMemory(0, 6), cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SendKeyEventAsync(uint keySym, bool down, CancellationToken cancellationToken = default)
    {
        if (keySym == 0 || Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = (byte)OdpClientMessageType.KeyEvent;
            BinaryPrimitives.WriteUInt32LittleEndian(_writeScratch.AsSpan(1, 4), keySym);
            _writeScratch[5] = (byte)(down ? 1 : 0);
            await _output.WriteAsync(_writeScratch.AsMemory(0, 6), cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text) || Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        return WriteLengthPrefixedAsync(OdpClientMessageType.TextEvent, Encoding.UTF8.GetBytes(text), cancellationToken);
    }

    public Task SendClientCutTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        return WriteLengthPrefixedAsync(OdpClientMessageType.ClipboardText, Encoding.UTF8.GetBytes(text ?? string.Empty), cancellationToken);
    }

    public Task SendClientClipboardImageAsync(byte[] pngBytes, CancellationToken cancellationToken = default)
    {
        if (pngBytes is null || pngBytes.Length == 0 || Volatile.Read(ref _disposed) != 0) return Task.CompletedTask;
        return WriteLengthPrefixedAsync(OdpClientMessageType.ClipboardImage, pngBytes, cancellationToken);
    }

    public async Task RequestDesktopSizeAsync(int width, int height, CancellationToken cancellationToken = default)
    {
        if (!SupportsRemoteResize || Volatile.Read(ref _disposed) != 0) return;
        var w = Math.Clamp(width, 320, 4096);
        var h = Math.Clamp(height, 240, 2160);
        w -= w % 2;
        h -= h % 2;
        if (w == Framebuffer.Width && h == Framebuffer.Height) return;

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = (byte)OdpClientMessageType.RequestResize;
            BinaryPrimitives.WriteUInt16LittleEndian(_writeScratch.AsSpan(1, 2), (ushort)w);
            BinaryPrimitives.WriteUInt16LittleEndian(_writeScratch.AsSpan(3, 2), (ushort)h);
            await _output.WriteAsync(_writeScratch.AsMemory(0, 5), cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public async Task SendQualityHintAsync(byte jpegQuality, ushort targetFps, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = (byte)OdpClientMessageType.QualityHint;
            _writeScratch[1] = Math.Clamp(jpegQuality, (byte)1, (byte)9);
            BinaryPrimitives.WriteUInt16LittleEndian(_writeScratch.AsSpan(2, 2), targetFps);
            await _output.WriteAsync(_writeScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        string? disconnectReason = null;
        var inFrame = false;
        var hasVisualChange = false;
        var currentFrameId = 0u;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await ReadExactAsync(_msgScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                var msgType = (OdpServerMessageType)_msgScratch[0];

                switch (msgType)
                {
                    case OdpServerMessageType.FrameBegin:
                        await ReadExactAsync(_msgScratch.AsMemory(0, 6), cancellationToken).ConfigureAwait(false);
                        currentFrameId = BinaryPrimitives.ReadUInt32LittleEndian(_msgScratch.AsSpan(0, 4));
                        inFrame = true;
                        hasVisualChange = false;
                        break;

                    case OdpServerMessageType.TileSolid:
                        await HandleTileSolidAsync(cancellationToken).ConfigureAwait(false);
                        hasVisualChange = true;
                        break;

                    case OdpServerMessageType.TileCacheHit:
                        await HandleTileCacheHitAsync(cancellationToken).ConfigureAwait(false);
                        hasVisualChange = true;
                        break;

                    case OdpServerMessageType.TileCopyRect:
                        await HandleTileCopyRectAsync(cancellationToken).ConfigureAwait(false);
                        hasVisualChange = true;
                        break;

                    case OdpServerMessageType.TileLosslessZlib:
                        await HandleTileLosslessZlibAsync(cancellationToken).ConfigureAwait(false);
                        hasVisualChange = true;
                        break;

                    case OdpServerMessageType.TileLossyJpeg:
                        await HandleTileLossyJpegAsync(cancellationToken).ConfigureAwait(false);
                        hasVisualChange = true;
                        break;

                    case OdpServerMessageType.TileH264:
                        await HandleTileH264Async(cancellationToken).ConfigureAwait(false);
                        hasVisualChange = true;
                        break;

                    case OdpServerMessageType.FrameEnd:
                        await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
                        var endFrameId = BinaryPrimitives.ReadUInt32LittleEndian(_msgScratch.AsSpan(0, 4));
                        var ackFrameId = inFrame ? currentFrameId : endFrameId;
                        inFrame = false;

                        if (hasVisualChange)
                        {
                            Framebuffer.CommitFrame();
                            Interlocked.Increment(ref _framesReceived);
                            hasVisualChange = false;
                            FrameUpdated?.Invoke();
                        }

                        if ((_serverCaps & OdpCapabilities.FrameAck) != 0)
                        {
                            var rtt = _options.RttProvider?.Invoke();
                            var rttMs = rtt is { } ts && ts >= TimeSpan.Zero
                                ? (uint)Math.Min(uint.MaxValue, ts.TotalMilliseconds)
                                : 0u;
                            await SendFrameAckAsync(ackFrameId, queueDepth: 0, rttMs, cancellationToken).ConfigureAwait(false);
                        }

                        break;

                    case OdpServerMessageType.Resize:
                        await HandleResizeAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    case OdpServerMessageType.ClipboardText:
                        await HandleClipboardTextAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    case OdpServerMessageType.ClipboardImage:
                        await HandleClipboardImageAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    case OdpServerMessageType.AudioPacket:
                        await HandleAudioPacketAsync(cancellationToken).ConfigureAwait(false);
                        break;

                    default:
                        throw new IOException($"Unknown ODP server message type {(byte)msgType}.");
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException)
        {
            disconnectReason = ex.Message;
        }
        finally
        {
            Disconnected?.Invoke(disconnectReason);
        }
    }

    private async ValueTask HandleTileSolidAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 11), cancellationToken).ConfigureAwait(false);
        var x = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(0, 2));
        var y = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(2, 2));
        var w = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(4, 2));
        var h = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(6, 2));
        var r = _msgScratch[8];
        var g = _msgScratch[9];
        var b = _msgScratch[10];

        Framebuffer.FillRect(x, y, w, h, r, g, b);
        Interlocked.Increment(ref _solidTiles);
    }

    private async ValueTask HandleTileCacheHitAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 6), cancellationToken).ConfigureAwait(false);
        var x = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(0, 2));
        var y = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(2, 2));
        var slotId = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(4, 2));

        if (!_tileCache.TryGet(slotId, out var tileRgba, out var tw, out var th))
        {
            throw new InvalidDataException($"ODP TileCacheHit referenced unpopulated slot {slotId}.");
        }

        Framebuffer.WriteTilePixels(x, y, tw, th, tileRgba);
        Interlocked.Increment(ref _cacheHitTiles);
    }

    private async ValueTask HandleTileCopyRectAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 12), cancellationToken).ConfigureAwait(false);
        var dstX = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(0, 2));
        var dstY = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(2, 2));
        var w = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(4, 2));
        var h = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(6, 2));
        var srcX = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(8, 2));
        var srcY = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(10, 2));

        Framebuffer.CopyRect(dstX, dstY, w, h, srcX, srcY);
        Interlocked.Increment(ref _copyRects);
    }

    private async ValueTask HandleTileLosslessZlibAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 14), cancellationToken).ConfigureAwait(false);
        var x = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(0, 2));
        var y = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(2, 2));
        var w = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(4, 2));
        var h = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(6, 2));
        var storeSlot = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(8, 2));
        var compressedLen = BinaryPrimitives.ReadInt32LittleEndian(_msgScratch.AsSpan(10, 4));

        if (w == 0 || h == 0)
        {
            throw new InvalidDataException($"Invalid ODP lossless tile dimensions {w}x{h}.");
        }

        if (compressedLen <= 0 || compressedLen > OdpProtocol.MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid ODP zlib payload length {compressedLen}.");
        }

        var pixelCount = w * h;
        var rawRgbLen = pixelCount * 3;
        var rawRgbaLen = pixelCount * 4;
        var useScratch = rawRgbLen <= _tileRgbScratch.Length && rawRgbaLen <= _tileRgbaScratch.Length;

        var compressed = ArrayPool<byte>.Shared.Rent(compressedLen);
        var rgbBuf = useScratch ? _tileRgbScratch : ArrayPool<byte>.Shared.Rent(rawRgbLen);
        var rgbaBuf = useScratch ? _tileRgbaScratch : ArrayPool<byte>.Shared.Rent(rawRgbaLen);
        try
        {
            await ReadExactAsync(compressed.AsMemory(0, compressedLen), cancellationToken).ConfigureAwait(false);

            _feedStream.SetSlice(compressed, 0, compressedLen);
            try
            {
                _persistentZlib ??= new ZLibStream(_feedStream, CompressionMode.Decompress, leaveOpen: true);
                _persistentZlib.ReadExactly(rgbBuf.AsSpan(0, rawRgbLen));
            }
            finally
            {
                _feedStream.ClearSlice();
            }

            var rgbaSpan = rgbaBuf.AsSpan(0, rawRgbaLen);
            RfbPixelUtils.ExpandRgb24ToRgba32(rgbBuf.AsSpan(0, rawRgbLen), rgbaSpan, pixelCount);

            if (storeSlot != OdpProtocol.NoCacheSlot
                && storeSlot < _tileCache.Capacity
                && w <= OdpProtocol.TileSize
                && h <= OdpProtocol.TileSize)
            {
                _tileCache.Store(storeSlot, rgbaSpan, w, h);
            }

            Framebuffer.WriteTilePixels(x, y, w, h, rgbaSpan);
            Interlocked.Increment(ref _losslessTiles);
        }
        finally
        {
            if (!useScratch)
            {
                ArrayPool<byte>.Shared.Return(rgbaBuf);
                ArrayPool<byte>.Shared.Return(rgbBuf);
            }

            ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    private async ValueTask HandleTileLossyJpegAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 12), cancellationToken).ConfigureAwait(false);
        var x = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(0, 2));
        var y = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(2, 2));
        var w = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(4, 2));
        var h = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(6, 2));
        var jpegLen = BinaryPrimitives.ReadInt32LittleEndian(_msgScratch.AsSpan(8, 4));

        if (jpegLen <= 0 || jpegLen > OdpProtocol.MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid ODP JPEG payload length {jpegLen}.");
        }

        var jpegBytes = new byte[jpegLen];
        await ReadExactAsync(jpegBytes, cancellationToken).ConfigureAwait(false);
        if (_options.JpegDecoder is null)
        {
            throw new InvalidDataException("Received ODP JPEG tile without a configured JPEG decoder.");
        }

        var ok = Framebuffer.WriteJpegRect(x, y, w, h, writeRow => _options.JpegDecoder(jpegBytes, w, h, writeRow));
        if (!ok)
        {
            throw new InvalidDataException($"Failed to decode ODP JPEG tile ({w}x{h}, {jpegLen} bytes).");
        }

        Interlocked.Increment(ref _jpegTiles);
    }

    private async ValueTask HandleTileH264Async(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 13), cancellationToken).ConfigureAwait(false);
        var x = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(0, 2));
        var y = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(2, 2));
        var w = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(4, 2));
        var h = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(6, 2));
        var annexBLen = BinaryPrimitives.ReadInt32LittleEndian(_msgScratch.AsSpan(9, 4));

        if (annexBLen <= 0 || annexBLen > OdpProtocol.MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid ODP H.264 payload length {annexBLen}.");
        }

        var annexB = ArrayPool<byte>.Shared.Rent(annexBLen);
        try
        {
            await ReadExactAsync(annexB.AsMemory(0, annexBLen), cancellationToken).ConfigureAwait(false);
            if (_options.VideoDecoder is null)
            {
                throw new InvalidDataException("Received ODP H.264 frame without a configured video decoder.");
            }

            var ok = Framebuffer.WriteJpegRect(
                x,
                y,
                w,
                h,
                writeRow => _options.VideoDecoder.DecodeAccessUnit(annexB.AsSpan(0, annexBLen), w, h, writeRow));
            if (!ok)
            {
                throw new InvalidDataException($"Failed to decode ODP H.264 access unit ({w}x{h}, {annexBLen} bytes).");
            }

            Interlocked.Increment(ref _h264Frames);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(annexB);
        }
    }

    private async ValueTask HandleResizeAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
        var width = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(0, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(_msgScratch.AsSpan(2, 2));
        if (width == 0 || height == 0) return;

        _options.VideoDecoder?.Reset();
        Framebuffer.Resize(width, height);
        Framebuffer.CommitFrame();
        DesktopResized?.Invoke(width, height);
        FrameUpdated?.Invoke();
    }

    private async ValueTask HandleClipboardTextAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadInt32LittleEndian(_msgScratch.AsSpan(0, 4));
        if (len < 0 || len > OdpProtocol.MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid ODP clipboard text length {len}.");
        }

        if (len == 0)
        {
            ServerClipboardReceived?.Invoke(string.Empty);
            return;
        }

        var buf = ArrayPool<byte>.Shared.Rent(len);
        try
        {
            await ReadExactAsync(buf.AsMemory(0, len), cancellationToken).ConfigureAwait(false);
            var text = Encoding.UTF8.GetString(buf, 0, len);
            ServerClipboardReceived?.Invoke(text);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private async ValueTask HandleClipboardImageAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadInt32LittleEndian(_msgScratch.AsSpan(0, 4));
        if (len <= 0 || len > OdpProtocol.MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid ODP clipboard image length {len}.");
        }

        var pngBytes = new byte[len];
        await ReadExactAsync(pngBytes, cancellationToken).ConfigureAwait(false);
        ServerClipboardImageReceived?.Invoke(pngBytes);
    }

    private async ValueTask HandleAudioPacketAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 10), cancellationToken).ConfigureAwait(false);
        var codec = (DesktopAudioCodec)_msgScratch[0];
        var sampleRate = BinaryPrimitives.ReadInt32LittleEndian(_msgScratch.AsSpan(1, 4));
        var channels = _msgScratch[5];
        var payloadLen = BinaryPrimitives.ReadInt32LittleEndian(_msgScratch.AsSpan(6, 4));
        if (payloadLen < 0 || payloadLen > OdpProtocol.MaxPayloadBytes)
        {
            throw new InvalidDataException($"Invalid ODP audio payload length {payloadLen}.");
        }

        var payload = payloadLen > 0 ? new byte[payloadLen] : [];
        if (payloadLen > 0)
        {
            await ReadExactAsync(payload, cancellationToken).ConfigureAwait(false);
        }

        if (_options.EnableAudio)
        {
            AudioPacketReceived?.Invoke(new DesktopAudioPacket(codec, sampleRate, channels, payload));
        }
    }

    private async ValueTask SendFrameAckAsync(uint frameId, ushort queueDepth, uint rttMs, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = (byte)OdpClientMessageType.FrameAck;
            BinaryPrimitives.WriteUInt32LittleEndian(_writeScratch.AsSpan(1, 4), frameId);
            BinaryPrimitives.WriteUInt16LittleEndian(_writeScratch.AsSpan(5, 2), queueDepth);
            BinaryPrimitives.WriteUInt32LittleEndian(_writeScratch.AsSpan(7, 4), rttMs);
            Interlocked.Increment(ref _framesAcked);
            await _output.WriteAsync(_writeScratch.AsMemory(0, 11), cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task WriteLengthPrefixedAsync(OdpClientMessageType msgType, byte[] payload, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(payload.Length, OdpProtocol.MaxPayloadBytes, nameof(payload));

        var total = 5 + payload.Length;
        var buf = ArrayPool<byte>.Shared.Rent(total);
        try
        {
            buf[0] = (byte)msgType;
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(1, 4), payload.Length);
            if (payload.Length > 0)
            {
                payload.CopyTo(buf.AsSpan(5, payload.Length));
            }

            await WriteRawAsync(buf.AsMemory(0, total), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private async Task WriteRawAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            await _output.WriteAsync(data, cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async ValueTask ReadExactAsync(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var avail = _readBufLen - _readBufPos;
            if (avail > 0)
            {
                var take = Math.Min(avail, buffer.Length - offset);
                _readBuf.AsMemory(_readBufPos, take).CopyTo(buffer[offset..]);
                _readBufPos += take;
                offset += take;
                continue;
            }

            if (buffer.Length - offset >= _readBuf.Length)
            {
                var direct = await _input.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
                if (direct <= 0)
                {
                    throw new EndOfStreamException("ODP stream closed by peer.");
                }

                Interlocked.Add(ref _bytesReceived, direct);
                offset += direct;
                continue;
            }

            var filled = await _input.ReadAsync(_readBuf.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (filled <= 0)
            {
                throw new EndOfStreamException("ODP stream closed by peer.");
            }

            Interlocked.Add(ref _bytesReceived, filled);
            _readBufPos = 0;
            _readBufLen = filled;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_readLoop is not null)
        {
            try
            {
                await _readLoop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }

        _tileCache.Clear();
        _persistentZlib?.Dispose();
        _persistentZlib = null;
        _feedStream.Dispose();
        _writeGate.Dispose();
        _cts.Dispose();
    }
}
