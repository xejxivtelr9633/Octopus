using System.Text.Json.Nodes;

namespace Octopus.Plugins.Runtime.Modules;

/// <summary>
/// Host sink implemented by <c>BotChannelRuntime</c> (or a test double) to receive inbound channel events,
/// connection state changes, logs, and per-connection persistent state from channel plugins.
/// </summary>
public interface IChannelPluginBridge
{
    Task<JsonNode?> OnReceiveAsync(PluginHost plugin, string connId, JsonObject eventPayload, CancellationToken cancellationToken);
    void OnStatus(PluginHost plugin, string connId, string state, string? detail);
    void OnLog(PluginHost plugin, string connId, string level, string message);
    Task<JsonNode?> GetStateAsync(PluginHost plugin, string connId, string key, CancellationToken cancellationToken);
    Task SetStateAsync(PluginHost plugin, string connId, string key, JsonNode? value, CancellationToken cancellationToken);
    /// <summary>Resolves the Bot inbox directory and channel slug for <paramref name="connId"/> when downloading media.</summary>
    (string InboxRoot, string ChannelSlug)? ResolveInbox(PluginHost plugin, string connId) => null;
    /// <summary>Resolves a host-owned outbound file path authorized for upload via <paramref name="fileRef"/>.</summary>
    string? ResolveAuthorizedFile(PluginHost plugin, string fileRef) => null;
}

/// <summary>
/// Exposes <c>channels.receive</c>, <c>channels.status</c>, <c>channels.log</c>, and <c>channels.state.get/set</c>
/// to plugins holding the high-risk <c>channels</c> permission.
/// </summary>
public sealed class ChannelsModule : IPluginApiModule
{
    public IChannelPluginBridge? Bridge { get; set; }

    public ChannelsModule(IChannelPluginBridge? bridge = null)
    {
        Bridge = bridge;
    }

    public void Register(PluginApiRouter router)
    {
        router.Request("channels.receive", ReceiveAsync);
        router.Notify("channels.status", Status);
        router.Notify("channels.log", Log);
        router.Request("channels.state.get", GetStateAsync);
        router.Request("channels.state.set", SetStateAsync);
    }

    private async Task<PluginReply> ReceiveAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("channels");
        var connId = call.RequiredString("connId");
        if (call["event"] is not JsonObject ev)
        {
            throw PluginApiException.Invalid("event object is required.");
        }
        var bridge = Bridge ?? throw new PluginApiException("Unavailable", "Channel runtime is not active.");
        var result = await bridge.OnReceiveAsync(call.Plugin, connId, ev, cancellationToken).ConfigureAwait(false);
        return PluginReply.Of(result);
    }

    private void Status(PluginCall call)
    {
        call.Plugin.Grants.Require("channels");
        var connId = call.RequiredString("connId");
        var state = call.RequiredString("state");
        var detail = call.String("detail");
        Bridge?.OnStatus(call.Plugin, connId, state, detail);
    }

    private void Log(PluginCall call)
    {
        call.Plugin.Grants.Require("channels");
        var connId = call.RequiredString("connId");
        var level = call.String("level") ?? "info";
        var message = call.String("message") ?? "";
        var logLevel = level.ToLowerInvariant() switch
        {
            "error" => PluginLogLevel.Error,
            "warn" or "warning" => PluginLogLevel.Warn,
            "debug" => PluginLogLevel.Debug,
            _ => PluginLogLevel.Info,
        };
        call.Plugin.Write(logLevel, $"[channel:{connId}] {message}");
        Bridge?.OnLog(call.Plugin, connId, level, message);
    }

    private async Task<PluginReply> GetStateAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("channels");
        var connId = call.RequiredString("connId");
        var key = call.RequiredString("key");
        var bridge = Bridge ?? throw new PluginApiException("Unavailable", "Channel runtime is not active.");
        var value = await bridge.GetStateAsync(call.Plugin, connId, key, cancellationToken).ConfigureAwait(false);
        return PluginReply.Of(value);
    }

    private async Task<PluginReply> SetStateAsync(PluginCall call, CancellationToken cancellationToken)
    {
        call.Plugin.Grants.Require("channels");
        var connId = call.RequiredString("connId");
        var key = call.RequiredString("key");
        var bridge = Bridge ?? throw new PluginApiException("Unavailable", "Channel runtime is not active.");
        await bridge.SetStateAsync(call.Plugin, connId, key, call["value"]?.DeepClone(), cancellationToken).ConfigureAwait(false);
        return PluginReply.Empty;
    }
}
