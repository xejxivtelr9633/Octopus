using System.Globalization;
using System.Text;
using AwAUI;
using AwAUI.UI;
using Octopus.App.AgentGui;
using Octopus.App.Localization;
using Octopus.App.Remote;
using Octopus.App.Settings;
using Octopus.App.Settings.Remote;
using Octopus.App.Settings.Ssh;
using Octopus.Platform;
using Octopus.Remote.Client;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Remote.Security;
using Octopus.Remote.Transport;
using Octopus.Ssh;
using Xunit;

namespace Octopus.App.Tests;

public sealed class RemoteFormatStringTests
{
    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void RemoteAgentGuiTabState_LifecycleBannerText_never_contains_raw_placeholder(string language)
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage(language);

            var state = new AwRemoteAgentGuiTabState { HostName = "Office-Mac" };
            var changedProperties = new List<string>();
            state.PropertyChanged += (_, args) =>
            {
                if (!string.IsNullOrEmpty(args.PropertyName))
                {
                    changedProperties.Add(args.PropertyName);
                }
            };

            state.LifecycleState = AwRemoteLifecycleState.Connecting;
            var connectingText = state.LifecycleBannerText;
            Assert.False(string.IsNullOrWhiteSpace(connectingText));
            Assert.DoesNotContain("{0}", connectingText, StringComparison.Ordinal);
            Assert.Contains("Office-Mac", connectingText, StringComparison.Ordinal);
            Assert.Contains(nameof(AwRemoteAgentGuiTabState.LifecycleBannerText), changedProperties);

            state.LifecycleState = AwRemoteLifecycleState.Offline;
            var offlineText = state.LifecycleBannerText;
            Assert.False(string.IsNullOrWhiteSpace(offlineText));
            Assert.DoesNotContain("{0}", offlineText, StringComparison.Ordinal);
            Assert.Contains("Office-Mac", offlineText, StringComparison.Ordinal);

            state.LifecycleState = AwRemoteLifecycleState.Hibernated;
            var hibernatedText = state.LifecycleBannerText;
            Assert.False(string.IsNullOrWhiteSpace(hibernatedText));
            Assert.DoesNotContain("{0}", hibernatedText, StringComparison.Ordinal);

            state.LifecycleState = AwRemoteLifecycleState.Connected;
            var connectedText = state.LifecycleBannerText;
            Assert.False(string.IsNullOrWhiteSpace(connectedText));
            Assert.DoesNotContain("{0}", connectedText, StringComparison.Ordinal);

            // Empty host name falls back cleanly without leaving raw format placeholders.
            state.HostName = string.Empty;
            state.IsCloudHost = false;
            state.LifecycleState = AwRemoteLifecycleState.Connecting;
            Assert.DoesNotContain("{0}", state.LifecycleBannerText, StringComparison.Ordinal);
            Assert.False(string.IsNullOrWhiteSpace(state.LifecycleBannerText));

