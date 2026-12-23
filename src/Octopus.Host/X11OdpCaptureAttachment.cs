using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO.Pipelines;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;
using Octopus.Remote.Host;

namespace Octopus.Host;

/// <summary>
/// Linux native X11 (<c>libX11</c> + <c>libXdamage</c> + <c>libXtst</c>) desktop capture &amp; input host speaking
/// <b>Octopus Desktop Protocol v2 (ODP v2)</b>: event-driven dirty-rect capture via XDamage, 64×64 xxHash64
/// Persistent Tile Cache, <c>FrameAck</c> end-to-end backpressure, dynamic resize, and UTF-8 / PNG rich clipboard.
/// Falls back cleanly to RFB (<c>TcpDesktopAttachment</c>) if any X11 library is unavailable.
/// </summary>
[SupportedOSPlatform("linux")]
internal sealed partial class X11OdpCaptureAttachment : IDesktopStreamAttachment
{
    private const int ZPixmap = 2;
    private const int DamageReportRawRectangles = 0;
    private const ulong AllPlanes = ~0UL;
    private const int MaxCaptureFps = 60;
    private const int FrameIntervalMs = 1000 / MaxCaptureFps;
    private const int IpcPrivate = 0;
    private const int IpcCreate0600 = 0x200 | 0x180; // IPC_CREAT | 0600
    private const int IpcRmid = 0;

    private readonly string _displayName;
    private readonly Action _onClosed;
    private readonly Action _onActivity;
    private readonly Pipe _clientInputPipe = new();
    private readonly PipeOutputStream _outputStream;
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _x11Gate = new();
    private readonly nint _rootWindow;
    private readonly int _damageEventBase;
    private readonly int _screen;
    private readonly bool _shmSupported;

    private nint _display;
    private nint _damage;
    private nint _shmImage;
    private XShmSegmentInfo _shmInfo;
    private bool _shmAttached;
    private int _shmWidth;
    private int _shmHeight;
    private int _width;
    private int _height;
    private byte _lastButtonMask;
    private byte[] _framebuffer = [];
    private (int X, int Y, int W, int H)[] _dirtyScratch = new (int, int, int, int)[64];
    private OdpEncoder? _encoder;
    private FfmpegH264Encoder? _h264Encoder;
    private bool _h264Enabled;
    private int _consecutiveMotionFrames;
    private bool _needsIdleLosslessRefinement;
    private long _lastH264FrameTickMs;
    private int _disposed;

    private X11OdpCaptureAttachment(
        string sessionId,
        string displayName,
        nint display,
        int screen,
        nint rootWindow,
        nint damage,
        int damageEventBase,
        bool shmSupported,
        int width,
        int height,
        bool chromeRunning,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput,
        Action onClosed,
        Action onActivity)
    {
        SessionId = sessionId;
        _displayName = displayName;
        _display = display;
        _screen = screen;
        _rootWindow = rootWindow;
        _damage = damage;
        _damageEventBase = damageEventBase;
        _shmSupported = shmSupported;
        _width = width;
        _height = height;
        ChromeRunning = chromeRunning;
        _onClosed = onClosed;
        _onActivity = onActivity;
        _outputStream = new PipeOutputStream(onOutput);
    }

    public string SessionId { get; }
    public int Width => Volatile.Read(ref _width);
    public int Height => Volatile.Read(ref _height);
    public bool ChromeRunning { get; }
    public string Protocol => "odp2";

