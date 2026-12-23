using AwAUI;
using AwAUI.Graphics;
using AwAUI.Platform;
using AwAUI.Threading;
using AwAUI.UI;
using Octopus.Remote.Desktop;

namespace Octopus.RemoteDesktop.AwAUI;

public enum RemoteDesktopInputMode
{
    /// <summary>Direct pointer mapping (default on desktop; touch-to-click on mobile).</summary>
    Direct = 0,

    /// <summary>Relative trackpad movement with a crisp virtual cursor (default on phones).</summary>
    Trackpad = 1,
}

/// <summary>
/// Pure AwAUI native-drawn remote desktop canvas backed by a zero-rebuild <see cref="DrawingSurface"/>,
/// a persistent unmanaged <see cref="Bitmap"/> updated incrementally via dirty-row <see cref="Bitmap.GetRow"/> copies
/// (zero per-frame 4MB allocation or GPU texture churn), coalesced 60Hz pointer-move streaming, and
/// <see cref="RfbClient"/> over the E2E encrypted channel.
/// </summary>
public sealed class RemoteDesktopSurface : Component
{
    private const byte ButtonLeft = 1 << 0;
    private const byte ButtonMiddle = 1 << 1;
    private const byte ButtonRight = 1 << 2;
    private const byte ButtonWheelUp = 1 << 3;
    private const byte ButtonWheelDown = 1 << 4;
    private const byte ButtonWheelLeft = 1 << 5;
    private const byte ButtonWheelRight = 1 << 6;
    private const long PointerMoveMinIntervalMs = 16;

    private readonly Ref<Element> _surfaceRef = new();
    private readonly DesktopImeClient _imeClient;
    private readonly Action<DrawingSurfacePaintContext> _drawSurface;
    private readonly Action<Rect, float> _contentBoxChanged;
    private readonly Action _invalidateSurfaceAction;
    private readonly Action<int, int> _ensureBitmapSizeAction;
    private readonly Action<int, int, ReadOnlySpan<byte>> _copyBitmapRowSpanAction;
    private readonly HashSet<uint> _textHandledKeySyms = [];

    private IDesktopClient? _subscribedClient;
    private Bitmap? _bitmap;
    private long _bitmapVersion = -1;
    private long _bitmapSizeVersion = -1;
    private int _bitmapWidth;
    private int _bitmapHeight;
    private int _paintScheduled;

    private Rect _lastContentBox;
    private Rect _lastDestRect;
    private byte _buttonMask;
    private float _cursorX = 640f;
    private float _cursorY = 400f;
    private bool _cursorInitialized;

    // Coalesced leading+trailing pointer-move throttling (avoids 500-1000Hz mouse floods while keeping hover pixel-exact)
    private long _lastPointerMoveSentMs;
    private int _lastSentMoveX = -1;
    private int _lastSentMoveY = -1;
    private int _pendingMoveX = -1;
    private int _pendingMoveY = -1;
    private int _pointerFlushArmed;
    private Timer? _pointerFlushTimer;

    // Trackpad gesture state
    private bool _trackpadActive;
    private Point _trackpadStart;
    private Point _trackpadLast;
    private long _trackpadDownTicks;
    private bool _trackpadMoved;

    // Debounced remote resize (reuses a single Timer to avoid per-pixel Timer allocations during drag)
    private Timer? _resizeTimer;
    private int _pendingResizeWidth;
    private int _pendingResizeHeight;

    public RemoteDesktopSurface()
    {
        _imeClient = new DesktopImeClient(this);
        _drawSurface = PaintSurface;
        _contentBoxChanged = OnContentBoxChanged;
        _invalidateSurfaceAction = ExecuteScheduledInvalidate;
        _ensureBitmapSizeAction = EnsureBitmapSize;
        _copyBitmapRowSpanAction = CopyBitmapRowSpan;
    }

    public IDesktopClient? Client { get; set; }

    public RemoteDesktopInputMode InputMode { get; set; } = RemoteDesktopInputMode.Direct;

