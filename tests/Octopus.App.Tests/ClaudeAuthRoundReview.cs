using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Octopus.Agents.Accounts;
using Octopus.Agents.Providers;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ClaudeAuthRoundReview(ITestOutputHelper output)
{
    private sealed class Run : IDisposable
    {
        private readonly Action<IServiceCollection>? _original = AppHost.ConfigureOverrides;
        public FakeRemoteHosts Remotes { get; } = new();
        public IProjectService Projects => AppHost.Get<IProjectService>();
        public CollabCoordinator Coordinator => AppHost.Get<CollabCoordinator>();
        public AgentProfile Profile => AppHost.Get<ISettingsStore>().Current.Agents.Profiles["claude"];
        public Project Project { get; }
        public ProjectItem Parent { get; }
        public string Root { get; }
        public string Work => Path.Combine(Root, "acct-work");
        public string Personal => Path.Combine(Root, "acct-personal");

        public Run()
        {
            AppHost.ConfigureOverrides = services =>
            {
                _original?.Invoke(services);
                services.Replace(ServiceDescriptor.Singleton<ISecretStore>(new ObservedSecrets()));
                services.Replace(ServiceDescriptor.Singleton<ICollabRemoteHosts>(Remotes));
                services.Replace(ServiceDescriptor.Singleton<IProviderStore>(new InMemoryProviderStore()));
            };
            TestApp.Fresh();
            Assert.IsType<InMemoryAccountStore>(AppHost.Get<IAccountStore>());
            Assert.IsType<ObservedSecrets>(AppHost.Get<ISecretStore>());
            Assert.IsType<AgentAccountService>(AppHost.Get<IAgentAccountService>());
            Assert.IsType<AgentBackendResolver>(AppHost.Get<IAgentBackendResolver>());
            Assert.IsType<ItemLaunchService>(AppHost.Get<IItemLaunchService>());
            Root = Directory.CreateDirectory(AppHost.Get<IAppPaths>().CacheDirectory).FullName;
            Directory.CreateDirectory(Work);
            Directory.CreateDirectory(Personal);
            var inertAgy = Path.Combine(Root, "agy");
            File.WriteAllText(inertAgy, "");
            AppHost.Get<IAccountStore>().Update(doc =>
            {
                foreach (var (id, directory) in new[] { ("default", Root), ("work", Work), ("personal", Personal) })
                {
                    doc.Accounts.Add(new()
                    {
                        AgentId = "claude",
                        Id = id,
                        Label = id,
                        Directory = directory,
                        Identity = id + "@example.invalid",
                        Origin = id == "default" ? AccountOrigin.Default : AccountOrigin.External
                    });
                }
                foreach (var id in new[] { "personal", "work" })
                {
                    doc.Accounts.Add(new() { AgentId = "agy", Id = id, Label = id, Identity = id + "@example.invalid" });
                }
                doc.ActiveGlobalAccounts["agy"] = "personal";
            });
            AppHost.Get<IProviderStore>().Update(doc => doc.Providers.Add(new() { Id = "offline", Name = "Offline", BaseUrl = "http://127.0.0.1:1/unused", Protocol = ProviderProtocol.Anthropic }));
            AppHost.Get<ISettingsStore>().Update(s =>
            {
                s.Agents.Profiles["claude"] = new AgentProfile { DefaultAccountId = "personal" };
                s.Agents.Profiles["agy"] = new AgentProfile { Command = inertAgy };
                s.Agents.UseSystemProxy = false;
                s.Agents.Collab.DefaultIsolation = CollabIsolationMode.Shared;
            });
            Project = Projects.AddProject(Directory.CreateDirectory(Path.Combine(Root, "project")).FullName);
            Parent = new() { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Owner", Surface = AgentSurface.Gui };
            Projects.AddItem(Project, Parent, activate: false);
        }

        public async Task<JsonObject> Call(JsonObject args)
        {
            var rpc = new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = 1,
                ["method"] = "tools/call",
                ["params"] = new JsonObject { ["name"] = "delegate_task", ["arguments"] = args.DeepClone() },
            };
            var reply = await Coordinator.Server.HandleRpcPayloadAsync(Parent.Id, rpc.ToJsonString(), TestContext.Current.CancellationToken);
            return JsonNode.Parse(reply!)!["result"]!.AsObject();
        }

        public int Children => Project.Items.Count(i => i.ParentItemId == Parent.Id);

        public void Dispose()
        {
            TestApp.Dispose();
            AppHost.ConfigureOverrides = _original;
        }
    }

    private static JsonObject Args(string surface = "terminal", string? account = null, string target = "claude", string goal = "Review this sample")
    {
        var args = new JsonObject { ["target"] = target, ["goal"] = goal, ["surface"] = surface, ["isolation"] = "shared" };
        if (account is not null) args["account"] = account;
        return args;
    }

    private static bool Error(JsonObject result) => (bool?)result["isError"] == true;
    private static JsonObject Body(JsonObject result) => JsonNode.Parse((string)result["content"]![0]!["text"]!)!.AsObject();

    private static IReadOnlyDictionary<string, string> LaunchEnvironment(string surface)
    {
        if (surface == "gui")
        {
            var recorder = AppHost.Get<FakeAcpSessionFactory>();
            Assert.True(Frames.Until(() => recorder.Created.Count > 0, milliseconds: 5000), "ACP launch was not recorded");
            return recorder.Created.Last().Plan.Environment;
        }
        var factory = AppHost.Get<FakeTerminalConnectionFactory>();
        Assert.True(Frames.Until(() => factory.Started.Count > 0, milliseconds: 5000), "PTY launch was not recorded");
        return factory.Started.Last().Environment;
    }


    private sealed class ObservedSecrets : ISecretStore
    {
        private readonly MemorySecretStore _store = new();
        public int Calls { get; private set; }
        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string name, CancellationToken ct = default)
        { Calls++; return _store.GetAsync(service, name, ct); }
        public Task SetAsync(string service, string name, string value, CancellationToken ct = default)
        { Calls++; return _store.SetAsync(service, name, value, ct); }
        public Task DeleteAsync(string service, string name, CancellationToken ct = default)
        { Calls++; return _store.DeleteAsync(service, name, ct); }
    }

    private static void SetCatalogOverride(string value)
    {
        var asm = typeof(Octopus.Agents.AgentCatalog).Assembly;
        var resource = asm.GetManifestResourceNames().Single(x => x.EndsWith(".Catalog.claude.json", StringComparison.OrdinalIgnoreCase));
        using var data = asm.GetManifestResourceStream(resource)!;
        var json = JsonNode.Parse(data, documentOptions: new System.Text.Json.JsonDocumentOptions { CommentHandling = System.Text.Json.JsonCommentHandling.Skip, AllowTrailingCommas = true })!;
        json["acp"]!["env"] = new JsonObject { ["CLAUDE_CONFIG_DIR"] = value };
        var folder = Directory.CreateDirectory(Path.Combine(AppHost.Get<IAppPaths>().DataDirectory, "agents"));
        File.WriteAllText(Path.Combine(folder.FullName, "review-claude.json"), json.ToJsonString());
        var cat = AppHost.Get<Octopus.Agents.IAgentCatalog>();
        cat.Reload();
        Assert.Equal(value, cat.Find("claude")!.Acp!.Env["CLAUDE_CONFIG_DIR"]);
    }

    private static async Task<string> RunCommand(string file, string dir, IEnumerable<string> argv, IReadOnlyDictionary<string, string>? env = null)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(file) { WorkingDirectory = dir, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in argv) psi.ArgumentList.Add(a);
        if (env != null) { psi.Environment.Clear(); foreach (var pair in env) psi.Environment[pair.Key] = pair.Value; }
        using var proc = System.Diagnostics.Process.Start(psi)!;
        var stdout = proc.StandardOutput.ReadToEndAsync();
        var stderr = proc.StandardError.ReadToEndAsync();
        await proc.WaitForExitAsync(TestContext.Current.CancellationToken);
        var err = await stderr;
        Assert.True(proc.ExitCode == 0, $"inert process exit={proc.ExitCode} error={err}");
        return (await stdout).Trim();
    }

    public static IEnumerable<object[]> AuthCases()
    {
        foreach (var surface in new[] { "gui", "terminal" })
        {
            foreach (var scenario in new[] { "sole-absent", "multi-absent", "sole-matching", "multi-matching", "sole-other-home", "multi-other-home" })
                yield return new object[] { surface, scenario };
        }
    }
    [AvaloniaTheory, FreshApp, MemberData(nameof(AuthCases))]
    public async Task Default_authentication_file_tracks_receipt(string surface, string scenario)
    {
        if (!File.Exists("/bin/zsh"))
        {
            return;
        }
        var fixture = Directory.CreateTempSubdirectory("pr90-auth-").FullName;
        var origDir = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        var origZ = Environment.GetEnvironmentVariable("ZDOTDIR");
        try
        {
            string Mk(string parent, string name) => Directory.CreateDirectory(Path.Combine(parent, name)).FullName;
            var a = Mk(fixture, "chosen home"); var b = Mk(fixture, "other home"); var cfg = Mk(a, ".claude"); var other = Mk(b, ".claude"); var z = Mk(fixture, "zsh");
            File.WriteAllText(Path.Combine(a, ".claude.json"), "home-A"); File.WriteAllText(Path.Combine(b, ".claude.json"), "home-B");
            File.WriteAllText(Path.Combine(cfg, ".claude.json"), "redirect-A"); File.WriteAllText(Path.Combine(other, ".claude.json"), "redirect-B");
            File.WriteAllText(Path.Combine(z, ".zshrc"), "export CLAUDE_CONFIG_DIR='" + other + "'\nprint -r -- read > '" + Path.Combine(fixture, "startup-read") + "'\n");
            Environment.SetEnvironmentVariable("ZDOTDIR", z); Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
            using var run = new Run();
            var accounts = AppHost.Get<IAccountStore>(); accounts.Update(doc =>
            {
                doc.Accounts.Single(x => x.AgentId == "claude" && x.IsDefaultOrigin).Directory = cfg;
                if (scenario.StartsWith("sole")) doc.Accounts.RemoveAll(x => x.AgentId == "claude" && !x.IsDefaultOrigin);
            });
            var def = AppHost.Get<Octopus.Agents.IAgentCatalog>().Find("claude")!; def.Accounts!.DefaultDir = cfg;
            run.Profile.DefaultAccountId = "default";
            run.Profile.Env["HOME"] = scenario.EndsWith("other-home") ? b : a;
            run.Profile.Env["ZDOTDIR"] = z;
            if (scenario.EndsWith("matching")) run.Profile.Env["CLAUDE_CONFIG_DIR"] = cfg;
            AppHost.Get<ISettingsStore>().Update(s => s.Terminal.Shell = "/bin/zsh");
            var receiver = Path.Combine(run.Root, "review-auth");
            File.WriteAllText(receiver, "#!/bin/sh\nif test \"${CLAUDE_CONFIG_DIR+x}\" = x; then kind=set; f=\"$CLAUDE_CONFIG_DIR/.claude.json\"; else kind=unset; f=\"$HOME/.claude.json\"; fi\ncase \"$f\" in '" + fixture + "'/\u002a) printf '%s|' \"$kind\"; /bin/cat \"$f\" ;; *) printf 'outside fixture' ;; esac\n".Replace("\\$", "$"));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(receiver, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            run.Profile.Command = receiver;
            var goal = "auth-" + Guid.NewGuid().ToString("N"); var args = Args(surface, "default", goal: goal);
            var acp = AppHost.Get<FakeAcpSessionFactory>(); var pty = AppHost.Get<FakeTerminalConnectionFactory>();
            acp.ConfigureNext = s => s.PromptHandler = async (_, _, _, ct) => { await Task.Delay(Timeout.Infinite, ct); return new Octopus.Acp.Protocol.AcpPromptResult { StopReason = "cancelled" }; };
            var result = await run.Call(args);
            if (Error(result)) { output.WriteLine($"surface={surface} scenario={scenario} refused_before_launch={result}"); Assert.True(scenario.EndsWith("other-home") || scenario.EndsWith("matching")); return; }
            var receipt = Body(result); string marker;
            if (surface == "gui")
            {
                Assert.True(Frames.Until(() => acp.Created.Any(s => s.SentPrompts.Any(p => p.Text.Contains(goal)))));
                var plan = acp.Created.Single(s => s.SentPrompts.Any(p => p.Text.Contains(goal))).Plan;
                marker = await RunCommand("/bin/sh", plan.WorkingDirectory, [receiver], plan.Environment);
            }
            else
            {
                Assert.True(Frames.Until(() => pty.Started.Count > 0)); var spec = pty.Started.Single();
                marker = await RunCommand(spec.FileName, spec.WorkingDirectory!, spec.Arguments, spec.Environment);
                Assert.True(File.Exists(Path.Combine(fixture, "startup-read")), "zsh startup did not execute");
            }
            var before = (acp.Created.Count, pty.Started.Count, acp.Created.Sum(s => s.SentPrompts.Count), pty.Connections.Sum(c => c.Written.Count));
            var second = await run.Call(args);
            output.WriteLine($"surface={surface} scenario={scenario} first={receipt["account_id"]} child={marker} retry={(Error(second) ? "refused" : Body(second)["account_id"]?.ToString())} unchanged={before == (acp.Created.Count, pty.Started.Count, acp.Created.Sum(s => s.SentPrompts.Count), pty.Connections.Sum(c => c.Written.Count))}");
            Assert.Equal("default", (string?)receipt["account_id"]);
            Assert.Equal("unset|home-A", marker); Assert.False(Error(second), second.ToJsonString());
            Assert.True((bool?)Body(second)["deduplicated"]);
            Assert.Equal(before, (acp.Created.Count, pty.Started.Count, acp.Created.Sum(s => s.SentPrompts.Count), pty.Connections.Sum(c => c.Written.Count)));
        }
        finally { Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", origDir); Environment.SetEnvironmentVariable("ZDOTDIR", origZ); Directory.Delete(fixture, true); }
    }
    private sealed class FakeRemoteHosts : ICollabRemoteHosts
    {
        public Dictionary<string, FakeRemoteHost> Hosts { get; } = new(StringComparer.Ordinal);
        public List<string> Syncs { get; } = [];

        public FakeRemoteHost Add(string hostId, string name) => Hosts[hostId] = new FakeRemoteHost(name);

        public int Connects { get; private set; }
        public Task<ICollabRemoteHost> ConnectAsync(string hostId, CancellationToken ct)
        {
            Connects++; return
            Hosts.TryGetValue(hostId, out var host)
                ? Task.FromResult<ICollabRemoteHost>(host)
                : Task.FromException<ICollabRemoteHost>(new IOException("offline"));
        }

        public string HostName(string hostId) => Hosts.TryGetValue(hostId, out var host) ? host.Name : hostId;

        public void RequestSync(string hostId) => Syncs.Add(hostId);
    }

    private sealed class FakeRemoteHost(string name) : ICollabRemoteHost
    {
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Dictionary<string, long> _sequences = new(StringComparer.Ordinal);
        private int _items;

        public string Name => name;
        public bool SupportsAcpGui { get; set; } = true;
        public bool SupportsScopedCancel { get; set; } = true;
        public Task Completion => _closed.Task;
        public event Action<Octopus.Remote.Protocol.AcpUpdateMessage>? AcpUpdated;
        public List<Octopus.Remote.Protocol.CreateItemMessage> Created { get; } = [];
        public List<string> Attached { get; } = [];
        public List<(string ItemId, string Text)> Prompts { get; } = [];
        public System.Collections.Concurrent.ConcurrentQueue<string> Cancels { get; } = new();
        public System.Collections.Concurrent.ConcurrentQueue<Octopus.Remote.Protocol.AcpRespondMessage> Responses { get; } = new();
        public Dictionary<string, Octopus.Remote.Protocol.AcpSnapshotMessage> Snapshots { get; } = new(StringComparer.Ordinal);

        public Task<Octopus.Remote.Protocol.ItemMessage> CreateItemAsync(Octopus.Remote.Protocol.CreateItemMessage request, CancellationToken ct)
        {
            Created.Add(request);
            var id = $"remote-item-{++_items}";
            return Task.FromResult(new Octopus.Remote.Protocol.ItemMessage { Id = id, ProjectId = request.ProjectId, Kind = request.Kind, AgentId = request.AgentId, Title = request.AgentId ?? "" });
        }

        public Task<Octopus.Remote.Protocol.AcpSnapshotMessage> AttachConversationAsync(string itemId, CancellationToken ct)
        {
            Attached.Add(itemId);
            var snapshot = Snapshots.TryGetValue(itemId, out var configured)
                ? configured
                : new Octopus.Remote.Protocol.AcpSnapshotMessage { ItemId = itemId, State = Octopus.Remote.Protocol.AcpStates.Connecting };
            _sequences[itemId] = snapshot.Sequence;
            return Task.FromResult(snapshot);
        }

        public Task DetachConversationAsync(string itemId, CancellationToken ct) => Task.CompletedTask;

        public Task SendPromptAsync(string itemId, string text, CancellationToken ct)
        {
            Prompts.Add((itemId, text));
            return Task.CompletedTask;
        }

        public Task CancelTurnAsync(string itemId, CancellationToken ct)
        {
            Cancels.Enqueue(itemId);
            return Task.CompletedTask;
        }

        public Task CancelTurnAsync(string itemId, string? collabThreadId, string? collabTaskId, string? collabDeliveryId, CancellationToken ct) =>
            CancelTurnAsync(itemId, ct);

        public Task RespondAsync(Octopus.Remote.Protocol.AcpRespondMessage answer, CancellationToken ct)
        {
            Responses.Enqueue(answer);
            return Task.CompletedTask;
        }

        /// <summary>Sends the next update of <paramref name="itemId"/> (its sequence is filled in).</summary>
        public void Push(string itemId, string? state, params Octopus.Remote.Protocol.AcpEntryMessage[] upserts)
        {
            var seq = _sequences[itemId] = _sequences.GetValueOrDefault(itemId) + 1;
            AcpUpdated?.Invoke(new Octopus.Remote.Protocol.AcpUpdateMessage { ItemId = itemId, Sequence = seq, State = state, Upserts = [.. upserts] });
        }


    }
}
