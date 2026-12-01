using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Octopus.Plugins.Runtime;
using Xunit;

namespace Octopus.Plugins.Jaunt.Tests;

/// <summary>
/// Exercises the shipped built-in <c>octopus.agent-dashboard</c> plugin on a real Jaunt engine against a fake
/// multi-session host bridge (#103).
/// </summary>
public sealed class AgentDashboardPluginTests
{
    private const string Id = "octopus.agent-dashboard";

    private static string PackageSource([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(here)!, "..", "..", "src", "Octopus.App", "BuiltinPlugins", Id));

    private static void CopyDirectory(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (var sub in Directory.GetDirectories(sourceDir))
        {
            CopyDirectory(sub, Path.Combine(destDir, Path.GetFileName(sub)));
        }
    }

    private sealed class FakeDashboardHostModule : IPluginApiModule
    {
        private readonly ConcurrentDictionary<string, PluginHost> _stateListeners = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, PluginHost> _toolListeners = new(StringComparer.Ordinal);

        public List<JsonObject> Sessions { get; } = [];
        public JsonObject? LastStatusBarUpdate { get; private set; }
        public JsonObject? LastPanelBadge { get; private set; }
        public List<string> ActivatedItems { get; } = [];
        public List<string> OpenedViews { get; } = [];
        public List<string> CancelledSessions { get; } = [];
        public List<(string ItemId, string Prompt)> SentPrompts { get; } = [];
        public string? NextPromptReply { get; set; }

        public void Register(PluginApiRouter router)
        {
            router.Sync("projects.current", _ => "null");
            router.Sync("sessions.active", _ => Sessions.FirstOrDefault(s => s["isActive"]?.GetValue<bool>() == true)?.ToJsonString() ?? "null");
            router.Request("sessions.list", (_, _) =>
            {
                var arr = new JsonArray();
                foreach (var s in Sessions) arr.Add(s.DeepClone());
                return Task.FromResult(PluginReply.Of(arr));
            });
            router.Request("sessions.cancel", (call, _) =>
            {
                var itemId = call.RequiredString("itemId");
                CancelledSessions.Add(itemId);
                return Task.FromResult(PluginReply.Of(true));
            });
            router.Request("sessions.sendPrompt", (call, _) =>
            {
                var itemId = call.RequiredString("itemId");
                var prompt = call.RequiredString("prompt");
                SentPrompts.Add((itemId, prompt));
                return Task.FromResult(PluginReply.Of(true));
            });
            router.Request("projects.activateItem", (call, _) =>
            {
                ActivatedItems.Add(call.RequiredString("itemId"));
                return Task.FromResult(PluginReply.Of(true));
            });
            router.Request("workspace.openView", (call, _) =>
            {
                OpenedViews.Add(call.RequiredString("viewId"));
                return Task.FromResult(PluginReply.Empty);
            });
            router.Request("ui.prompt", (_, _) => Task.FromResult(NextPromptReply is null ? PluginReply.Empty : PluginReply.Of(NextPromptReply)));
            router.Notify("statusBar.create", _ => { });
            router.Notify("statusBar.remove", _ => { });
            router.Notify("statusBar.update", call =>
            {
                if (call["state"] is JsonObject st) LastStatusBarUpdate = (JsonObject)st.DeepClone();
            });
            router.Notify("panels.badge", call =>
            {
                LastPanelBadge = new JsonObject
                {
                    ["panelId"] = call.String("panelId"),
                    ["text"] = call.String("text"),
                    ["color"] = call.String("color"),
                };
            });
            router.Notify("providers.register", _ => { });
            router.Notify("providers.unregister", _ => { });
            router.Notify("commands.register", _ => { });
            router.Notify("commands.unregister", _ => { });
        }

        public void Subscribed(PluginHost plugin, PluginSubscription subscription)
        {
            if (subscription.Event == "sessions.stateChanged") _stateListeners[subscription.Key] = plugin;
            else if (subscription.Event == "sessions.toolCalled") _toolListeners[subscription.Key] = plugin;
        }

        public void Unsubscribed(PluginHost plugin, PluginSubscription subscription)
        {
            _stateListeners.TryRemove(subscription.Key, out _);
            _toolListeners.TryRemove(subscription.Key, out _);
        }

        public void EmitStateChanged(string itemId, string state)
        {
            foreach (var (key, host) in _stateListeners)
            {
                host.EmitTo(key, new JsonObject { ["itemId"] = itemId, ["state"] = state });
            }
        }
    }

