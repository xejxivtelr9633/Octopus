using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;

namespace Octopus.Remote.Desktop;

/// <summary>
/// Callback invoked per decoded row of a Tight JPEG rectangle to copy RGBA8888 pixels directly into the framebuffer.
/// </summary>
public delegate void RfbJpegRowWriter(int rowIndex, ReadOnlySpan<byte> rgbaRow);

/// <summary>
/// Pluggable NativeAOT-safe JPEG decoder used by <see cref="RfbTightDecoder"/> when decoding Tight JPEG rectangles.
/// </summary>
public delegate bool RfbJpegDecoder(byte[] jpegBytes, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow);

/// <summary>
/// High-performance RFB Tight encoding (Encoding 7) decoder compatible with TigerVNC / TightVNC servers.
/// Supports Fill (<c>0x80</c>), JPEG (<c>0x90</c>), and Basic (<c>0x00..0x7F</c>) with Copy, Palette (1-bit and 8-bit),
/// and Gradient filters across 4 persistent <see cref="ZLibStream"/> channels with zero per-rectangle wrapper allocations.
/// </summary>
internal sealed class RfbTightDecoder(RfbJpegDecoder? jpegDecoder) : IDisposable
{
    private const int StreamCount = 4;
    private const int MaxTightCompressedBytes = 32 * 1024 * 1024;

    private readonly ZeroCopyFeedStream[] _feeds =
    [
        new ZeroCopyFeedStream(),
        new ZeroCopyFeedStream(),
        new ZeroCopyFeedStream(),
        new ZeroCopyFeedStream(),
    ];
    private readonly ZLibStream?[] _zlibs = new ZLibStream?[StreamCount];
    private readonly uint[] _paletteRgba = new uint[256];
    private readonly byte[] _ctrlScratch = new byte[4];

