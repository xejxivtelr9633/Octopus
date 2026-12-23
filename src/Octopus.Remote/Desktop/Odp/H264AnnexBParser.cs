using System.Buffers;
using System.Buffers.Binary;

namespace Octopus.Remote.Desktop.Odp;

/// <summary>H.264 NAL unit slice represented as a byte range inside an Annex-B buffer (excluding the start code).</summary>
public readonly record struct H264NalUnit(int Offset, int Length, byte NalType)
{
    public const byte TypeNonIdrSlice = 1;
    public const byte TypeIdrSlice = 5;
    public const byte TypeSei = 6;
    public const byte TypeSps = 7;
    public const byte TypePps = 8;
    public const byte TypeAud = 9;

    public bool IsVcl => NalType is >= 1 and <= 5;
}

/// <summary>
/// Zero-allocation H.264 Annex-B byte-stream parser and Annex-B → AVCC converter used by both the host H.264
/// encoder (access-unit splitting) and client hardware decoders (Apple VideoToolbox, Windows MF, Android MediaCodec,
/// HarmonyOS AVCodec).
/// </summary>
public static class H264AnnexBParser
{
    /// <summary>
    /// Scans <paramref name="annexB"/> for <c>00 00 01</c> and <c>00 00 00 01</c> start codes and appends each NAL unit
    /// (excluding start code bytes) into <paramref name="output"/>.
    /// </summary>
    public static int ParseNalUnits(ReadOnlySpan<byte> annexB, List<H264NalUnit> output)
    {
        output.Clear();
        var len = annexB.Length;
        var pos = 0;

        while (pos < len)
        {
            var startCodePos = FindStartCode(annexB, pos, out var startCodeLen);
            if (startCodePos < 0) break;

            var nalStart = startCodePos + startCodeLen;
            var nextStartCode = FindStartCode(annexB, nalStart, out _);
            var nalEnd = nextStartCode >= 0 ? nextStartCode : len;

            // Trim trailing zero padding bytes before the next start code if any.
            while (nalEnd > nalStart && annexB[nalEnd - 1] == 0 && nextStartCode < 0)
            {
                nalEnd--;
            }

            if (nalEnd > nalStart)
            {
                var nalType = (byte)(annexB[nalStart] & 0x1F);
                output.Add(new H264NalUnit(nalStart, nalEnd - nalStart, nalType));
            }

            pos = nextStartCode >= 0 ? nextStartCode : len;
        }

        return output.Count;
    }

    /// <summary>
    /// Converts VCL NAL units in <paramref name="annexB"/> into 4-byte big-endian length-prefixed AVCC format
    /// (required by Apple VideoToolbox <c>CMSampleBuffer</c>), while optionally extracting the latest SPS/PPS NALs.
    /// Returns the number of AVCC bytes written to <paramref name="avccDestination"/>.
    /// </summary>
    public static int ConvertToAvcc(
        ReadOnlySpan<byte> annexB,
        Span<byte> avccDestination,
        List<H264NalUnit> scratchNals,
        out ReadOnlySpan<byte> sps,
        out ReadOnlySpan<byte> pps,
        out bool isKeyFrame)
    {
        sps = default;
        pps = default;
        isKeyFrame = false;

        ParseNalUnits(annexB, scratchNals);
        var written = 0;

        for (var i = 0; i < scratchNals.Count; i++)
        {
            var nal = scratchNals[i];
            var slice = annexB.Slice(nal.Offset, nal.Length);

            if (nal.NalType == H264NalUnit.TypeSps)
            {
                sps = slice;
                continue;
            }

            if (nal.NalType == H264NalUnit.TypePps)
            {
                pps = slice;
                continue;
            }

            if (nal.NalType is H264NalUnit.TypeAud or H264NalUnit.TypeSei)
            {
                continue;
            }

            if (nal.NalType == H264NalUnit.TypeIdrSlice)
            {
                isKeyFrame = true;
            }

            if (written + 4 + nal.Length > avccDestination.Length)
            {
                return -1;
            }

            BinaryPrimitives.WriteUInt32BigEndian(avccDestination.Slice(written, 4), (uint)nal.Length);
            slice.CopyTo(avccDestination.Slice(written + 4, nal.Length));
            written += 4 + nal.Length;
        }

        return written;
    }

    /// <summary>Finds the next <c>00 00 01</c> or <c>00 00 00 01</c> start code at or after <paramref name="startIndex"/>.</summary>
    public static int FindStartCode(ReadOnlySpan<byte> data, int startIndex, out int startCodeLength)
    {
        var len = data.Length;
        var i = startIndex;
        while (i + 2 < len)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                if (data[i + 2] == 1)
                {
                    startCodeLength = 3;
                    return i;
                }

                if (i + 3 < len && data[i + 2] == 0 && data[i + 3] == 1)
                {
                    startCodeLength = 4;
                    return i;
                }
            }