    private static async Task<(Harness Harness, PluginHost Host, FakeDashboardHostModule Fake)> StartDashboardAsync(
        Action<FakeDashboardHostModule>? seed = null)
    {
        var harness = new Harness
        {
            Options = new PluginManagerOptions
            {
                RestartDelays = [TimeSpan.FromMilliseconds(50)],
                MaxCrashes = 3,
                Budgets = TurnBudgets.Default,
            },
        };
        CopyDirectory(PackageSource(), Path.Combine(harness.BuiltinRoot, Id));
        var fake = new FakeDashboardHostModule();
        seed?.Invoke(fake);
        harness.ExtraModules.Add(fake);
        var manager = await harness.StartAsync();
        await Harness.WaitUntil(() => manager.Find(Id)?.State is PluginHostState.Running or PluginHostState.Failed);
        var host = manager.Find(Id)!;
        Assert.True(host.State == PluginHostState.Running, host.LastError + "\n" + string.Join("\n", host.Log.Select(l => l.Text)));
        return (harness, host, fake);
    }

    private static JsonObject Session(
        string itemId,
        string agentName,
        string title,
        string state,
        string projectId,
        string projectName,
        string phase = "executing",
        string? activeTool = null,
        JsonObject? pendingApproval = null,
        long totalTokens = 0,
        double? costUsd = null,
        int runningSubagents = 0,
        int runningShells = 0) => new()
        {
            ["itemId"] = itemId,
            ["agentId"] = agentName.ToLowerInvariant(),
            ["agentName"] = agentName,
            ["title"] = title,
            ["state"] = state,
            ["phase"] = phase,
            ["phaseLabel"] = phase,
            ["projectId"] = projectId,
            ["projectName"] = projectName,
            ["branch"] = "main",
            ["activeTool"] = activeTool,
            ["pendingApproval"] = pendingApproval,
            ["totalTokens"] = totalTokens,
            ["estimatedCostUsd"] = costUsd,
            ["durationMs"] = 12_000,
            ["turnCount"] = 2,
            ["toolCalls"] = 5,
            ["failedToolCalls"] = state == "error" ? 1 : 0,
            ["subagentCount"] = runningSubagents,
            ["runningSubagentCount"] = runningSubagents,
            ["backgroundShellCount"] = runningShells,
            ["runningBackgroundShellCount"] = runningShells,
            ["isTurnActive"] = state is "working" or "waiting",
            ["isActive"] = false,
        };

