using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.Agents.Accounts;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>
/// C4 account selection: delegate_task resolves a known account through the catalog and account service before it
/// spawns, keeps the account on the launch options, and never exposes account directories or secrets.
/// </summary>
public sealed class CollabAccountSelectionTests
{
    private sealed class TestPaths(string root) : IAppPaths
    {
        public string DataDirectory { get; } = Path.Combine(root, "data");
        public string CacheDirectory { get; } = Path.Combine(root, "cache");
    }

    private sealed class RecordingBridge(string itemId, string agentId, string title, string cwd) : ICollabSessionBridge
    {
        public string ItemId => itemId;
        public string AgentId => agentId;
        public string DisplayTitle => title;
        public string WorkingDirectory => cwd;
        public bool IsBusy => false;
        public bool IsConnected => true;
        public string? CurrentStatusDetail => null;
        public string? LaunchedAccountDirectory { get; init; }
        public string? LaunchedAccountId { get; init; }
        public string? LaunchedBackendRef { get; init; }
        public CollabLaunchEvidence? LaunchedEvidence { get; init; }
        public List<string> Prompts { get; } = [];

        public Task<bool> DeliverCollabPromptAsync(string promptText, string? threadId = null, string? taskId = null, CancellationToken cancellationToken = default)
        {
            Prompts.Add(promptText);
            return Task.FromResult(true);
        }

        public string ReadRecentSummary(int maxTurns = 5) => "(fake summary)";
    }

