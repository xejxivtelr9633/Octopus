using System.Buffers.Binary;

namespace Octopus.Remote.Desktop.Odp;

public static class OdpProtocol
{
    public static ReadOnlySpan<byte> Magic => "ODP2"u8;
    public const ushort Version = 2;
    public const int TileSize = 64;
    public const int MaxPayloadBytes = 16 * 1024 * 1024;
    public const ushort NoCacheSlot = 0xFFFF;
    internal const int MaxDesktopNameBytes = 4096;

    public static async ValueTask<OdpClientHello> ReadClientHelloAsync(Stream input, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(input);
        var buf = new byte[13];
        await input.ReadExactlyAsync(buf, cancellationToken).ConfigureAwait(false);

        var msgType = (OdpClientMessageType)buf[0];
        if (msgType != OdpClientMessageType.ClientHello)
        {
            throw new InvalidDataException($"Expected ODP ClientHello (1), got {buf[0]}.");
        }

        if (!buf.AsSpan(1, 4).SequenceEqual(Magic))
        {
            throw new InvalidDataException("Invalid ODP ClientHello magic.");
        }

        var version = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(5, 2));
        if (version != Version)
        {
            throw new InvalidDataException($"Unsupported ODP protocol version {version}; expected {Version}.");
        }

        var caps = (OdpCapabilities)BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(7, 4));
        var tileCacheCapacity = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(11, 2));
        return new OdpClientHello(version, caps, tileCacheCapacity);
    }
}

public readonly record struct OdpClientHello(
    ushort Version,
    OdpCapabilities Capabilities,
    ushort TileCacheCapacity);

[Flags]
public enum OdpCapabilities : uint
{
    None = 0,
    TileCache = 1u << 0,
    ZlibTile = 1u << 1,
    JpegTile = 1u << 2,
    H264Stream = 1u << 3,
    FrameAck = 1u << 4,
    RichClipboard = 1u << 5,
    Audio = 1u << 6,
    DynamicResize = 1u << 7,
}

public enum OdpServerMessageType : byte
{
    ServerHello = 1,
    FrameBegin = 2,
    TileSolid = 3,
    TileCacheHit = 4,
    TileCopyRect = 5,
    TileLosslessZlib = 6,
    TileLossyJpeg = 7,
    TileH264 = 8,
    FrameEnd = 9,
    Resize = 10,
    ClipboardText = 11,
    ClipboardImage = 12,
    AudioPacket = 13,
}

public enum OdpClientMessageType : byte
{
    ClientHello = 1,
    FrameAck = 2,
    PointerEvent = 3,
    KeyEvent = 4,
    TextEvent = 5,
    RequestResize = 6,
    ClipboardText = 7,
    ClipboardImage = 8,
    QualityHint = 9,
}

public readonly record struct OdpStats(
    long FramesReceived,
    long BytesReceived,
    long SolidTiles,
    long CacheHitTiles,
    long LosslessTiles,
    long JpegTiles,
    long H264Frames,
    long CopyRects,
    long FramesAcked);