    /// <summary>When true, resizing the surface dynamically sends remote resize requests to the host.</summary>
    public bool AutoResizeRemote { get; set; } = true;

    public float Zoom { get; set; } = 1f;

    public Action<string>? OnServerClipboard { get; set; }

    public Action<byte[]>? OnServerClipboardImage { get; set; }

    public Action<DesktopAudioPacket>? OnAudioPacket { get; set; }

    protected override void OnMount()
    {
        BindClient(Client);
    }

    protected override void OnUnmount()
    {
        UnbindClient();
        _pointerFlushTimer?.Dispose();
        _pointerFlushTimer = null;
        Volatile.Write(ref _pointerFlushArmed, 0);
        _resizeTimer?.Dispose();
        _resizeTimer = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _bitmapVersion = -1;
        _bitmapSizeVersion = -1;
    }

    protected override bool PropsEqual(Component other) => false;

    protected override void AdoptProps(Component other)
    {
        var o = (RemoteDesktopSurface)other;
        Client = o.Client;
        InputMode = o.InputMode;
        AutoResizeRemote = o.AutoResizeRemote;
        Zoom = o.Zoom;
        OnServerClipboard = o.OnServerClipboard;
        OnServerClipboardImage = o.OnServerClipboardImage;
        OnAudioPacket = o.OnAudioPacket;
        BindClient(Client);
        InvalidateSurface();
    }

    protected override Node Build()
    {
        BindClient(Client);

        return new DrawingSurface
        {
            Ref = _surfaceRef,
            Style = "flex: 1; width: 100%; height: 100%; min-width: 0; min-height: 0; cursor: default;",
            ClipToBounds = true,
            AlwaysRepaint = false,
            TabIndex = 0,
            Draw = _drawSurface,
            TextInputClient = _imeClient,
            OnContentBoxChanged = _contentBoxChanged,
            OnKeyDown = OnSurfaceKeyDown,
            OnKeyUp = OnSurfaceKeyUp,
            OnPointerDown = OnSurfacePointerDown,
            OnPointerMove = OnSurfacePointerMove,
            OnPointerUp = OnSurfacePointerUp,
            OnPointerCancel = OnSurfacePointerCancel,
            OnWheel = OnSurfaceWheel,
            OnBlur = OnSurfaceBlur,
        };
    }

    /// <summary>Triggers a left click at the current virtual cursor (for mobile touchbars).</summary>
    public void TapLeftClick() => _ = ClickAtCursorAsync(ButtonLeft);

    /// <summary>Triggers a right click at the current virtual cursor (for mobile touchbars).</summary>
    public void TapRightClick() => _ = ClickAtCursorAsync(ButtonRight);

    /// <summary>Sends vertical wheel notches (+ up, - down) at the current virtual cursor.</summary>
    public void Scroll(int notches)
    {
        if (Client is null || notches == 0) return;
        _ = SendWheelAtAsync((int)_cursorX, (int)_cursorY, notches > 0 ? ButtonWheelUp : ButtonWheelDown, Math.Min(8, Math.Abs(notches)));
    }

    /// <summary>Sends a key chord such as Ctrl+C / Ctrl+V / Esc / Tab.</summary>
    public void SendChord(params uint[] keySyms)
    {
        if (Client is not { } rfb || keySyms.Length == 0) return;
        _ = SendChordAsync(rfb, keySyms);
    }

    /// <summary>Sends committed Unicode text (ASCII or CJK) into the remote desktop.</summary>
    public void SendText(string text)
    {
        if (Client is not { } rfb || string.IsNullOrEmpty(text)) return;
        _ = rfb.SendTextAsync(text);
    }

    /// <summary>Syncs clipboard text to the remote desktop and optionally pastes with Ctrl+V.</summary>
    public void SendClipboard(string text, bool andPaste = false)
    {
        if (Client is not { } client) return;
        _ = SendClipboardAsync(client, text, andPaste);
    }

