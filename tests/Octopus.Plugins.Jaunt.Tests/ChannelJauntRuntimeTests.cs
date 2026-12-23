using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Octopus.Plugins.Runtime;
using Octopus.Plugins.Runtime.Modules;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

public sealed class ChannelJauntRuntimeTests
{
    private sealed class FakeChannelBridge(string inboxRoot) : IChannelPluginBridge
    {
        public ConcurrentQueue<(string ConnId, JsonObject Event)> Received { get; } = new();
        public ConcurrentQueue<(string ConnId, string State, string? Detail)> Statuses { get; } = new();
        public ConcurrentDictionary<string, JsonNode?> State { get; } = new(StringComparer.Ordinal);

        public Task<JsonNode?> OnReceiveAsync(PluginHost plugin, string connId, JsonObject eventPayload, CancellationToken cancellationToken)
        {
            Received.Enqueue((connId, (JsonObject)eventPayload.DeepClone()));
            return Task.FromResult<JsonNode?>(new JsonObject { ["ok"] = true });
        }

        public void OnStatus(PluginHost plugin, string connId, string state, string? detail) =>
            Statuses.Enqueue((connId, state, detail));

        public void OnLog(PluginHost plugin, string connId, string level, string message) { }

        public Task<JsonNode?> GetStateAsync(PluginHost plugin, string connId, string key, CancellationToken cancellationToken) =>
            Task.FromResult(State.TryGetValue($"{connId}:{key}", out var v) ? v?.DeepClone() : null);

        public Task SetStateAsync(PluginHost plugin, string connId, string key, JsonNode? value, CancellationToken cancellationToken)
        {
            State[$"{connId}:{key}"] = value?.DeepClone();
            return Task.CompletedTask;
        }

        public (string InboxRoot, string ChannelSlug)? ResolveInbox(PluginHost plugin, string connId) => (inboxRoot, "testchan");
    }

    [Fact]
    public async Task ChannelPlugin_LifecycleStateCryptoAndMediaWorkInJaunt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = new Harness();
        var inboxDir = Path.Combine(harness.DataDirectory, "bot-home");
        Directory.CreateDirectory(inboxDir);

        var bridge = new FakeChannelBridge(inboxDir);
        var channelsModule = new ChannelsModule(bridge);
        using var mediaModule = new MediaModule(channelsModule);
        using var netModule = new NetModule();
        using var socketModule = new SocketModule();
        var cryptoModule = new CryptoModule();

        harness.ExtraModules.AddRange([netModule, channelsModule, mediaModule, socketModule, cryptoModule]);

        // Local HTTP server for media download & upload verification
        using var http = new HttpListener();
        var port = GetFreePort();
        var baseUrl = $"http://localhost:{port}/";
        http.Prefixes.Add(baseUrl);
        http.Start();

