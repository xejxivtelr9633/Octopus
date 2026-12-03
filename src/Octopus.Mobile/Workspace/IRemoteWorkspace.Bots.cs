namespace Octopus.Mobile.Workspace;

public partial interface IRemoteWorkspace
{
    /// <summary>True when <paramref name="host"/> supports the <c>bots</c> capability.</summary>
    bool SupportsBots(RemoteHost host) => false;

    Task<RemoteBot> CreateBotAsync(RemoteHost host, CreateRemoteBotRequest request, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBot> ImportBotAsync(RemoteHost host, string shareLink, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBot> UpdateBotAsync(
        RemoteBot bot,
        bool? isPaused = null,
        bool? lookAroundEnabled = null,
        bool? tidyUpMemoryEnabled = null,
        string? agentId = null,
        string? name = null,
        CancellationToken cancellationToken = default,
        string? defaultModelId = null) =>
        throw new IOException("Bots are not supported on this host.");

    Task<IReadOnlyList<BotModelChoice>> ListBotDefaultModelsAsync(RemoteBot bot, string agentId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<BotModelChoice>>([]);

    Task DeleteBotAsync(RemoteBot bot, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBotChat> CreateBotChatAsync(RemoteBot bot, CreateRemoteBotChatRequest request, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task<RemoteBotChat> OpenBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task CloseBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task RenameBotChatAsync(RemoteBotChat chat, string? title, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task DeleteBotChatAsync(RemoteBotChat chat, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task ResolveBotWorkItemAsync(RemoteBot bot, RemoteBotWorkItem item, string? chosenOption = null, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    /// <summary>Adds a catalog connector to the Bot, or re-configures it, with the token entered on the phone. The token goes to the host once and is never kept on the phone.</summary>
    Task ConfigureBotConnectorAsync(RemoteBot bot, string appId, string? variableValue, string? bearerToken, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");

    Task ToggleBotConnectorAsync(RemoteBot bot, RemoteBotConnector connector, bool enabled, CancellationToken cancellationToken = default) =>
        throw new IOException("Bots are not supported on this host.");
}
