using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace Octopus.Remote.Desktop;

/// <summary>Configuration for <see cref="RfbClient"/> encoding preferences, adaptive quality, and pluggable JPEG decoding.</summary>
public sealed class RfbClientOptions
{
    /// <summary>Optional NativeAOT-safe JPEG decoder enabling RFB Tight+JPEG rectangles (5-15× smaller web/media frames).</summary>
    public RfbJpegDecoder? JpegDecoder { get; init; }

    /// <summary>Tight JPEG quality level (0 = smallest, 9 = highest; default 6).</summary>
    public int JpegQualityLevel { get; init; } = 6;

    /// <summary>Tight/ZRLE zlib compression level (0 = fastest, 9 = smallest; default 2 for low-latency 60 FPS).</summary>
    public int CompressionLevel { get; init; } = 2;

    /// <summary>When true, advertises RichCursor (-239) so the server stops baking cursor sprites into the framebuffer.</summary>
    public bool HideRemoteCursor { get; init; } = true;

    /// <summary>When true, advertises Tight encoding even without a JPEG decoder (for Fill/Basic/Palette/Gradient rects).</summary>
    public bool EnableTightWithoutJpeg { get; init; }

    /// <summary>Optional transport RTT provider (e.g. <c>RemoteConnection.LastRtt</c>) for RDP-style adaptive quality.</summary>
    public Func<TimeSpan?>? RttProvider { get; init; }

    /// <summary>When true and <see cref="RttProvider"/> is supplied, dynamically adjusts JPEG quality and zlib level by RTT.</summary>
    public bool EnableAdaptiveQuality { get; init; } = true;

    /// <summary>
    /// When true, triggers an RDP-style idle lossless refinement pass (~280ms after JPEG motion stops) so UI text
    /// sharpens to crisp lossless quality automatically.
    /// </summary>
    public bool EnableIdleLosslessRefinement { get; init; } = true;
}

/// <summary>Snapshot of lightweight RFB protocol performance counters.</summary>
public readonly record struct RfbStats(
    long FramesReceived,
    long RectsReceived,
    long BytesReceived,
    long TightRects,
    long JpegRects,
    long ZrleRects,
    long CopyRects,
    long RawRects,
    long FenceResponses,
    bool ContinuousUpdatesActive,
    bool ExtendedClipboardActive,
    int ActiveJpegQuality);

/// <summary>
/// Pure-C#, NativeAOT-compatible RFB 3.8 (VNC) client operating over any full-duplex pair of streams
/// (such as <c>RemoteDesktopStream</c> inside the E2E encrypted <c>RemoteConnection</c>).
/// Supports Tight (Fill/Basic/Palette/Gradient/JPEG), ZRLE, CopyRect, Raw, ContinuousUpdates (-313),
/// Fence (-312), RichCursor (-239), ExtendedClipboard (-1063131698 UTF-8), RTT-driven adaptive quality with
/// idle lossless refinement, DesktopSize, ExtendedDesktopSize (dynamic SetDesktopSize), pointer/wheel, and keyboard/Unicode input.
/// </summary>
public sealed class RfbClient : IDesktopClient
{
    private const int EncodingRaw = 0;
    private const int EncodingCopyRect = 1;
    private const int EncodingTight = 7;
    private const int EncodingZrle = 16;
    private const int PseudoCompressLevelBase = -256;
    private const int PseudoJpegQualityBase = -32;
    private const int PseudoRichCursor = -239;
    private const int PseudoDesktopSize = -223;
    private const int PseudoExtendedDesktopSize = -308;
    private const int PseudoFence = -312;
    private const int PseudoContinuousUpdates = -313;
    private const int PseudoExtendedClipboard = -1063131698; // 0xC0A1E5CE

    private const uint FenceFlagRequest = 0x8000_0000u;
    private const uint FenceSupportedFlagsMask = 0x0000_0007u;

    // RFB Extended Clipboard flags
    private const uint ExtClipFormatUtf8 = 1u << 0;
    private const uint ExtClipActionCaps = 1u << 24;
    private const uint ExtClipActionRequest = 1u << 25;
    private const uint ExtClipActionPeek = 1u << 26;
    private const uint ExtClipActionNotify = 1u << 27;
    private const uint ExtClipActionProvide = 1u << 28;
    private const uint ExtClipMaxUnsolicitedBytes = 1024 * 1024;
    private const long AdaptiveCooldownMs = 2000;
    private const int IdleRefinementDelayMs = 280;

    private readonly Stream _input;
    private readonly Stream _output;
    private readonly RfbClientOptions _options;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly RfbZrleDecoder _zrle = new();
    private readonly RfbTightDecoder _tight;
    private readonly Func<Memory<byte>, CancellationToken, ValueTask> _readExactDelegate;
    private readonly byte[] _readBuf = new byte[64 * 1024];
    private readonly byte[] _msgScratch = new byte[24];
    private readonly byte[] _writeScratch = new byte[80];
    private int _readBufPos;
    private int _readBufLen;