    private sealed record Fixture(
        Project Project,
        ProjectItem Parent,
        InMemoryAccountStore Store,
        MemorySecretStore Secrets,
        AgentAccountService Accounts,
        string Root,
        string DefaultDir,
        string WorkDir,
        CollabCoordinator Coordinator) : IDisposable
    {
        public void Dispose()
        {
            Coordinator.Dispose();
            try
            {
                if (Directory.Exists(Root)) Directory.Delete(Root, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static JsonObject Body(JsonObject toolResult) =>
        JsonNode.Parse(toolResult["content"]![0]!["text"]!.GetValue<string>())!.AsObject();

    private static Fixture CreateFixture(string prefix, bool withAgy = false)
    {
        var root = Directory.CreateTempSubdirectory(prefix).FullName;
        var home = Path.Combine(root, "home");
        var defaultDir = Path.Combine(root, "default-claude");
        var workDir = Path.Combine(root, "work-claude");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(defaultDir);
        Directory.CreateDirectory(workDir);

        var now = DateTimeOffset.UtcNow;
        var doc = new AccountsDocument
        {
            Accounts =
            [
                new AgentAccountRecord
                {
                    Id = AgentAccountRecord.DefaultId,
                    AgentId = "claude",
                    Label = "Default",
                    Origin = AccountOrigin.Default,
                    Directory = defaultDir,
                    Identity = "default@example.test",
                    CreatedAt = DateTimeOffset.MinValue,
                },
                new AgentAccountRecord
                {
                    Id = "work",
                    AgentId = "claude",
                    Label = "Work",
                    Origin = AccountOrigin.Managed,
                    Directory = workDir,
                    Identity = "work@example.test",
                    CreatedAt = now,
                },
            ],
        };
        if (withAgy)
        {
            doc.Accounts.Add(new AgentAccountRecord
            {
                Id = "personal",
                AgentId = "agy",
                Label = "Personal",
                Origin = AccountOrigin.Managed,
                CreatedAt = now.AddMinutes(-1),
            });
            doc.Accounts.Add(new AgentAccountRecord
            {
                Id = "work",
                AgentId = "agy",
                Label = "Work",
                Origin = AccountOrigin.Managed,
                CreatedAt = now,
            });
            doc.ActiveGlobalAccounts["agy"] = "personal";
        }

        var store = new InMemoryAccountStore(doc);
        var secrets = new MemorySecretStore();
        var accounts = new AgentAccountService(store, new TestPaths(root), secrets, new ShellCommandBuilder(), home: home);
        // The default account's auth file lives under this home; keep the fixture's default directory under it.
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.Profiles["claude"] = new AgentProfile
        {
            Env = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["HOME"] = root,
                ["USERPROFILE"] = root,
            },
        });

        var projects = AppHost.Get<IProjectService>();
        var project = projects.AddProject(root);
        var parent = new ProjectItem { Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "Lead", Surface = AgentSurface.Gui };
        projects.AddItem(project, parent);
        var coordinator = new CollabCoordinator(
            projects,
            AppHost.Get<IAgentCatalog>(),
            AppHost.Get<IAgentScanner>(),
            AppHost.Get<ISettingsStore>(),
            new CollabMcpServer(),
            accounts: accounts);

        return new Fixture(project, parent, store, secrets, accounts, root, defaultDir, workDir, coordinator);
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegate_task_selects_a_known_env_account_and_the_launch_resolves_it()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-");
        var projects = AppHost.Get<IProjectService>();

        var response = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Run the review.", ["surface"] = "gui", ["account"] = "work" },
            ct));
        Assert.Null(response["isError"]);
        Assert.Equal("work", response["account_id"]!.GetValue<string>());
        Assert.Equal("Work", response["account_label"]!.GetValue<string>());

        var child = projects.FindItem(response["session_id"]!.GetValue<string>())!;
        Assert.Equal("work", child.Launch?.AccountId);

        var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
        var resolved = fixture.Accounts.Resolve(
            definition,
            AppHost.Get<ISettingsStore>().Current.Agents.ProfileOf("claude"),
            fixture.Project,
            child.Launch);
        Assert.Equal("work", resolved.Account?.Id);
        Assert.Equal(fixture.WorkDir, resolved.Environment?["CLAUDE_CONFIG_DIR"]);

        // The response names the account; it never carries the directory or any credential material.
        var json = response.ToJsonString();
        Assert.DoesNotContain(fixture.WorkDir, json, StringComparison.Ordinal);
        Assert.DoesNotContain("credential", json, StringComparison.OrdinalIgnoreCase);

        // The terminal surface receives the same launch option; ItemLaunchService resolves it the same way.
        var terminal = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Run the terminal review.", ["surface"] = "terminal", ["account"] = "work" },
            ct));
        var terminalChild = projects.FindItem(terminal["session_id"]!.GetValue<string>())!;
        Assert.Equal(AgentSurface.Terminal, terminalChild.Surface);
        Assert.Equal("work", terminalChild.Launch?.AccountId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Unknown_and_inapplicable_accounts_are_rejected_before_spawning()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-reject-");
        var projects = AppHost.Get<IProjectService>();

        var unknown = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Unknown account.", ["account"] = "missing" },
            ct);
        Assert.True(unknown["isError"]?.GetValue<bool>());
        Assert.Contains("missing", unknown["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
        Assert.Empty(fixture.Coordinator.GetThreadsForItem(fixture.Parent.Id));
        Assert.DoesNotContain(projects.FindProjectOf(fixture.Parent.Id)!.Items, i => i.ParentItemId == fixture.Parent.Id);

        // gemini declares no account capability, so an account selection is inapplicable even if the id exists.
        var inapplicable = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "gemini", ["goal"] = "Unsupported account.", ["account"] = "work" },
            ct);
        Assert.True(inapplicable["isError"]?.GetValue<bool>());
        Assert.Contains("does not support account", inapplicable["content"]![0]!["text"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Global_keyring_selection_is_refused_when_it_would_change_the_machine_wide_account()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-agy-", withAgy: true);

        // The live keychain slot is shared by every agy session. Delegating must not change it behind other tabs.
        var refused = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "agy", ["goal"] = "Check the UI.", ["surface"] = "gui", ["account"] = "work" },
            ct);
        Assert.True(refused["isError"]?.GetValue<bool>());
        Assert.Contains("machine-wide", refused["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("personal", fixture.Accounts.GetActiveGlobalAccountId("agy"));
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));

        // The account already active on this machine is the only one a delegation may name.
        var accepted = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "agy", ["goal"] = "Check the terminal.", ["surface"] = "gui", ["account"] = "personal" },
            ct));
        Assert.Null(accepted["isError"]);
        Assert.Equal("personal", accepted["account_id"]!.GetValue<string>());
        Assert.Equal("personal", fixture.Accounts.GetActiveGlobalAccountId("agy"));
        var child = AppHost.Get<IProjectService>().FindItem(accepted["session_id"]!.GetValue<string>())!;
        Assert.Equal("personal", child.Launch?.AccountId);
    }

    [AvaloniaFact, FreshApp]
    public async Task Existing_session_identity_rejects_a_different_account_and_accepts_its_own()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-existing-");
        var projects = AppHost.Get<IProjectService>();
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Worker",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { AccountId = "work" },
        };
        projects.AddItem(fixture.Project, worker, activate: false);
        fixture.Coordinator.RegisterGuiSession(new RecordingBridge(worker.Id, "claude", worker.Title, fixture.Project.Path) { LaunchedAccountDirectory = fixture.WorkDir });

        var own = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Keep the same identity.", ["account"] = "work" },
            ct));
        Assert.Null(own["isError"]);
        Assert.True(own["reused_existing_session"]!.GetValue<bool>());
        Assert.Equal("work", own["account_id"]!.GetValue<string>());

        var different = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Try to switch.", ["account"] = "default" },
            ct);
        Assert.True(different["isError"]?.GetValue<bool>());
        Assert.Contains("already", different["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Single(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("provider:offline", true)]
    [InlineData("tunnel:fixture", true)]
    [InlineData("account:personal", false)]
    public async Task Running_global_keyring_session_verifies_its_actual_backend(string backendRef, bool refused)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-agy-warm-", withAgy: true);
        var projects = AppHost.Get<IProjectService>();
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "agy",
            Title = "Keyring worker",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { AccountId = "personal" },
        };
        projects.AddItem(fixture.Project, worker, activate: false);
        fixture.Coordinator.RegisterGuiSession(new RecordingBridge(worker.Id, "agy", worker.Title, fixture.Project.Path)
        {
            LaunchedAccountId = "personal",
            LaunchedBackendRef = backendRef,
        });

        var response = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Use the running keyring session.", ["account"] = "personal" },
            ct);

        Assert.Equal(refused, response["isError"]?.GetValue<bool>() == true);
        if (refused)
        {
            Assert.Contains("non-account backend", response["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
            Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
            return;
        }
        Assert.True((bool?)Body(response)["reused_existing_session"]);
        Assert.Equal("personal", (string?)Body(response)["account_id"]);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Warm_default_evidence_requires_the_account_home(bool matching)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-default-warm-");
        var projects = AppHost.Get<IProjectService>();
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Default worker",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { AccountId = "default" },
        };
        projects.AddItem(fixture.Project, worker, activate: false);
        var home = matching ? fixture.Root : Path.Combine(fixture.Root, "other-home");
        fixture.Coordinator.RegisterGuiSession(new RecordingBridge(worker.Id, "claude", worker.Title, fixture.Project.Path)
        {
            LaunchedAccountId = "default",
            LaunchedBackendRef = "account:default",
            LaunchedEvidence = new CollabLaunchEvidence(
                fixture.DefaultDir,
                fixture.Project.Path,
                "default",
                "account:default",
                home,
                false),
        });

        var response = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Use the running default session.", ["account"] = "default" },
            ct);

        if (!matching)
        {
            Assert.True(response["isError"]?.GetValue<bool>());
            var text = response["content"]![0]!["text"]!.GetValue<string>();
            Assert.Contains("home directory", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(home, text, StringComparison.Ordinal);
            Assert.DoesNotContain(fixture.DefaultDir, text, StringComparison.Ordinal);
            Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
            return;
        }
        Assert.Null(response["isError"]);
        Assert.True((bool?)Body(response)["reused_existing_session"]);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Profile_config_directory_conflict_is_refused_before_spawn(string surface)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-conflict-");
        var profile = new AgentProfile();
        profile.Env["CLAUDE_CONFIG_DIR"] = fixture.DefaultDir;
        AppHost.Get<ISettingsStore>().Current.Agents.Profiles["claude"] = profile;

        var response = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Use the work account.", ["surface"] = surface, ["account"] = "work" },
            ct);

        Assert.True(response["isError"]?.GetValue<bool>());
        Assert.Contains("configuration directory", response["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
        Assert.Empty(fixture.Coordinator.GetThreadsForItem(fixture.Parent.Id));
        Assert.DoesNotContain(fixture.Project.Items, i => i.ParentItemId == fixture.Parent.Id);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Stopped_global_keyring_tab_is_refused_before_waking(string surface)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-stopped-", withAgy: true);
        var projects = AppHost.Get<IProjectService>();
        var tab = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "agy",
            Title = "Stopped work session",
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions { AccountId = "work" },
        };
        projects.AddItem(fixture.Project, tab, activate: false);

        var response = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = tab.Id, ["goal"] = "Wake the old session.", ["surface"] = surface, ["account"] = "work" },
            ct);

        Assert.True(response["isError"]?.GetValue<bool>());
        Assert.Contains("machine-wide", response["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
        Assert.Empty(fixture.Coordinator.GetThreadsForItem(fixture.Parent.Id));
        Assert.Equal("personal", fixture.Accounts.GetActiveGlobalAccountId("agy"));
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("gui")]
    [InlineData("terminal")]
    public async Task Stopped_tab_saved_config_directory_must_match_the_selected_account(string surface)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-stopped-env-");
        var projects = AppHost.Get<IProjectService>();
        var tab = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Stopped with another directory",
            Surface = surface == "gui" ? AgentSurface.Gui : AgentSurface.Terminal,
            Launch = new AgentLaunchOptions
            {
                AccountId = "work",
                Env = new() { ["CLAUDE_CONFIG_DIR"] = fixture.DefaultDir },
            },
        };
        projects.AddItem(fixture.Project, tab, activate: false);

        // A stopped tab is launched again from its saved options, where the per-tab environment is applied after the
        // account and profile environments. Waking it would run the default directory while claiming the work account.
        var response = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = tab.Id, ["goal"] = "Wake the saved tab.", ["surface"] = surface, ["account"] = "work" },
            ct);

        Assert.True(response["isError"]?.GetValue<bool>());
        Assert.Contains("configuration directory", response["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
        Assert.Empty(fixture.Coordinator.GetThreadsForItem(fixture.Parent.Id));
        Assert.DoesNotContain(fixture.Project.Items, i => i.ParentItemId == fixture.Parent.Id);
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("object")]
    [InlineData("number")]
    [InlineData("null")]
    [InlineData("blank")]
    public async Task Malformed_account_selector_is_refused_before_dispatch(string variant)
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-malformed-");
        var args = new JsonObject { ["target"] = "claude", ["goal"] = "Refuse a malformed selector.", ["surface"] = "terminal" };
        args["account"] = variant switch
        {
            "object" => new JsonObject { ["id"] = "work" },
            "number" => 12,
            "null" => null,
            _ => "  ",
        };

        var response = await fixture.Coordinator.CallToolAsync(fixture.Parent.Id, "delegate_task", args, ct);

        Assert.True(response["isError"]?.GetValue<bool>());
        Assert.Contains("account", response["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
        Assert.Empty(fixture.Coordinator.GetThreadsForItem(fixture.Parent.Id));
        Assert.DoesNotContain(fixture.Project.Items, i => i.ParentItemId == fixture.Parent.Id);
    }

    [AvaloniaFact, FreshApp]
    public async Task Running_session_with_a_different_launched_directory_is_refused()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-warm-mismatch-");
        var projects = AppHost.Get<IProjectService>();
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Started with personal",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { AccountId = "work" },
        };
        projects.AddItem(fixture.Project, worker, activate: false);
        var bridge = new RecordingBridge(worker.Id, "claude", worker.Title, fixture.Project.Path)
        {
            LaunchedAccountDirectory = fixture.DefaultDir,
        };
        fixture.Coordinator.RegisterGuiSession(bridge);

        var response = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Use the saved work identity.", ["account"] = "work" },
            ct);

        Assert.True(response["isError"]?.GetValue<bool>());
        Assert.Contains("configuration directory", response["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
        Assert.Empty(bridge.Prompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Running_session_keeps_its_launch_evidence_when_the_profile_changes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-warm-match-");
        var projects = AppHost.Get<IProjectService>();
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Started with work",
            Surface = AgentSurface.Gui,
            Launch = new AgentLaunchOptions { AccountId = "work" },
        };
        projects.AddItem(fixture.Project, worker, activate: false);
        var bridge = new RecordingBridge(worker.Id, "claude", worker.Title, fixture.Project.Path)
        {
            LaunchedAccountDirectory = fixture.WorkDir,
        };
        fixture.Coordinator.RegisterGuiSession(bridge);

        // The profile is edited after the process started; the running process keeps its work directory.
        var profile = new AgentProfile();
        profile.Env["CLAUDE_CONFIG_DIR"] = fixture.DefaultDir;
        AppHost.Get<ISettingsStore>().Current.Agents.Profiles["claude"] = profile;

        var response = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Keep the original identity.", ["account"] = "work" },
            ct);
        var body = Body(response);

        Assert.Null(response["isError"]);
        Assert.True(body["reused_existing_session"]!.GetValue<bool>());
        Assert.Equal("work", body["account_id"]!.GetValue<string>());
        Assert.Single(bridge.Prompts);
    }

    [AvaloniaFact, FreshApp]
    public async Task Existing_default_session_is_not_claimed_as_todays_preferred_account()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-preference-");
        var projects = AppHost.Get<IProjectService>();
        var worker = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = "claude",
            Title = "Started without an explicit account",
            Surface = AgentSurface.Gui,
            // A null AccountId is the launch default, but it does not record which account that was.
            Launch = new AgentLaunchOptions(),
        };
        projects.AddItem(fixture.Project, worker, activate: false);
        fixture.Coordinator.RegisterGuiSession(new RecordingBridge(worker.Id, "claude", worker.Title, fixture.Project.Path) { LaunchedAccountDirectory = fixture.WorkDir });

        // The user changes the profile preference after the session started; that must not rewrite its identity.
        AppHost.Get<ISettingsStore>().Update(s => s.Agents.ProfileOf("claude").DefaultAccountId = "work");

        var refused = await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = worker.Id, ["goal"] = "Claim the new preference.", ["account"] = "work" },
            ct);
        Assert.True(refused["isError"]?.GetValue<bool>());
        Assert.Contains("explicit", refused["content"]![0]!["text"]!.GetValue<string>(), StringComparison.OrdinalIgnoreCase);
        Assert.Empty(fixture.Coordinator.GetTasksForItem(fixture.Parent.Id));
    }

    [AvaloniaFact, FreshApp]
    public async Task Account_is_part_of_delegation_dedup_identity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-dedup-");
        var projects = AppHost.Get<IProjectService>();
        var goal = "Review the same change.";
        JsonObject Args(string? account)
        {
            var args = new JsonObject { ["target"] = "claude", ["goal"] = goal, ["surface"] = "gui" };
            if (account is not null) args["account"] = account;
            return args;
        }

        var first = Body(await fixture.Coordinator.CallToolAsync(fixture.Parent.Id, "delegate_task", Args("work"), ct));
        Assert.False(first["deduplicated"]?.GetValue<bool>() ?? false);

        // Repeating the exact explicit-account delegation reuses one task and one child.
        var repeated = Body(await fixture.Coordinator.CallToolAsync(fixture.Parent.Id, "delegate_task", Args("work"), ct));
        Assert.True(repeated["deduplicated"]!.GetValue<bool>());
        Assert.Equal(first["task_id"]!.GetValue<string>(), repeated["task_id"]!.GetValue<string>());
        Assert.Equal("work", repeated["account_id"]!.GetValue<string>());

        // A different account is a different delegation, not the work child.
        var otherResult = await fixture.Coordinator.CallToolAsync(fixture.Parent.Id, "delegate_task", Args("default"), ct);
        Assert.True(otherResult["isError"] is null, (string)otherResult["content"]![0]!["text"]!);
        var other = Body(otherResult);
        Assert.False(other["deduplicated"]?.GetValue<bool>() ?? false);
        Assert.NotEqual(first["task_id"]!.GetValue<string>(), other["task_id"]!.GetValue<string>());

        // Omitting the option after an explicit one must not reuse the explicit child either.
        var defaulted = Body(await fixture.Coordinator.CallToolAsync(fixture.Parent.Id, "delegate_task", Args(null), ct));
        Assert.False(defaulted["deduplicated"]?.GetValue<bool>() ?? false);
        Assert.NotEqual(first["session_id"]!.GetValue<string>(), defaulted["session_id"]!.GetValue<string>());

        // The omitted variant has its own stable identity.
        var defaultedAgain = Body(await fixture.Coordinator.CallToolAsync(fixture.Parent.Id, "delegate_task", Args(null), ct));
        Assert.True(defaultedAgain["deduplicated"]!.GetValue<bool>());
        Assert.Equal(defaulted["task_id"]!.GetValue<string>(), defaultedAgain["task_id"]!.GetValue<string>());

        Assert.Equal(3, fixture.Coordinator.GetTasksForItem(fixture.Parent.Id).Count);
        Assert.Equal(3, fixture.Coordinator.GetSpawnedChildren(fixture.Parent.Id).Count);
    }

    [AvaloniaFact, FreshApp]
    public async Task Delegation_without_an_account_keeps_the_default_selection()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = CreateFixture("octopus-c4-account-default-");
        var response = Body(await fixture.Coordinator.CallToolAsync(
            fixture.Parent.Id,
            "delegate_task",
            new JsonObject { ["target"] = "claude", ["goal"] = "Use the default.", ["surface"] = "gui" },
            ct));
        Assert.Null(response["isError"]);
        Assert.Null(response["account_id"]);
        var child = AppHost.Get<IProjectService>().FindItem(response["session_id"]!.GetValue<string>())!;
        Assert.Null(child.Launch?.AccountId);

        var definition = AppHost.Get<IAgentCatalog>().Find("claude")!;
        var resolved = fixture.Accounts.Resolve(
            definition,
            AppHost.Get<ISettingsStore>().Current.Agents.ProfileOf("claude"),
            fixture.Project,
            child.Launch);
        Assert.Equal(AgentAccountRecord.DefaultId, resolved.Account?.Id);
    }
}