    public async ValueTask<bool> DecodeRectAsync(
        Func<Memory<byte>, CancellationToken, ValueTask> readExactAsync,
        int rectX,
        int rectY,
        int rectW,
        int rectH,
        RfbFramebuffer framebuffer,
        CancellationToken cancellationToken)
    {
        await readExactAsync(_ctrlScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        var compCtrl = _ctrlScratch[0];

        // Bits 0..3 reset the corresponding persistent zlib streams before decoding this rectangle.
        for (var i = 0; i < StreamCount; i++)
        {
            if ((compCtrl & (1 << i)) != 0)
            {
                _zlibs[i]?.Dispose();
                _zlibs[i] = null;
            }
        }

        var topBits = compCtrl >> 4;

        // FillCompression (0x80): 1 TPIXEL (R, G, B)
        if (topBits == 0x08)
        {
            await readExactAsync(_ctrlScratch.AsMemory(0, 3), cancellationToken).ConfigureAwait(false);
            framebuffer.FillRect(rectX, rectY, rectW, rectH, _ctrlScratch[0], _ctrlScratch[1], _ctrlScratch[2]);
            return false;
        }

        // JpegCompression (0x90): compact length + raw JPEG stream
        if (topBits == 0x09)
        {
            var jpegLen = await ReadCompactLengthAsync(readExactAsync, cancellationToken).ConfigureAwait(false);
            if (jpegLen <= 0 || jpegLen > MaxTightCompressedBytes)
            {
                throw new InvalidDataException($"Invalid Tight JPEG payload length {jpegLen}.");
            }

            var jpegBytes = new byte[jpegLen];
            await readExactAsync(jpegBytes.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (jpegDecoder is null)
            {
                throw new InvalidDataException("Received Tight JPEG rectangle without a configured JPEG decoder.");
            }

            var ok = framebuffer.WriteJpegRect(rectX, rectY, rectW, rectH, writeRow =>
                jpegDecoder(jpegBytes, rectW, rectH, writeRow));
            if (!ok)
            {
                throw new InvalidDataException($"Failed to decode Tight JPEG rectangle ({rectW}x{rectH}, {jpegLen} bytes).");
            }

            return true;
        }

        // BasicCompression (0x00..0x7F)
        if ((compCtrl & 0x80) != 0)
        {
            throw new InvalidDataException($"Unsupported Tight compression control 0x{compCtrl:X2}.");
        }

        var streamId = (compCtrl >> 4) & 0x03;
        var filterId = 0;
        if ((compCtrl & 0x40) != 0)
        {
            await readExactAsync(_ctrlScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            filterId = _ctrlScratch[0];
        }

        switch (filterId)
        {
            case 0: // CopyFilter (raw TPIXEL RGB24)
                await DecodeCopyFilterAsync(readExactAsync, streamId, rectX, rectY, rectW, rectH, framebuffer, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case 1: // PaletteFilter (1-bit or 8-bit indexed)
                await DecodePaletteFilterAsync(readExactAsync, streamId, rectX, rectY, rectW, rectH, framebuffer, cancellationToken)
                    .ConfigureAwait(false);
                break;
            case 2: // GradientFilter (per-channel Paeth-like gradient predictor)
                await DecodeGradientFilterAsync(readExactAsync, streamId, rectX, rectY, rectW, rectH, framebuffer, cancellationToken)
                    .ConfigureAwait(false);
                break;
            default:
                throw new InvalidDataException($"Unsupported Tight filter id {filterId}.");
        }

        return false;
    }

    private async ValueTask DecodeCopyFilterAsync(
        Func<Memory<byte>, CancellationToken, ValueTask> readExactAsync,
        int streamId,
        int rectX,
        int rectY,
        int rectW,
        int rectH,
        RfbFramebuffer framebuffer,
        CancellationToken cancellationToken)
    {
        var pixelCount = rectW * rectH;
        var rawSize = pixelCount * 3;
        if (rawSize <= 0) return;

        var rawBuf = ArrayPool<byte>.Shared.Rent(rawSize);
        var rgbaBuf = ArrayPool<byte>.Shared.Rent(pixelCount * 4);
        try
        {
            await ReadBasicDataAsync(readExactAsync, streamId, rawBuf, rawSize, cancellationToken).ConfigureAwait(false);
            RfbPixelUtils.ExpandRgb24ToRgba32(rawBuf.AsSpan(0, rawSize), rgbaBuf.AsSpan(0, pixelCount * 4), pixelCount);
            framebuffer.WriteTilePixels(rectX, rectY, rectW, rectH, rgbaBuf.AsSpan(0, pixelCount * 4));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rgbaBuf);
            ArrayPool<byte>.Shared.Return(rawBuf);
        }
    }

    private async ValueTask DecodePaletteFilterAsync(
        Func<Memory<byte>, CancellationToken, ValueTask> readExactAsync,
        int streamId,
        int rectX,
        int rectY,
        int rectW,
        int rectH,
        RfbFramebuffer framebuffer,
        CancellationToken cancellationToken)
    {
        await readExactAsync(_ctrlScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        var paletteSize = _ctrlScratch[0] + 1;
        var paletteBytesLen = paletteSize * 3;
        var paletteRgb = ArrayPool<byte>.Shared.Rent(paletteBytesLen);
        try
        {
            await readExactAsync(paletteRgb.AsMemory(0, paletteBytesLen), cancellationToken).ConfigureAwait(false);
            var s = 0;
            for (var i = 0; i < paletteSize; i++, s += 3)
            {
                _paletteRgba[i] = (uint)(paletteRgb[s] | (paletteRgb[s + 1] << 8) | (paletteRgb[s + 2] << 16) | (0xFF << 24));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(paletteRgb);
        }

        if (rectW <= 0 || rectH <= 0) return;

        var oneBit = paletteSize <= 2;
        var rowBytes = oneBit ? (rectW + 7) / 8 : rectW;
        var rawSize = rowBytes * rectH;
        var rawBuf = ArrayPool<byte>.Shared.Rent(rawSize);
        var rowRgba = ArrayPool<byte>.Shared.Rent(rectW * 4);
        try
        {
            await ReadBasicDataAsync(readExactAsync, streamId, rawBuf, rawSize, cancellationToken).ConfigureAwait(false);

            framebuffer.RunBatch(writer =>
            {
                var dstU32 = MemoryMarshal.Cast<byte, uint>(rowRgba.AsSpan(0, rectW * 4));
                if (oneBit)
                {
                    var c0 = _paletteRgba[0];
                    var c1 = paletteSize > 1 ? _paletteRgba[1] : c0;
                    for (var row = 0; row < rectH; row++)
                    {
                        var rowBase = row * rowBytes;
                        var x = 0;
                        for (var bIdx = 0; bIdx < rowBytes; bIdx++)
                        {
                            var bits = rawBuf[rowBase + bIdx];
                            var end = Math.Min(rectW, x + 8);
                            for (var bit = 7; x < end; x++, bit--)
                            {
                                dstU32[x] = ((bits >> bit) & 1) != 0 ? c1 : c0;
                            }
                        }

                        writer.WriteRowRgba(rectX, rectY + row, rowRgba.AsSpan(0, rectW * 4));
                    }
                }
                else
                {
                    for (var row = 0; row < rectH; row++)
                    {
                        var rowBase = row * rowBytes;
                        for (var x = 0; x < rectW; x++)
                        {
                            var idx = rawBuf[rowBase + x];
                            dstU32[x] = _paletteRgba[idx < paletteSize ? idx : 0];
                        }

                        writer.WriteRowRgba(rectX, rectY + row, rowRgba.AsSpan(0, rectW * 4));
                    }
                }
            });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowRgba);
            ArrayPool<byte>.Shared.Return(rawBuf);
        }
    }

    private async ValueTask DecodeGradientFilterAsync(
        Func<Memory<byte>, CancellationToken, ValueTask> readExactAsync,
        int streamId,
        int rectX,
        int rectY,
        int rectW,
        int rectH,
        RfbFramebuffer framebuffer,
        CancellationToken cancellationToken)
    {
        var pixelCount = rectW * rectH;
        var rawSize = pixelCount * 3;
        if (rawSize <= 0) return;

        var rawBuf = ArrayPool<byte>.Shared.Rent(rawSize);
        var prevRow = ArrayPool<byte>.Shared.Rent(rectW * 3);
        var currRow = ArrayPool<byte>.Shared.Rent(rectW * 3);
        var rowRgba = ArrayPool<byte>.Shared.Rent(rectW * 4);
        try
        {
            await ReadBasicDataAsync(readExactAsync, streamId, rawBuf, rawSize, cancellationToken).ConfigureAwait(false);
            Array.Clear(prevRow, 0, rectW * 3);

            framebuffer.RunBatch(writer =>
            {
                var srcPos = 0;
                for (var y = 0; y < rectH; y++)
                {
                    var leftR = 0;
                    var leftG = 0;
                    var leftB = 0;
                    var aboveLeftR = 0;
                    var aboveLeftG = 0;
                    var aboveLeftB = 0;

                    for (var x = 0; x < rectW; x++)
                    {
                        var off = x * 3;
                        var aboveR = prevRow[off];
                        var aboveG = prevRow[off + 1];
                        var aboveB = prevRow[off + 2];

                        var estR = Math.Clamp(leftR + aboveR - aboveLeftR, 0, 255);
                        var estG = Math.Clamp(leftG + aboveG - aboveLeftG, 0, 255);
                        var estB = Math.Clamp(leftB + aboveB - aboveLeftB, 0, 255);

                        var r = (byte)((estR + rawBuf[srcPos]) & 0xFF);
                        var g = (byte)((estG + rawBuf[srcPos + 1]) & 0xFF);
                        var b = (byte)((estB + rawBuf[srcPos + 2]) & 0xFF);
                        srcPos += 3;

                        currRow[off] = r;
                        currRow[off + 1] = g;
                        currRow[off + 2] = b;

                        aboveLeftR = aboveR;
                        aboveLeftG = aboveG;
                        aboveLeftB = aboveB;
                        leftR = r;
                        leftG = g;
                        leftB = b;
                    }

                    RfbPixelUtils.ExpandRgb24ToRgba32(currRow.AsSpan(0, rectW * 3), rowRgba.AsSpan(0, rectW * 4), rectW);
                    writer.WriteRowRgba(rectX, rectY + y, rowRgba.AsSpan(0, rectW * 4));
                    (prevRow, currRow) = (currRow, prevRow);
                }
            });
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rowRgba);
            ArrayPool<byte>.Shared.Return(currRow);
            ArrayPool<byte>.Shared.Return(prevRow);
            ArrayPool<byte>.Shared.Return(rawBuf);
        }
    }

    private async ValueTask ReadBasicDataAsync(
        Func<Memory<byte>, CancellationToken, ValueTask> readExactAsync,
        int streamId,
        byte[] outputBuffer,
        int rawSize,
        CancellationToken cancellationToken)
    {
        // Tight spec: payloads strictly smaller than 12 bytes are sent uncompressed with no compact length prefix.
        if (rawSize < 12)
        {
            await readExactAsync(outputBuffer.AsMemory(0, rawSize), cancellationToken).ConfigureAwait(false);
            return;
        }

        var compressedLen = await ReadCompactLengthAsync(readExactAsync, cancellationToken).ConfigureAwait(false);
        if (compressedLen <= 0 || compressedLen > MaxTightCompressedBytes)
        {
            throw new InvalidDataException($"Invalid Tight compressed length {compressedLen}.");
        }

        var compressed = ArrayPool<byte>.Shared.Rent(compressedLen);
        try
        {
            await readExactAsync(compressed.AsMemory(0, compressedLen), cancellationToken).ConfigureAwait(false);
            var feed = _feeds[streamId];
            feed.SetSlice(compressed, 0, compressedLen);
            var zlib = _zlibs[streamId] ??= new ZLibStream(feed, CompressionMode.Decompress, leaveOpen: true);

            try
            {
                var offset = 0;
                while (offset < rawSize)
                {
                    var read = zlib.Read(outputBuffer, offset, rawSize - offset);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Unexpected end of Tight zlib stream {streamId} ({offset}/{rawSize} bytes).");
                    }

                    offset += read;
                }
            }
            finally
            {
                feed.ClearSlice();
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(compressed);
        }
    }

    private async ValueTask<int> ReadCompactLengthAsync(
        Func<Memory<byte>, CancellationToken, ValueTask> readExactAsync,
        CancellationToken cancellationToken)
    {
        await readExactAsync(_ctrlScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
        var b0 = _ctrlScratch[0];
        var len = b0 & 0x7F;
        if ((b0 & 0x80) != 0)
        {
            await readExactAsync(_ctrlScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
            var b1 = _ctrlScratch[0];
            len |= (b1 & 0x7F) << 7;
            if ((b1 & 0x80) != 0)
            {
                await readExactAsync(_ctrlScratch.AsMemory(0, 1), cancellationToken).ConfigureAwait(false);
                var b2 = _ctrlScratch[0];
                len |= b2 << 14;
            }
        }

        return len;
    }

    public void Dispose()
    {
        for (var i = 0; i < StreamCount; i++)
        {
            _zlibs[i]?.Dispose();
            _zlibs[i] = null;
            _feeds[i].Dispose();
        }
    }
}
