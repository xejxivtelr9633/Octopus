using System.Runtime.InteropServices;

namespace Octopus.Remote.Desktop;

/// <summary>
/// Thread-safe RGBA8888 pixel framebuffer updated by <see cref="RfbClient"/> on its receive loop and consumed
/// incrementally by UI renderers (<c>RemoteDesktopSurface</c>) via dirty-rectangle row copies into a persistent
/// native <c>Bitmap</c> (zero per-frame full-screen copy or unmanaged allocation).
/// </summary>
public sealed class RfbFramebuffer
{
    private readonly Lock _gate = new();
    private byte[] _pixels = [];
    private int _width;
    private int _height;
    private long _version;
    private long _sizeVersion;

    // Accumulated dirty rectangle since the last consumer pull (empty when _dirtyX0 >= _dirtyX1).
    private int _dirtyX0;
    private int _dirtyY0;
    private int _dirtyX1;
    private int _dirtyY1;

    public int Width
    {
        get { lock (_gate) return _width; }
    }

    public int Height
    {
        get { lock (_gate) return _height; }
    }

    public long Version
    {
        get { lock (_gate) return _version; }
    }

    public void Resize(int width, int height)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            if (_width == width && _height == height && _pixels.Length == width * height * 4)
            {
                return;
            }

            _width = width;
            _height = height;
            _pixels = new byte[width * height * 4];
            // Fill opaque dark background using vectorized Span<uint>.Fill.
            MemoryMarshal.Cast<byte, uint>(_pixels.AsSpan()).Fill(0xFF161210u);
            MarkDirtyFullLocked();
            _sizeVersion++;
            _version++;
        }
    }

    public void WriteRawRect(int x, int y, int width, int height, ReadOnlySpan<byte> rgbaOrRgbx)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            WriteRawRectLocked(x, y, width, height, rgbaOrRgbx, forceOpaqueAlpha: true);
        }
    }

    public void FillRect(int x, int y, int width, int height, byte r, byte g, byte b)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            FillRectLocked(x, y, width, height, r, g, b);
        }
    }

    public void WriteTilePixels(int tileX, int tileY, int tileW, int tileH, ReadOnlySpan<byte> tileRgba)
    {
        if (tileW <= 0 || tileH <= 0) return;
        lock (_gate)
        {
            // ZRLE/Tight decoders already write 0xFF into every alpha byte, so skip redundant alpha fixup.
            WriteRawRectLocked(tileX, tileY, tileW, tileH, tileRgba, forceOpaqueAlpha: false);
        }
    }

    /// <summary>
    /// Decodes a JPEG rectangle directly into the framebuffer row-by-row under a single lock acquisition
    /// without allocating an intermediate RGBA buffer.
    /// </summary>
    internal bool WriteJpegRect(int x, int y, int width, int height, Func<RfbJpegRowWriter, bool> decode)
    {
        if (width <= 0 || height <= 0) return true;
        lock (_gate)
        {
            if (_width <= 0 || _height <= 0) return true;
            var stride = _width * 4;
            var x0 = Math.Max(0, x);
            var x1 = Math.Min(_width, x + width);
            var copyPixels = x1 - x0;
            var y0 = Math.Max(0, y);
            var y1 = Math.Min(_height, y + height);
            var srcXOffset = (x0 - x) * 4;
            var copyBytes = copyPixels * 4;

            var ok = decode((rowIndex, rgbaRow) =>
            {
                if (copyPixels <= 0) return;
                var dy = y + rowIndex;
                if (dy < y0 || dy >= y1) return;
                if (srcXOffset + copyBytes > rgbaRow.Length) return;
                var dstOffset = (dy * stride) + (x0 * 4);
                rgbaRow.Slice(srcXOffset, copyBytes).CopyTo(_pixels.AsSpan(dstOffset, copyBytes));
            });

            if (ok && copyPixels > 0 && y0 < y1)
            {
                ExpandDirtyLocked(x0, y0, x1, y1);
            }

            return ok;
        }
    }

    /// <summary>Executes a batch of pixel writes under a single lock acquisition (avoids per-tile lock churn during ZRLE).</summary>
    internal void RunBatch(Action<BatchWriter> writeAction)
    {
        lock (_gate)
        {
            writeAction(new BatchWriter(this));
        }
    }

    public void CopyRect(int dstX, int dstY, int width, int height, int srcX, int srcY)
    {
        if (width <= 0 || height <= 0) return;
        lock (_gate)
        {
            if (_width <= 0 || _height <= 0) return;
            var clampedW = Math.Min(width, Math.Min(_width - Math.Max(0, dstX), _width - Math.Max(0, srcX)));
            var clampedH = Math.Min(height, Math.Min(_height - Math.Max(0, dstY), _height - Math.Max(0, srcY)));
            if (clampedW <= 0 || clampedH <= 0 || dstX < 0 || dstY < 0 || srcX < 0 || srcY < 0) return;

            var stride = _width * 4;
            var rowBytes = clampedW * 4;
            var pixels = _pixels.AsSpan();

            // Zero-allocation overlap-safe copy: iterate bottom-to-top when scrolling down; Span.CopyTo handles same-row memmove.
            if (dstY > srcY)
            {
                for (var row = clampedH - 1; row >= 0; row--)
                {
                    var srcOff = ((srcY + row) * stride) + (srcX * 4);
                    var dstOff = ((dstY + row) * stride) + (dstX * 4);
                    pixels.Slice(srcOff, rowBytes).CopyTo(pixels.Slice(dstOff, rowBytes));
                }
            }
            else
            {
                for (var row = 0; row < clampedH; row++)
                {
                    var srcOff = ((srcY + row) * stride) + (srcX * 4);
                    var dstOff = ((dstY + row) * stride) + (dstX * 4);
                    pixels.Slice(srcOff, rowBytes).CopyTo(pixels.Slice(dstOff, rowBytes));
                }
            }

            ExpandDirtyLocked(dstX, dstY, dstX + clampedW, dstY + clampedH);
        }
    }

    public void CommitFrame()
    {
        lock (_gate)
        {
            _version++;
        }
    }

    /// <summary>
    /// Copies only the changed sub-row spans inside the dirty rectangle since the consumer's last synced version directly
    /// into <paramref name="copyRowSpan"/> (typically <c>Bitmap.GetRow(y).Slice(xByteOffset, span.Length)</c>), minimizing
    /// CPU memory traffic on small incremental UI updates.
    /// </summary>
    public bool TryCopyDirtyRect(
        ref long consumerVersion,
        ref long consumerSizeVersion,
        Action<int, int> ensureSize,
        Action<int, int, ReadOnlySpan<byte>> copyRowSpan,
        out int width,
        out int height)
    {
        lock (_gate)
        {
            width = _width;
            height = _height;
            if (_width <= 0 || _height <= 0 || _pixels.Length == 0)
            {
                return false;
            }

            if (consumerVersion == _version && consumerSizeVersion == _sizeVersion)
            {
                return false;
            }

            var fullCopy = consumerSizeVersion != _sizeVersion || consumerVersion < 0 || _dirtyX0 >= _dirtyX1 || _dirtyY0 >= _dirtyY1;
            if (consumerSizeVersion != _sizeVersion)
            {
                ensureSize(_width, _height);
            }

            var x0 = fullCopy ? 0 : Math.Clamp(_dirtyX0, 0, _width);
            var x1 = fullCopy ? _width : Math.Clamp(_dirtyX1, 0, _width);
            var y0 = fullCopy ? 0 : Math.Clamp(_dirtyY0, 0, _height);
            var y1 = fullCopy ? _height : Math.Clamp(_dirtyY1, 0, _height);
            var xByteOffset = x0 * 4;
            var copyBytes = (x1 - x0) * 4;
            if (copyBytes > 0 && y0 < y1)
            {
                var stride = _width * 4;
                var pixels = _pixels.AsSpan();
                for (var y = y0; y < y1; y++)
                {
                    copyRowSpan(y, xByteOffset, pixels.Slice((y * stride) + xByteOffset, copyBytes));
                }
            }

            consumerVersion = _version;
            consumerSizeVersion = _sizeVersion;
            _dirtyX0 = _width;
            _dirtyY0 = _height;
            _dirtyX1 = 0;
            _dirtyY1 = 0;
            return true;
        }
    }

    /// <summary>
    /// Copies full dirty rows since the consumer's last synced version directly into <paramref name="copyRow"/>.
    /// Prefer <see cref="TryCopyDirtyRect"/> for horizontal sub-row culling.
    /// </summary>
    public bool TryCopyDirtyRows(
        ref long consumerVersion,
        ref long consumerSizeVersion,
        Action<int, int> ensureSize,
        Action<int, ReadOnlySpan<byte>> copyRow,
        out int width,
        out int height)
    {
        lock (_gate)
        {
            width = _width;
            height = _height;
            if (_width <= 0 || _height <= 0 || _pixels.Length == 0)
            {
                return false;
            }

            if (consumerVersion == _version && consumerSizeVersion == _sizeVersion)
            {
                return false;
            }

            var fullCopy = consumerSizeVersion != _sizeVersion || consumerVersion < 0 || _dirtyX0 >= _dirtyX1 || _dirtyY0 >= _dirtyY1;
            if (consumerSizeVersion != _sizeVersion)
            {
                ensureSize(_width, _height);
            }

            var y0 = fullCopy ? 0 : Math.Clamp(_dirtyY0, 0, _height);
            var y1 = fullCopy ? _height : Math.Clamp(_dirtyY1, 0, _height);
            var stride = _width * 4;
            var pixels = _pixels.AsSpan();
            for (var y = y0; y < y1; y++)
            {
                copyRow(y, pixels.Slice(y * stride, stride));
            }

            consumerVersion = _version;
            consumerSizeVersion = _sizeVersion;
            _dirtyX0 = _width;
            _dirtyY0 = _height;
            _dirtyX1 = 0;
            _dirtyY1 = 0;
            return true;
        }
    }

    /// <summary>
    /// Copies the latest RGBA8888 pixels into <paramref name="destination"/> (growing it when needed).
    /// Returns false when no framebuffer has been initialized yet.
    /// </summary>
    public bool TryCopySnapshot(ref byte[] destination, out int width, out int height, out long version)
    {
        lock (_gate)
        {
            width = _width;
            height = _height;
            version = _version;
            if (_width <= 0 || _height <= 0 || _pixels.Length == 0)
            {
                return false;
            }

            if (destination.Length != _pixels.Length)
            {
                destination = new byte[_pixels.Length];
            }

            Buffer.BlockCopy(_pixels, 0, destination, 0, _pixels.Length);
            return true;
        }
    }

    private void WriteRawRectLocked(int x, int y, int width, int height, ReadOnlySpan<byte> rgbaOrRgbx, bool forceOpaqueAlpha)
    {
        if (_width <= 0 || _height <= 0) return;
        var stride = _width * 4;
        var srcRowBytes = width * 4;
        var x0 = Math.Max(0, x);
        var x1 = Math.Min(_width, x + width);
        var copyPixels = x1 - x0;
        if (copyPixels <= 0) return;

        var y0 = Math.Max(0, y);
        var y1 = Math.Min(_height, y + height);
        if (y0 >= y1) return;

        var copyBytes = copyPixels * 4;
        var srcXOffset = (x0 - x) * 4;
        var pixelsSpan = _pixels.AsSpan();

        for (var dy = y0; dy < y1; dy++)
        {
            var srcOffset = ((dy - y) * srcRowBytes) + srcXOffset;
            if (srcOffset + copyBytes > rgbaOrRgbx.Length) break;

            var dstOffset = (dy * stride) + (x0 * 4);
            var dstSlice = pixelsSpan.Slice(dstOffset, copyBytes);
            rgbaOrRgbx.Slice(srcOffset, copyBytes).CopyTo(dstSlice);

            if (forceOpaqueAlpha)
            {
                RfbPixelUtils.ForceOpaqueAlphaInPlace(dstSlice);
            }
        }

        ExpandDirtyLocked(x0, y0, x1, y1);
    }

    private void FillRectLocked(int x, int y, int width, int height, byte r, byte g, byte b)
    {
        if (_width <= 0 || _height <= 0) return;
        var x0 = Math.Max(0, x);
        var y0 = Math.Max(0, y);
        var x1 = Math.Min(_width, x + width);
        var y1 = Math.Min(_height, y + height);
        if (x0 >= x1 || y0 >= y1) return;

        var packed = (uint)(r | (g << 8) | (b << 16) | (0xFF << 24));
        var stride = _width * 4;
        var rowPixels = x1 - x0;
        var pixelsSpan = _pixels.AsSpan();
        for (var row = y0; row < y1; row++)
        {
            var dstSlice = pixelsSpan.Slice((row * stride) + (x0 * 4), rowPixels * 4);
            MemoryMarshal.Cast<byte, uint>(dstSlice).Fill(packed);
        }

        ExpandDirtyLocked(x0, y0, x1, y1);
    }

    private void MarkDirtyFullLocked()
    {
        _dirtyX0 = 0;
        _dirtyY0 = 0;
        _dirtyX1 = _width;
        _dirtyY1 = _height;
    }

    private void ExpandDirtyLocked(int x0, int y0, int x1, int y1)
    {
        if (_dirtyX0 >= _dirtyX1 || _dirtyY0 >= _dirtyY1)
        {
            _dirtyX0 = x0;
            _dirtyY0 = y0;
            _dirtyX1 = x1;
            _dirtyY1 = y1;
        }
        else
        {
            if (x0 < _dirtyX0) _dirtyX0 = x0;
            if (y0 < _dirtyY0) _dirtyY0 = y0;
            if (x1 > _dirtyX1) _dirtyX1 = x1;
            if (y1 > _dirtyY1) _dirtyY1 = y1;
        }
    }

    private void WriteRowRgbaLocked(int x, int y, ReadOnlySpan<byte> rgbaRow)
    {
        if (_width <= 0 || _height <= 0 || y < 0 || y >= _height) return;
        var rowPixels = rgbaRow.Length / 4;
        if (rowPixels <= 0) return;

        var x0 = Math.Max(0, x);
        var x1 = Math.Min(_width, x + rowPixels);
        var copyPixels = x1 - x0;
        if (copyPixels <= 0) return;

        var srcOffset = (x0 - x) * 4;
        var copyBytes = copyPixels * 4;
        var dstOffset = (y * _width * 4) + (x0 * 4);
        rgbaRow.Slice(srcOffset, copyBytes).CopyTo(_pixels.AsSpan(dstOffset, copyBytes));
        ExpandDirtyLocked(x0, y, x1, y + 1);
    }

    internal readonly struct BatchWriter(RfbFramebuffer owner)
    {
        public void WriteTilePixels(int x, int y, int w, int h, ReadOnlySpan<byte> rgba) =>
            owner.WriteRawRectLocked(x, y, w, h, rgba, forceOpaqueAlpha: false);

        public void WriteRowRgba(int x, int y, ReadOnlySpan<byte> rgbaRow) =>
            owner.WriteRowRgbaLocked(x, y, rgbaRow);

        public void FillRect(int x, int y, int w, int h, byte r, byte g, byte b) =>
            owner.FillRectLocked(x, y, w, h, r, g, b);
    }
}