    /// <summary>Syncs a PNG image to the remote desktop clipboard (ODP v2 rich clipboard) and optionally pastes.</summary>
    public void SendClipboardImage(byte[] pngBytes, bool andPaste = false)
    {
        if (Client is not { } client || pngBytes is not { Length: > 0 }) return;
        _ = SendClipboardImageAsync(client, pngBytes, andPaste);
    }

    private static async Task SendClipboardAsync(IDesktopClient client, string text, bool andPaste)
    {
        await client.SendClientCutTextAsync(text).ConfigureAwait(false);
        if (andPaste)
        {
            await Task.Delay(30).ConfigureAwait(false);
            await SendChordAsync(client, [RfbKeySyms.ControlL, 'v']).ConfigureAwait(false);
        }
    }

    private static async Task SendClipboardImageAsync(IDesktopClient client, byte[] pngBytes, bool andPaste)
    {
        await client.SendClientClipboardImageAsync(pngBytes).ConfigureAwait(false);
        if (andPaste)
        {
            await Task.Delay(30).ConfigureAwait(false);
            await SendChordAsync(client, [RfbKeySyms.ControlL, 'v']).ConfigureAwait(false);
        }
    }

    private static async Task SendChordAsync(IDesktopClient client, uint[] keySyms)
    {
        for (var i = 0; i < keySyms.Length; i++)
        {
            await client.SendKeyEventAsync(keySyms[i], down: true).ConfigureAwait(false);
        }

        for (var i = keySyms.Length - 1; i >= 0; i--)
        {
            await client.SendKeyEventAsync(keySyms[i], down: false).ConfigureAwait(false);
        }
    }

    private async Task ClickAtCursorAsync(byte button)
    {
        if (Client is not { } rfb) return;
        var x = (int)_cursorX;
        var y = (int)_cursorY;
        await rfb.SendPointerEventAsync(x, y, button).ConfigureAwait(false);
        await rfb.SendPointerEventAsync(x, y, 0).ConfigureAwait(false);
    }

    private void BindClient(IDesktopClient? next)
    {
        if (ReferenceEquals(_subscribedClient, next)) return;
        UnbindClient();
        _subscribedClient = next;
        _bitmapVersion = -1;
        _bitmapSizeVersion = -1;
        _textHandledKeySyms.Clear();
        if (next is not null)
        {
            next.FrameUpdated += OnRfbFrameUpdated;
            next.DesktopResized += OnRfbDesktopResized;
            next.ServerClipboardReceived += OnRfbClipboard;
            next.ServerClipboardImageReceived += OnRfbClipboardImage;
            next.AudioPacketReceived += OnRfbAudioPacket;
            if (next.Framebuffer.Width > 0 && next.Framebuffer.Height > 0 && !_cursorInitialized)
            {
                _cursorX = next.Framebuffer.Width * 0.5f;
                _cursorY = next.Framebuffer.Height * 0.5f;
                _cursorInitialized = true;
            }
        }
    }

    private void UnbindClient()
    {
        if (_subscribedClient is null) return;
        _subscribedClient.FrameUpdated -= OnRfbFrameUpdated;
        _subscribedClient.DesktopResized -= OnRfbDesktopResized;
        _subscribedClient.ServerClipboardReceived -= OnRfbClipboard;
        _subscribedClient.ServerClipboardImageReceived -= OnRfbClipboardImage;
        _subscribedClient.AudioPacketReceived -= OnRfbAudioPacket;
        _subscribedClient = null;
    }

    private void OnRfbFrameUpdated() => PostInvalidateSurface();

    private void OnRfbDesktopResized(int width, int height)
    {
        _cursorX = Math.Clamp(_cursorX, 0f, Math.Max(0, width - 1));
        _cursorY = Math.Clamp(_cursorY, 0f, Math.Max(0, height - 1));
        _cursorInitialized = true;
        PostInvalidateSurface();
    }

    private void OnRfbClipboard(string text)
    {
        var handler = OnServerClipboard;
        if (handler is null) return;
        PostToUi(() => handler(text));
    }

