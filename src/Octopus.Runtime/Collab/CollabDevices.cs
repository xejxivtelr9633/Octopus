using System.Runtime.CompilerServices;
using Octopus.App.Activity;
using Octopus.App.Remote;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Runtime;

namespace Octopus.App.Collab;

/// <summary>An agent another computer offers.</summary>
public sealed record CollabDeviceAgent(string AgentId, string Name, bool IsDefault);

/// <summary>A paired computer or Octopus Cloud machine, with the agents it offered when last connected.</summary>
public sealed record CollabDevice(string DeviceId, string Name, bool IsOnline, IReadOnlyList<CollabDeviceAgent> Agents);

/// <summary>The other computers the collaboration tools can start and follow sessions on.</summary>
public interface ICollabDevices
{
    string LocalDeviceName { get; }

    string? LocalDeviceId { get; }

    IReadOnlyList<CollabDevice> ListDevices();

    string HostName(string hostId);

    /// <summary>The connection to the device, made when there is none.</summary>
    Task<ICollabDeviceConnection> ConnectAsync(string hostId, CancellationToken cancellationToken);

    /// <summary>What a followed session is doing, for its row in the sidebar.</summary>
    void ReportActivity(string itemId, ItemActivity activity);
}

/// <summary>One connection to a device, as far as the collaboration tools use it.</summary>
public interface ICollabDeviceConnection
{
    bool SupportsGuiSessions { get; }

    /// <summary>Completes when the connection ends.</summary>
    Task Completion { get; }

    event Action<AcpUpdateMessage>? Updated;

    Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken cancellationToken);

    Task<AcpSnapshotMessage> AttachAsync(string itemId, CancellationToken cancellationToken);

    Task PromptAsync(string itemId, string text, CancellationToken cancellationToken);

    Task CancelTurnAsync(string itemId, CancellationToken cancellationToken);
}

/// <summary>The real devices: this computer's connections to its paired hosts.</summary>
public sealed class RuntimeCollabDevices(RemoteClientRuntime runtime, IItemActivityService? activities = null) : ICollabDevices
{
    // One adapter per live client, so every session followed on it shares one subscription.
    private readonly ConditionalWeakTable<RemoteHostClient, Connection> _connections = [];

    public string LocalDeviceName => runtime.LocalDeviceName;

    public string? LocalDeviceId => runtime.LocalDeviceId;

    public IReadOnlyList<CollabDevice> ListDevices() =>
    [
        .. runtime.Hosts.Peers
            .Where(static p => p.Kind.IsHost())
            .Select(p => new CollabDevice(
                p.Id,
                p.Name,
                runtime.StateOf(p.Id) == RemoteHostState.Connected,
                [.. runtime.AgentsOf(p.Id).Where(static a => a.SupportsAcp).Select(static a => new CollabDeviceAgent(a.Id, a.Name, a.IsDefault))])),
    ];

    public string HostName(string hostId) => runtime.HostName(hostId);

    public async Task<ICollabDeviceConnection> ConnectAsync(string hostId, CancellationToken cancellationToken)
    {
        var client = runtime.ClientOf(hostId)
            ?? (runtime.Hosts.Find(hostId) is not null
                ? await runtime.ConnectAsync(hostId).WaitAsync(cancellationToken).ConfigureAwait(false)
                : await runtime.ConnectCloudAsync(hostId, cancellationToken).ConfigureAwait(false));
        return _connections.GetValue(client, static c => new Connection(c));
    }

    public void ReportActivity(string itemId, ItemActivity activity)
    {
        if (activities is not null) HostDispatcher.Run(() => activities.ReportRemote(itemId, activity));
    }

    private sealed class Connection : ICollabDeviceConnection
    {
        private readonly RemoteHostClient _client;

        public Connection(RemoteHostClient client)
        {
            _client = client;
            _client.AcpUpdated += update => Updated?.Invoke(update);
        }

        public event Action<AcpUpdateMessage>? Updated;

        public bool SupportsGuiSessions => _client.SupportsAcpGui;

        public Task Completion => _client.Completion;

        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request, CancellationToken cancellationToken) =>
            _client.CreateItemAsync(request, cancellationToken);

        public Task<AcpSnapshotMessage> AttachAsync(string itemId, CancellationToken cancellationToken) =>
            _client.AttachConversationAsync(itemId, cancellationToken);

        public Task PromptAsync(string itemId, string text, CancellationToken cancellationToken) =>
            _client.SendPromptAsync(itemId, text, cancellationToken: cancellationToken);

        public Task CancelTurnAsync(string itemId, CancellationToken cancellationToken) => _client.CancelTurnAsync(itemId, cancellationToken);
    }
}