    private Task? _readLoop;
    private bool _supportsExtendedDesktopSize;
    private volatile bool _continuousUpdatesActive;
    private volatile bool _supportsExtendedClipboard;
    private uint _primaryScreenId = 1;
    private int _disposed;

    // Adaptive quality & idle lossless refinement state
    private int _activeJpegQuality;
    private int _activeCompressionLevel;
    private long _lastQualityAdjustMs;
    private volatile bool _refinementPending;
    private volatile bool _refinementActive;
    private Timer? _idleRefineTimer;
    private string _lastClientClipboard = "";

    private long _framesReceived;
    private long _rectsReceived;
    private long _bytesReceived;
    private long _tightRects;
    private long _jpegRects;
    private long _zrleRects;
    private long _copyRects;
    private long _rawRects;
    private long _fenceResponses;

    public RfbClient(Stream input, Stream output, RfbClientOptions? options = null)
    {
        _input = input;
        _output = output;
        _options = options ?? new RfbClientOptions();
        _activeJpegQuality = Math.Clamp(_options.JpegQualityLevel, 0, 9);
        _activeCompressionLevel = Math.Clamp(_options.CompressionLevel, 0, 9);
        _tight = new RfbTightDecoder(_options.JpegDecoder);
        _readExactDelegate = ReadExactAsync;
    }

    public RfbFramebuffer Framebuffer { get; } = new();
    public string DesktopName { get; private set; } = "";
    public string ProtocolName => "rfb";
    public bool SupportsRemoteResize => _supportsExtendedDesktopSize;
    public bool SupportsRichClipboard => _supportsExtendedClipboard;
    public bool ContinuousUpdatesActive => _continuousUpdatesActive;

    public RfbStats GetStats() => new(
        Volatile.Read(ref _framesReceived),
        Volatile.Read(ref _rectsReceived),
        Volatile.Read(ref _bytesReceived),
        Volatile.Read(ref _tightRects),
        Volatile.Read(ref _jpegRects),
        Volatile.Read(ref _zrleRects),
        Volatile.Read(ref _copyRects),
        Volatile.Read(ref _rawRects),
        Volatile.Read(ref _fenceResponses),
        _continuousUpdatesActive,
        _supportsExtendedClipboard,
        Volatile.Read(ref _activeJpegQuality));

    public event Action? FrameUpdated;
    public event Action<int, int>? DesktopResized;
    public event Action<string>? ServerClipboardReceived;
    public event Action<byte[]>? ServerClipboardImageReceived
    {
        add { }
        remove { }
    }
    public event Action<DesktopAudioPacket>? AudioPacketReceived
    {
        add { }
        remove { }
    }
    public event Action<string?>? Disconnected;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
        var ct = linked.Token;

        // 1. ProtocolVersion handshake (12 bytes: "RFB 003.008\n")
        var versionBuf = new byte[12];
        await ReadExactAsync(versionBuf, ct).ConfigureAwait(false);
        var serverVersion = Encoding.ASCII.GetString(versionBuf);
        if (!serverVersion.StartsWith("RFB ", StringComparison.Ordinal))
        {
            throw new IOException($"Unexpected RFB server banner: '{serverVersion.Trim()}'.");
        }

        var minor = serverVersion.Length >= 11 && int.TryParse(serverVersion.AsSpan(8, 3), out var m) ? m : 8;
        var replyVersion = minor >= 8 ? "RFB 003.008\n" : (minor >= 7 ? "RFB 003.007\n" : "RFB 003.003\n");
        await WriteRawAsync(Encoding.ASCII.GetBytes(replyVersion), ct).ConfigureAwait(false);

        // 2. Security negotiation (local Xvnc inside E2E channel advertises SecurityType.None = 1)
        if (minor >= 7)
        {
            var countBuf = new byte[1];
            await ReadExactAsync(countBuf, ct).ConfigureAwait(false);
            var typeCount = countBuf[0];
            if (typeCount == 0)
            {
                var reason = await ReadReasonStringAsync(ct).ConfigureAwait(false);
                throw new IOException($"RFB server rejected connection: {reason}");
            }

            var types = new byte[typeCount];
            await ReadExactAsync(types, ct).ConfigureAwait(false);
            if (!types.Contains((byte)1))
            {
                throw new IOException("RFB server did not offer SecurityType None inside encrypted tunnel.");
            }

            await WriteRawAsync(new byte[] { 1 }, ct).ConfigureAwait(false);

            if (minor >= 8)
            {
                var resultBuf = new byte[4];
                await ReadExactAsync(resultBuf, ct).ConfigureAwait(false);
                var status = BinaryPrimitives.ReadUInt32BigEndian(resultBuf);
                if (status != 0)
                {
                    var reason = await ReadReasonStringAsync(ct).ConfigureAwait(false);
                    throw new IOException($"RFB authentication failed: {reason}");
                }
            }
        }
        else
        {
            var secBuf = new byte[4];
            await ReadExactAsync(secBuf, ct).ConfigureAwait(false);
            var secType = BinaryPrimitives.ReadUInt32BigEndian(secBuf);
            if (secType != 1)
            {
                throw new IOException($"Unsupported RFB 3.3 security type {secType}.");
            }
        }