    private void OnRfbClipboardImage(byte[] pngBytes)
    {
        var handler = OnServerClipboardImage;
        if (handler is null) return;
        PostToUi(() => handler(pngBytes));
    }

    private void OnRfbAudioPacket(DesktopAudioPacket packet)
    {
        OnAudioPacket?.Invoke(packet);
    }

    private IDispatcher? GetDispatcher() =>
        Root?.Host?.Dispatcher ?? Reactive.CurrentThreadDispatcher ?? Reactive.DefaultDispatcher;

    private void PostToUi(Action action)
    {
        var dispatcher = GetDispatcher();
        if (dispatcher is not null)
        {
            if (dispatcher.CheckAccess()) action();
            else dispatcher.Post(action);
        }
        else
        {
            action();
        }
    }

    private void PostInvalidateSurface()
    {
        if (!IsMounted) return;
        // Coalesce burst RFB updates to a single queued UI paint (zero closure allocations).
        if (Interlocked.Exchange(ref _paintScheduled, 1) != 0) return;
        PostToUi(_invalidateSurfaceAction);
    }

    private void ExecuteScheduledInvalidate()
    {
        Volatile.Write(ref _paintScheduled, 0);
        if (!IsMounted) return;
        InvalidateSurface();
    }

    private void InvalidateSurface()
    {
        if (_surfaceRef.Current is DrawingSurfaceElement element)
        {
            element.InvalidatePaint();
        }
    }

    private void EnsureBitmapSize(int width, int height)
    {
        if (_bitmap is not null && _bitmapWidth == width && _bitmapHeight == height)
        {
            return;
        }

        _bitmap?.Dispose();
        _bitmap = new Bitmap(new PixelSize(width, height), PixelFormat.Rgba8888);
        _bitmapWidth = width;
        _bitmapHeight = height;
    }

    private void CopyBitmapRowSpan(int y, int xByteOffset, ReadOnlySpan<byte> rowRgba)
    {
        if (_bitmap is null) return;
        rowRgba.CopyTo(_bitmap.GetRow(y).Slice(xByteOffset, rowRgba.Length));
    }

    private void PaintSurface(DrawingSurfacePaintContext ctx)
    {
        var dc = ctx.DrawingContext;
        var box = ctx.ContentBox;
        dc.FillRect(box, Color.FromRgb(16, 18, 22));

        var rfb = _subscribedClient;
        if (rfb is null) return;

        var fb = rfb.Framebuffer;
        if (fb.TryCopyDirtyRect(
                ref _bitmapVersion,
                ref _bitmapSizeVersion,
                _ensureBitmapSizeAction,
                _copyBitmapRowSpanAction,
                out var w,
                out var h))
        {
            _bitmap?.Invalidate();
            _bitmapWidth = w;
            _bitmapHeight = h;
        }

        if (_bitmap is null || _bitmapWidth <= 0 || _bitmapHeight <= 0 || box.Width <= 0f || box.Height <= 0f)
        {
            return;
        }

        var zoom = Math.Clamp(Zoom, 0.5f, 3f);
        var scaleX = box.Width / _bitmapWidth;
        var scaleY = box.Height / _bitmapHeight;
        var fitScale = MathF.Min(scaleX, scaleY) * zoom;
        var drawW = _bitmapWidth * fitScale;
        var drawH = _bitmapHeight * fitScale;

        // When zoomed in on mobile trackpad mode, smoothly pan the viewport to keep the virtual cursor centered.
        float drawX;
        float drawY;
        if (InputMode == RemoteDesktopInputMode.Trackpad && zoom > 1.01f && _cursorInitialized)
        {
            var cursorRatioX = _cursorX / _bitmapWidth;
            var cursorRatioY = _cursorY / _bitmapHeight;
            drawX = drawW <= box.Width
                ? box.X + ((box.Width - drawW) * 0.5f)
                : Math.Clamp(box.X + (box.Width * 0.5f) - (cursorRatioX * drawW), box.Right - drawW, box.X);
            drawY = drawH <= box.Height
                ? box.Y + ((box.Height - drawH) * 0.5f)
                : Math.Clamp(box.Y + (box.Height * 0.5f) - (cursorRatioY * drawH), box.Bottom - drawH, box.Y);
        }
        else
        {
            drawX = box.X + ((box.Width - drawW) * 0.5f);
            drawY = box.Y + ((box.Height - drawH) * 0.5f);
        }

        var dest = new Rect(drawX, drawY, drawW, drawH);
        _lastDestRect = dest;

        // Use nearest sampling at exact 1:1 pixel ratio for razor-sharp UI text; linear when scaled.
        var sampling = MathF.Abs(fitScale - 1f) < 0.01f ? ImageSampling.Nearest : ImageSampling.Linear;
        dc.DrawImage(_bitmap, dest, sampling);

        if (InputMode == RemoteDesktopInputMode.Trackpad && _cursorInitialized)
        {
            var cx = dest.X + ((_cursorX / _bitmapWidth) * dest.Width);
            var cy = dest.Y + ((_cursorY / _bitmapHeight) * dest.Height);
            var outer = new RoundRect(new Rect(cx - 6f, cy - 6f, 12f, 12f), 6f);
            var inner = new RoundRect(new Rect(cx - 4f, cy - 4f, 8f, 8f), 4f);
            dc.FillRoundRect(in outer, Color.FromRgb(15, 23, 42).WithAlpha(0.86f));
            dc.FillRoundRect(in inner, Color.FromRgb(255, 255, 255).WithAlpha(0.96f));
        }
    }

