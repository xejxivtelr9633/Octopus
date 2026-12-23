using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace Octopus.Plugins.Runtime.Modules;

/// <summary>
/// WebSocket client module (<c>socket.open</c>, <c>socket.send</c>, <c>socket.close</c>) for channel plugins.
/// Enforces <c>net.sockets</c> host allowlists, <c>wss://</c>-only (with <c>ws://</c> allowed exclusively for
/// explicitly granted <c>localhost</c>), SSRF private-IP blocking, and at most 2 concurrent connections per plugin.
/// </summary>
public sealed class SocketModule : IPluginApiModule, IDisposable
{
    public const int MaxSocketsPerPlugin = 2;
    public const int MaxMessageBytes = 4 * 1024 * 1024;

    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolveHost;
    private readonly ConcurrentDictionary<string, ManagedSocket> _sockets = new(StringComparer.Ordinal);
    private readonly Lock _slotGate = new();
    private readonly Dictionary<PluginHost, int> _slotsByPlugin = new(ReferenceEqualityComparer.Instance);
    private long _nextId;

    private sealed class ManagedSocket(string id, PluginHost plugin, ClientWebSocket ws, CancellationTokenSource cts)
    {
        public string Id { get; } = id;
        public PluginHost Plugin { get; } = plugin;
        public ClientWebSocket WebSocket { get; } = ws;
        public CancellationTokenSource Cts { get; } = cts;
        public SemaphoreSlim SendGate { get; } = new(1, 1);
    }

    public SocketModule(Func<string, CancellationToken, Task<IPAddress[]>>? resolveHost = null)
    {
        _resolveHost = resolveHost ?? Dns.GetHostAddressesAsync;
    }

    public void Dispose()
    {
        foreach (var (_, s) in _sockets)
        {
            CloseAndDispose(s);
        }
        _sockets.Clear();
        lock (_slotGate)
        {
            _slotsByPlugin.Clear();
        }
    }

    public void Register(PluginApiRouter router)
    {
        router.Request("socket.open", OpenAsync);
        router.Request("socket.send", SendAsync);
        router.Request("socket.close", CloseAsync);
    }

    public void Reset(PluginHost plugin)
    {
        foreach (var (id, s) in _sockets)
        {
            if (ReferenceEquals(s.Plugin, plugin) && _sockets.TryRemove(id, out _))
            {
                CloseAndDispose(s);
                ReleaseSlot(plugin);
            }
        }
    }

    private bool TryReserveSlot(PluginHost plugin)
    {
        lock (_slotGate)
        {
            var current = _slotsByPlugin.GetValueOrDefault(plugin);
            if (current >= MaxSocketsPerPlugin) return false;
            _slotsByPlugin[plugin] = current + 1;
            return true;
        }
    }

    private void ReleaseSlot(PluginHost plugin)
    {
        lock (_slotGate)
        {
            if (!_slotsByPlugin.TryGetValue(plugin, out var current)) return;
            if (current <= 1) _slotsByPlugin.Remove(plugin);
            else _slotsByPlugin[plugin] = current - 1;
        }
    }

    private async Task<PluginReply> OpenAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("net.sockets");
        var allowedHosts = call.Plugin.Grants.Details("net.sockets");
        var rawUrl = call.RequiredString("url");
        var url = ParseSocketUrl(rawUrl, allowedHosts);

        if (NetModule.IsInternalHost(url) && !NetModule.AllowsLoopbackForHost(url.Host, allowedHosts))
        {
            throw new PluginApiException("Io", $"{url.Host} resolves only to internal addresses.");
        }

        // Atomically reserve a connection slot BEFORE awaiting DNS / TCP connect to eliminate concurrent TOCTOU.
        if (!TryReserveSlot(call.Plugin))
        {
            throw new PluginApiException("Limit", $"At most {MaxSocketsPerPlugin} concurrent socket connections are allowed.");
        }

