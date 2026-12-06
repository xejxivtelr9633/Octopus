using System.Net;
using System.Net.Sockets;
using System.Text;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Remote.Tests;

public sealed class TailnetRelayHttpHandlerTests
{
    [Theory]
    [InlineData("http://100.64.0.2:18476/v1/info", true)]
    [InlineData("http://100.127.255.255", true)]
    [InlineData("http://100.63.255.255", false)]
    [InlineData("http://100.128.0.0", false)]
    [InlineData("http://[fd7a:115c:a1e0::2]:18476/v1/devices", true)]
    [InlineData("http://[fd7a:115c:a1e1::2]", false)]
    [InlineData("http://[::ffff:100.64.0.2]", true)]
    [InlineData("http://[::ffff:100.128.0.2]", false)]
    [InlineData("http://100.64.0.2.example.com", false)]
    [InlineData("http://relay.example.ts.net", false)]
    [InlineData("http://100.64.0.2@example.com", false)]
    [InlineData("http://user@100.64.0.2", false)]
    [InlineData("https://100.64.0.2:18476/v1/info", false)]
    [InlineData("http://192.168.1.2", false)]
    [InlineData("http://127.0.0.1", false)]
    [InlineData("relative", false)]
    public void OnlyLiteralTailnetHttpSelectsTheDirectTransport(string url, bool expected)
        => Assert.Equal(expected, TailnetRelayHttpHandler.IsTailnetHttp(new Uri(url, UriKind.RelativeOrAbsolute)));

    [Theory]
    [InlineData("http://100.64.0.2:18476/v1/devices", null, HttpStatusCode.Accepted)]
    [InlineData("http://100.64.0.2:18476/v1/devices", "example.com", HttpStatusCode.OK)]
    [InlineData("https://100.64.0.2:18476/v1/devices", null, HttpStatusCode.OK)]
    [InlineData("http://example.com/v1/devices", null, HttpStatusCode.OK)]
    public async Task NonMatchingRequestsKeepThePlatformPolicy(string url, string? host, HttpStatusCode expected)
    {
        using var handler = new TailnetRelayHttpHandler(
            new ReplyHandler(HttpStatusCode.OK), new ReplyHandler(HttpStatusCode.Accepted));
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Host = host;
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task TailnetResponseCannotRedirectToPublicHttp()
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var local = (IPEndPoint)listener.LocalEndpoint;
        using var direct = TailnetRelayHttpHandler.CreateDirectTransport();
        Assert.False(direct.UseProxy);
        var calls = 0;
        direct.ConnectCallback = async (context, token) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref calls));
            Assert.Equal("100.64.0.2", context.DnsEndPoint.Host);
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(local, token);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        using var handler = new TailnetRelayHttpHandler(new ReplyHandler(HttpStatusCode.BadRequest), direct);
        using var client = new HttpClient(handler);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://100.64.0.2:18476/v1/devices");
        request.Headers.Authorization = new("Bearer", "synthetic");
        var requestTask = client.SendAsync(request, ct);
        using var accepted = await listener.AcceptTcpClientAsync(ct);
        await using var stream = accepted.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("GET /v1/devices HTTP/1.1", await reader.ReadLineAsync(ct));
        string? line;
        do { line = await reader.ReadLineAsync(ct); } while (!string.IsNullOrEmpty(line));
        await stream.WriteAsync("HTTP/1.1 302 Found\r\nLocation: http://example.com/\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), ct);
        using var response = await requestTask;
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal(1, calls);
    }

    private sealed class ReplyHandler(HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status));
    }
}
