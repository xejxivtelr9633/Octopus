using System.Buffers;
using AwAUI.Graphics;
using AwAUI.Imaging;
using Octopus.Remote.Client;
using Octopus.Remote.Desktop;
using Octopus.Remote.Desktop.Odp;
using Octopus.RemoteDesktop.AwAUI.Video;

namespace Octopus.RemoteDesktop.AwAUI;

/// <summary>
/// Owns an active encrypted <see cref="RemoteDesktopStream"/> paired with either an RDP-inspired
/// <see cref="OdpClient"/> (ODP v2: 64×64 Persistent Tile Cache + FrameAck backpressure + Rich UTF-8/PNG Clipboard +
/// Audio + H.264 hook) or an optimized <see cref="RfbClient"/> (RFB 3.8: Tight+JPEG + ContinuousUpdates + Fence +
/// ExtendedClipboard UTF-8 + RTT-adaptive quality + idle lossless refinement).
/// Shared across Desktop (<c>Octopus.App</c>) and Mobile (<c>Octopus.Mobile</c>).
/// </summary>
public sealed class RemoteDesktopSession : IAsyncDisposable
{
    private readonly RemoteDesktopStream _stream;
    private readonly IDesktopClient _client;
    private readonly IOdpVideoDecoder? _ownedVideoDecoder;
    private int _disposed;

    private RemoteDesktopSession(RemoteDesktopStream stream, IDesktopClient client, IOdpVideoDecoder? ownedVideoDecoder)
    {
        _stream = stream;
        _client = client;
        _ownedVideoDecoder = ownedVideoDecoder;
    }

    public IDesktopClient Client => _client;

    /// <summary>Alias for <see cref="Client"/> preserving source compatibility across desktop and mobile callers.</summary>
    public IDesktopClient Rfb => _client;

    public RfbFramebuffer Framebuffer => _client.Framebuffer;
    public string SessionId => _stream.SessionId;
    public string Protocol => _client.ProtocolName;
    public bool ChromeRunning => _stream.ChromeRunning;

    public static async Task<RemoteDesktopSession> AttachAsync(
        RemoteHostClient hostClient,
        int width = 1280,
        int height = 800,
        bool launchChrome = true,
        string? initialUrl = null,
        CancellationToken cancellationToken = default,
        string? preferredProtocol = "odp2",
        int tileCacheCapacity = 2048,
        IOdpVideoDecoder? videoDecoder = null)
    {
        ArgumentNullException.ThrowIfNull(hostClient);
        var stream = await hostClient.AttachDesktopAsync(
            width,
            height,
            launchChrome,
            initialUrl,
            cancellationToken,
            preferredProtocol).ConfigureAwait(false);

        Func<TimeSpan?> rttProvider = () => hostClient.Connection.LastRtt;
        var isOdp = string.Equals(stream.Protocol, "odp2", StringComparison.OrdinalIgnoreCase);
        IOdpVideoDecoder? ownedDecoder = null;
        var effectiveVideoDecoder = videoDecoder;
        if (isOdp && effectiveVideoDecoder is null)
        {
            ownedDecoder = PlatformVideoDecoders.CreateDefault();
            effectiveVideoDecoder = ownedDecoder;
        }

        IDesktopClient client = isOdp
            ? new OdpClient(
                stream.Input,
                stream.Output,
                new OdpClientOptions
                {
                    JpegDecoder = DecodeTightJpeg,
                    VideoDecoder = effectiveVideoDecoder,
                    TileCacheCapacity = tileCacheCapacity,
                    RttProvider = rttProvider,
                    EnableAudio = true,
                })
            : new RfbClient(
                stream.Input,
                stream.Output,
                new RfbClientOptions
                {
                    JpegDecoder = DecodeTightJpeg,
                    JpegQualityLevel = 6,
                    CompressionLevel = 2,
                    HideRemoteCursor = true,
                    RttProvider = rttProvider,
                    EnableAdaptiveQuality = true,
                    EnableIdleLosslessRefinement = true,
                });

        try
        {
            await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
            return new RemoteDesktopSession(stream, client, ownedDecoder);
        }
        catch
        {
            await client.DisposeAsync().ConfigureAwait(false);
            ownedDecoder?.Dispose();
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static bool DecodeTightJpeg(byte[] jpegBytes, int expectedWidth, int expectedHeight, RfbJpegRowWriter writeRow)
    {
        try
        {
            using var decoded = JpegCodec.Decode(jpegBytes);
            var h = Math.Min(decoded.Height, expectedHeight);
            var w = Math.Min(decoded.Width, expectedWidth);
            if (w <= 0 || h <= 0) return true;

            var rowByteCount = w * 4;
            if (decoded.Format == PixelFormat.Rgba8888)
            {
                for (var y = 0; y < h; y++)
                {
                    writeRow(y, decoded.GetRow(y)[..rowByteCount]);
                }

                return true;
            }

            // Defensive fallback if an imaging codec ever returns BGRA8888: swap R/B per row via pooled buffer.
            var swapRow = ArrayPool<byte>.Shared.Rent(rowByteCount);
            try
            {
                var dst = swapRow.AsSpan(0, rowByteCount);
                for (var y = 0; y < h; y++)
                {
                    var src = decoded.GetRow(y)[..rowByteCount];
                    for (var i = 0; i < rowByteCount; i += 4)
                    {
                        dst[i] = src[i + 2];
                        dst[i + 1] = src[i + 1];
                        dst[i + 2] = src[i];
                        dst[i + 3] = 0xFF;
                    }

                    writeRow(y, dst);
                }

                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(swapRow);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or IndexOutOfRangeException)
        {
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _client.DisposeAsync().ConfigureAwait(false);
        _ownedVideoDecoder?.Dispose();
        await _stream.DisposeAsync().ConfigureAwait(false);
    }
}