            state.IsCloudHost = true;
            state.LifecycleState = AwRemoteLifecycleState.Offline;
            Assert.DoesNotContain("{0}", state.LifecycleBannerText, StringComparison.Ordinal);
            Assert.Contains(AppLangResources.Get(AppLangResourceKind.AccountCloudDeviceBadge), state.LifecycleBannerText, StringComparison.Ordinal);
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
        }
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en-US")]
    public void Remote_and_ssh_error_format_strings_never_render_raw_placeholder(string language)
    {
        var previousLang = AppLangResources.CurrentLanguage;
        try
        {
            AppLangResources.TrySetLanguage(language);

            var relayFailedWithError = AwRemoteAccessPageView.FormatRelayFailedStatus("TLS handshake failed");
            Assert.DoesNotContain("{0}", relayFailedWithError, StringComparison.Ordinal);
            Assert.Contains("TLS handshake failed", relayFailedWithError, StringComparison.Ordinal);

            var relayFailedFallback = AwRemoteAccessPageView.FormatRelayFailedStatus(null);
            Assert.False(string.IsNullOrWhiteSpace(relayFailedFallback));
            Assert.DoesNotContain("{0}", relayFailedFallback, StringComparison.Ordinal);

            var cloudError = AppLangResources.Format(AppLangResourceKind.AccountCloudLastErrorPrefix, "Out of quota");
            Assert.DoesNotContain("{0}", cloudError, StringComparison.Ordinal);
            Assert.Contains("Out of quota", cloudError, StringComparison.Ordinal);

            var sshRejectedWithDetail = AwSshPageView.FormatTestOutcome(new SshTestResult(SshTestOutcome.CommandRejected, "exit 127"));
            Assert.DoesNotContain("{0}", sshRejectedWithDetail, StringComparison.Ordinal);
            Assert.Contains("exit 127", sshRejectedWithDetail, StringComparison.Ordinal);

            var sshRejectedFallback = AwSshPageView.FormatTestOutcome(new SshTestResult(SshTestOutcome.CommandRejected));
            Assert.False(string.IsNullOrWhiteSpace(sshRejectedFallback));
            Assert.DoesNotContain("{0}", sshRejectedFallback, StringComparison.Ordinal);

            var sshFailedWithDetail = AwSshPageView.FormatTestOutcome(new SshTestResult(SshTestOutcome.Failed, "Connection refused"));
            Assert.DoesNotContain("{0}", sshFailedWithDetail, StringComparison.Ordinal);
            Assert.Contains("Connection refused", sshFailedWithDetail, StringComparison.Ordinal);

            var sshFailedFallback = AwSshPageView.FormatTestOutcome(new SshTestResult(SshTestOutcome.Failed));
            Assert.False(string.IsNullOrWhiteSpace(sshFailedFallback));
            Assert.DoesNotContain("{0}", sshFailedFallback, StringComparison.Ordinal);

            Assert.DoesNotContain("{0}", AwSshPageView.FormatTestOutcome(new SshTestResult(SshTestOutcome.Connected)), StringComparison.Ordinal);
            Assert.DoesNotContain(
                "{0}",
                AwSshPageView.FormatTestOutcome(new SshTestResult(SshTestOutcome.AuthenticationNeeded, "Permission denied")),
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "{0}",
                AwSshPageView.FormatTestOutcome(new SshTestResult(SshTestOutcome.MoshServerMissing)),
                StringComparison.Ordinal);
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
        }
    }

    [Fact]
    public void AwSettingsView_refreshes_remote_devices_when_client_or_bridge_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        var previousLang = AppLangResources.CurrentLanguage;
        using var session = AwTestApp.Fresh();
        var remoteDir = Path.Combine(session.Paths.DataDirectory, "remote");
        Directory.CreateDirectory(session.Paths.DataDirectory);
        Directory.CreateDirectory(remoteDir);

        using var localHostIdentity = DeviceIdentity.Create();
        using var remoteHostIdentity = DeviceIdentity.Create();

        var hello = new HelloMessage
        {
            Protocol = RemoteProtocol.Version,
            MinProtocol = RemoteProtocol.Version,
            MaxProtocol = RemoteProtocol.LatestVersion,
            AppVersion = "2.0.0-test",
            Capabilities = [RemoteMethods.CapabilityWorkspace],
        };

        var localPeers = new PairedPeerStore(Path.Combine(remoteDir, "local-devices.json"));
        var remotePeers = new PairedPeerStore(Path.Combine(remoteDir, "remote-devices.json"));

        var localHostService = new RemoteHostService(
            localHostIdentity,
            () => new DeviceDescription("Local-Mac", DeviceKind.Desktop),
            localPeers,
            new StubHostWorkspace("Local-Mac"),
            hello);
        var remoteHostService = new RemoteHostService(
            remoteHostIdentity,
            () => new DeviceDescription("Relay-Desktop", DeviceKind.Desktop),
            remotePeers,
            new StubHostWorkspace("Relay-Desktop"),
            hello);

        remoteHostService.OpenPairing(TimeSpan.FromMinutes(2));

        var identityProvider = new RemoteIdentityProvider(session.Paths, new FileSecretStore(session.Paths));
        using var clientRuntime = new RemoteClientRuntime(identityProvider, session.Settings);
        using var bridge = new AwRemoteHostBridge(
            localHostService,
            "Local-Mac",
            clientRuntime: clientRuntime,
            dispatcher: session.PlatformServices.Dispatcher);

        var serveTasks = new List<Task>();
        clientRuntime.Dial = (_, _) =>
        {
            var (clientTransport, hostTransport) = InMemoryTransport.CreatePair();
            serveTasks.Add(remoteHostService.ServeAsync(hostTransport, cancellationToken: ct));
            return Task.FromResult<IMessageTransport>(clientTransport);
        };

        try
        {
            AppLangResources.TrySetLanguage("zh-CN");

            var settingsView = new AwSettingsView
            {
                Settings = session.Settings,
                RemoteHostBridge = bridge,
                RemoteClientRuntime = clientRuntime,
            };

            using var handle = session.MountNode(settingsView, new Size(960, 680));
            var shellRoot = FindBySlot(handle.Root.RootElement, "settings-view");
            Assert.NotNull(shellRoot);

            var initialRev = ReadDevicesRevision(shellRoot!);
            Assert.Single(settingsView.EffectiveDevices);

            var relayLink = remoteHostService
                .CreatePairingLink([RemoteHostConnections.RelayAddress(remoteHostIdentity.Id).ToString()])!
                .ToString();
            var pairedPeer = WaitFor(clientRuntime.PairAsync(relayLink, null, ct), session, TimeSpan.FromSeconds(10), ct);
            session.PumpFrames(2);

            var afterPairRev = ReadDevicesRevision(shellRoot!);
            Assert.True(afterPairRev > initialRev);

            var remoteKey = AwSettingsDeviceOption.RemoteKey(pairedPeer.Id);
            var onlineOption = Assert.Single(
                settingsView.EffectiveDevices,
                d => string.Equals(d.Key, remoteKey, StringComparison.Ordinal));
            Assert.True(onlineOption.IsOnline);
            Assert.Equal("中继在线", onlineOption.Subtitle);

            settingsView.SelectDevice(remoteKey);
            session.PumpFrames(2);

            var trigger = FindBySlot(handle.Root.RootElement, "settings-device-trigger");
            Assert.NotNull(trigger);
            Assert.Contains("中继在线", CollectText(trigger!), StringComparison.Ordinal);

            // Disconnecting fires StateChanged / bridge.Changed; AwSettingsView must re-render without manual interaction.
            WaitFor(clientRuntime.DisconnectAsync(pairedPeer.Id), session, TimeSpan.FromSeconds(5), ct);
            session.PumpFrames(2);

            var afterDisconnectRev = ReadDevicesRevision(shellRoot!);
            Assert.True(afterDisconnectRev > afterPairRev);

            var offlineOption = Assert.Single(
                settingsView.EffectiveDevices,
                d => string.Equals(d.Key, remoteKey, StringComparison.Ordinal));
            Assert.False(offlineOption.IsOnline);
            Assert.Equal(AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsStateOffline), offlineOption.Subtitle);
            Assert.Contains(
                AppLangResources.Get(AppLangResourceKind.SettingsRemoteHostsStateOffline),
                CollectText(trigger!),
                StringComparison.Ordinal);
        }
        finally
        {
            AppLangResources.TrySetLanguage(previousLang);
            WaitFor(remoteHostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
            WaitFor(localHostService.DisposeAsync().AsTask(), session, TimeSpan.FromSeconds(5), ct);
        }
    }

    private static int ReadDevicesRevision(Element shellRoot) =>
        int.TryParse(shellRoot.GetAttribute("data-devices-rev"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var rev)
            ? rev
            : -1;

    private static Element? FindBySlot(Element root, string slot)
    {
        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            if (FindBySlot(child, slot) is { } match)
            {
                return match;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        AppendText(root, sb);
        return sb.ToString();
    }

    private static void AppendText(Element element, StringBuilder sb)
    {
        if (!string.IsNullOrWhiteSpace(element.TextContent))
        {
            sb.Append(element.TextContent).Append(' ');
        }

        foreach (var child in element.Children)
        {
            AppendText(child, sb);
        }
    }

    private static T WaitFor<T>(Task<T> task, AwTestSession session, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            session.PumpFrames(1);
            Thread.Sleep(10);
        }

        return task.GetAwaiter().GetResult();
    }

    private static void WaitFor(Task task, AwTestSession session, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!task.IsCompleted && DateTime.UtcNow < deadline && !ct.IsCancellationRequested)
        {
            session.PumpFrames(1);
            Thread.Sleep(10);
        }

        task.GetAwaiter().GetResult();
    }

    private sealed class StubHostWorkspace(string name) : IHostWorkspace
    {
        public HostInfoMessage Info { get; } = new()
        {
            Name = name,
            Os = "macos",
            AppVersion = "2.0.0-test",
            Home = "/tmp/stub",
        };

        public event Action? Changed
        {
            add { }
            remove { }
        }

        public event Action<ItemMessage>? ItemChanged
        {
            add { }
            remove { }
        }

        public Task<IReadOnlyList<ProjectMessage>> ListProjectsAsync() => Task.FromResult<IReadOnlyList<ProjectMessage>>([]);
        public Task<ProjectMessage> CreateProjectAsync(CreateProjectMessage request) => throw new NotSupportedException();
        public Task<IReadOnlyList<ItemMessage>> ListItemsAsync(string projectId) => Task.FromResult<IReadOnlyList<ItemMessage>>([]);
        public Task<ItemMessage> CreateItemAsync(CreateItemMessage request) => throw new NotSupportedException();
        public Task RemoveItemAsync(string itemId) => Task.CompletedTask;
        public Task RenameItemAsync(string itemId, string? title) => Task.CompletedTask;
        public Task<IReadOnlyList<AgentMessage>> ListAgentsAsync() => Task.FromResult<IReadOnlyList<AgentMessage>>([]);
        public Task<ISessionAttachment> AttachAsync(
            string itemId,
            int columns,
            int rows,
            bool nativeSnapshot,
            bool claimSize,
            ISessionSink sink) => throw new NotSupportedException();
        public Task RestartAsync(string itemId) => Task.CompletedTask;
        public Task<string> ResolveAsync(string path) => Task.FromResult(path);
        public Task<IReadOnlyList<FileEntryMessage>> ListAsync(string directory) => Task.FromResult<IReadOnlyList<FileEntryMessage>>([]);
        public Task<bool> ExistsAsync(string path) => Task.FromResult(true);
        public Task<(byte[] Data, long Size)> ReadAsync(string path, long offset, int length) => Task.FromResult((Array.Empty<byte>(), 0L));
        public Task WriteAsync(string path, string upload, byte[] data, bool last) => Task.CompletedTask;
        public Task CreateFileAsync(string path) => Task.CompletedTask;
        public Task CreateDirectoryAsync(string path) => Task.CompletedTask;
        public Task RenameAsync(string path, string newPath) => Task.CompletedTask;
        public Task DeleteAsync(string path, bool isDirectory) => Task.CompletedTask;
        public Task<IDisposable> WatchAsync(string folder, Action changed) => Task.FromResult<IDisposable>(new NoopDisposable());
        public Task<BrowseFolderResultMessage> BrowseFolderAsync(BrowseFolderMessage request) => Task.FromResult(new BrowseFolderResultMessage());
        public Task<string> BrowseCreateDirectoryAsync(CreateBrowseFolderMessage request) => Task.FromResult("/tmp/stub");
        public Task<string> GitAsync(string method, string arguments) => Task.FromResult("{}");

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose()
            {
            }
        }
    }
}
