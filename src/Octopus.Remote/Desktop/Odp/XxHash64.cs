using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// Pure-C#, NativeAOT-safe, bounds-check-free implementation of the 64-bit xxHash64 algorithm used for fast ODP tile hashing.
/// </summary>
internal static class XxHash64
{
    private const ulong Prime1 = 0x9E37_79B1_85EB_CA87UL;
    private const ulong Prime2 = 0xC2B2_AE3D_27D4_EB4FUL;
    private const ulong Prime3 = 0x1656_67B1_9E37_79F9UL;
    private const ulong Prime4 = 0x85EB_CA77_C2B2_AE63UL;
    private const ulong Prime5 = 0x27D4_EB2F_1656_67C5UL;

    public static ulong Compute(ReadOnlySpan<byte> data, ulong seed = 0)
    {
        unchecked
        {
            var len = data.Length;
            ref var baseRef = ref MemoryMarshal.GetReference(data);
            var offset = 0;
            ulong h64;

            if (len >= 32)
            {
                var v1 = seed + Prime1 + Prime2;
                var v2 = seed + Prime2;
                var v3 = seed;
                var v4 = seed - Prime1;
                var limit = len - 32;

                while (offset <= limit)
                {
                    v1 = Round(v1, ReadUInt64LE(ref baseRef, offset));
                    v2 = Round(v2, ReadUInt64LE(ref baseRef, offset + 8));
                    v3 = Round(v3, ReadUInt64LE(ref baseRef, offset + 16));
                    v4 = Round(v4, ReadUInt64LE(ref baseRef, offset + 24));
                    offset += 32;
                }

                h64 = BitOperations.RotateLeft(v1, 1)
                    + BitOperations.RotateLeft(v2, 7)
                    + BitOperations.RotateLeft(v3, 12)
                    + BitOperations.RotateLeft(v4, 18);

                h64 = MergeRound(h64, v1);
                h64 = MergeRound(h64, v2);
                h64 = MergeRound(h64, v3);
                h64 = MergeRound(h64, v4);
            }
            else
            {
                h64 = seed + Prime5;
            }

            h64 += (ulong)len;

            while (offset + 8 <= len)
            {
                var k1 = Round(0, ReadUInt64LE(ref baseRef, offset));
                h64 ^= k1;
                h64 = (BitOperations.RotateLeft(h64, 27) * Prime1) + Prime4;
                offset += 8;
            }

            if (offset + 4 <= len)
            {
                h64 ^= ReadUInt32LE(ref baseRef, offset) * Prime1;
                h64 = (BitOperations.RotateLeft(h64, 23) * Prime2) + Prime3;
                offset += 4;
            }

            while (offset < len)
            {
                h64 ^= Unsafe.Add(ref baseRef, offset) * Prime5;
                h64 = BitOperations.RotateLeft(h64, 11) * Prime1;
                offset++;
            }

            h64 ^= h64 >> 33;
            h64 *= Prime2;
            h64 ^= h64 >> 29;
            h64 *= Prime3;
            h64 ^= h64 >> 32;

            return h64;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong ReadUInt64LE(ref byte baseRef, int offset)
    {
        var v = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref baseRef, offset));
        return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ReadUInt32LE(ref byte baseRef, int offset)
    {
        var v = Unsafe.ReadUnaligned<uint>(ref Unsafe.Add(ref baseRef, offset));
        return BitConverter.IsLittleEndian ? v : BinaryPrimitives.ReverseEndianness(v);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Round(ulong acc, ulong input)
    {
        unchecked
        {
            acc += input * Prime2;
            acc = BitOperations.RotateLeft(acc, 31);
            return acc * Prime1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MergeRound(ulong acc, ulong val)
    {
        unchecked
        {
            val = Round(0, val);
            acc ^= val;
            return (acc * Prime1) + Prime4;
        }
    }
}
