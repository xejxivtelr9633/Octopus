using System.Net;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Settings.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

public sealed class ProviderImportUiTests
{
    [AvaloniaFact]
    public async Task Import_dialog_never_probes_network_on_open_and_commits_selected_endpoints()
    {
        var probeCount = 0;
        var countingHttp = new HttpClient(new CountingHandler(() => Interlocked.Increment(ref probeCount)));
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var service = new ModelProviderService(store, secrets, countingHttp);
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = new SettingsTestSupport.FakeScanner("claude", "codex");

        var uri = new Uri("octopus://provider/import?v=1&baseUrl=https://relay.example.com&apiKey=sk-ui-secret-42&name=NewAPI&source=new-api");
        Assert.True(ProviderImportLink.TryParse(uri, out var payload, out var error), error);

        var vm = new ProviderImportDialogViewModel(payload!, service, catalog, scanner);
        var view = new ProviderImportDialogView(vm);
        var window = new Window { Width = 640, Height = 640, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();

            // Security invariant: zero outbound HTTP requests before explicit user action.
            Assert.Equal(0, Volatile.Read(ref probeCount));
            Assert.Equal("relay.example.com", vm.TargetHostSummary);
            Assert.Equal("HTTPS ✓", vm.SecurityBadgeText);
            Assert.Equal(2, vm.SelectedCount);
            Assert.True(vm.CanImport);

            // Commit without fetching remote models -> saves 2 providers & stores keys in secret store.
            vm.FetchRemoteModels = false;
            var ok = await vm.ImportAsync();
            Dispatcher.UIThread.RunJobs();

            Assert.True(ok);
            Assert.True(vm.IsCompleted);
            Assert.Equal(0, Volatile.Read(ref probeCount));

            var saved = service.ListProviders();
            Assert.Equal(2, saved.Count);
            Assert.Contains(saved, p => p.Protocol == ProviderProtocol.Anthropic && p.BaseUrl == "https://relay.example.com");
            Assert.Contains(saved, p => p.Protocol == ProviderProtocol.OpenAIResponses && p.BaseUrl == "https://relay.example.com/v1");
            foreach (var p in saved)
            {
                Assert.Equal("sk-ui-secret-42", await service.ReadSecretAsync(p.Id));
            }
        }
        finally
        {
            window.Close();
        }
    }

    [AvaloniaFact]
    public void Draft_bridge_prefills_providers_editor_both_before_and_after_view_model_creation()
    {
        var store = new InMemoryProviderStore();
        var secrets = new MemorySecretStore();
        var service = new ModelProviderService(store, secrets);
        var bridge = new ProviderImportDraftBridge();

        var draft = new ProviderEditorDraftRequest(
            new ModelProviderRecord
            {
                Name = "Bridge Relay",
                Protocol = ProviderProtocol.Anthropic,
                BaseUrl = "https://bridge.example.com",
            },
            InitialApiKey: "sk-bridge-key",
            IsNew: true);

        // Case 1: published before Settings page opens.
        bridge.Publish(draft);
        using var vm = new ProvidersSettingsViewModel(
            service,
            AppHost.Get<IAgentCatalog>(),
            new SettingsTestSupport.FakeScanner("claude"),
            draftBridge: bridge);
        Dispatcher.UIThread.RunJobs();

        Assert.True(vm.IsEditing);
        Assert.Equal("Bridge Relay", vm.Editor!.Name);
        Assert.Equal("sk-bridge-key", vm.Editor.ApiKeyInput);

        // Case 2: published while Settings page is already open.
        vm.Editor.CancelCommand.Execute(null);
        Assert.False(vm.IsEditing);

        bridge.Publish(new ProviderEditorDraftRequest(
            new ModelProviderRecord
            {
                Name = "Second Relay",
                Protocol = ProviderProtocol.OpenAIResponses,
                BaseUrl = "https://second.example.com/v1",
            },
            InitialApiKey: "sk-second",
            IsNew: true));
        Dispatcher.UIThread.RunJobs();

        Assert.True(vm.IsEditing);
        Assert.Equal("Second Relay", vm.Editor!.Name);
        Assert.Equal("sk-second", vm.Editor.ApiKeyInput);
    }

    [Fact]
    public async Task ProtocolActivation_forwards_large_12kib_provider_import_uri()
    {
        var ct = TestContext.Current.CancellationToken;
        var pipe = "oct-big-" + Guid.NewGuid().ToString("N")[..8];
        var received = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = ProtocolActivation.StartServer(uri => received.TrySetResult(uri), pipe);

        var bigData = new string('A', 12_000);
        var uri = new Uri($"octopus://provider/import?v=1&data={bigData}");
        Assert.True(ProtocolActivation.TryForwardToRunningInstance(uri, pipe, timeoutMs: 1000));

        var delivered = await received.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        Assert.Equal(uri.AbsoluteUri, delivered.AbsoluteUri);
    }

    private sealed class CountingHandler(Action onSend) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            onSend();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"data":[]}""", Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class InMemoryProviderStore : IProviderStore
    {
        public ProvidersDocument Current { get; private set; } = new();
        public Exception? LastError => null;
        public event EventHandler? Changed;
        public void Load() { }
        public void Update(Action<ProvidersDocument> mutate)
        {
            mutate(Current);
            Current = JsonProviderStore.Normalize(Current);
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    private sealed class MemorySecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _map = new(StringComparer.Ordinal);
        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string account, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.TryGetValue($"{service}:{account}", out var v) ? v : null);
        public Task SetAsync(string service, string account, string secret, CancellationToken cancellationToken = default)
        {
            _map[$"{service}:{account}"] = secret;
            return Task.CompletedTask;
        }
        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken = default)
        {
            _map.Remove($"{service}:{account}");
            return Task.CompletedTask;
        }
    }
}
