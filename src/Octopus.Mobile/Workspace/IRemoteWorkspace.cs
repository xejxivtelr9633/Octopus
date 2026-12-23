using System.Collections.ObjectModel;
using Octopus.Mobile.Teams;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;
using Octopus.RemoteDesktop.AwAUI;
using Octopus.Terminal;

namespace Octopus.Mobile.Workspace;

/// <summary>Account session seam for sign-in, sign-out, OAuth, Apple Sign-In, custom relay server, and CoWork Wallet state.</summary>
public interface IAccountSession
{
    bool IsSignedIn { get; }
    bool IsLocalOnly { get; }
    string DisplayName { get; }
    string? Email { get; }
    string? Server { get; }
    string WalletBalanceText { get; }
    bool IsSigningIn => false;
    string? PendingSignInCode => null;
    Uri? PendingSignInUri => null;
    string? LastSignInError => null;
    CoWorkIntegrationStatus? CachedCoWorkStatus => null;
    CoWorkTeamsInfo? CachedCoWorkTeams => null;
    CoWorkRechargeOptionsInfo? CachedCoWorkRechargeOptions => null;

    event Action? Changed;

    Task SignInAsync(string? server = null, CancellationToken cancellationToken = default);
    Task SignInWithKeyAsync(string server, string accessKey, CancellationToken cancellationToken = default) =>
        SignInAsync(server, cancellationToken);
    void UseLocalOnly();
    Task SignOutAsync(CancellationToken cancellationToken = default);

    Task<CoWorkIntegrationStatus?> GetCoWorkStatusAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CoWorkIntegrationStatus?>(null);
    Task<CoWorkTeamsInfo?> GetCoWorkTeamsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<CoWorkTeamsInfo?>(null);
    Task<(bool Succeeded, string? SelectedTeamId, string? SelectedTeamName, string? Error)> SelectCoWorkTeamAsync(
        string teamId,
        CancellationToken cancellationToken = default) =>
        Task.FromResult<(bool, string?, string?, string?)>((false, null, null, "unsupported"));
    Task<CoWorkRechargeOptionsResult> GetCoWorkRechargeOptionsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new CoWorkRechargeOptionsResult(false, null, "unsupported"));
    Task<CoWorkRechargeCheckoutResult> CreateCoWorkRechargeCheckoutAsync(
        decimal amount,
        string? currency = null,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CoWorkRechargeCheckoutResult(false, null, "unsupported"));
    Task<CoWorkRechargeOrderResult> GetCoWorkRechargeOrderAsync(
        string orderNo,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new CoWorkRechargeOrderResult(false, null, "unsupported"));
}

/// <summary>
/// Unified mobile remote workspace seam bridging pages/view models to real E2E remote hosts
/// or <see cref="Demo.DemoWorkspace"/> for preview and deterministic headless tests.
/// </summary>
public interface IRemoteWorkspace
{
    ObservableCollection<RemoteHost> Hosts { get; }
    ObservableCollection<AccountDevice> OtherDevices { get; }
    ObservableCollection<PendingApproval> PendingApprovals { get; }
    bool MirrorsTerminals { get; }
    bool IsCloudEnabled => false;
    MobileCloudMachine? CloudMachine => null;

    event Action? Changed;

    /// <summary>
    /// Raised, rate limited, while one conversation's text streams. <see cref="Changed"/> stays quiet for those updates so
    /// that only the open conversation repaints.
    /// </summary>
    event Action<RemoteSession>? ConversationChanged
    {
        add { }
        remove { }
    }

    Task RefreshAsync(CancellationToken cancellationToken = default);
    void OnAppBackgrounded();
    void OnAppForegrounded();
    void OnNetworkChanged();

    Task<AccessOutcome> AccessWithPasswordAsync(RemoteHost host, string password, CancellationToken cancellationToken = default);
    PairingAttempt BeginPairing(RemoteHost host);
    PairingAttempt BeginPairingByTarget(string target);
    Task<RemoteSession> CreateSessionAsync(RemoteProject project, NewSessionRequest request, CancellationToken cancellationToken = default);
    Task RenameSessionAsync(RemoteSession session, string? title, CancellationToken cancellationToken = default);
    Task RestartSessionAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task CloseSessionAsync(RemoteSession session, CancellationToken cancellationToken = default);

    ITerminalConnectionFactory OpenTerminal(RemoteSession session);
    void CloseTerminal(RemoteSession session);
    Task ClaimSizeAsync(RemoteSession session, int columns, int rows);
    Task ReleaseSizeAsync(RemoteSession session);