    private static string TreeText(JsonNode? node)
    {
        if (node is null) return "";
        var parts = new List<string>();
        Walk(node, parts);
        return string.Join("\n", parts);

        static void Walk(JsonNode n, List<string> outList)
        {
            if (n is JsonObject obj)
            {
                if (obj["p"] is JsonObject props)
                {
                    foreach (var key in new[] { "value", "text", "label", "title", "message", "detail", "placeholder" })
                    {
                        if (props[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrEmpty(s))
                        {
                            outList.Add(s);
                        }
                    }
                }
                if (obj["c"] is JsonArray arr)
                {
                    foreach (var child in arr) if (child is not null) Walk(child, outList);
                }
            }
        }
    }

    private static List<JsonObject> FindNodes(JsonNode? node, string type)
    {
        var matches = new List<JsonObject>();
        Walk(node, type, matches);
        return matches;

        static void Walk(JsonNode? n, string t, List<JsonObject> acc)
        {
            if (n is JsonObject obj)
            {
                if (obj["t"]?.GetValue<string>() == t) acc.Add(obj);
                if (obj["c"] is JsonArray arr)
                {
                    foreach (var child in arr) Walk(child, t, acc);
                }
            }
        }
    }

    [Fact]
    public async Task StatusBar_PanelBadge_And_LiveStateEvent_SummarizeMultiAgentSessions()
    {
        var (harness, host, fake) = await StartDashboardAsync(f =>
        {
            f.Sessions.Add(Session("s1", "Claude", "Refactor auth", "working", "p1", "Octopus", activeTool: "Edit Auth.cs", totalTokens: 12_300, costUsd: 0.42, runningSubagents: 2));
            f.Sessions.Add(Session("s2", "Codex", "Run migrations", "waiting", "p2", "Server", phase: "plangate", pendingApproval: new JsonObject { ["title"] = "Approve Bash", ["detail"] = "npm test" }));
        });
        await using var __ = harness;

        await Harness.WaitUntil(() => fake.LastStatusBarUpdate?["visible"]?.GetValue<bool>() == true);
        Assert.Equal("warning", fake.LastStatusBarUpdate!["level"]?.GetValue<string>());
        var statusText = fake.LastStatusBarUpdate["text"]?.GetValue<string>() ?? "";
        Assert.Contains("1", statusText);
        Assert.Equal("1", fake.LastPanelBadge?["text"]?.GetValue<string>());
        Assert.Equal("warning", fake.LastPanelBadge?["color"]?.GetValue<string>());

        // Transition s2 from waiting -> ready, then emit stateChanged; badge clears & bar shifts to accent (1 running).
        fake.Sessions[1]["state"] = "ready";
        fake.Sessions[1]["pendingApproval"] = null;
        fake.Sessions[1]["isTurnActive"] = false;
        fake.EmitStateChanged("s2", "ready");

        await Harness.WaitUntil(() => fake.LastStatusBarUpdate?["level"]?.GetValue<string>() == "accent");
        Assert.Equal("1", fake.LastPanelBadge?["text"]?.GetValue<string>());
        Assert.Equal("accent", fake.LastPanelBadge?["color"]?.GetValue<string>());
    }

    [Fact]
    public async Task DashboardView_RendersSessions_Filters_Jumps_And_Controls()
    {
        var (harness, host, fake) = await StartDashboardAsync(f =>
        {
            f.Sessions.Add(Session("s1", "Claude", "Fix parser", "working", "p1", "Octopus", activeTool: "Run tests", totalTokens: 15_000, costUsd: 0.55));
            f.Sessions.Add(Session("s2", "Codex", "Deploy check", "waiting", "p2", "Relay", phase: "plangate", pendingApproval: new JsonObject { ["title"] = "Approve SSH", ["detail"] = "ssh host" }));
            f.Sessions.Add(Session("s3", "Gemini", "Docs pass", "ready", "p1", "Octopus", phase: "completed"));
        });
        await using var __ = harness;

        var ct = TestContext.Current.CancellationToken;
        var openJson = await host.InvokeAsync(
            "view.open",
            ["view", "octopus.agent-dashboard.board", new JsonObject { ["instanceId"] = "v1", ["visible"] = true }],
            TimeSpan.FromSeconds(5),
            ct);
        var openTree = JsonNode.Parse(openJson)!["tree"]!;

        // Refresh runs asynchronously; wait until view.update emits the populated board.
        await Harness.WaitUntil(() =>
        {
            var latest = harness.Captured.Notifications.LastOrDefault(n => n.Method == "view.update" && n.Args?["instanceId"]?.GetValue<string>() == "v1");
            return latest.Args?["tree"] is not null && TreeText(latest.Args["tree"]).Contains("Fix parser");
        });

        var latestTree = harness.Captured.Notifications.Last(n => n.Method == "view.update" && n.Args?["instanceId"]?.GetValue<string>() == "v1").Args!["tree"]!;
        var allText = TreeText(latestTree);
        Assert.Contains("Fix parser", allText);
        Assert.Contains("Deploy check", allText);
        Assert.Contains("Approve SSH", allText);
        Assert.Contains("Run tests", allText);

        // Click the first "Go Approve" button (s2 comes first by attention priority).
        var buttons = FindNodes(latestTree, "Button");
        var approveBtn = buttons.First(b => (b["p"]?["label"]?.GetValue<string>() ?? "") is "Go Approve" or "前往审批");
        var approveHandler = approveBtn["p"]!["onClick"]!["$h"]!.GetValue<string>();
        await host.InvokeAsync("view.event", ["v1", approveHandler, new JsonArray()], TimeSpan.FromSeconds(5), ct);
        Assert.Contains("s2", fake.ActivatedItems);

        // Click Stop on an active session.
        var stopBtn = buttons.First(b => (b["p"]?["label"]?.GetValue<string>() ?? "") is "Stop" or "停止");
        var stopHandler = stopBtn["p"]!["onClick"]!["$h"]!.GetValue<string>();
        await host.InvokeAsync("view.event", ["v1", stopHandler, new JsonArray()], TimeSpan.FromSeconds(5), ct);
        Assert.NotEmpty(fake.CancelledSessions);

        // Filter to Waiting only: "Fix parser" disappears while "Deploy check" remains.
        var segmented = FindNodes(latestTree, "Segmented").First();
        var filterHandler = segmented["p"]!["onChange"]!["$h"]!.GetValue<string>();
        await host.InvokeAsync("view.event", ["v1", filterHandler, new JsonArray("waiting")], TimeSpan.FromSeconds(5), ct);

        await Harness.WaitUntil(() =>
        {
            var latest = harness.Captured.Notifications.LastOrDefault(n => n.Method == "view.update" && n.Args?["instanceId"]?.GetValue<string>() == "v1");
            var txt = TreeText(latest.Args?["tree"]);
            return txt.Contains("Deploy check") && !txt.Contains("Fix parser");
        });
    }
}
