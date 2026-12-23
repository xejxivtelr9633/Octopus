using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Octopus.Remote.Desktop;

/// <summary>
/// High-throughput RFC 6143 §7.7.6 ZRLE decoder backed by a single persistent <see cref="ZLibStream"/> and a 64 KiB
/// decompressed read buffer (eliminating per-byte virtual <c>ZLibStream.Read</c> calls) plus vectorized
/// <see cref="Span{T}.Fill"/> for solid/RLE tiles and single-lock batched framebuffer commits.
/// </summary>
internal sealed class RfbZrleDecoder : IDisposable
{
    private const int TileSize = 64;
    private const int InflateBufferSize = 64 * 1024;

    private readonly ZeroCopyFeedStream _feed = new();
    private ZLibStream? _zlib;
    private readonly byte[] _inflated = new byte[InflateBufferSize];
    private int _inflatedPos;
    private int _inflatedLen;

    private readonly byte[] _tileRgba = new byte[TileSize * TileSize * 4];
    private readonly byte[] _rawTileRgb = new byte[TileSize * TileSize * 3];
    private readonly uint[] _paletteRgba = new uint[128];
    private readonly byte[] _paletteRgb = new byte[128 * 3];

    public void DecodeRect(byte[] compressedBuffer, int compressedOffset, int compressedLength, int rectX, int rectY, int rectW, int rectH, RfbFramebuffer framebuffer)
    {
        _feed.SetSlice(compressedBuffer, compressedOffset, compressedLength);
        _zlib ??= new ZLibStream(_feed, CompressionMode.Decompress, leaveOpen: true);

        try
        {
            framebuffer.RunBatch(writer =>
            {
                for (var ty = 0; ty < rectH; ty += TileSize)
                {
                    var th = Math.Min(TileSize, rectH - ty);
                    for (var tx = 0; tx < rectW; tx += TileSize)
                    {
                        var tw = Math.Min(TileSize, rectW - tx);
                        DecodeTile(rectX + tx, rectY + ty, tw, th, writer);
                    }
                }
            });
        }
        finally
        {
            _feed.ClearSlice();
        }
    }

