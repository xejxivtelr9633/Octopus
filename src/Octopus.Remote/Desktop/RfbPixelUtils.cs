using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

namespace Octopus.Remote.Desktop;

/// <summary>
/// Vectorized and unrolled pixel conversion primitives shared across RFB decoders and <see cref="RfbFramebuffer"/>.
/// </summary>
public static class RfbPixelUtils
{
    /// <summary>
    /// Forces the alpha channel (<c>0xFF00_0000u</c>) of packed RGBA8888 pixels in-place using AVX2 (<see cref="Vector256"/>)
    /// or NEON/SSE2 (<see cref="Vector128"/>) SIMD with a scalar tail.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ForceOpaqueAlphaInPlace(Span<byte> rgbaBytes)
    {
        var pixels = MemoryMarshal.Cast<byte, uint>(rgbaBytes);
        var count = pixels.Length;
        var i = 0;
        ref var baseRef = ref MemoryMarshal.GetReference(pixels);

        if (Vector256.IsHardwareAccelerated && count >= Vector256<uint>.Count)
        {
            var alphaMask = Vector256.Create(0xFF00_0000u);
            var limit = count - Vector256<uint>.Count;
            for (; i <= limit; i += Vector256<uint>.Count)
            {
                ref var ptr = ref Unsafe.Add(ref baseRef, i);
                var v = Vector256.LoadUnsafe(ref ptr);
                Vector256.BitwiseOr(v, alphaMask).StoreUnsafe(ref ptr);
            }
        }
        else if (Vector128.IsHardwareAccelerated && count >= Vector128<uint>.Count)
        {
            var alphaMask = Vector128.Create(0xFF00_0000u);
            var limit = count - Vector128<uint>.Count;
            for (; i <= limit; i += Vector128<uint>.Count)
            {
                ref var ptr = ref Unsafe.Add(ref baseRef, i);
                var v = Vector128.LoadUnsafe(ref ptr);
                Vector128.BitwiseOr(v, alphaMask).StoreUnsafe(ref ptr);
            }
        }

        for (; i < count; i++)
        {
            Unsafe.Add(ref baseRef, i) |= 0xFF00_0000u;
        }
    }