    private void OnContentBoxChanged(Rect box, float scale)
    {
        _lastContentBox = box;
        if (!AutoResizeRemote || Client is not { SupportsRemoteResize: true }) return;
        if (box.Width < 320f || box.Height < 240f) return;

        // Cap dynamic resolution to 1920x1200 to preserve high frame rates and low bandwidth.
        var targetW = Math.Clamp((int)MathF.Round(box.Width), 640, 1920);
        var targetH = Math.Clamp((int)MathF.Round(box.Height), 480, 1200);
        targetW -= targetW % 2;
        targetH -= targetH % 2;
        _pendingResizeWidth = targetW;
        _pendingResizeHeight = targetH;

        if (_resizeTimer is null)
        {
            _resizeTimer = new Timer(static state =>
            {
                var self = (RemoteDesktopSurface)state!;
                var rfb = self._subscribedClient;
                if (rfb is not null)
                {
                    _ = rfb.RequestDesktopSizeAsync(
                        Volatile.Read(ref self._pendingResizeWidth),
                        Volatile.Read(ref self._pendingResizeHeight));
                }
            }, this, 350, Timeout.Infinite);
        }
        else
        {
            _resizeTimer.Change(350, Timeout.Infinite);
        }
    }

    private (int X, int Y) MapToRemote(Point eventPos)
    {
        var bounds = _surfaceRef.Current?.GetBoundingClientRect() ?? _lastContentBox;
        var localX = eventPos.X - bounds.X;
        var localY = eventPos.Y - bounds.Y;
        var dest = _lastDestRect.Width > 0f && _lastDestRect.Height > 0f
            ? _lastDestRect
            : new Rect(0f, 0f, MathF.Max(1f, bounds.Width), MathF.Max(1f, bounds.Height));

        var fbW = Math.Max(1, _bitmapWidth > 0 ? _bitmapWidth : (_subscribedClient?.Framebuffer.Width ?? 1280));
        var fbH = Math.Max(1, _bitmapHeight > 0 ? _bitmapHeight : (_subscribedClient?.Framebuffer.Height ?? 800));
        var nx = Math.Clamp((localX - dest.X) / MathF.Max(1f, dest.Width), 0f, 1f);
        var ny = Math.Clamp((localY - dest.Y) / MathF.Max(1f, dest.Height), 0f, 1f);
        return ((int)MathF.Round(nx * (fbW - 1)), (int)MathF.Round(ny * (fbH - 1)));
    }