    IReadOnlyList<ConversationEntry> GetConversationEntries(RemoteSession session);
    Task<IReadOnlyList<ConversationEntry>> AttachConversationAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task DetachConversationAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task<ConversationEntry> SendConversationMessageAsync(RemoteSession session, string text, CancellationToken cancellationToken = default);

    /// <summary>Sends text with attachments; behind a running turn it waits in the host's queue unless it is immediate.</summary>
    Task<ConversationEntry> SendConversationMessageAsync(RemoteSession session, ConversationMessage message, CancellationToken cancellationToken = default) =>
        SendConversationMessageAsync(session, message.Text, cancellationToken);

    /// <summary>The choices, queue and tasks of an attached conversation; the same instance until one of them changes.</summary>
    ConversationDetails GetConversationDetails(RemoteSession session) => ConversationDetails.Empty;

    /// <param name="session">The conversation.</param>
    /// <param name="kind">One of <see cref="Octopus.Remote.Protocol.AcpOptionKinds"/>.</param>
    /// <param name="value">The chosen id, or <c>true</c>/<c>false</c> for a switch.</param>
    /// <param name="configId">Which custom option, when <paramref name="kind"/> is custom.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task SetConversationOptionAsync(RemoteSession session, string kind, string value, string? configId = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <param name="session">The conversation.</param>
    /// <param name="action">One of <see cref="Octopus.Remote.Protocol.AcpQueueActions"/>.</param>
    /// <param name="promptId">The queued prompt; null for clear.</param>
    /// <param name="cancellationToken">Cancels the request.</param>
    Task ManageConversationQueueAsync(RemoteSession session, string action, string? promptId = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    /// <summary>Whom a prompt of this conversation can address with <c>@</c>; empty when the host cannot say.</summary>
    Task<IReadOnlyList<ConversationMentionTarget>> ListMentionTargetsAsync(RemoteSession session, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<ConversationMentionTarget>>([]);

    /// <summary>Fetches entries older than the first one here. Returns false when there was nothing to add.</summary>
    Task<bool> LoadEarlierConversationEntriesAsync(RemoteSession session, CancellationToken cancellationToken = default) => Task.FromResult(false);

    /// <summary>Hands the host a file for this conversation and returns the path it has there.</summary>
    Task<string> UploadConversationAttachmentAsync(
        RemoteSession session,
        string name,
        byte[] data,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.FromException<string>(new NotSupportedException());

    Task CancelConversationAsync(RemoteSession session, CancellationToken cancellationToken = default);
    Task AnswerQuestionAsync(
        RemoteSession session,
        string entryId,
        IReadOnlyDictionary<string, List<string>>? answers,
        IReadOnlyDictionary<string, string>? freeText = null,
        CancellationToken cancellationToken = default);
    Task ResolveApprovalAsync(PendingApproval approval, bool allow, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<RemoteFileEntry>> ListFilesAsync(RemoteProject project, string? folder = null, CancellationToken cancellationToken = default);
    Task<RemoteFileContent> ReadFileAsync(RemoteProject project, string path, CancellationToken cancellationToken = default);
    Task SaveFileAsync(RemoteProject project, string path, string text, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<RemoteChange>> GetChangesAsync(RemoteProject project, CancellationToken cancellationToken = default);

    Task<RemoteBot> CreateBotAsync(RemoteHost host, string name, string agentId, string soul, CancellationToken cancellationToken = default);
    Task ToggleScheduleAsync(BotCalendarEntry schedule, bool enabled, CancellationToken cancellationToken = default);

    /// <summary>Removes a paired host (including stale cloud hosts) from the mobile device list (#423).</summary>
    Task RemoveHostAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    // Interactive Bot management
    Task<RemoteSession> CreateBotChatAsync(RemoteBot bot, string? title = null, string? agentId = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Bot chat creation is not supported by this workspace.");
    Task<RemoteSession> OpenBotChatAsync(RemoteBot bot, RemoteSession chat, CancellationToken cancellationToken = default) =>
        Task.FromResult(chat);
    Task<RemoteSession> ClearBotChatAsync(RemoteBot bot, RemoteSession chat, CancellationToken cancellationToken = default) =>
        Task.FromResult(chat);
    Task<BotDocumentContent> ReadBotDocumentAsync(RemoteBot bot, string fileName, CancellationToken cancellationToken = default) =>
        Task.FromResult(new BotDocumentContent(fileName, string.Equals(fileName, "MEMORY.md", StringComparison.OrdinalIgnoreCase) ? bot.MemoryMarkdown : bot.SoulMarkdown, [], CanSave: true));
    Task WriteBotDocumentAsync(RemoteBot bot, string fileName, byte[] expectedBytes, string content, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task SetBotPausedAsync(RemoteBot bot, bool isPaused, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<IReadOnlyList<AgentChoiceMessage>> ListBotDefaultModelsAsync(RemoteBot bot, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<AgentChoiceMessage>>([]);
    Task RefreshHostAgentsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task UpdateBotConfigAsync(RemoteBot bot, string? backendRef, string? model, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task UpdateBotConfigAsync(RemoteBot bot, string? agentId, string? backendRef, string? model, CancellationToken cancellationToken = default) =>
        UpdateBotConfigAsync(bot, backendRef, model, cancellationToken);
    Task ToggleBotChannelAsync(RemoteBot bot, BotChannelBinding channel, bool enabled, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task ResolveBotWorkItemAsync(RemoteBot bot, RemoteBotWorkItem item, string? status = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    // Octopus Cloud Machines lifecycle
    Task<MobileCloudMachine?> ProvisionCloudAsync(string? name = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<MobileCloudMachine?>(null);
    Task<RemoteHost?> WakeCloudAsync(RemoteHost? host = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<RemoteHost?>(null);
    Task StopCloudAsync(string machineId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<RemoteHost?> ConnectCloudHostAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<RemoteHost?>(host);
    Task<RemoteDesktopSession> AttachCloudDesktopAsync(
        RemoteHost host,
        int width = 1280,
        int height = 800,
        bool launchChrome = true,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Cloud remote desktop is not supported by this workspace.");
    Task OpenCloudDesktopUrlAsync(RemoteHost host, string url, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task StopCloudDesktopAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    // Remote Platform Management (Usage, SSH Tunnels, Desktop Settings)
    Task<RemoteUsageSummary> GetUsageSummaryAsync(RemoteHost host, bool forceRefresh = false, CancellationToken cancellationToken = default) =>
        Task.FromResult(RemoteUsageSummary.Empty);
    Task<IReadOnlyList<RemoteSshHost>> ListSshHostsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteSshHost>>([]);
    Task<RemoteSshTestResult> TestSshHostAsync(RemoteHost host, string alias, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RemoteSshTestResult("unavailable", "Not supported"));
    Task<IReadOnlyList<RemoteTunnel>> ListTunnelsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<RemoteTunnel>>([]);
    Task<RemoteTunnel> CreateTunnelAsync(RemoteHost host, CreateRemoteTunnelRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Tunnel creation is not supported by this workspace.");
    Task<RemoteTunnel> StartTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Starting tunnels is not supported by this workspace.");
    Task<RemoteTunnel> StopTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Stopping tunnels is not supported by this workspace.");
    Task DeleteTunnelAsync(RemoteHost host, string projectId, string tunnelId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<RemoteHostSettings> GetHostSettingsAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Host settings are not supported by this workspace.");
    Task<RemoteHostSettings> UpdateHostSettingsAsync(RemoteHost host, UpdateHostSettingsMessage update, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Updating host settings is not supported by this workspace.");
    Task<RemoteCleanupResult> RunWorkspaceCleanupAsync(RemoteHost host, CancellationToken cancellationToken = default) =>
        Task.FromResult(new RemoteCleanupResult(0, 0, "No candidates"));

    // Per-host LAN preference
    bool? GetLanPreference(string hostId) => null;
    Task SetLanPreferenceAsync(string hostId, bool enabled, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    // Octopus Team spaces & shared machines
    string? ActiveTeamId => null;
    IReadOnlyList<MobileTeamSpace> Teams => [];
    Task<IReadOnlyList<MobileTeamSpace>> ListTeamsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamSpace>>([]);
    Task<IReadOnlyList<MobileTeamMachine>> ListTeamMachinesAsync(string teamId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamMachine>>([]);
    Task<IReadOnlyList<MobileTeamSession>> ListTeamSessionsAsync(string teamId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<MobileTeamSession>>([]);
    Task SetActiveTeamAsync(string? teamId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;
    Task<RemoteHost?> OpenTeamMachineAsync(MobileTeamMachine machine, CancellationToken cancellationToken = default) =>
        Task.FromResult<RemoteHost?>(null);
}