        var slotOwnedByManaged = false;
        ClientWebSocket? ws = null;
        try
        {
            // Resolve DNS and block SSRF private/internal addresses unless explicitly allowed localhost.
            var allowLoopback = NetModule.AllowsLoopbackForHost(url.Host, allowedHosts);
            var addresses = await _resolveHost(url.Host, cancellationToken).ConfigureAwait(false);
            var usable = addresses.Where(a => !NetModule.IsInternal(a) || (allowLoopback && NetModule.IsLoopbackAddress(a))).ToArray();
            if (usable.Length == 0)
            {
                throw new PluginApiException("Io", $"{url.Host} resolves only to internal addresses.");
            }

            ws = new ClientWebSocket();
            if (call["headers"] is JsonObject headers)
            {
                foreach (var (k, v) in headers)
                {
                    if (v is JsonValue jv && jv.TryGetValue<string>(out var text)
                        && !k.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                        && !k.Equals("Host", StringComparison.OrdinalIgnoreCase))
                    {
                        ws.Options.SetRequestHeader(k, text);
                    }
                }
            }
            if (call["protocols"] is JsonArray protocols)
            {
                foreach (var p in protocols)
                {
                    if (p is JsonValue jv && jv.TryGetValue<string>(out var proto) && !string.IsNullOrWhiteSpace(proto))
                    {
                        ws.Options.AddSubProtocol(proto);
                    }
                }
            }

            var httpHandler = new SocketsHttpHandler
            {
                UseCookies = false,
                Credentials = null,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                ConnectCallback = async (ctx, ct) =>
                {
                    var resolved = await _resolveHost(ctx.DnsEndPoint.Host, ct).ConfigureAwait(false);
                    var ok = resolved.Where(a => !NetModule.IsInternal(a) || (allowLoopback && NetModule.IsLoopbackAddress(a))).ToArray();
                    if (ok.Length == 0) throw new HttpRequestException($"{ctx.DnsEndPoint.Host} resolves only to internal addresses.");
                    var sock = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                    try
                    {
                        await sock.ConnectAsync(ok, ctx.DnsEndPoint.Port, ct).ConfigureAwait(false);
                        return new NetworkStream(sock, ownsSocket: true);
                    }
                    catch
                    {
                        sock.Dispose();
                        throw;
                    }
                },
            };

            try
            {
                using var invoker = new HttpMessageInvoker(httpHandler, disposeHandler: true);
                await ws.ConnectAsync(url, invoker, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is WebSocketException or HttpRequestException or IOException)
            {
                throw new PluginApiException("Io", e.Message);
            }

            var id = $"ws_{Interlocked.Increment(ref _nextId)}";
            var managed = new ManagedSocket(id, call.Plugin, ws, new CancellationTokenSource());
            _sockets[id] = managed;
            slotOwnedByManaged = true;
            _ = Task.Run(() => ReceiveLoopAsync(managed));
            return PluginReply.Of(new JsonObject { ["id"] = id });
        }
        finally
        {
            if (!slotOwnedByManaged)
            {
                ws?.Dispose();
                ReleaseSlot(call.Plugin);
            }
        }
    }

    private async Task<PluginReply> SendAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var id = call.RequiredString("id");
        if (!_sockets.TryGetValue(id, out var managed) || !ReferenceEquals(managed.Plugin, call.Plugin))
        {
            throw new PluginApiException("NotFound", $"Socket \"{id}\" is not open.");
        }

        var isBinary = call.Bool("binary");
        byte[] payload;
        if (isBinary)
        {
            var b64 = call.Text.Length > 0 ? call.Text : call.String("base64") ?? "";
            payload = Convert.FromBase64String(b64);
        }
        else
        {
            var txt = call.Text.Length > 0 ? call.Text : call.String("text") ?? "";
            payload = Encoding.UTF8.GetBytes(txt);
        }

        if (payload.Length > MaxMessageBytes)
        {
            throw new PluginApiException("TooLarge", $"WebSocket frame exceeds {MaxMessageBytes} byte limit.");
        }

