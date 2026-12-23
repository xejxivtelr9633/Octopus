namespace Octopus.Remote.Desktop.Odp;

/// <summary>
/// Pluggable hardware or software H.264 Annex-B video decoder for ODP v2 <see cref="OdpServerMessageType.TileH264"/> frames.
/// </summary>
public interface IOdpVideoDecoder : IDisposable
{
    bool DecodeAccessUnit(ReadOnlySpan<byte> annexB, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow);
    void Reset();
}

/// <summary>
/// Pluggable NativeAOT-safe JPEG encoder used by <see cref="OdpEncoder"/> for high-entropy tiles.
/// <paramref name="quality"/> is a standard 1..100 JPEG quality value.
/// </summary>
public delegate byte[]? OdpJpegEncoder(ReadOnlySpan<byte> rgbaPixels, int width, int height, int quality);