    public static X11OdpCaptureAttachment? TryCreate(
        string sessionId,
        string displayName,
        bool chromeRunning,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput,
        Action onClosed,
        Action onActivity)
    {
        if (!OperatingSystem.IsLinux()) return null;

        nint display = 0;
        nint damage = 0;
        try
        {
            _ = XInitThreads();
            display = XOpenDisplay(displayName);
            if (display == 0) return null;

            if (XDamageQueryExtension(display, out var damageEventBase, out _) == 0)
            {
                _ = XCloseDisplay(display);
                return null;
            }

            if (XTestQueryExtension(display, out _, out _, out _, out _) == 0)
            {
                _ = XCloseDisplay(display);
                return null;
            }

            var screen = XDefaultScreen(display);
            var root = XRootWindow(display, screen);
            if (XGetWindowAttributes(display, root, out var attrs) == 0 || attrs.Width <= 0 || attrs.Height <= 0)
            {
                _ = XCloseDisplay(display);
                return null;
            }

            damage = XDamageCreate(display, root, DamageReportRawRectangles);
            if (damage == 0)
            {
                _ = XCloseDisplay(display);
                return null;
            }

            var shmSupported = false;
            try { shmSupported = XShmQueryExtension(display) != 0; }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }

            _ = XSync(display, discard: 0);
            return new X11OdpCaptureAttachment(
                sessionId,
                displayName,
                display,
                screen,
                root,
                damage,
                damageEventBase,
                shmSupported,
                attrs.Width,
                attrs.Height,
                chromeRunning,
                onOutput,
                onClosed,
                onActivity);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            if (damage != 0 && display != 0)
            {
                try { XDamageDestroy(display, damage); } catch { }
            }

            if (display != 0)
            {
                try { _ = XCloseDisplay(display); } catch { }
            }

            return null;
        }
    }

    public void Start() => _ = Task.Run(RunSessionAsync);

    public async ValueTask WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        if (data.IsEmpty || Volatile.Read(ref _disposed) != 0) return;
        _onActivity();
        await _clientInputPipe.Writer.WriteAsync(data, cancellationToken).ConfigureAwait(false);
    }

    private async Task RunSessionAsync()
    {
        var ct = _cts.Token;
        try
        {
            using var inputStream = _clientInputPipe.Reader.AsStream();
            var hello = await OdpProtocol.ReadClientHelloAsync(inputStream, ct).ConfigureAwait(false);

            var cacheCapacity = Math.Clamp((int)hello.TileCacheCapacity, OdpTileCache.MinCapacity, OdpTileCache.MaxCapacity);
            _encoder = new OdpEncoder(cacheCapacity, maxInFlightFrames: 2);

            var serverCaps = OdpCapabilities.TileCache
                | OdpCapabilities.ZlibTile
                | OdpCapabilities.FrameAck
                | OdpCapabilities.RichClipboard
                | OdpCapabilities.DynamicResize;

            if ((hello.Capabilities & OdpCapabilities.H264Stream) != 0 && FfmpegH264Encoder.IsAvailable)
            {
                _h264Enabled = true;
                _h264Encoder = new FfmpegH264Encoder();
                serverCaps |= OdpCapabilities.H264Stream;
            }

            await _encoder.WriteServerHelloAsync(
                _outputStream,
                _width,
                _height,
                "Octopus Cloud",
                serverCaps,
                ct).ConfigureAwait(false);

            // Start client control/input pump in parallel with XDamage capture loop.
            var inputTask = Task.Run(() => PumpClientMessagesAsync(inputStream, ct), CancellationToken.None);
            var captureTask = Task.Run(() => PumpCaptureLoopAsync(ct), CancellationToken.None);

            await Task.WhenAny(inputTask, captureTask).ConfigureAwait(false);
            await _cts.CancelAsync().ConfigureAwait(false);
            try { await Task.WhenAll(inputTask, captureTask).ConfigureAwait(false); }
            catch (Exception) { }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or EndOfStreamException or OperationCanceledException)
        {
        }
        finally
        {
            await DisposeAsync().ConfigureAwait(false);
            _onClosed();
        }
    }

    private async Task PumpCaptureLoopAsync(CancellationToken ct)
    {
        var dirtyRects = new List<(int X, int Y, int W, int H)>(32);
        var needFullFrame = true;

        while (!ct.IsCancellationRequested)
        {
            var frameStartTs = Stopwatch.GetTimestamp();
            var encoder = _encoder;
            if (encoder is null) break;

            // Check for X11 display size changes + drain XDamage events.
            var resized = false;
            var newW = _width;
            var newH = _height;
            dirtyRects.Clear();

            lock (_x11Gate)
            {
                if (_display == 0) break;
                if (XGetWindowAttributes(_display, _rootWindow, out var attrs) != 0
                    && attrs.Width > 0
                    && attrs.Height > 0
                    && (attrs.Width != _width || attrs.Height != _height))
                {
                    _width = attrs.Width;
                    _height = attrs.Height;
                    newW = _width;
                    newH = _height;
                    resized = true;
                    needFullFrame = true;
                    ReleaseShmLocked();
                }

                DrainDamageEventsLocked(dirtyRects);
            }

            if (resized)
            {
                encoder.ResetCache();
                _h264Encoder?.Reset();
                _consecutiveMotionFrames = 0;
                _needsIdleLosslessRefinement = false;
                await encoder.WriteResizeAsync(_outputStream, newW, newH, ct).ConfigureAwait(false);
            }

            if (needFullFrame || dirtyRects.Count > 0)
            {
                // RDP FrameAck end-to-end backpressure: hold off encoding when client already has >=2 frames in flight.
                if (!needFullFrame && encoder.ShouldThrottleFrame())
                {
                    await WaitRemainingFrameBudgetAsync(frameStartTs, ct).ConfigureAwait(false);
                    continue;
                }

                var w = _width;
                var h = _height;
                var neededBytes = w * h * 4;
                if (_framebuffer.Length != neededBytes)
                {
                    _framebuffer = new byte[neededBytes];
                    needFullFrame = true;
                }

                int capX, capY, capW, capH;
                if (needFullFrame)
                {
                    capX = 0;
                    capY = 0;
                    capW = w;
                    capH = h;
                    dirtyRects.Clear();
                }
                else
                {
                    var minX = w;
                    var minY = h;
                    var maxX = 0;
                    var maxY = 0;
                    for (var i = 0; i < dirtyRects.Count; i++)
                    {
                        var r = dirtyRects[i];
                        var rx0 = Math.Clamp(r.X, 0, w);
                        var ry0 = Math.Clamp(r.Y, 0, h);
                        var rx1 = Math.Clamp(r.X + r.W, 0, w);
                        var ry1 = Math.Clamp(r.Y + r.H, 0, h);
                        if (rx0 < rx1 && ry0 < ry1)
                        {
                            if (rx0 < minX) minX = rx0;
                            if (ry0 < minY) minY = ry0;
                            if (rx1 > maxX) maxX = rx1;
                            if (ry1 > maxY) maxY = ry1;
                        }
                    }

                    if (minX >= maxX || minY >= maxY)
                    {
                        await WaitRemainingFrameBudgetAsync(frameStartTs, ct).ConfigureAwait(false);
                        continue;
                    }

                    capX = minX;
                    capY = minY;
                    capW = maxX - minX;
                    capH = maxY - minY;
                }

                var captured = CaptureRegionToFramebuffer(capX, capY, capW, capH, w, h);
                if (captured)
                {
                    var sentH264 = false;
                    var dirtyAreaRatio = (double)(capW * capH) / Math.Max(1, w * h);
                    if (!needFullFrame && _h264Enabled && _h264Encoder is not null && dirtyAreaRatio >= 0.30)
                    {
                        _consecutiveMotionFrames++;
                        if (_consecutiveMotionFrames >= 2)
                        {
                            // Ensure full-screen framebuffer is fresh for inter-frame H.264 encoding.
                            if (capW < w || capH < h)
                            {
                                _ = CaptureRegionToFramebuffer(0, 0, w, h, w, h);
                            }

                            var encodedUnit = await _h264Encoder.EncodeFrameAsync(
                                _framebuffer.AsMemory(0, neededBytes),
                                w,
                                h,
                                encoder.JpegQuality,
                                ct).ConfigureAwait(false);
                            if (encodedUnit is { } unit && unit.AnnexB.Length > 0)
                            {
                                await encoder.WriteH264FrameAsync(
                                    _outputStream,
                                    0,
                                    0,
                                    w,
                                    h,
                                    unit.AnnexB,
                                    unit.IsKeyFrame,
                                    ct).ConfigureAwait(false);
                                _lastH264FrameTickMs = Environment.TickCount64;
                                _needsIdleLosslessRefinement = true;
                                sentH264 = true;
                            }
                        }
                    }
                    else
                    {
                        _consecutiveMotionFrames = 0;
                    }

                    if (!sentH264)
                    {
                        ReadOnlyMemory<(int X, int Y, int W, int H)> dirtyMemory;
                        if (needFullFrame)
                        {
                            dirtyMemory = ReadOnlyMemory<(int X, int Y, int W, int H)>.Empty;
                        }
                        else
                        {
                            if (_dirtyScratch.Length < dirtyRects.Count)
                            {
                                _dirtyScratch = new (int, int, int, int)[dirtyRects.Count];
                            }

                            dirtyRects.CopyTo(_dirtyScratch);
                            dirtyMemory = _dirtyScratch.AsMemory(0, dirtyRects.Count);
                        }

                        await encoder.EncodeFrameAsync(
                            _outputStream,
                            _framebuffer.AsMemory(0, neededBytes),
                            w,
                            h,
                            dirtyMemory,
                            forceLossless: false,
                            ct).ConfigureAwait(false);
                        needFullFrame = false;
                    }
                }
            }
            else if (_needsIdleLosslessRefinement
                && Environment.TickCount64 - _lastH264FrameTickMs >= 250
                && !encoder.ShouldThrottleFrame())
            {
                // MS-RDPEGFX Progressive-style idle lossless refinement: sharpen text to 100% lossless clarity once motion settles.
                _needsIdleLosslessRefinement = false;
                _consecutiveMotionFrames = 0;
                var w = _width;
                var h = _height;
                var neededBytes = w * h * 4;
                if (_framebuffer.Length == neededBytes && CaptureRegionToFramebuffer(0, 0, w, h, w, h))
                {
                    await encoder.EncodeFrameAsync(
                        _outputStream,
                        _framebuffer.AsMemory(0, neededBytes),
                        w,
                        h,
                        ReadOnlyMemory<(int X, int Y, int W, int H)>.Empty,
                        forceLossless: true,
                        ct).ConfigureAwait(false);
                }
            }

            await WaitRemainingFrameBudgetAsync(frameStartTs, ct).ConfigureAwait(false);
        }
    }

    private static Task WaitRemainingFrameBudgetAsync(long frameStartTs, CancellationToken ct)
    {
        var elapsedMs = (int)Stopwatch.GetElapsedTime(frameStartTs).TotalMilliseconds;
        var remainingMs = FrameIntervalMs - elapsedMs;
        return remainingMs > 1 ? Task.Delay(remainingMs, ct) : Task.CompletedTask;
    }

    private unsafe void DrainDamageEventsLocked(List<(int X, int Y, int W, int H)> dirtyRects)
    {
        var hadDamage = false;
        var evBuf = stackalloc byte[192];
        while (XPending(_display) > 0)
        {
            _ = XNextEvent(_display, evBuf);
            var evType = *(int*)evBuf;
            if (evType == _damageEventBase)
            {
                // XDamageNotifyEvent layout on LP64: type(0), serial(8), send_event(16), display(24), drawable(32),
                // damage(40), level(48), more(52), timestamp(56), area{short x(64), y(66), ushort w(68), h(70)}.
                var x = *(short*)(evBuf + 64);
                var y = *(short*)(evBuf + 66);
                var w = *(ushort*)(evBuf + 68);
                var h = *(ushort*)(evBuf + 70);
                if (w > 0 && h > 0)
                {
                    dirtyRects.Add((x, y, w, h));
                    hadDamage = true;
                }
            }
        }

        if (hadDamage && _damage != 0)
        {
            XDamageSubtract(_display, _damage, 0, 0);
        }
    }

    private unsafe bool CaptureRegionToFramebuffer(int x, int y, int width, int height, int fbW, int fbH)
    {
        lock (_x11Gate)
        {
            if (_display == 0) return false;

            // Fast path: MIT-SHM zero-copy shared memory capture (eliminates Unix socket copy + XImage malloc/free per frame).
            if (_shmSupported && EnsureShmImageLocked(fbW, fbH)
                && XShmGetImage(_display, _rootWindow, _shmImage, 0, 0, AllPlanes) != 0)
            {
                var shmImg = *(XImageNative*)_shmImage;
                if (shmImg.Data != 0 && shmImg.BitsPerPixel == 32)
                {
                    CopyImageRegionToFramebuffer(shmImg, srcOriginX: x, srcOriginY: y, dstX: x, dstY: y, width, height, fbW, fbH);
                    return true;
                }
            }

            // Fallback path: XGetImage over Unix domain socket for dirty bounding box only.
            var imgPtr = XGetImage(_display, _rootWindow, x, y, (uint)width, (uint)height, AllPlanes, ZPixmap);
            if (imgPtr == 0) return false;

            try
            {
                var img = *(XImageNative*)imgPtr;
                if (img.Data == 0 || img.BitsPerPixel != 32 || img.Width <= 0 || img.Height <= 0)
                {
                    return false;
                }

                CopyImageRegionToFramebuffer(img, srcOriginX: 0, srcOriginY: 0, dstX: x, dstY: y, Math.Min(img.Width, width), Math.Min(img.Height, height), fbW, fbH);
                return true;
            }
            finally
            {
                _ = XDestroyImage(imgPtr);
            }
        }
    }

    private unsafe void CopyImageRegionToFramebuffer(
        XImageNative img,
        int srcOriginX,
        int srcOriginY,
        int dstX,
        int dstY,
        int width,
        int height,
        int fbW,
        int fbH)
    {
        var copyW = Math.Min(width, fbW - dstX);
        var copyH = Math.Min(height, fbH - dstY);
        if (copyW <= 0 || copyH <= 0) return;

        var isBgrx = img.RedMask == 0x00FF_0000UL && img.BlueMask == 0x0000_00FFUL;
        var dstStride = fbW * 4;
        var rowBytes = copyW * 4;
        var srcBase = (byte*)img.Data;

        for (var row = 0; row < copyH; row++)
        {
            var srcRow = new ReadOnlySpan<byte>(srcBase + ((srcOriginY + row) * img.BytesPerLine) + (srcOriginX * 4), rowBytes);
            var dstSlice = _framebuffer.AsSpan(((dstY + row) * dstStride) + (dstX * 4), rowBytes);
            if (isBgrx)
            {
                // AVX2 / NEON SIMD BGRX -> RGBA8888 conversion (8 pixels per instruction on AVX2, 4 on NEON).
                RfbPixelUtils.ConvertBgrxToRgba(srcRow, dstSlice);
            }
            else
            {
                srcRow.CopyTo(dstSlice);
                RfbPixelUtils.ForceOpaqueAlphaInPlace(dstSlice);
            }
        }
    }

    private unsafe bool EnsureShmImageLocked(int width, int height)
    {
        if (_shmAttached && _shmImage != 0 && _shmWidth == width && _shmHeight == height)
        {
            return true;
        }

        ReleaseShmLocked();

        var visual = XDefaultVisual(_display, _screen);
        var depth = (uint)XDefaultDepth(_display, _screen);
        _shmInfo = default;

        var imgPtr = XShmCreateImage(_display, visual, depth, ZPixmap, 0, ref _shmInfo, (uint)width, (uint)height);
        if (imgPtr == 0) return false;

        var img = *(XImageNative*)imgPtr;
        var bytes = (nuint)(img.BytesPerLine * img.Height);
        if (bytes == 0)
        {
            _ = XDestroyImage(imgPtr);
            return false;
        }

        var shmId = ShmGet(IpcPrivate, bytes, IpcCreate0600);
        if (shmId < 0)
        {
            _ = XDestroyImage(imgPtr);
            return false;
        }

        var shmAddr = ShmAt(shmId, 0, 0);
        if (shmAddr == -1 || shmAddr == 0)
        {
            _ = ShmCtl(shmId, IpcRmid, 0);
            _ = XDestroyImage(imgPtr);
            return false;
        }

        _shmInfo.ShmId = shmId;
        _shmInfo.ShmAddr = shmAddr;
        _shmInfo.ReadOnly = 0;
        ((XImageNative*)imgPtr)->Data = shmAddr;

        if (XShmAttach(_display, ref _shmInfo) == 0)
        {
            _ = ShmDt(shmAddr);
            _ = ShmCtl(shmId, IpcRmid, 0);
            ((XImageNative*)imgPtr)->Data = 0;
            _ = XDestroyImage(imgPtr);
            return false;
        }

        _ = XSync(_display, discard: 0);
        // Mark segment for automatic kernel cleanup as soon as both processes detach or exit (prevents container IPC leaks).
        _ = ShmCtl(shmId, IpcRmid, 0);
        _shmImage = imgPtr;
        _shmAttached = true;
        _shmWidth = width;
        _shmHeight = height;
        return true;
    }

    private unsafe void ReleaseShmLocked()
    {
        if (_shmAttached && _display != 0)
        {
            try { _ = XShmDetach(_display, ref _shmInfo); } catch { }
            _shmAttached = false;
        }

        if (_shmImage != 0)
        {
            try
            {
                ((XImageNative*)_shmImage)->Data = 0;
                _ = XDestroyImage(_shmImage);
            }
            catch
            {
            }

            _shmImage = 0;
        }

        if (_shmInfo.ShmAddr != 0 && _shmInfo.ShmAddr != -1)
        {
            try { _ = ShmDt(_shmInfo.ShmAddr); } catch { }
            _shmInfo.ShmAddr = 0;
        }

        _shmWidth = 0;
        _shmHeight = 0;
    }

    private async Task PumpClientMessagesAsync(Stream input, CancellationToken ct)
    {
        var scratch = new byte[16];
        while (!ct.IsCancellationRequested)
        {
            var readType = await input.ReadAsync(scratch.AsMemory(0, 1), ct).ConfigureAwait(false);
            if (readType <= 0) break;

            var msgType = (OdpClientMessageType)scratch[0];
            switch (msgType)
            {
                case OdpClientMessageType.FrameAck:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 10), ct).ConfigureAwait(false);
                    var frameId = BinaryPrimitives.ReadUInt32LittleEndian(scratch.AsSpan(0, 4));
                    var queueDepth = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(4, 2));
                    var rttMs = BinaryPrimitives.ReadUInt32LittleEndian(scratch.AsSpan(6, 4));
                    _encoder?.OnFrameAck(frameId, queueDepth, rttMs);
                    break;
                }
                case OdpClientMessageType.PointerEvent:
                {
                    // Matches OdpClient.SendPointerEventAsync layout: [x:u16][y:u16][buttonMask:u8]
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 5), ct).ConfigureAwait(false);
                    var x = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(0, 2));
                    var y = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(2, 2));
                    var buttonMask = scratch[4];
                    InjectPointerEvent(x, y, buttonMask);
                    break;
                }
                case OdpClientMessageType.KeyEvent:
                {
                    // Matches OdpClient.SendKeyEventAsync layout: [keySym:u32][down:u8]
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 5), ct).ConfigureAwait(false);
                    var keySym = BinaryPrimitives.ReadUInt32LittleEndian(scratch.AsSpan(0, 4));
                    var down = scratch[4] != 0;
                    InjectKeyEvent(keySym, down);
                    break;
                }
                case OdpClientMessageType.TextEvent:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                    var len = BinaryPrimitives.ReadInt32LittleEndian(scratch.AsSpan(0, 4));
                    if (len is < 0 or > 65536) throw new InvalidDataException($"Invalid ODP text length {len}.");
                    if (len > 0)
                    {
                        var buf = ArrayPool<byte>.Shared.Rent(len);
                        try
                        {
                            await input.ReadExactlyAsync(buf.AsMemory(0, len), ct).ConfigureAwait(false);
                            var text = Encoding.UTF8.GetString(buf, 0, len);
                            await InjectTextAsync(text, ct).ConfigureAwait(false);
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                    }

                    break;
                }
                case OdpClientMessageType.RequestResize:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                    var reqW = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(0, 2));
                    var reqH = BinaryPrimitives.ReadUInt16LittleEndian(scratch.AsSpan(2, 2));
                    _ = ApplyResizeAsync(reqW, reqH);
                    break;
                }
                case OdpClientMessageType.ClipboardText:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                    var len = BinaryPrimitives.ReadInt32LittleEndian(scratch.AsSpan(0, 4));
                    if (len is < 0 or > OdpProtocol.MaxPayloadBytes) throw new InvalidDataException($"Invalid ODP clipboard text length {len}.");
                    var buf = new byte[len];
                    if (len > 0) await input.ReadExactlyAsync(buf, ct).ConfigureAwait(false);
                    await WriteXClipAsync("text/plain;charset=utf-8", buf, ct).ConfigureAwait(false);
                    break;
                }
                case OdpClientMessageType.ClipboardImage:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 4), ct).ConfigureAwait(false);
                    var len = BinaryPrimitives.ReadInt32LittleEndian(scratch.AsSpan(0, 4));
                    if (len is < 0 or > OdpProtocol.MaxPayloadBytes) throw new InvalidDataException($"Invalid ODP clipboard image length {len}.");
                    var buf = new byte[len];
                    if (len > 0) await input.ReadExactlyAsync(buf, ct).ConfigureAwait(false);
                    await WriteXClipAsync("image/png", buf, ct).ConfigureAwait(false);
                    break;
                }
                case OdpClientMessageType.QualityHint:
                {
                    await input.ReadExactlyAsync(scratch.AsMemory(0, 3), ct).ConfigureAwait(false);
                    _encoder?.SetQualityHint(scratch[0]);
                    break;
                }
                default:
                    throw new InvalidDataException($"Unknown ODP client message type {msgType}.");
            }
        }
    }

    private void InjectPointerEvent(int x, int y, byte buttonMask)
    {
        lock (_x11Gate)
        {
            if (_display == 0) return;
            _ = XTestFakeMotionEvent(_display, -1, x, y, 0);
            var changed = (byte)(buttonMask ^ _lastButtonMask);
            for (var bit = 0; bit < 7; bit++)
            {
                var mask = (byte)(1 << bit);
                if ((changed & mask) != 0)
                {
                    var isPress = (buttonMask & mask) != 0 ? 1 : 0;
                    _ = XTestFakeButtonEvent(_display, (uint)(bit + 1), isPress, 0);
                }
            }

            _lastButtonMask = buttonMask;
            _ = XFlush(_display);
        }
    }

    private void InjectKeyEvent(uint keySym, bool down)
    {
        if (keySym == 0) return;
        lock (_x11Gate)
        {
            if (_display == 0) return;
            var keycode = XKeysymToKeycode(_display, keySym);
            if (keycode == 0) return;
            _ = XTestFakeKeyEvent(_display, keycode, down ? 1 : 0, 0);
            _ = XFlush(_display);
        }
    }

    private async Task InjectTextAsync(string text, CancellationToken ct)
    {
        var allAscii = true;
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] > 0x7E || text[i] < 0x20)
            {
                allAscii = false;
                break;
            }
        }

        if (allAscii)
        {
            var shiftCode = GetKeycode(RfbKeySyms.ShiftL);
            foreach (var ch in text)
            {
                var sym = (uint)ch;
                var needShift = NeedsShift(ch);
                if (needShift && shiftCode != 0) InjectKeycode(shiftCode, down: true);
                InjectKeyEvent(sym, down: true);
                InjectKeyEvent(sym, down: false);
                if (needShift && shiftCode != 0) InjectKeycode(shiftCode, down: false);
            }

            return;
        }

        // For CJK / Emoji / non-ASCII Unicode, stage into X11 clipboard and trigger Ctrl+V.
        await WriteXClipAsync("text/plain;charset=utf-8", Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
        InjectKeyEvent(RfbKeySyms.ControlL, down: true);
        InjectKeyEvent('v', down: true);
        InjectKeyEvent('v', down: false);
        InjectKeyEvent(RfbKeySyms.ControlL, down: false);
    }

    private uint GetKeycode(uint keySym)
    {
        lock (_x11Gate)
        {
            return _display == 0 ? 0u : XKeysymToKeycode(_display, keySym);
        }
    }

    private void InjectKeycode(uint keycode, bool down)
    {
        lock (_x11Gate)
        {
            if (_display == 0 || keycode == 0) return;
            _ = XTestFakeKeyEvent(_display, keycode, down ? 1 : 0, 0);
            _ = XFlush(_display);
        }
    }

    private static bool NeedsShift(char c) =>
        c is (>= 'A' and <= 'Z') or '!' or '@' or '#' or '$' or '%' or '^' or '&' or '*' or '(' or ')' or '_' or '+'
            or '{' or '}' or '|' or ':' or '"' or '<' or '>' or '?' or '~';

    private async Task ApplyResizeAsync(int width, int height)
    {
        var w = Math.Clamp(width, 640, 2560);
        var h = Math.Clamp(height, 480, 1600);
        w -= w % 2;
        h -= h % 2;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "xrandr",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["DISPLAY"] = _displayName;
            psi.ArgumentList.Add("--fb");
            psi.ArgumentList.Add(string.Create(CultureInfo.InvariantCulture, $"{w}x{h}"));
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                await proc.WaitForExitAsync(_cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
        }
    }

    private async Task WriteXClipAsync(string mimeType, byte[] data, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "xclip",
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.Environment["DISPLAY"] = _displayName;
            psi.ArgumentList.Add("-selection");
            psi.ArgumentList.Add("clipboard");
            psi.ArgumentList.Add("-t");
            psi.ArgumentList.Add(mimeType);
            psi.ArgumentList.Add("-i");
            using var proc = Process.Start(psi);
            if (proc is not null)
            {
                await proc.StandardInput.BaseStream.WriteAsync(data, ct).ConfigureAwait(false);
                proc.StandardInput.Close();
            }
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        {
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
        _cts.Cancel();
        _clientInputPipe.Writer.Complete();
        _clientInputPipe.Reader.Complete();
        _h264Encoder?.Dispose();
        _h264Encoder = null;
        _encoder?.Dispose();
        _encoder = null;

        lock (_x11Gate)
        {
            ReleaseShmLocked();
            if (_damage != 0 && _display != 0)
            {
                try { XDamageDestroy(_display, _damage); } catch { }
                _damage = 0;
            }

            if (_display != 0)
            {
                try { _ = XCloseDisplay(_display); } catch { }
                _display = 0;
            }
        }

        _cts.Dispose();
        return ValueTask.CompletedTask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XWindowAttributes
    {
        public int X;
        public int Y;
        public int Width;
        public int Height;
        public int BorderWidth;
        public int Depth;
        public nint Visual;
        public nint Root;
        public int Class;
        public int BitGravity;
        public int WinGravity;
        public int BackingStore;
        public nuint BackingPlanes;
        public nuint BackingPixel;
        public int SaveUnder;
        public nint Colormap;
        public int MapInstalled;
        public int MapState;
        public nint AllEventMasks;
        public nint YourEventMask;
        public nint DoNotPropagateMask;
        public int OverrideRedirect;
        public nint Screen;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XImageNative
    {
        public int Width;
        public int Height;
        public int XOffset;
        public int Format;
        public nint Data;
        public int ByteOrder;
        public int BitmapUnit;
        public int BitmapBitOrder;
        public int BitmapPad;
        public int Depth;
        public int BytesPerLine;
        public int BitsPerPixel;
        public nuint RedMask;
        public nuint GreenMask;
        public nuint BlueMask;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct XShmSegmentInfo
    {
        public nuint ShmSeg;
        public int ShmId;
        public nint ShmAddr;
        public int ReadOnly;
    }

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int XInitThreads();

    [LibraryImport("libX11.so.6", StringMarshalling = StringMarshalling.Utf8)]
    private static partial nint XOpenDisplay(string? displayName);

    [LibraryImport("libX11.so.6")]
    private static partial int XCloseDisplay(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial int XDefaultScreen(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial nint XDefaultVisual(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial int XDefaultDepth(nint display, int screenNumber);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmQueryExtension(nint display);

    [LibraryImport("libXext.so.6")]
    private static partial nint XShmCreateImage(
        nint display,
        nint visual,
        uint depth,
        int format,
        nint data,
        ref XShmSegmentInfo shminfo,
        uint width,
        uint height);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmAttach(nint display, ref XShmSegmentInfo shminfo);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmDetach(nint display, ref XShmSegmentInfo shminfo);

    [LibraryImport("libXext.so.6")]
    private static partial int XShmGetImage(nint display, nint drawable, nint image, int x, int y, ulong planeMask);

    [LibraryImport("libc.so.6", EntryPoint = "shmget")]
    private static partial int ShmGet(int key, nuint size, int shmflg);

    [LibraryImport("libc.so.6", EntryPoint = "shmat")]
    private static partial nint ShmAt(int shmid, nint shmaddr, int shmflg);

    [LibraryImport("libc.so.6", EntryPoint = "shmdt")]
    private static partial int ShmDt(nint shmaddr);

    [LibraryImport("libc.so.6", EntryPoint = "shmctl")]
    private static partial int ShmCtl(int shmid, int cmd, nint buf);

    [LibraryImport("libX11.so.6")]
    private static partial nint XRootWindow(nint display, int screenNumber);

    [LibraryImport("libX11.so.6")]
    private static partial int XGetWindowAttributes(nint display, nint window, out XWindowAttributes attributes);

    [LibraryImport("libX11.so.6")]
    private static partial nint XGetImage(nint display, nint drawable, int x, int y, uint width, uint height, ulong planeMask, int format);

    [LibraryImport("libX11.so.6")]
    private static partial int XDestroyImage(nint ximage);

    [LibraryImport("libX11.so.6")]
    private static partial int XPending(nint display);

    [LibraryImport("libX11.so.6")]
    private static unsafe partial int XNextEvent(nint display, byte* eventReturn);

    [LibraryImport("libX11.so.6")]
    private static partial int XSync(nint display, int discard);

    [LibraryImport("libX11.so.6")]
    private static partial int XFlush(nint display);

    [LibraryImport("libX11.so.6")]
    private static partial uint XKeysymToKeycode(nint display, nuint keysym);

    [LibraryImport("libXdamage.so.1")]
    private static partial int XDamageQueryExtension(nint display, out int eventBase, out int errorBase);

    [LibraryImport("libXdamage.so.1")]
    private static partial nint XDamageCreate(nint display, nint drawable, int level);

    [LibraryImport("libXdamage.so.1")]
    private static partial void XDamageDestroy(nint display, nint damage);

    [LibraryImport("libXdamage.so.1")]
    private static partial void XDamageSubtract(nint display, nint damage, nint repair, nint parts);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestQueryExtension(nint display, out int eventBase, out int errorBase, out int majorVersion, out int minorVersion);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestFakeButtonEvent(nint display, uint button, int isPress, nuint delay);

    [LibraryImport("libXtst.so.6")]
    private static partial int XTestFakeKeyEvent(nint display, uint keycode, int isPress, nuint delay);

    private sealed class PipeOutputStream(Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput) : Stream
    {
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) =>
            onOutput(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            onOutput(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            onOutput(buffer, cancellationToken);
    }
}