        await managed.SendGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await managed.WebSocket.SendAsync(
                payload,
                isBinary ? WebSocketMessageType.Binary : WebSocketMessageType.Text,
                endOfMessage: true,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException)
        {
            throw new PluginApiException("Io", e.Message);
        }
        finally
        {
            managed.SendGate.Release();
        }
        return PluginReply.Empty;
    }

    private async Task<PluginReply> CloseAsync(PluginCall call, CancellationToken cancellationToken)
    {
        var id = call.RequiredString("id");
        // Verify ownership BEFORE removing from _sockets so another plugin cannot close/evict sockets it does not own.
        if (!_sockets.TryGetValue(id, out var existing) || !ReferenceEquals(existing.Plugin, call.Plugin))
        {
            return PluginReply.Empty;
        }
        if (_sockets.TryRemove(new KeyValuePair<string, ManagedSocket>(id, existing)))
        {
            var code = (WebSocketCloseStatus)((int?)call.Long("code") ?? (int)WebSocketCloseStatus.NormalClosure);
            var reason = call.String("reason") ?? "";
            try
            {
                if (existing.WebSocket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    cts.CancelAfter(TimeSpan.FromSeconds(2));
                    await existing.WebSocket.CloseAsync(code, reason, cts.Token).ConfigureAwait(false);
                }
            }
            catch { }
            finally
            {
                CloseAndDispose(existing);
                ReleaseSlot(existing.Plugin);
            }
        }
        return PluginReply.Empty;
    }

    private async Task ReceiveLoopAsync(ManagedSocket managed)
    {
        var buffer = new byte[16 * 1024];
        using var ms = new MemoryStream();
        try
        {
            while (!managed.Cts.IsCancellationRequested && managed.WebSocket.State == WebSocketState.Open)
            {
                ms.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await managed.WebSocket.ReceiveAsync(buffer, managed.Cts.Token).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        var closeCode = (int)(result.CloseStatus ?? WebSocketCloseStatus.NormalClosure);
                        var closeReason = result.CloseStatusDescription ?? "";
                        managed.Plugin.Emit("socket.close", new JsonObject
                        {
                            ["id"] = managed.Id,
                            ["code"] = closeCode,
                            ["reason"] = closeReason,
                        });
                        return;
                    }
                    if (ms.Length + result.Count > MaxMessageBytes)
                    {
                        throw new IOException("WebSocket message exceeded maximum allowed size.");
                    }
                    ms.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var bytes = ms.ToArray();
                if (result.MessageType == WebSocketMessageType.Binary)
                {
                    managed.Plugin.Emit("socket.message", new JsonObject
                    {
                        ["id"] = managed.Id,
                        ["kind"] = "binary",
                        ["base64"] = Convert.ToBase64String(bytes),
                    });
                }
                else
                {
                    managed.Plugin.Emit("socket.message", new JsonObject
                    {
                        ["id"] = managed.Id,
                        ["kind"] = "text",
                        ["text"] = Encoding.UTF8.GetString(bytes),
                    });
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal close
        }
        catch (Exception e) when (e is WebSocketException or IOException or ObjectDisposedException)
        {
            managed.Plugin.Emit("socket.error", new JsonObject
            {
                ["id"] = managed.Id,
                ["message"] = e.Message,
            });
            managed.Plugin.Emit("socket.close", new JsonObject
            {
                ["id"] = managed.Id,
                ["code"] = 1006,
                ["reason"] = e.Message,
            });
        }
        finally
        {
            if (_sockets.TryRemove(new KeyValuePair<string, ManagedSocket>(managed.Id, managed)))
            {
                CloseAndDispose(managed);
                ReleaseSlot(managed.Plugin);
            }
        }
    }

    internal static Uri ParseSocketUrl(string rawUrl, IReadOnlyList<string> allowedHosts)
    {
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var url) || url.UserInfo.Length > 0)
        {
            throw PluginApiException.Invalid($"\"{rawUrl}\" is not an absolute URL.");
        }
        var localhost = url.IsLoopback && NetModule.AllowsLoopbackForHost(url.Host, allowedHosts);
        if (url.Scheme != "wss" && !(localhost && url.Scheme == "ws"))
        {
            throw PluginApiException.Invalid("Only wss:// WebSocket addresses are allowed.");
        }
        if (!NetModule.HostAllowed(url.Host, allowedHosts))
        {
            throw PluginApiException.Denied($"net.sockets:{url.Host}", canRequest: false);
        }
        return url;
    }

    private static void CloseAndDispose(ManagedSocket managed)
    {
        try { managed.Cts.Cancel(); } catch { }
        try { managed.WebSocket.Abort(); } catch { }
        try { managed.WebSocket.Dispose(); } catch { }
        try { managed.Cts.Dispose(); } catch { }
        try { managed.SendGate.Dispose(); } catch { }
    }
}
