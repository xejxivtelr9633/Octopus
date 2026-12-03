using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using Octopus.Remote.Relay;
using Xunit;

namespace Octopus.Remote.Tests;

// Only this test process's default proxy changes, never OS proxy settings. Other collections must not observe it.
[CollectionDefinition("Relay proxy defaults", DisableParallelization = true)]
public sealed class RelayProxyDefaultsCollection;

[Collection("Relay proxy defaults")]
public sealed class RelayLoopbackProxyTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData("http://127.0.0.1:8080/")]
    [InlineData("https://localhost:8080/")]
    [InlineData("ws://[::1]:8080/")]
    [InlineData("http://127.42.0.2:8080/")]
    public void Loopback_addresses_never_consult_the_system_proxy(string address)
    {
        var proxy = new RelayHttp.LoopbackBypassProxy(new RejectProxy());
        var destination = new Uri(address);
        Assert.True(proxy.IsBypassed(destination));
        Assert.Equal(destination, proxy.GetProxy(destination));
    }

    [Theory]
    [InlineData("https://relay.example.com/")]
    [InlineData("https://localhost.example.com/")]
    [InlineData("http://192.0.2.24:8080/")]
    [InlineData("http://[2001:db8::1]/")]
    public void External_addresses_keep_the_original_proxy_decision_and_credentials(string address)
    {
        var credentials = new NetworkCredential("test-user", "synthetic-password");
        var original = new WebProxy("http://proxy.example.invalid:8123") { Credentials = credentials };
        var wrapper = new RelayHttp.LoopbackBypassProxy(original);
        var destination = new Uri(address);
        Assert.Equal(original.IsBypassed(destination), wrapper.IsBypassed(destination));
        Assert.Equal(original.GetProxy(destination), wrapper.GetProxy(destination));
        Assert.Same(credentials, wrapper.Credentials);
        wrapper.Credentials = CredentialCache.DefaultNetworkCredentials;
        Assert.Same(CredentialCache.DefaultNetworkCredentials, original.Credentials);

        using var socket = new ClientWebSocket();
        socket.Options.Proxy = original;
        RelayHttp.ConfigureWebSocket(socket.Options, new UriBuilder(destination) { Scheme = "wss", Port = 443 }.Uri);
        Assert.Same(original, socket.Options.Proxy);
    }

    [Fact]
    public void Platform_handler_override_is_preserved_including_its_tls_and_proxy_policy()
    {
        var previous = RelayHttp.HandlerFactory;
        using var custom = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
        try
        {
            RelayHttp.HandlerFactory = decompress =>
            {
                Assert.False(decompress);
                return custom;
            };
            Assert.Same(custom, RelayHttp.CreateRelayHandler());
            Assert.False(custom.UseProxy);
            Assert.False(custom.AllowAutoRedirect);
        }
        finally { RelayHttp.HandlerFactory = previous; }
    }

    // No [::1] case here: the managed HttpListener on non-Windows platforms rejects IPv6 literal
    // prefixes ("Invalid port in prefix"), independently of the code under test. The IPv6 loopback
    // bypass decision itself is covered by Loopback_addresses_never_consult_the_system_proxy.
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("localhost")]
    public async Task Relay_http_and_websocket_reach_loopback_when_default_proxy_would_reject_it(string host)
    {
        var original = HttpClient.DefaultProxy;
        try
        {
            HttpClient.DefaultProxy = new RejectProxy();
            await using var http = new LocalServer(host);
            using var client = new HttpClient(RelayHttp.CreateRelayHandler());
            Assert.Equal("direct", await client.GetStringAsync(http.Address, TestContext.Current.CancellationToken).WaitAsync(Limit, TestContext.Current.CancellationToken));
            Assert.Equal("/", (await http.Received.WaitAsync(Limit, TestContext.Current.CancellationToken)).Path);

            await using var ws = new LocalServer(host, upgrade: true);
            using var socket = await RelaySockets.ConnectAsync(RelayEndpoint.TryCreate(ws.Address.ToString(), "synthetic-token")!, "v1/host", TestContext.Current.CancellationToken)
                .WaitAsync(Limit, TestContext.Current.CancellationToken);
            var request = await ws.Received.WaitAsync(Limit, TestContext.Current.CancellationToken);
            Assert.Equal("/v1/host", request.Path);
            Assert.Equal("Bearer synthetic-token", request.Authorization);
            Assert.Equal(WebSocketState.Open, socket.State);
        }
        finally { HttpClient.DefaultProxy = original; }
    }

    [Fact]
    public async Task Redirect_from_loopback_to_external_origin_uses_system_proxy_and_drops_original_authorization()
    {
        var original = HttpClient.DefaultProxy;
        try
        {
            await using var proxy = new ForwardProxy();
            HttpClient.DefaultProxy = new WebProxy(proxy.Address);
            await using var local = new LocalServer("127.0.0.1", redirect: "http://external-relay.example.invalid/redirected");
            using var client = new HttpClient(RelayHttp.CreateRelayHandler());
            using var request = new HttpRequestMessage(HttpMethod.Get, local.Address);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "local-only-synthetic-token");
            using var response = await client.SendAsync(request, TestContext.Current.CancellationToken).WaitAsync(Limit, TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Bearer local-only-synthetic-token", (await local.Received).Authorization);
            var forwarded = await proxy.Received.WaitAsync(Limit, TestContext.Current.CancellationToken);
            Assert.Equal("/redirected", forwarded.Path);
            Assert.Equal("external-relay.example.invalid", forwarded.Host);
            Assert.Null(forwarded.Authorization);
        }
        finally { HttpClient.DefaultProxy = original; }
    }

    private sealed class RejectProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; }
        public Uri GetProxy(Uri destination) => throw new InvalidOperationException("Loopback was sent to the proxy.");
        public bool IsBypassed(Uri host) => throw new InvalidOperationException("Loopback consulted the proxy.");
    }

    private sealed record ReceivedRequest(string Path, string Host, string? Authorization);

    private sealed class ForwardProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        public Uri Address { get; }
        public Task<ReceivedRequest> Received { get; }

        public ForwardProxy()
        {
            _listener.Start();
            Address = new Uri($"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/");
            Received = ServeAsync();
        }

        private async Task<ReceivedRequest> ServeAsync()
        {
            using var socket = await _listener.AcceptTcpClientAsync(_stop.Token);
            await using var stream = socket.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
            var first = await reader.ReadLineAsync(_stop.Token) ?? throw new IOException("Missing proxy request.");
            var target = new Uri(first.Split(' ')[1]);
            string? authorization = null;
            while (await reader.ReadLineAsync(_stop.Token) is { Length: > 0 } header)
            {
                if (header.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) authorization = header["Authorization:".Length..].Trim();
            }
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 6\r\nConnection: close\r\n\r\ndirect"), _stop.Token);
            return new ReceivedRequest(target.AbsolutePath, target.Host, authorization);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            try { await Received; }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException) { }
            _stop.Dispose();
        }
    }

    private sealed class LocalServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private WebSocket? _socket;
        public Uri Address { get; }
        public Task<ReceivedRequest> Received { get; }

        public LocalServer(string host, bool upgrade = false, string? redirect = null)
        {
            using var probe = new TcpListener(host == "[::1]" ? IPAddress.IPv6Loopback : IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Address = new Uri($"http://{host}:{port}/");
            _listener.Prefixes.Add(Address.ToString());
            _listener.Start();
            Received = ServeAsync(upgrade, redirect);
        }

        private async Task<ReceivedRequest> ServeAsync(bool upgrade, string? redirect)
        {
            var context = await _listener.GetContextAsync().WaitAsync(_stop.Token);
            var received = new ReceivedRequest(context.Request.Url!.AbsolutePath, context.Request.Url.Host, context.Request.Headers["Authorization"]);
            if (upgrade)
            {
                _socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            }
            else
            {
                if (redirect is not null)
                {
                    context.Response.StatusCode = 302;
                    context.Response.RedirectLocation = redirect;
                }
                var body = Encoding.UTF8.GetBytes("direct");
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body, _stop.Token);
                context.Response.Close();
            }
            return received;
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Close();
            _socket?.Dispose();
            try { await Received; }
            catch (Exception e) when (e is HttpListenerException or OperationCanceledException or ObjectDisposedException) { }
            _stop.Dispose();
        }
    }
}
