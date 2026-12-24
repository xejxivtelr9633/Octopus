using System.Text.Json.Nodes;
using Octopus.Agents;
using Octopus.App.Bots;
using Octopus.App.Common;
using Octopus.Core.Agents;
using Octopus.Core.Bots;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class BotCloudDesktopToolsTests
{
    private sealed class StubAgentScanner : IAgentScanner
    {
        public AgentScanResult Current { get; } = new();

        public bool IsScanning => false;

        public event EventHandler? Changed
        {
            add { }
            remove { }
        }

        public Task LoadCacheAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<AgentScanResult> ScanAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public AgentInstallation? Find(string agentId) => null;
    }

    private sealed class FakeDesktop : ICloudDesktopHostService
    {
        public bool IsSupported { get; init; } = true;

        public string? BrowserEndpoint { get; init; } = "http://127.0.0.1:9222";

        public string? DeniedReason { get; init; }

        public List<DesktopEnsureMessage> EnsureCalls { get; } = [];

        public TimeSpan KeepAliveRequested { get; private set; }

        public Task<DesktopStatusMessage> GetStatusAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DesktopStatusMessage { Supported = IsSupported });

        public Task<DesktopStatusMessage> EnsureAsync(DesktopEnsureMessage request, CancellationToken cancellationToken = default)
        {
            EnsureCalls.Add(request);
            return Task.FromResult(new DesktopStatusMessage
            {
                Supported = true,
                Entitled = DeniedReason is null,
                Running = DeniedReason is null,
                ChromeRunning = DeniedReason is null,
                Reason = DeniedReason,
            });
        }

        public Task<IDesktopStreamAttachment> AttachAsync(
            DesktopAttachMessage request,
            Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput,
            Action onClosed,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<DesktopStatusMessage> OpenUrlAsync(DesktopOpenUrlMessage request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DesktopStatusMessage { Supported = true });

        public void KeepAlive(TimeSpan duration) => KeepAliveRequested = duration;

        public Task<string?> WaitForBrowserAsync(TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(BrowserEndpoint);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Fixture : IDisposable
    {
        private readonly AwTestSession _session;
        private readonly JsonBotStore _store;

        public BotService Bots { get; }
        public BotScheduler Scheduler { get; }
        public BotScheduleMcpServer Mcp { get; }
        public BotDefinition Bot { get; }

        public Fixture(FakeDesktop? desktop)
        {
            _session = AwTestApp.Fresh();
            Directory.CreateDirectory(_session.Paths.DataDirectory);
            Directory.CreateDirectory(_session.Paths.Home);
            var comparer = new PathComparer(ignoreCase: OperatingSystem.IsMacOS() || OperatingSystem.IsWindows());
            _store = new JsonBotStore(_session.Paths);
            var home = new BotHomeManager(new BotRootOptions(_session.Paths.Home));
            Bots = new BotService(_store, new AgentCatalog(_session.Paths), new StubAgentScanner(), _session.Settings, comparer, home);
            Scheduler = new BotScheduler(Bots, static () => null);
            Mcp = new BotScheduleMcpServer(Bots, Scheduler)
            {
                CloudDesktopProvider = () => desktop,
            };
            Bot = Bots.CreateBot(new NewBotRequest(Name: "Web", AgentId: "codex", Color: "#4F46E5", TemplateId: "blank", Soul: ""));
        }

        public Task<JsonObject> CallAsync(string tool, JsonObject? args) =>
            Mcp.CallOnUiAsync(Bot.HomeChatId!, tool, args);

        public void Dispose()
        {
            Mcp.Dispose();
            Scheduler.Dispose();
            _store.Dispose();
            _session.Dispose();
        }
    }

    private static string TextOf(JsonObject result) => result["content"]![0]!["text"]!.GetValue<string>();

    private static bool IsError(JsonObject result) => result["isError"]?.GetValue<bool>() ?? false;

    [Fact]
    public async Task Desktop_ensure_starts_browser_keeps_it_alive_and_returns_cdp_endpoint()
    {
        var desktop = new FakeDesktop();
        using var fx = new Fixture(desktop);

        var result = await fx.CallAsync("desktop_ensure", new JsonObject { ["url"] = "https://example.com", ["keep_alive_minutes"] = 45 });

        Assert.False(IsError(result));
        var payload = JsonNode.Parse(TextOf(result))!;
        Assert.True(payload["browser_ready"]!.GetValue<bool>());
        Assert.Equal("http://127.0.0.1:9222", payload["cdp_endpoint"]!.GetValue<string>());
        var call = Assert.Single(desktop.EnsureCalls);
        Assert.True(call.LaunchChrome);
        Assert.Equal("https://example.com", call.InitialUrl);
        Assert.Equal(TimeSpan.FromMinutes(45), desktop.KeepAliveRequested);
    }

    [Fact]
    public async Task Desktop_ensure_clamps_keep_alive_and_reports_browser_not_ready()
    {
        var desktop = new FakeDesktop { BrowserEndpoint = null };
        using var fx = new Fixture(desktop);

        var result = await fx.CallAsync("desktop_ensure", new JsonObject { ["keep_alive_minutes"] = 100000 });

        var payload = JsonNode.Parse(TextOf(result))!;
        Assert.False(payload["browser_ready"]!.GetValue<bool>());
        Assert.Null(payload["cdp_endpoint"]);
        Assert.NotNull(payload["warning"]);
        Assert.Equal(TimeSpan.FromMinutes(480), desktop.KeepAliveRequested);
    }

    [Fact]
    public async Task Desktop_tools_fail_cleanly_without_a_cloud_desktop()
    {
        using var noService = new Fixture(desktop: null);
        using var unsupported = new Fixture(new FakeDesktop { IsSupported = false });
        using var denied = new Fixture(new FakeDesktop { DeniedReason = "desktop_not_entitled" });

        foreach (var fx in new[] { noService, unsupported })
        {
            Assert.True(IsError(await fx.CallAsync("desktop_ensure", null)));
            Assert.True(IsError(await fx.CallAsync("desktop_request_takeover", new JsonObject { ["reason"] = "log in" })));
        }

        var deniedResult = await denied.CallAsync("desktop_ensure", null);
        Assert.True(IsError(deniedResult));
        Assert.Contains("desktop_not_entitled", TextOf(deniedResult), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Request_takeover_opens_login_page_and_adds_a_needs_you_work_item()
    {
        var desktop = new FakeDesktop();
        using var fx = new Fixture(desktop);

        var result = await fx.CallAsync(
            "desktop_request_takeover",
            new JsonObject { ["reason"] = "Log in to GitHub and finish 2FA", ["url"] = "https://github.com/login" });

        Assert.False(IsError(result));
        var payload = JsonNode.Parse(TextOf(result))!;
        Assert.Contains("Remote Desktop", payload["next_steps"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal("https://github.com/login", Assert.Single(desktop.EnsureCalls).InitialUrl);
        Assert.Equal(TimeSpan.FromMinutes(120), desktop.KeepAliveRequested);

        var item = Assert.Single(fx.Bots.Bots.First(b => b.Id == fx.Bot.Id).Items);
        Assert.Equal(payload["work_item_id"]!.GetValue<string>(), item.Id);
        Assert.Equal(BotWorkItemStatus.NeedsYou, item.Status);
        Assert.Equal("Log in to GitHub and finish 2FA", item.Question);
    }

    [Fact]
    public async Task Request_takeover_requires_a_reason_and_creates_nothing_without_one()
    {
        var desktop = new FakeDesktop();
        using var fx = new Fixture(desktop);

        var result = await fx.CallAsync("desktop_request_takeover", new JsonObject());

        Assert.True(IsError(result));
        Assert.Empty(desktop.EnsureCalls);
        Assert.Empty(fx.Bots.Bots.First(b => b.Id == fx.Bot.Id).Items);
    }

    [Fact]
    public void Tool_schemas_advertise_the_desktop_tools()
    {
        var names = BotScheduleMcpServer.BuildToolSchemas().Select(t => t!["name"]!.GetValue<string>()).ToList();

        Assert.Contains("desktop_ensure", names);
        Assert.Contains("desktop_request_takeover", names);
    }
}