        // 3. ClientInit (shared = 1)
        await WriteRawAsync(new byte[] { 1 }, ct).ConfigureAwait(false);

        // 4. ServerInit (24 bytes header + name)
        var initBuf = new byte[24];
        await ReadExactAsync(initBuf, ct).ConfigureAwait(false);
        var width = BinaryPrimitives.ReadUInt16BigEndian(initBuf.AsSpan(0, 2));
        var height = BinaryPrimitives.ReadUInt16BigEndian(initBuf.AsSpan(2, 2));
        var nameLen = BinaryPrimitives.ReadUInt32BigEndian(initBuf.AsSpan(20, 4));
        if (nameLen > 0 && nameLen <= 4096)
        {
            var nameBuf = new byte[nameLen];
            await ReadExactAsync(nameBuf, ct).ConfigureAwait(false);
            DesktopName = Encoding.UTF8.GetString(nameBuf);
        }

        Framebuffer.Resize(width, height);

        // 5. SetPixelFormat: 32bpp, depth 24, little-endian, true-color, R=0, G=8, B=16 (direct RGBA8888 layout!)
        var pixelFormat = new byte[20];
        pixelFormat[0] = 0; // SetPixelFormat
        pixelFormat[4] = 32; // bits-per-pixel
        pixelFormat[5] = 24; // depth
        pixelFormat[6] = 0; // big-endian-flag = false (little-endian)
        pixelFormat[7] = 1; // true-colour-flag = true
        BinaryPrimitives.WriteUInt16BigEndian(pixelFormat.AsSpan(8, 2), 255); // red-max
        BinaryPrimitives.WriteUInt16BigEndian(pixelFormat.AsSpan(10, 2), 255); // green-max
        BinaryPrimitives.WriteUInt16BigEndian(pixelFormat.AsSpan(12, 2), 255); // blue-max
        pixelFormat[14] = 0; // red-shift
        pixelFormat[15] = 8; // green-shift
        pixelFormat[16] = 16; // blue-shift
        await WriteRawAsync(pixelFormat, ct).ConfigureAwait(false);

        // 6. SetEncodings (Tight+JPEG when decoder provided, ZRLE, CopyRect, Raw, ContinuousUpdates, Fence, Cursor, ExtClip, Resize)
        await SendSetEncodingsAsync(preferLosslessZrle: false, ct).ConfigureAwait(false);