            i++;
        }

        startCodeLength = 0;
        return -1;
    }
}

/// <summary>
/// Incremental H.264 Annex-B access-unit (picture) splitter for streaming zero-latency encoders such as
/// <c>ffmpeg -c:v libx264 -tune zerolatency -bf 0 -f h264 pipe:1</c>.
/// Emits each complete picture as soon as the next picture's header (AUD/SPS/PPS/VCL with <c>first_mb_in_slice == 0</c>)
/// begins, or on explicit flush.
/// </summary>
public sealed class H264AnnexBAccessUnitSplitter
{
    private readonly ArrayBufferWriter<byte> _pending = new(64 * 1024);
    private bool _hasVclInPending;

    public void Append(ReadOnlySpan<byte> chunk, Action<ReadOnlySpan<byte>, bool> onAccessUnit)
    {
        if (chunk.IsEmpty) return;

        var startPos = _pending.WrittenCount;
        var dst = _pending.GetSpan(chunk.Length);
        chunk.CopyTo(dst);
        _pending.Advance(chunk.Length);

        var searchFrom = Math.Max(0, startPos - 4);
        DrainCompleteUnits(searchFrom, onAccessUnit);
    }

    public void Flush(Action<ReadOnlySpan<byte>, bool> onAccessUnit)
    {
        if (_pending.WrittenCount > 0 && _hasVclInPending)
        {
            var span = _pending.WrittenSpan;
            onAccessUnit(span, ContainsIdr(span));
        }

        _pending.ResetWrittenCount();
        _hasVclInPending = false;
    }

    public void Reset()
    {
        _pending.ResetWrittenCount();
        _hasVclInPending = false;
    }

    private void DrainCompleteUnits(int searchFrom, Action<ReadOnlySpan<byte>, bool> onAccessUnit)
    {
        var scanPos = searchFrom;
        while (true)
        {
            var span = _pending.WrittenSpan;
            var scPos = H264AnnexBParser.FindStartCode(span, scanPos, out var scLen);
            if (scPos < 0 || scPos + scLen + 1 >= span.Length)
            {
                return;
            }

            var nalStart = scPos + scLen;
            var nalType = (byte)(span[nalStart] & 0x1F);

            // A new access unit starts when we already saw a VCL NAL in _pending and now encounter AUD, SPS, PPS, SEI,
            // or a new VCL NAL whose first_mb_in_slice == 0 (Exp-Golomb bit 7 == 1 -> byte >= 0x80).
            var startsNewPicture = _hasVclInPending && (
                nalType is H264NalUnit.TypeAud or H264NalUnit.TypeSps or H264NalUnit.TypePps or H264NalUnit.TypeSei
                || (nalType is H264NalUnit.TypeIdrSlice or H264NalUnit.TypeNonIdrSlice
                    && nalStart + 1 < span.Length
                    && (span[nalStart + 1] & 0x80) != 0));

            if (startsNewPicture && scPos > 0)
            {
                var unit = span[..scPos];
                onAccessUnit(unit, ContainsIdr(unit));

                // Shift remaining tail to index 0
                var remaining = span[scPos..];
                var remainingLen = remaining.Length;
                var temp = ArrayPool<byte>.Shared.Rent(remainingLen);
                try
                {
                    remaining.CopyTo(temp);
                    _pending.ResetWrittenCount();
                    temp.AsSpan(0, remainingLen).CopyTo(_pending.GetSpan(remainingLen));
                    _pending.Advance(remainingLen);
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(temp);
                }

                _hasVclInPending = nalType is >= 1 and <= 5;
                scanPos = scLen + 1;
                continue;
            }

            if (nalType is >= 1 and <= 5)
            {
                _hasVclInPending = true;
            }

            scanPos = nalStart + 1;
        }
    }

    private static bool ContainsIdr(ReadOnlySpan<byte> accessUnit)
    {
        var pos = 0;
        while (pos < accessUnit.Length)
        {
            var sc = H264AnnexBParser.FindStartCode(accessUnit, pos, out var scLen);
            if (sc < 0 || sc + scLen >= accessUnit.Length) return false;
            if ((accessUnit[sc + scLen] & 0x1F) == H264NalUnit.TypeIdrSlice) return true;
            pos = sc + scLen + 1;
        }

        return false;
    }
}