    private void SendPointerMoveThrottled(IDesktopClient rfb, int rx, int ry)
    {
        if (rx == _lastSentMoveX && ry == _lastSentMoveY) return;
        var now = Environment.TickCount64;
        var elapsed = now - _lastPointerMoveSentMs;
        if (elapsed >= PointerMoveMinIntervalMs)
        {
            _lastPointerMoveSentMs = now;
            _lastSentMoveX = rx;
            _lastSentMoveY = ry;
            Volatile.Write(ref _pendingMoveX, -1);
            _ = rfb.SendPointerEventAsync(rx, ry, _buttonMask);
            return;
        }

        // Trailing-edge coalesce: remember the latest coordinates and flush once the 16ms window expires.
        Volatile.Write(ref _pendingMoveX, rx);
        Volatile.Write(ref _pendingMoveY, ry);
        if (Interlocked.Exchange(ref _pointerFlushArmed, 1) == 0)
        {
            var delay = (int)Math.Max(1, PointerMoveMinIntervalMs - elapsed);
            if (_pointerFlushTimer is null)
            {
                _pointerFlushTimer = new Timer(static state => ((RemoteDesktopSurface)state!).FlushPendingPointerMove(), this, delay, Timeout.Infinite);
            }
            else
            {
                _pointerFlushTimer.Change(delay, Timeout.Infinite);
            }
        }
    }

    private void FlushPendingPointerMove()
    {
        Volatile.Write(ref _pointerFlushArmed, 0);
        var rx = Volatile.Read(ref _pendingMoveX);
        var ry = Volatile.Read(ref _pendingMoveY);
        if (rx < 0 || ry < 0) return;
        if (rx == _lastSentMoveX && ry == _lastSentMoveY) return;
        if (_subscribedClient is not { } rfb) return;

        _lastPointerMoveSentMs = Environment.TickCount64;
        _lastSentMoveX = rx;
        _lastSentMoveY = ry;
        Volatile.Write(ref _pendingMoveX, -1);
        _ = rfb.SendPointerEventAsync(rx, ry, _buttonMask);
    }