        // 7. Request initial full framebuffer and start pump loop
        await SendFramebufferUpdateRequestAsync(incremental: false, 0, 0, width, height, ct).ConfigureAwait(false);
        _readLoop = Task.Run(() => ReadLoopAsync(_cts.Token), CancellationToken.None);
    }

    private Task SendSetEncodingsAsync(bool preferLosslessZrle, CancellationToken cancellationToken)
    {
        var encodings = BuildPreferredEncodings(preferLosslessZrle);
        var encMsg = new byte[4 + (encodings.Count * 4)];
        encMsg[0] = 2; // SetEncodings
        BinaryPrimitives.WriteUInt16BigEndian(encMsg.AsSpan(2, 2), (ushort)encodings.Count);
        for (var i = 0; i < encodings.Count; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(encMsg.AsSpan(4 + (i * 4), 4), encodings[i]);
        }

        return WriteRawAsync(encMsg, cancellationToken);
    }

    private List<int> BuildPreferredEncodings(bool preferLosslessZrle)
    {
        var list = new List<int>(13);
        var hasJpeg = _options.JpegDecoder is not null;
        if (!preferLosslessZrle && (hasJpeg || _options.EnableTightWithoutJpeg))
        {
            list.Add(EncodingTight);
        }

        list.Add(EncodingZrle);
        if (preferLosslessZrle && (hasJpeg || _options.EnableTightWithoutJpeg))
        {
            list.Add(EncodingTight);
        }

        list.Add(EncodingCopyRect);
        list.Add(EncodingRaw);
        list.Add(PseudoCompressLevelBase + Math.Clamp(Volatile.Read(ref _activeCompressionLevel), 0, 9));
        if (hasJpeg && !preferLosslessZrle)
        {
            list.Add(PseudoJpegQualityBase + Math.Clamp(Volatile.Read(ref _activeJpegQuality), 0, 9));
        }

        if (_options.HideRemoteCursor)
        {
            list.Add(PseudoRichCursor);
        }

        list.Add(PseudoContinuousUpdates);
        list.Add(PseudoFence);
        list.Add(PseudoExtendedClipboard);
        list.Add(PseudoExtendedDesktopSize);
        list.Add(PseudoDesktopSize);
        return list;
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
            _writeScratch[0] = 5; // PointerEvent
            _writeScratch[1] = buttonMask;
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(2, 2), cx);
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(4, 2), cy);
            await _output.WriteAsync(_writeScratch.AsMemory(0, 6), cancellationToken).ConfigureAwait(false);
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
            _writeScratch[0] = 4; // KeyEvent
            _writeScratch[1] = (byte)(down ? 1 : 0);
            _writeScratch[2] = 0;
            _writeScratch[3] = 0;
            BinaryPrimitives.WriteUInt32BigEndian(_writeScratch.AsSpan(4, 4), keySym);
            await _output.WriteAsync(_writeScratch.AsMemory(0, 8), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Sends a string as sequential Unicode KeySym press/release pairs in a single coalesced write.</summary>
    public async Task SendTextAsync(string text, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text) || Volatile.Read(ref _disposed) != 0) return;
        var maxBytes = text.Length * 16;
        var buf = ArrayPool<byte>.Shared.Rent(maxBytes);
        try
        {
            var offset = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                var sym = RfbKeySyms.FromRune(rune);
                if (sym == 0) continue;
                buf[offset] = 4;
                buf[offset + 1] = 1;
                buf[offset + 2] = 0;
                buf[offset + 3] = 0;
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(offset + 4, 4), sym);
                offset += 8;

                buf[offset] = 4;
                buf[offset + 1] = 0;
                buf[offset + 2] = 0;
                buf[offset + 3] = 0;
                BinaryPrimitives.WriteUInt32BigEndian(buf.AsSpan(offset + 4, 4), sym);
                offset += 8;
            }

            if (offset > 0)
            {
                await WriteRawAsync(buf.AsMemory(0, offset), cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public Task SendClientCutTextAsync(string text, CancellationToken cancellationToken = default)
    {
        var safeText = text ?? string.Empty;
        _lastClientClipboard = safeText;
        if (_supportsExtendedClipboard)
        {
            return SendExtendedClipboardProvideUtf8Async(safeText, cancellationToken);
        }

        var latin1 = Encoding.Latin1.GetBytes(safeText);
        var msg = new byte[8 + latin1.Length];
        msg[0] = 6; // ClientCutText
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(4, 4), (uint)latin1.Length);
        latin1.CopyTo(msg.AsSpan(8));
        return WriteRawAsync(msg, cancellationToken);
    }

    public Task SendClientClipboardImageAsync(byte[] pngBytes, CancellationToken cancellationToken = default)
    {
        _ = pngBytes;
        _ = cancellationToken;
        return Task.CompletedTask;
    }

    /// <summary>Requests a dynamic remote framebuffer resize via RFB <c>SetDesktopSize</c> (message 251).</summary>
    public Task RequestDesktopSizeAsync(int width, int height, CancellationToken cancellationToken = default)
    {
        if (!_supportsExtendedDesktopSize) return Task.CompletedTask;
        var w = Math.Clamp(width, 640, 2560);
        var h = Math.Clamp(height, 480, 1600);
        w -= w % 2;
        h -= h % 2;
        if (w == Framebuffer.Width && h == Framebuffer.Height) return Task.CompletedTask;

        // Message 251: 1B type + 1B pad + 2B w + 2B h + 1B numScreens + 1B pad + 16B screen descriptor
        var msg = new byte[24];
        msg[0] = 251;
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(2, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(4, 2), (ushort)h);
        msg[6] = 1; // 1 screen
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(8, 4), _primaryScreenId);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(12, 2), 0); // x
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(14, 2), 0); // y
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(16, 2), (ushort)w);
        BinaryPrimitives.WriteUInt16BigEndian(msg.AsSpan(18, 2), (ushort)h);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(20, 4), 0); // flags
        return WriteRawAsync(msg, cancellationToken);
    }

    private Task SendExtendedClipboardCapsAsync(CancellationToken cancellationToken)
    {
        // Extended ClientCutText: negative length (-8), 4B flags (Caps + all actions + UTF-8), 4B max UTF-8 size.
        var msg = new byte[8 + 8];
        msg[0] = 6;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(4, 4), -8);
        var flags = ExtClipActionCaps | ExtClipActionRequest | ExtClipActionPeek | ExtClipActionNotify | ExtClipActionProvide | ExtClipFormatUtf8;
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(8, 4), flags);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(12, 4), ExtClipMaxUnsolicitedBytes);
        return WriteRawAsync(msg, cancellationToken);
    }

    private Task SendExtendedClipboardRequestUtf8Async(CancellationToken cancellationToken)
    {
        var msg = new byte[8 + 4];
        msg[0] = 6;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(4, 4), -4);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(8, 4), ExtClipActionRequest | ExtClipFormatUtf8);
        return WriteRawAsync(msg, cancellationToken);
    }

    private Task SendExtendedClipboardProvideUtf8Async(string text, CancellationToken cancellationToken)
    {
        var utf8 = Encoding.UTF8.GetBytes(text);
        var raw = new byte[4 + utf8.Length + 1];
        // TigerVNC ExtendedClipboard UTF-8 format includes trailing NUL in its length prefix.
        BinaryPrimitives.WriteUInt32BigEndian(raw.AsSpan(0, 4), (uint)(utf8.Length + 1));
        utf8.CopyTo(raw.AsSpan(4));
        raw[4 + utf8.Length] = 0;

        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zs.Write(raw);
                zs.Flush();
            }

            compressed = ms.ToArray();
        }

        var payloadLen = 4 + compressed.Length;
        var msg = new byte[8 + payloadLen];
        msg[0] = 6;
        BinaryPrimitives.WriteInt32BigEndian(msg.AsSpan(4, 4), -payloadLen);
        BinaryPrimitives.WriteUInt32BigEndian(msg.AsSpan(8, 4), ExtClipActionProvide | ExtClipFormatUtf8);
        compressed.CopyTo(msg.AsSpan(12));
        return WriteRawAsync(msg, cancellationToken);
    }

    private async Task SendFramebufferUpdateRequestAsync(bool incremental, int x, int y, int width, int height, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = 3; // FramebufferUpdateRequest
            _writeScratch[1] = (byte)(incremental ? 1 : 0);
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(2, 2), (ushort)Math.Max(0, x));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(4, 2), (ushort)Math.Max(0, y));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(6, 2), (ushort)Math.Max(1, width));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(8, 2), (ushort)Math.Max(1, height));
            await _output.WriteAsync(_writeScratch.AsMemory(0, 10), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task SendEnableContinuousUpdatesAsync(bool enable, int x, int y, int width, int height, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = 150; // EnableContinuousUpdates
            _writeScratch[1] = (byte)(enable ? 1 : 0);
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(2, 2), (ushort)Math.Max(0, x));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(4, 2), (ushort)Math.Max(0, y));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(6, 2), (ushort)Math.Max(1, width));
            BinaryPrimitives.WriteUInt16BigEndian(_writeScratch.AsSpan(8, 2), (ushort)Math.Max(1, height));
            await _output.WriteAsync(_writeScratch.AsMemory(0, 10), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task SendFenceResponseAsync(uint flags, byte[] payload, int payloadLength, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            _writeScratch[0] = 248; // Fence
            _writeScratch[1] = 0;
            _writeScratch[2] = 0;
            _writeScratch[3] = 0;
            BinaryPrimitives.WriteUInt32BigEndian(_writeScratch.AsSpan(4, 4), flags & FenceSupportedFlagsMask);
            _writeScratch[8] = (byte)payloadLength;
            if (payloadLength > 0)
            {
                payload.AsSpan(0, payloadLength).CopyTo(_writeScratch.AsSpan(9, payloadLength));
            }

            await _output.WriteAsync(_writeScratch.AsMemory(0, 9 + payloadLength), cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken cancellationToken)
    {
        string? disconnectReason = null;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await ReadExactAsync(_msgScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                switch (_msgScratch[0])
                {
                    case 0: // FramebufferUpdate
                        await HandleFramebufferUpdateAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case 1: // SetColourMapEntries
                        await SkipColourMapEntriesAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case 2: // Bell
                        break;
                    case 3: // ServerCutText (legacy Latin-1 or ExtendedClipboard UTF-8)
                        await HandleServerCutTextAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    case 150: // EndOfContinuousUpdates (TigerVNC signals support & completion; re-enable immediately)
                        _continuousUpdatesActive = true;
                        await SendEnableContinuousUpdatesAsync(
                            enable: true,
                            0,
                            0,
                            Framebuffer.Width,
                            Framebuffer.Height,
                            cancellationToken).ConfigureAwait(false);
                        break;
                    case 248: // Fence (TigerVNC congestion-control & RTT pacing)
                        await HandleFenceAsync(cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        throw new IOException($"Unknown RFB server message type {_msgScratch[0]}.");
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

    private async Task HandleFenceAsync(CancellationToken cancellationToken)
    {
        // 3B padding + 4B flags + 1B payload length
        await ReadExactAsync(_msgScratch.AsMemory(0, 8), cancellationToken).ConfigureAwait(false);
        var flags = BinaryPrimitives.ReadUInt32BigEndian(_msgScratch.AsSpan(3, 4));
        var payloadLen = (int)_msgScratch[7];
        if (payloadLen > 64)
        {
            throw new InvalidDataException($"Invalid RFB Fence payload length {payloadLen}.");
        }

        var payload = ArrayPool<byte>.Shared.Rent(Math.Max(1, payloadLen));
        try
        {
            if (payloadLen > 0)
            {
                await ReadExactAsync(payload.AsMemory(0, payloadLen), cancellationToken).ConfigureAwait(false);
            }

            if ((flags & FenceFlagRequest) != 0)
            {
                await SendFenceResponseAsync(flags, payload, payloadLen, cancellationToken).ConfigureAwait(false);
                Interlocked.Increment(ref _fenceResponses);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    private async Task HandleFramebufferUpdateAsync(CancellationToken cancellationToken)
    {
        await ReadExactAsync(_msgScratch.AsMemory(0, 3), cancellationToken).ConfigureAwait(false);
        var rectCount = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(1, 2));
        var resized = false;
        var hasVisualChange = false;
        var frameHadJpeg = false;

        for (var i = 0; i < rectCount; i++)
        {
            await ReadExactAsync(_msgScratch.AsMemory(0, 12), cancellationToken).ConfigureAwait(false);
            var rx = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(0, 2));
            var ry = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(2, 2));
            var rw = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(4, 2));
            var rh = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(6, 2));
            var encoding = BinaryPrimitives.ReadInt32BigEndian(_msgScratch.AsSpan(8, 4));
            Interlocked.Increment(ref _rectsReceived);

            switch (encoding)
            {
                case EncodingRaw:
                {
                    var byteLen = rw * rh * 4;
                    if (byteLen > 0)
                    {
                        var raw = ArrayPool<byte>.Shared.Rent(byteLen);
                        try
                        {
                            await ReadExactAsync(raw.AsMemory(0, byteLen), cancellationToken).ConfigureAwait(false);
                            Framebuffer.WriteRawRect(rx, ry, rw, rh, raw.AsSpan(0, byteLen));
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(raw);
                        }
                    }

                    Interlocked.Increment(ref _rawRects);
                    hasVisualChange = true;
                    break;
                }
                case EncodingCopyRect:
                {
                    await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
                    var sx = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(0, 2));
                    var sy = BinaryPrimitives.ReadUInt16BigEndian(_msgScratch.AsSpan(2, 2));
                    Framebuffer.CopyRect(rx, ry, rw, rh, sx, sy);
                    Interlocked.Increment(ref _copyRects);
                    hasVisualChange = true;
                    break;
                }
                case EncodingTight:
                {
                    var wasJpeg = await _tight.DecodeRectAsync(
                        _readExactDelegate,
                        rx,
                        ry,
                        rw,
                        rh,
                        Framebuffer,
                        cancellationToken).ConfigureAwait(false);
                    Interlocked.Increment(ref _tightRects);
                    if (wasJpeg)
                    {
                        Interlocked.Increment(ref _jpegRects);
                        frameHadJpeg = true;
                    }

                    hasVisualChange = true;
                    break;
                }
                case EncodingZrle:
                {
                    await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
                    var compressedLen = BinaryPrimitives.ReadInt32BigEndian(_msgScratch.AsSpan(0, 4));
                    if (compressedLen < 0 || compressedLen > 64 * 1024 * 1024)
                    {
                        throw new InvalidDataException($"Invalid ZRLE length {compressedLen}.");
                    }

                    var compressed = ArrayPool<byte>.Shared.Rent(compressedLen);
                    try
                    {
                        await ReadExactAsync(compressed.AsMemory(0, compressedLen), cancellationToken).ConfigureAwait(false);
                        _zrle.DecodeRect(compressed, 0, compressedLen, rx, ry, rw, rh, Framebuffer);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(compressed);
                    }

                    Interlocked.Increment(ref _zrleRects);
                    hasVisualChange = true;
                    break;
                }
                case PseudoRichCursor:
                {
                    // Skip server cursor bitmap (w*h*4) + 1-bit transparency mask (((w+7)/8)*h); client draws native/virtual cursor.
                    var cursorBytes = (rw * rh * 4) + (((rw + 7) / 8) * rh);
                    if (cursorBytes > 0)
                    {
                        await SkipExactAsync(cursorBytes, cancellationToken).ConfigureAwait(false);
                    }

                    break;
                }
                case PseudoDesktopSize:
                {
                    if (rw > 0 && rh > 0)
                    {
                        Framebuffer.Resize(rw, rh);
                        resized = true;
                    }

                    break;
                }
                case PseudoExtendedDesktopSize:
                {
                    _supportsExtendedDesktopSize = true;
                    await ReadExactAsync(_msgScratch.AsMemory(0, 4), cancellationToken).ConfigureAwait(false);
                    var screenCount = _msgScratch[0];
                    if (screenCount > 0)
                    {
                        var screensBuf = ArrayPool<byte>.Shared.Rent(screenCount * 16);
                        try
                        {
                            await ReadExactAsync(screensBuf.AsMemory(0, screenCount * 16), cancellationToken).ConfigureAwait(false);
                            _primaryScreenId = BinaryPrimitives.ReadUInt32BigEndian(screensBuf.AsSpan(0, 4));
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(screensBuf);
                        }
                    }

                    if (rw > 0 && rh > 0 && (rw != Framebuffer.Width || rh != Framebuffer.Height))
                    {
                        Framebuffer.Resize(rw, rh);
                        resized = true;
                    }

                    break;
                }
                default:
                    throw new IOException($"Unsupported RFB rectangle encoding {encoding}.");
            }
        }

        if (hasVisualChange || resized)
        {
            Framebuffer.CommitFrame();
            Interlocked.Increment(ref _framesReceived);
            if (resized)
            {
                DesktopResized?.Invoke(Framebuffer.Width, Framebuffer.Height);
            }

            FrameUpdated?.Invoke();
        }

        // If an idle lossless refinement pass just landed, immediately restore Tight+JPEG for future motion.
        if (_refinementActive && hasVisualChange && !frameHadJpeg)
        {
            _refinementActive = false;
            await SendSetEncodingsAsync(preferLosslessZrle: false, cancellationToken).ConfigureAwait(false);
        }
        else if (frameHadJpeg && _options.EnableIdleLosslessRefinement && _options.JpegDecoder is not null)
        {
            ArmIdleLosslessRefinement();
        }

        await MaybeAdaptQualityAsync(cancellationToken).ConfigureAwait(false);

        if (_continuousUpdatesActive)
        {
            // When continuous updates are active, only re-register the region after a resize (zero per-frame RTT stall!).
            if (resized)
            {
                await SendEnableContinuousUpdatesAsync(
                    enable: true,
                    0,
                    0,
                    Framebuffer.Width,
                    Framebuffer.Height,
                    cancellationToken).ConfigureAwait(false);
                await SendFramebufferUpdateRequestAsync(
                    incremental: false,
                    0,
                    0,
                    Framebuffer.Width,
                    Framebuffer.Height,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        else
        {
            // Legacy stop-and-wait fallback for servers that do not support ContinuousUpdates (-313).
            await SendFramebufferUpdateRequestAsync(
                incremental: !resized,
                0,
                0,
                Framebuffer.Width,
                Framebuffer.Height,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task MaybeAdaptQualityAsync(CancellationToken cancellationToken)
    {
        if (!_options.EnableAdaptiveQuality || _options.JpegDecoder is null || _options.RttProvider is null) return;
        if (_refinementActive) return;

        var now = Environment.TickCount64;
        if (now - _lastQualityAdjustMs < AdaptiveCooldownMs) return;

        var rtt = _options.RttProvider();
        if (rtt is null || rtt.Value <= TimeSpan.Zero) return;

        var ms = rtt.Value.TotalMilliseconds;
        var (targetQuality, targetCompress) = ms switch
        {
            < 45 => (8, 1),
            < 120 => (6, 2),
            _ => (3, 4),
        };

        if (targetQuality == Volatile.Read(ref _activeJpegQuality)
            && targetCompress == Volatile.Read(ref _activeCompressionLevel))
        {
            return;
        }

        _lastQualityAdjustMs = now;
        Volatile.Write(ref _activeJpegQuality, targetQuality);
        Volatile.Write(ref _activeCompressionLevel, targetCompress);
        await SendSetEncodingsAsync(preferLosslessZrle: false, cancellationToken).ConfigureAwait(false);
    }

    private void ArmIdleLosslessRefinement()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _refinementPending = true;
        if (_idleRefineTimer is null)
        {
            _idleRefineTimer = new Timer(static state =>
            {
                var self = (RfbClient)state!;
                _ = self.TriggerIdleLosslessRefinementAsync();
            }, this, IdleRefinementDelayMs, Timeout.Infinite);
        }
        else
        {
            _idleRefineTimer.Change(IdleRefinementDelayMs, Timeout.Infinite);
        }
    }

    private async Task TriggerIdleLosslessRefinementAsync()
    {
        if (!_refinementPending || Volatile.Read(ref _disposed) != 0) return;
        _refinementPending = false;
        _refinementActive = true;
        try
        {
            await SendSetEncodingsAsync(preferLosslessZrle: true, _cts.Token).ConfigureAwait(false);
            await SendFramebufferUpdateRequestAsync(
                incremental: false,
                0,
                0,
                Framebuffer.Width,
                Framebuffer.Height,
                _cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
            _refinementActive = false;
        }
    }

    private async ValueTask SkipExactAsync(int byteCount, CancellationToken cancellationToken)
    {
        var chunk = ArrayPool<byte>.Shared.Rent(Math.Min(byteCount, 16 * 1024));
        try
        {
            var remaining = byteCount;
            while (remaining > 0)
            {
                var take = Math.Min(remaining, chunk.Length);
                await ReadExactAsync(chunk.AsMemory(0, take), cancellationToken).ConfigureAwait(false);
                remaining -= take;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(chunk);
        }
    }

    private async Task SkipColourMapEntriesAsync(CancellationToken cancellationToken)
    {
        var hdr = new byte[5];
        await ReadExactAsync(hdr, cancellationToken).ConfigureAwait(false);
        var count = BinaryPrimitives.ReadUInt16BigEndian(hdr.AsSpan(3, 2));
        if (count > 0)
        {
            await SkipExactAsync(count * 6, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task HandleServerCutTextAsync(CancellationToken cancellationToken)
    {
        var hdr = new byte[7];
        await ReadExactAsync(hdr, cancellationToken).ConfigureAwait(false);
        var signedLen = BinaryPrimitives.ReadInt32BigEndian(hdr.AsSpan(3, 4));

        // Negative length signals RFB ExtendedClipboard (-1063131698) payload!
        if (signedLen < 0)
        {
            var extLen = signedLen == int.MinValue ? 0 : -signedLen;
            if (extLen < 4 || extLen > 8 * 1024 * 1024)
            {
                throw new InvalidDataException($"Invalid ExtendedClipboard length {extLen}.");
            }

            await HandleExtendedClipboardAsync(extLen, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (signedLen == 0) return;
        if (signedLen > 4 * 1024 * 1024)
        {
            throw new InvalidDataException($"ServerCutText length {signedLen} exceeds maximum.");
        }

        var textBytes = new byte[signedLen];
        await ReadExactAsync(textBytes, cancellationToken).ConfigureAwait(false);
        var text = Encoding.UTF8.GetString(textBytes);
        ServerClipboardReceived?.Invoke(text);
    }

    private async Task HandleExtendedClipboardAsync(int extLen, CancellationToken cancellationToken)
    {
        var payload = ArrayPool<byte>.Shared.Rent(extLen);
        try
        {
            await ReadExactAsync(payload.AsMemory(0, extLen), cancellationToken).ConfigureAwait(false);
            var flags = BinaryPrimitives.ReadUInt32BigEndian(payload.AsSpan(0, 4));
            var action = flags & 0xFF00_0000u;

            if ((action & ExtClipActionCaps) != 0)
            {
                _supportsExtendedClipboard = (flags & ExtClipFormatUtf8) != 0;
                if (_supportsExtendedClipboard)
                {
                    await SendExtendedClipboardCapsAsync(cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if ((action & ExtClipActionNotify) != 0)
            {
                if ((flags & ExtClipFormatUtf8) != 0)
                {
                    await SendExtendedClipboardRequestUtf8Async(cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if ((action & ExtClipActionRequest) != 0)
            {
                if ((flags & ExtClipFormatUtf8) != 0 && !string.IsNullOrEmpty(_lastClientClipboard))
                {
                    await SendExtendedClipboardProvideUtf8Async(_lastClientClipboard, cancellationToken).ConfigureAwait(false);
                }

                return;
            }

            if ((action & ExtClipActionProvide) != 0 && (flags & ExtClipFormatUtf8) != 0 && extLen > 4)
            {
                using var ms = new MemoryStream(payload, 4, extLen - 4, writable: false);
                using var zs = new ZLibStream(ms, CompressionMode.Decompress);
                using var outMs = new MemoryStream();
                await zs.CopyToAsync(outMs, cancellationToken).ConfigureAwait(false);
                var raw = outMs.GetBuffer();
                var rawLen = (int)outMs.Length;
                if (rawLen >= 4)
                {
                    var utf8Len = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(raw.AsSpan(0, 4)), (uint)(rawLen - 4));
                    while (utf8Len > 0 && raw[4 + utf8Len - 1] == 0)
                    {
                        utf8Len--;
                    }

                    var text = Encoding.UTF8.GetString(raw, 4, utf8Len);
                    ServerClipboardReceived?.Invoke(text);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    private async Task<string> ReadReasonStringAsync(CancellationToken cancellationToken)
    {
        var lenBuf = new byte[4];
        await ReadExactAsync(lenBuf, cancellationToken).ConfigureAwait(false);
        var len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (len == 0 || len > 4096) return "unknown";
        var buf = new byte[len];
        await ReadExactAsync(buf, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(buf);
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

            // Bypass internal buffer for large payloads (Raw/ZRLE/Tight bodies) to avoid an extra copy.
            if (buffer.Length - offset >= _readBuf.Length)
            {
                var direct = await _input.ReadAsync(buffer[offset..], cancellationToken).ConfigureAwait(false);
                if (direct <= 0)
                {
                    throw new EndOfStreamException("RFB stream closed by peer.");
                }

                Interlocked.Add(ref _bytesReceived, direct);
                offset += direct;
                continue;
            }

            var filled = await _input.ReadAsync(_readBuf.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (filled <= 0)
            {
                throw new EndOfStreamException("RFB stream closed by peer.");
            }

            Interlocked.Add(ref _bytesReceived, filled);
            _readBufPos = 0;
            _readBufLen = filled;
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

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _idleRefineTimer?.Dispose();
        _idleRefineTimer = null;
        await _cts.CancelAsync().ConfigureAwait(false);
        if (_readLoop is not null)
        {
            try { await _readLoop.ConfigureAwait(false); }
            catch (Exception) { }
        }

        _tight.Dispose();
        _zrle.Dispose();
        _writeGate.Dispose();
        _cts.Dispose();
    }
}