        string? uploadedText = null;
        var serverTask = Task.Run(async () =>
        {
            while (http.IsListening)
            {
                HttpListenerContext ctx;
                try { ctx = await http.GetContextAsync().ConfigureAwait(false); }
                catch { break; }

                if (ctx.Request.Url?.AbsolutePath == "/download/sample.txt")
                {
                    var bytes = Encoding.UTF8.GetBytes("hello-from-server");
                    ctx.Response.ContentType = "text/plain";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes).ConfigureAwait(false);
                    ctx.Response.Close();
                }
                else if (ctx.Request.Url?.AbsolutePath == "/upload")
                {
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    uploadedText = await reader.ReadToEndAsync().ConfigureAwait(false);
                    var resp = Encoding.UTF8.GetBytes("""{"ok":true}""");
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = resp.Length;
                    await ctx.Response.OutputStream.WriteAsync(resp).ConfigureAwait(false);
                    ctx.Response.Close();
                }
                else
                {
                    ctx.Response.StatusCode = 404;
                    ctx.Response.Close();
                }
            }
        }, ct);

        harness.Plugin(
            "acme.channel",
            """
            import { channels, crypto, media } from 'octopus';

            export function activate(ctx) {
              ctx.subscriptions.push(channels.register('echo', {
                async verify(req) {
                  const h = await crypto.hmacSha256('secret', req.token ?? '');
                  return { ok: true, sig: h.hex };
                },
                async start(conn) {
                  conn.status('online', 'ready');
                  await conn.state.set('cursor', 7);
                  const cur = await conn.state.get('cursor');
                  const dl = await media.download(conn.settings.downloadUrl, { connId: conn.id, filename: 'sample.txt' });
                  const up = await media.upload(dl.ref, { url: conn.settings.uploadUrl, fileField: 'doc', form: { note: 'hi' } });
                  await conn.receive({ kind: 'message', cursor: cur, fileRef: dl.ref, rel: dl.relativePath, uploadStatus: up.status });
                },
                async send(cmd) {
                  return { messageId: 'm_' + (cmd.opId ?? '1'), echoed: cmd.text };
                },
                async stop(conn) {
                  conn.status('offline', 'stopped');
                },
              }));
            }
            """,
            """
            "activation": ["onChannel:echo"],
            "permissions": {
              "channels": true,
              "net": { "hosts": ["localhost"], "requestsPerMinute": 120 }
            },
            "contributes": {
              "channels": [
                {
                  "id": "echo",
                  "title": "Echo",
                  "auth": { "kind": "form", "fields": [] },
                  "capabilities": { "text": { "format": "plain", "maxLength": 4096 } }
                }
              ]
            }
            """);

        var manager = await harness.StartAsync();
        await manager.FireAsync("onChannel:echo");
        var host = manager.Find("acme.channel");
        Assert.NotNull(host);
        Assert.Equal(PluginHostState.Running, host!.State);

        var verifyJson = await host.InvokeAsync("channel.verify:echo", [new JsonObject { ["token"] = "abc" }], cancellationToken: ct);
        var verify = JsonNode.Parse(verifyJson)!.AsObject();
        Assert.True(verify["ok"]!.GetValue<bool>());
        Assert.Equal(64, verify["sig"]!.GetValue<string>().Length);

        await host.InvokeAsync("channel.start:echo", [new JsonObject
        {
            ["connId"] = "ch_test0001",
            ["settings"] = new JsonObject
            {
                ["downloadUrl"] = baseUrl + "download/sample.txt",
                ["uploadUrl"] = baseUrl + "upload",
            },
        }], cancellationToken: ct);

        await Harness.WaitUntil(() => !bridge.Received.IsEmpty, timeoutMs: 10_000);
        Assert.True(bridge.Received.TryDequeue(out var ev));
        Assert.Equal("ch_test0001", ev.ConnId);
        Assert.Equal(7, ev.Event["cursor"]!.GetValue<int>());
        Assert.Equal(200, ev.Event["uploadStatus"]!.GetValue<int>());
        var rel = ev.Event["rel"]!.GetValue<string>();
        Assert.StartsWith("inbox/testchan/", rel);
        Assert.Contains("hello-from-server", uploadedText ?? "");

        var sendJson = await host.InvokeAsync("channel.send:echo", [new JsonObject { ["opId"] = "op9", ["text"] = "hi" }], cancellationToken: ct);
        var sendRes = JsonNode.Parse(sendJson)!.AsObject();
        Assert.Equal("m_op9", sendRes["messageId"]!.GetValue<string>());

        await host.InvokeAsync("channel.stop:echo", [new JsonObject { ["connId"] = "ch_test0001" }], cancellationToken: ct);
        await Harness.WaitUntil(() => bridge.Statuses.Any(s => s.State == "offline"), timeoutMs: 5_000);

        http.Stop();
        await Task.WhenAny(serverTask, Task.Delay(500, ct));
    }

    [Fact]
    public async Task SocketModule_RoundTripsTextAndBinaryFramesInJaunt()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var harness = new Harness();
        using var socketModule = new SocketModule();
        harness.ExtraModules.Add(socketModule);

        using var http = new HttpListener();
        var port = GetFreePort();
        http.Prefixes.Add($"http://localhost:{port}/");
        http.Start();

        var serverTask = Task.Run(async () =>
        {
            try
            {
                var ctx = await http.GetContextAsync().ConfigureAwait(false);
                var wsCtx = await ctx.AcceptWebSocketAsync(subProtocol: null).ConfigureAwait(false);
                var ws = wsCtx.WebSocket;
                var buf = new byte[4096];
                for (var i = 0; i < 2; i++)
                {
                    var r = await ws.ReceiveAsync(buf, ct).ConfigureAwait(false);
                    if (r.MessageType == WebSocketMessageType.Close) break;
                    await ws.SendAsync(buf.AsMemory(0, r.Count), r.MessageType, true, ct).ConfigureAwait(false);
                }
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", ct).ConfigureAwait(false);
            }
            catch { }
        }, ct);

        harness.Plugin(
            "acme.ws",
            """
            import { commands, socket } from 'octopus';

            export function activate(ctx) {
              ctx.subscriptions.push(commands.register('acme.ws.ping', async (url) => {
                const ws = await socket(url);
                await ws.send('hello-ws');
                const f1 = await ws.receive();
                await ws.send(new Uint8Array([1, 2, 3, 4]));
                const f2 = await ws.receive();
                await ws.close();
                return { text: f1.value.text, binLen: f2.value.data.length, first: f2.value.data[0], last: f2.value.data[3] };
              }));
            }
            """,
            """
            "activation": ["onStartup"],
            "permissions": { "net": { "sockets": ["localhost"] } },
            "contributes": { "commands": [{ "id": "acme.ws.ping", "title": "Ping WS" }] }
            """);

        var manager = await harness.StartAsync();
        var host = manager.Find("acme.ws");
        Assert.NotNull(host);

        var resJson = await host!.InvokeAsync("command:acme.ws.ping", [$"ws://localhost:{port}/ws"], cancellationToken: ct);
        var res = JsonNode.Parse(resJson)!.AsObject();
        Assert.Equal("hello-ws", res["text"]!.GetValue<string>());
        Assert.Equal(4, res["binLen"]!.GetValue<int>());
        Assert.Equal(1, res["first"]!.GetValue<int>());
        Assert.Equal(4, res["last"]!.GetValue<int>());

        http.Stop();
        await Task.WhenAny(serverTask, Task.Delay(500, ct));
    }

    private static int GetFreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