    /// <summary>
    /// Expands tightly packed 24-bit <c>[R, G, B]</c> pixels into opaque 32-bit <c>[R, G, B, 0xFF]</c> pixels using
    /// 4× unaligned 32-bit loads on little-endian CPUs (zero bounds checks in the inner loop).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ExpandRgb24ToRgba32(ReadOnlySpan<byte> srcRgb, Span<byte> dstRgba, int pixelCount)
    {
        if (pixelCount <= 0) return;

        var dstU32 = MemoryMarshal.Cast<byte, uint>(dstRgba);
        ref var srcRef = ref MemoryMarshal.GetReference(srcRgb);
        ref var dstRef = ref MemoryMarshal.GetReference(dstU32);

        if (BitConverter.IsLittleEndian)
        {
            // For any pixel i < pixelCount - 1, reading 4 bytes at offset (i * 3) stays strictly within (pixelCount * 3) bytes.
            var safeLimit = pixelCount - 1;
            var i = 0;
            var s = 0;
            var unrollLimit = safeLimit - 3;

            for (; i < unrollLimit; i += 4, s += 12)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, s)) | 0xFF00_0000u;
                Unsafe.Add(ref dstRef, i + 1) = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, s + 3)) | 0xFF00_0000u;
                Unsafe.Add(ref dstRef, i + 2) = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, s + 6)) | 0xFF00_0000u;
                Unsafe.Add(ref dstRef, i + 3) = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, s + 9)) | 0xFF00_0000u;
            }

            for (; i < safeLimit; i++, s += 3)
            {
                Unsafe.Add(ref dstRef, i) = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref srcRef, s)) | 0xFF00_0000u;
            }

            // Final pixel (3-byte read only so we never read past srcRgb).
            var r = Unsafe.Add(ref srcRef, s);
            var g = Unsafe.Add(ref srcRef, s + 1);
            var b = Unsafe.Add(ref srcRef, s + 2);
            Unsafe.Add(ref dstRef, safeLimit) = (uint)(r | (g << 8) | (b << 16) | (0xFF << 24));
        }
        else
        {
            var s = 0;
            for (var i = 0; i < pixelCount; i++, s += 3)
            {
                var r = Unsafe.Add(ref srcRef, s);
                var g = Unsafe.Add(ref srcRef, s + 1);
                var b = Unsafe.Add(ref srcRef, s + 2);
                Unsafe.Add(ref dstRef, i) = (uint)(r | (g << 8) | (b << 16) | (0xFF << 24));
            }
        }
    }

    /// <summary>
    /// Packs 32-bit <c>[R, G, B, A]</c> pixels into tightly packed 24-bit <c>[R, G, B]</c> pixels using 4× unrolled
    /// unaligned writes on little-endian CPUs (zero bounds checks in the hot loop).
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void PackRgba32ToRgb24(ReadOnlySpan<byte> srcRgba, Span<byte> dstRgb, int pixelCount)
    {
        if (pixelCount <= 0) return;

        var srcU32 = MemoryMarshal.Cast<byte, uint>(srcRgba);
        ref var srcRef = ref MemoryMarshal.GetReference(srcU32);
        ref var dstRef = ref MemoryMarshal.GetReference(dstRgb);

        if (BitConverter.IsLittleEndian)
        {
            // For any pixel i < pixelCount - 1, writing 4 bytes at offset (i * 3) stays strictly within (pixelCount * 3) bytes;
            // the overlapping 4th byte is immediately overwritten by pixel (i + 1).
            var safeLimit = pixelCount - 1;
            var i = 0;
            var d = 0;
            var unrollLimit = safeLimit - 3;

            for (; i < unrollLimit; i += 4, d += 12)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, d), Unsafe.Add(ref srcRef, i));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, d + 3), Unsafe.Add(ref srcRef, i + 1));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, d + 6), Unsafe.Add(ref srcRef, i + 2));
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, d + 9), Unsafe.Add(ref srcRef, i + 3));
            }

            for (; i < safeLimit; i++, d += 3)
            {
                Unsafe.WriteUnaligned(ref Unsafe.Add(ref dstRef, d), Unsafe.Add(ref srcRef, i));
            }

            var last = Unsafe.Add(ref srcRef, safeLimit);
            Unsafe.Add(ref dstRef, d) = (byte)last;
            Unsafe.Add(ref dstRef, d + 1) = (byte)(last >> 8);
            Unsafe.Add(ref dstRef, d + 2) = (byte)(last >> 16);
        }
        else
        {
            ref var srcBytes = ref MemoryMarshal.GetReference(srcRgba);
            var s = 0;
            var d = 0;
            for (var i = 0; i < pixelCount; i++, s += 4, d += 3)
            {
                Unsafe.Add(ref dstRef, d) = Unsafe.Add(ref srcBytes, s);
                Unsafe.Add(ref dstRef, d + 1) = Unsafe.Add(ref srcBytes, s + 1);
                Unsafe.Add(ref dstRef, d + 2) = Unsafe.Add(ref srcBytes, s + 2);
            }
        }
    }

    /// <summary>
    /// Converts X11/Windows <c>BGRX</c> 32bpp pixels to opaque <c>RGBA8888</c> (<c>A = 0xFF</c>) using AVX2
    /// (<c>Vector256.Shuffle</c>) or NEON/SSSE3 (<c>Vector128.Shuffle</c>) SIMD with a scalar tail.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static void ConvertBgrxToRgba(ReadOnlySpan<byte> srcBgrx, Span<byte> dstRgba)
    {
        var byteLen = Math.Min(srcBgrx.Length, dstRgba.Length) & ~3;
        if (byteLen <= 0) return;

        ref var srcRef = ref MemoryMarshal.GetReference(srcBgrx);
        ref var dstRef = ref MemoryMarshal.GetReference(dstRgba);
        var offset = 0;

        if (Vector256.IsHardwareAccelerated && byteLen >= 32)
        {
            var shuffleMask = Vector256.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15,
                18, 17, 16, 19, 22, 21, 20, 23, 26, 25, 24, 27, 30, 29, 28, 31);
            var alphaMask = Vector256.Create(0xFF00_0000u).AsByte();
            var limit = byteLen - 32;
            for (; offset <= limit; offset += 32)
            {
                var v = Vector256.LoadUnsafe(ref Unsafe.Add(ref srcRef, offset));
                var swapped = Vector256.Shuffle(v, shuffleMask);
                Vector256.BitwiseOr(swapped, alphaMask).StoreUnsafe(ref Unsafe.Add(ref dstRef, offset));
            }
        }
        else if (Vector128.IsHardwareAccelerated && byteLen >= 16)
        {
            var shuffleMask = Vector128.Create(
                (byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15);
            var alphaMask = Vector128.Create(0xFF00_0000u).AsByte();
            var limit = byteLen - 16;
            for (; offset <= limit; offset += 16)
            {
                var v = Vector128.LoadUnsafe(ref Unsafe.Add(ref srcRef, offset));
                var swapped = Vector128.Shuffle(v, shuffleMask);
                Vector128.BitwiseOr(swapped, alphaMask).StoreUnsafe(ref Unsafe.Add(ref dstRef, offset));
            }
        }

        for (; offset < byteLen; offset += 4)
        {
            Unsafe.Add(ref dstRef, offset) = Unsafe.Add(ref srcRef, offset + 2);
            Unsafe.Add(ref dstRef, offset + 1) = Unsafe.Add(ref srcRef, offset + 1);
            Unsafe.Add(ref dstRef, offset + 2) = Unsafe.Add(ref srcRef, offset);
            Unsafe.Add(ref dstRef, offset + 3) = 0xFF;
        }
    }

    /// <summary>
    /// Converts semi-planar <c>NV12</c> (Y plane + interleaved UV plane, BT.601 studio swing) into opaque
    /// <c>RGBA8888</c> row-by-row directly through <paramref name="writeRow"/> using fixed-point arithmetic and a
    /// single pooled row buffer (zero per-frame heap allocation). Used by Windows Media Foundation, Android MediaCodec,
    /// and HarmonyOS AVCodec hardware H.264 decoders.
    /// </summary>
    public static void ConvertNv12ToRgba(
        ReadOnlySpan<byte> yPlane,
        int yStride,
        ReadOnlySpan<byte> uvPlane,
        int uvStride,
        int width,
        int height,
        RfbJpegRowWriter writeRow)
    {
        if (width <= 0 || height <= 0) return;
        var rowBytes = width * 4;
        var rowBuf = ArrayPool<byte>.Shared.Rent(rowBytes);
        try
        {
            var dst = rowBuf.AsSpan(0, rowBytes);
            ref var yRef = ref MemoryMarshal.GetReference(yPlane);
            ref var uvRef = ref MemoryMarshal.GetReference(uvPlane);
            ref var dstRef = ref MemoryMarshal.GetReference(dst);

            for (var y = 0; y < height; y++)
            {
                var yRowOff = y * yStride;
                var uvRowOff = (y >> 1) * uvStride;
                var d = 0;
                for (var x = 0; x < width; x++, d += 4)
                {
                    var uvOff = uvRowOff + (x & ~1);
                    var c = Unsafe.Add(ref yRef, yRowOff + x) - 16;
                    if (c < 0) c = 0;
                    var u = Unsafe.Add(ref uvRef, uvOff) - 128;
                    var v = Unsafe.Add(ref uvRef, uvOff + 1) - 128;

                    var yScaled = (298 * c) + 128;
                    var r = (yScaled + (409 * v)) >> 8;
                    var g = (yScaled - (100 * u) - (208 * v)) >> 8;
                    var b = (yScaled + (516 * u)) >> 8;

                    Unsafe.Add(ref dstRef, d) = (byte)Math.Clamp(r, 0, 255);
                    Unsafe.Add(ref dstRef, d + 1) = (byte)Math.Clamp(g, 0, 255);
                    Unsafe.Add(ref dstRef, d + 2) = (byte)Math.Clamp(b, 0, 255);
                    Unsafe.Add(ref dstRef, d + 3) = 0xFF;
                }

                writeRow(y, dst);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowBuf);
        }
    }

    /// <summary>
    /// Converts planar <c>YUV420p</c> (Y, U, V planes, BT.601 studio swing) into opaque <c>RGBA8888</c> row-by-row
    /// through <paramref name="writeRow"/> with a single pooled row buffer.
    /// </summary>
    public static void ConvertYuv420pToRgba(
        ReadOnlySpan<byte> yPlane,
        int yStride,
        ReadOnlySpan<byte> uPlane,
        int uStride,
        ReadOnlySpan<byte> vPlane,
        int vStride,
        int width,
        int height,
        RfbJpegRowWriter writeRow,
        int uvPixelStride = 1)
    {
        if (width <= 0 || height <= 0) return;
        var rowBytes = width * 4;
        var rowBuf = ArrayPool<byte>.Shared.Rent(rowBytes);
        try
        {
            var dst = rowBuf.AsSpan(0, rowBytes);
            ref var yRef = ref MemoryMarshal.GetReference(yPlane);
            ref var uRef = ref MemoryMarshal.GetReference(uPlane);
            ref var vRef = ref MemoryMarshal.GetReference(vPlane);
            ref var dstRef = ref MemoryMarshal.GetReference(dst);

            for (var y = 0; y < height; y++)
            {
                var yRowOff = y * yStride;
                var uRowOff = (y >> 1) * uStride;
                var vRowOff = (y >> 1) * vStride;
                var d = 0;
                for (var x = 0; x < width; x++, d += 4)
                {
                    var chromaX = (x >> 1) * uvPixelStride;
                    var c = Unsafe.Add(ref yRef, yRowOff + x) - 16;
                    if (c < 0) c = 0;
                    var u = Unsafe.Add(ref uRef, uRowOff + chromaX) - 128;
                    var v = Unsafe.Add(ref vRef, vRowOff + chromaX) - 128;

                    var yScaled = (298 * c) + 128;
                    var r = (yScaled + (409 * v)) >> 8;
                    var g = (yScaled - (100 * u) - (208 * v)) >> 8;
                    var b = (yScaled + (516 * u)) >> 8;

                    Unsafe.Add(ref dstRef, d) = (byte)Math.Clamp(r, 0, 255);
                    Unsafe.Add(ref dstRef, d + 1) = (byte)Math.Clamp(g, 0, 255);
                    Unsafe.Add(ref dstRef, d + 2) = (byte)Math.Clamp(b, 0, 255);
                    Unsafe.Add(ref dstRef, d + 3) = 0xFF;
                }

                writeRow(y, dst);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowBuf);
        }
    }
}

/// <summary>
/// Zero-copy slice-backed stream feeding persistent <see cref="System.IO.Compression.ZLibStream"/> instances across
/// consecutive ZRLE / Tight rectangles without allocating per-rectangle wrapper streams.
/// </summary>
internal sealed class ZeroCopyFeedStream : Stream
{
    private byte[]? _buffer;
    private int _pos;
    private int _end;

    public void SetSlice(byte[] buffer, int offset, int length)
    {
        _buffer = buffer;
        _pos = offset;
        _end = offset + length;
    }

    public void ClearSlice()
    {
        _buffer = null;
        _pos = 0;
        _end = 0;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (_buffer is null || _pos >= _end) return 0;
        var take = Math.Min(buffer.Length, _end - _pos);
        _buffer.AsSpan(_pos, take).CopyTo(buffer);
        _pos += take;
        return take;
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