    private void OnSurfacePointerDown(PointerEvent e)
    {
        _surfaceRef.Current?.Focus();
        if (Client is not { } rfb) return;

        if (InputMode == RemoteDesktopInputMode.Trackpad)
        {
            _trackpadActive = true;
            _trackpadStart = e.Position;
            _trackpadLast = e.Position;
            _trackpadDownTicks = Environment.TickCount64;
            _trackpadMoved = false;
            e.CurrentTarget?.SetPointerCapture(e.PointerId);
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        var (rx, ry) = MapToRemote(e.Position);
        _cursorX = rx;
        _cursorY = ry;
        _cursorInitialized = true;
        _buttonMask |= ToRfbButtonBit(e.Button);
        _lastSentMoveX = rx;
        _lastSentMoveY = ry;
        _lastPointerMoveSentMs = Environment.TickCount64;
        e.CurrentTarget?.SetPointerCapture(e.PointerId);
        _ = rfb.SendPointerEventAsync(rx, ry, _buttonMask);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void OnSurfacePointerMove(PointerEvent e)
    {
        if (Client is not { } rfb) return;

        if (InputMode == RemoteDesktopInputMode.Trackpad)
        {
            if (!_trackpadActive) return;
            var dx = e.Position.X - _trackpadLast.X;
            var dy = e.Position.Y - _trackpadLast.Y;
            _trackpadLast = e.Position;
            if (MathF.Abs(e.Position.X - _trackpadStart.X) > 6f || MathF.Abs(e.Position.Y - _trackpadStart.Y) > 6f)
            {
                _trackpadMoved = true;
            }

            var fbW = Math.Max(1, _bitmapWidth > 0 ? _bitmapWidth : rfb.Framebuffer.Width);
            var fbH = Math.Max(1, _bitmapHeight > 0 ? _bitmapHeight : rfb.Framebuffer.Height);
            _cursorX = Math.Clamp(_cursorX + (dx * 1.6f), 0f, fbW - 1);
            _cursorY = Math.Clamp(_cursorY + (dy * 1.6f), 0f, fbH - 1);
            _cursorInitialized = true;
            SendPointerMoveThrottled(rfb, (int)_cursorX, (int)_cursorY);
            PostInvalidateSurface();
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        var (rx, ry) = MapToRemote(e.Position);
        _cursorX = rx;
        _cursorY = ry;
        _cursorInitialized = true;
        SendPointerMoveThrottled(rfb, rx, ry);
    }

    private void OnSurfacePointerUp(PointerEvent e)
    {
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        if (Client is not { } rfb) return;

        if (InputMode == RemoteDesktopInputMode.Trackpad)
        {
            if (!_trackpadActive) return;
            _trackpadActive = false;
            var elapsed = Environment.TickCount64 - _trackpadDownTicks;
            if (!_trackpadMoved && elapsed < 320)
            {
                _ = ClickAtCursorAsync(ButtonLeft);
            }

            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        var (rx, ry) = MapToRemote(e.Position);
        _buttonMask = (byte)(_buttonMask & ~ToRfbButtonBit(e.Button));
        _lastSentMoveX = rx;
        _lastSentMoveY = ry;
        _ = rfb.SendPointerEventAsync(rx, ry, _buttonMask);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void OnSurfacePointerCancel(PointerEvent e)
    {
        e.CurrentTarget?.ReleasePointerCapture(e.PointerId);
        _trackpadActive = false;
        if (_buttonMask != 0 && Client is { } rfb)
        {
            _buttonMask = 0;
            _ = rfb.SendPointerEventAsync((int)_cursorX, (int)_cursorY, 0);
        }
    }

    private void OnSurfaceWheel(WheelEvent e)
    {
        if (Client is null) return;
        var (rx, ry) = InputMode == RemoteDesktopInputMode.Trackpad
            ? ((int)_cursorX, (int)_cursorY)
            : MapToRemote(e.Position);

        if (e.DeltaY != 0f)
        {
            var notches = Math.Clamp((int)MathF.Ceiling(MathF.Abs(e.DeltaY) / 40f), 1, 6);
            var btn = e.DeltaY < 0f ? ButtonWheelUp : ButtonWheelDown;
            _ = SendWheelAtAsync(rx, ry, btn, notches);
        }

        if (e.DeltaX != 0f)
        {
            var notches = Math.Clamp((int)MathF.Ceiling(MathF.Abs(e.DeltaX) / 40f), 1, 6);
            var btn = e.DeltaX < 0f ? ButtonWheelLeft : ButtonWheelRight;
            _ = SendWheelAtAsync(rx, ry, btn, notches);
        }

        e.PreventDefault();
        e.StopPropagation();
    }

    private async Task SendWheelAtAsync(int x, int y, byte wheelBit, int count)
    {
        if (Client is not { } rfb) return;
        for (var i = 0; i < count; i++)
        {
            await rfb.SendPointerEventAsync(x, y, (byte)(_buttonMask | wheelBit)).ConfigureAwait(false);
            await rfb.SendPointerEventAsync(x, y, _buttonMask).ConfigureAwait(false);
        }
    }

    private void OnSurfaceKeyDown(KeyEvent e)
    {
        if (Client is not { } rfb) return;

        var hasCommandMod = e.Modifiers.HasFlag(KeyModifiers.Control)
            || e.Modifiers.HasFlag(KeyModifiers.Alt)
            || e.Modifiers.HasFlag(KeyModifiers.Meta);

        if (!hasCommandMod && !string.IsNullOrEmpty(e.Text) && !char.IsControl(e.Text[0]))
        {
            var keySym = ResolveKeySym(e);
            if (keySym != 0) _textHandledKeySyms.Add(keySym);
            _ = rfb.SendTextAsync(e.Text);
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        var sym = ResolveKeySym(e);
        if (sym != 0)
        {
            _ = rfb.SendKeyEventAsync(sym, down: true);
            e.PreventDefault();
            e.StopPropagation();
        }
    }

    private void OnSurfaceKeyUp(KeyEvent e)
    {
        if (Client is not { } rfb) return;
        var sym = ResolveKeySym(e);
        if (sym == 0) return;

        // Avoid emitting a duplicate KeyUp when OnSurfaceKeyDown already sent a full down+up pair via SendTextAsync.
        if (_textHandledKeySyms.Remove(sym))
        {
            e.PreventDefault();
            e.StopPropagation();
            return;
        }

        _ = rfb.SendKeyEventAsync(sym, down: false);
        e.PreventDefault();
        e.StopPropagation();
    }

    private void OnSurfaceBlur(FocusEvent e)
    {
        _ = e;
        _textHandledKeySyms.Clear();
        if (Client is not { } rfb) return;
        _ = ReleaseModifiersAsync(rfb);
    }

    private static async Task ReleaseModifiersAsync(IDesktopClient rfb)
    {
        await rfb.SendKeyEventAsync(RfbKeySyms.ControlL, down: false).ConfigureAwait(false);
        await rfb.SendKeyEventAsync(RfbKeySyms.ShiftL, down: false).ConfigureAwait(false);
        await rfb.SendKeyEventAsync(RfbKeySyms.AltL, down: false).ConfigureAwait(false);
        await rfb.SendKeyEventAsync(RfbKeySyms.SuperL, down: false).ConfigureAwait(false);
    }

    private static uint ResolveKeySym(KeyEvent e)
    {
        var sym = RfbKeySyms.FromKeyName(e.Key.ToString());
        if (sym != 0) return sym;
        sym = RfbKeySyms.FromKeyName(e.PhysicalKey.ToString());
        if (sym != 0) return sym;
        if (!string.IsNullOrEmpty(e.Text))
        {
            foreach (var rune in e.Text.EnumerateRunes())
            {
                return RfbKeySyms.FromRune(rune);
            }
        }

        return 0;
    }

    private static byte ToRfbButtonBit(PointerButtons button) => button switch
    {
        PointerButtons.Left => ButtonLeft,
        PointerButtons.Middle => ButtonMiddle,
        PointerButtons.Right => ButtonRight,
        _ => 0,
    };

    private sealed class DesktopImeClient(RemoteDesktopSurface owner) : ITextInputClient
    {
        private string _composition = string.Empty;

        public TextInputOptions Options { get; } = new(TextInputContentType.Text, multiline: false, autoCorrect: false)
        {
            AutoCapitalization = TextInputAutoCapitalization.None,
            ShowSuggestions = false,
        };

        public int Length => _composition.Length;
        public TextInputRange Selection { get; set; } = TextInputRange.Caret(0);
        public TextInputRange? Composition => _composition.Length > 0 ? new TextInputRange(0, _composition.Length) : null;

        public string GetText(TextInputRange range)
        {
            var clamped = range.Clamp(_composition.Length);
            return clamped.IsEmpty ? string.Empty : _composition.Substring(clamped.Start, clamped.Length);
        }

        public Rect GetCaretRect()
        {
            var bounds = owner._surfaceRef.Current?.GetBoundingClientRect() ?? owner._lastContentBox;
            return new Rect(bounds.X + 12f, bounds.Y + 12f, 2f, 16f);
        }

        public Rect GetTextBounds(TextInputRange range) => GetCaretRect();

        public void SetComposition(string text, TextInputRange selection)
        {
            _composition = text ?? string.Empty;
            Selection = selection.Clamp(_composition.Length);
        }

        public void Commit(string text)
        {
            _composition = string.Empty;
            Selection = TextInputRange.Caret(0);
            if (!string.IsNullOrEmpty(text))
            {
                owner.SendText(text);
            }
        }

        public void ReplaceRange(TextInputRange range, string text) => Commit(text);
    }
}
