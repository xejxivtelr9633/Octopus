using System.Net;

namespace Octopus.Remote.Relay;

/// <summary>
/// Android's network security config cannot express IP ranges. Use a direct managed transport only for
/// plaintext relay HTTP requests addressed to literal Tailscale IPs; leave the native stack in charge of
/// all other requests, including HTTPS. This does not join or verify a tailnet.
/// </summary>
internal sealed class TailnetRelayHttpHandler(HttpMessageHandler platform, HttpMessageHandler tailnet) : HttpMessageHandler
{
    private readonly HttpMessageInvoker _platform = new(platform);
    private readonly HttpMessageInvoker _tailnet = new(tailnet);

    internal static SocketsHttpHandler CreateDirectTransport() => new()
    {
        // Don't let an HTTP redirect or a system proxy move a tailnet request outside the configured endpoint.
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(10),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    };

    internal static bool IsTailnetHttp(Uri? uri)
    {
        if (uri is not { IsAbsoluteUri: true, Scheme: "http", UserInfo.Length: 0 }
            || !IPAddress.TryParse(uri.IdnHost, out var address))
        {
            return false;
        }

        if (address.IsIPv4MappedToIPv6)
        {
            address = address.MapToIPv4();
        }

        Span<byte> bytes = stackalloc byte[16];
        if (!address.TryWriteBytes(bytes, out var length))
        {
            return false;
        }

        ReadOnlySpan<byte> ipv6Prefix = [0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0];
        return length == 4
            ? bytes[0] == 100 && (bytes[1] & 0xc0) == 0x40 // 100.64.0.0/10
            : length == 16 && bytes[..6].SequenceEqual(ipv6Prefix); // fd7a:115c:a1e0::/48
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => (request.Headers.Host is null && IsTailnetHttp(request.RequestUri) ? _tailnet : _platform)
            .SendAsync(request, cancellationToken);

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _platform.Dispose();
            _tailnet.Dispose();
        }

        base.Dispose(disposing);
    }
}
