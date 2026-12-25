using System.Buffers.Binary;
using AwAUI.Graphics;
using AwAUI.Imaging;
using AwAUI.Platform;
using Octopus.Runtime;

namespace Octopus.App.AgentGui;

/// <summary>A validated original PNG, or the decoded clipboard pixels when no usable PNG is offered.</summary>
internal sealed record AwPastedImage(byte[]? Png, Bitmap? Bitmap) : IDisposable
{
    public byte[] GetPngBytes() => Png ?? (Bitmap is { } bitmap ? PngCodec.Encode(bitmap) : []);

    public void Dispose() => Bitmap?.Dispose();
}

internal static class AwPastedImages
{
    private static readonly string[] PngFormats = ["image/png", "public.png"];
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>Called only for explicit image paste. Keep platform clipboard calls on the host UI dispatcher.</summary>
    public static async Task<AwPastedImage?> ReadAsync(Clipboard clipboard)
    {
        ArgumentNullException.ThrowIfNull(clipboard);
        foreach (var format in PngFormats)
        {
            byte[]? data;
            try
            {
                data = await HostDispatcher.InvokeAsync<byte[]?>(() => clipboard.GetDataAsync(format)).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
            {
                continue;
            }

            if (data is not null && IsSupportedPng(data))
            {
                // Validate by decoding, but keep the original bytes, including ancillary chunks.
                return new AwPastedImage(data, null);
            }
        }

        return await FromBitmapAsync(HostDispatcher.InvokeAsync<Bitmap?>(clipboard.GetImageAsync)).ConfigureAwait(false);
    }

    public static async Task<AwPastedImage?> FromBitmapAsync(Task<Bitmap?> bitmapTask) =>
        await bitmapTask.ConfigureAwait(false) is { } bitmap ? new AwPastedImage(null, bitmap) : null;

    internal static bool IsSupportedPng(byte[] data)
    {
        if (data.Length > Clipboard.MaxDataLength || !PngCodec.CanDecode(data) || !HasCompleteChunks(data))
        {
            return false;
        }

        try
        {
            using var decoded = PngCodec.Decode(data);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException or OverflowException)
        {
            return false;
        }
    }

    // The decoder stops at IEND and does not check chunk CRCs. Reject malformed/trailing data before retaining a file.
    private static bool HasCompleteChunks(ReadOnlySpan<byte> data)
    {
        var offset = 8;
        var sawHeader = false;
        var sawImageData = false;
        while (data.Length - offset >= 12)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            if (length > (uint)(data.Length - offset - 12))
            {
                return false;
            }

            var size = (int)length;
            var type = data.Slice(offset + 4, 4);
            foreach (var value in type)
            {
                if (value is not (>= (byte)'A' and <= (byte)'Z') and not (>= (byte)'a' and <= (byte)'z'))
                {
                    return false;
                }
            }

            if ((type[2] & 0x20) != 0)
            {
                return false;
            }

            var chunk = data.Slice(offset + 4, 4 + size);
            var expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(data[(offset + 8 + size)..]);
            var crc = uint.MaxValue;
            foreach (var value in chunk)
            {
                crc = CrcTable[(crc ^ value) & 0xff] ^ (crc >> 8);
            }

            if ((crc ^ uint.MaxValue) != expectedCrc)
            {
                return false;
            }

            if (!sawHeader)
            {
                if (!type.SequenceEqual("IHDR"u8) || size != 13)
                {
                    return false;
                }

                // PngCodec's non-interlaced decoder expects standard compression and filtering.
                if (chunk[14] != 0 || chunk[15] != 0 || chunk[16] != 0)
                {
                    return false;
                }

                sawHeader = true;
            }
            else if (type.SequenceEqual("IHDR"u8))
            {
                return false;
            }
            else if (type.SequenceEqual("IDAT"u8))
            {
                sawImageData |= size > 0;
            }
            else if (type.SequenceEqual("IEND"u8))
            {
                return sawImageData && size == 0 && offset + 12 == data.Length;
            }
            else if ((type[0] & 0x20) == 0 && !type.SequenceEqual("PLTE"u8))
            {
                // Unknown critical chunks cannot be safely interpreted by this decoder.
                return false;
            }

            offset += size + 12;
        }

        return false;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (var i = 0; i < table.Length; i++)
        {
            var crc = (uint)i;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xedb88320U : 0U);
            }

            table[i] = crc;
        }

        return table;
    }
}