    private void DecodeTile(int tileX, int tileY, int tw, int th, RfbFramebuffer.BatchWriter writer)
    {
        var subencoding = ReadByte();
        var pixelCount = tw * th;

        if (subencoding == 0)
        {
            // Raw CPIXELs: bulk-read 3*N bytes in one call, unrolled 4x expand to RGBA uints.
            var rgbLen = pixelCount * 3;
            ReadExact(_rawTileRgb.AsSpan(0, rgbLen));
            RfbPixelUtils.ExpandRgb24ToRgba32(_rawTileRgb.AsSpan(0, rgbLen), _tileRgba.AsSpan(0, pixelCount * 4), pixelCount);
            writer.WriteTilePixels(tileX, tileY, tw, th, _tileRgba.AsSpan(0, pixelCount * 4));
            return;
        }

        if (subencoding == 1)
        {
            // Solid tile: 1 CPIXEL
            var r = ReadByte();
            var g = ReadByte();
            var b = ReadByte();
            writer.FillRect(tileX, tileY, tw, th, r, g, b);
            return;
        }

        if (subencoding is >= 2 and <= 16)
        {
            // Packed palette
            var paletteSize = subencoding;
            ReadPalette(paletteSize);
            var bitsPerIndex = paletteSize == 2 ? 1 : (paletteSize <= 4 ? 2 : 4);
            var mask = (1 << bitsPerIndex) - 1;
            var dstU32 = MemoryMarshal.Cast<byte, uint>(_tileRgba.AsSpan(0, pixelCount * 4));

            var d = 0;
            for (var row = 0; row < th; row++)
            {
                var bitBuffer = 0;
                var bitsLeft = 0;
                for (var col = 0; col < tw; col++)
                {
                    if (bitsLeft == 0)
                    {
                        bitBuffer = ReadByte();
                        bitsLeft = 8;
                    }

                    bitsLeft -= bitsPerIndex;
                    var idx = (bitBuffer >> bitsLeft) & mask;
                    dstU32[d++] = _paletteRgba[idx < paletteSize ? idx : 0];
                }
            }

            writer.WriteTilePixels(tileX, tileY, tw, th, _tileRgba.AsSpan(0, pixelCount * 4));
            return;
        }

        if (subencoding == 128)
        {
            // Plain RLE
            var dstU32 = MemoryMarshal.Cast<byte, uint>(_tileRgba.AsSpan(0, pixelCount * 4));
            var filled = 0;
            while (filled < pixelCount)
            {
                var r = ReadByte();
                var g = ReadByte();
                var b = ReadByte();
                var packed = (uint)(r | (g << 8) | (b << 16) | (0xFF << 24));
                var runLen = Math.Min(ReadRunLength(), pixelCount - filled);
                dstU32.Slice(filled, runLen).Fill(packed);
                filled += runLen;
            }

            writer.WriteTilePixels(tileX, tileY, tw, th, _tileRgba.AsSpan(0, pixelCount * 4));
            return;
        }

        if (subencoding >= 130)
        {
            // Palette RLE
            var paletteSize = subencoding - 128;
            ReadPalette(paletteSize);
            var dstU32 = MemoryMarshal.Cast<byte, uint>(_tileRgba.AsSpan(0, pixelCount * 4));

            var filled = 0;
            while (filled < pixelCount)
            {
                var b0 = ReadByte();
                var idx = b0 & 0x7F;
                var runLen = (b0 & 0x80) != 0 ? ReadRunLength() : 1;
                var packed = _paletteRgba[idx < paletteSize ? idx : 0];
                var clamped = Math.Min(runLen, pixelCount - filled);
                dstU32.Slice(filled, clamped).Fill(packed);
                filled += clamped;
            }

            writer.WriteTilePixels(tileX, tileY, tw, th, _tileRgba.AsSpan(0, pixelCount * 4));
            return;
        }

        throw new InvalidDataException($"Unsupported RFB ZRLE subencoding {subencoding}.");
    }

    private void ReadPalette(int paletteSize)
    {
        ReadExact(_paletteRgb.AsSpan(0, paletteSize * 3));
        var s = 0;
        for (var i = 0; i < paletteSize; i++)
        {
            _paletteRgba[i] = (uint)(_paletteRgb[s] | (_paletteRgb[s + 1] << 8) | (_paletteRgb[s + 2] << 16) | (0xFF << 24));
            s += 3;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private int ReadRunLength()
    {
        var len = 1;
        while (true)
        {
            var b = ReadByte();
            len += b;
            if (b != 255) return len;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private byte ReadByte() =>
        _inflatedPos < _inflatedLen ? _inflated[_inflatedPos++] : FillAndReadByte();

    private byte FillAndReadByte()
    {
        RefillInflated();
        return _inflated[_inflatedPos++];
    }

    private void ReadExact(Span<byte> destination)
    {
        var offset = 0;
        while (offset < destination.Length)
        {
            var avail = _inflatedLen - _inflatedPos;
            if (avail > 0)
            {
                var take = Math.Min(avail, destination.Length - offset);
                _inflated.AsSpan(_inflatedPos, take).CopyTo(destination.Slice(offset, take));
                _inflatedPos += take;
                offset += take;
                continue;
            }

            RefillInflated();
        }
    }

    private void RefillInflated()
    {
        var zlib = _zlib ?? throw new InvalidOperationException("ZRLE stream is not initialized.");
        var read = zlib.Read(_inflated, 0, _inflated.Length);
        if (read <= 0)
        {
            throw new EndOfStreamException("Unexpected end of ZRLE zlib stream.");
        }

        _inflatedPos = 0;
        _inflatedLen = read;
    }

    public void Dispose()
    {
        _zlib?.Dispose();
        _feed.Dispose();
    }
}
