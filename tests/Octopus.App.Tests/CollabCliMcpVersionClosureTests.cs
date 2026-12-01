using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Headless.XUnit;
using Octopus.Agents;
using Octopus.Agents.Signals;
using Octopus.App.Collab;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.Core.Agents;
using Octopus.Core.Projects;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal.MiniPty;
using Xunit;

namespace Octopus.App.Tests;

/// <summary>Review closure: version evidence follows the selected executable, stale leased plugins are removed, and a malformed detect block plans safely.</summary>
public sealed class CollabCliMcpVersionClosureTests
{
    private const string Prompt = "Closure prompt";

    private static string WriteInert(string directory, string name)
    {
        var path = Path.Combine(Directory.CreateDirectory(directory).FullName, name);
        File.WriteAllText(path, "#!/bin/sh\nexit 1\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }

    private static void WriteDefinition(
        IAgentCatalog catalog,
        IAppPaths paths,
        string id,
        string? capabilityJson,
        string detectJson)
    {
        var agents = Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "agents")).FullName;
        // Written as text so that "detect": null reaches the loader as null instead of an omitted property.
        var capability = capabilityJson is null ? "" : $",\"cliMcp\":{capabilityJson}";
        var text = $"{{\"id\":\"{id}\",\"name\":\"Closure {id}\","
            + "\"capabilities\":{\"prompt\":{\"mode\":\"positional\"}},"
            + $"\"detect\":{detectJson}{capability}}}";
        File.WriteAllText(Path.Combine(agents, id + ".json"), text);
        catalog.Reload();
        Assert.True(catalog.Find(id)?.IsCustom);
    }

    private static string Detect(params string[] names) =>
        new JsonObject { ["executables"] = new JsonArray(names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()) }.ToJsonString();

    private static ProjectItem NewItem(IProjectService projects, Project project, string agentId)
    {
        var item = new ProjectItem
        {
            Kind = ProjectItemKind.Agent,
            AgentId = agentId,
            Title = agentId,
            Surface = AgentSurface.Terminal,
            Launch = new AgentLaunchOptions { Prompt = Prompt },
        };
        projects.AddItem(project, item, activate: false);
        return item;
    }

    private static void UseProfile(ISettingsStore settings, string agentId, string? command) =>
        settings.Current.Agents.Profiles[agentId] = new AgentProfile { Command = command };

    private static void UseInstallation(IAgentScanner scanner, string agentId, string path, string? version)
    {
        scanner.Current.Installations.RemoveAll(i => i.AgentId == agentId);
        scanner.Current.Installations.Add(new AgentInstallation { AgentId = agentId, Path = path, Version = version });
    }

    [AvaloniaFact, FreshApp]
    public void Version_evidence_follows_the_selected_executable()
    {
        if (OperatingSystem.IsWindows()) return; // posix shell-script harness: inert sh forwarders are not executable on windows
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-version-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());
            Assert.True(settings.Current.Agents.Collab.Enabled && settings.Current.Agents.Collab.EnableTerminalBridge);

            var selected = WriteInert(root, "closure-newer");
            var other = WriteInert(root, "closure-older");
            var project = projects.AddProject(root);
            const string id = "pr85-version-evidence";
            WriteDefinition(catalog, paths, id,
                """{"mode":"claudeConfig","minVersion":"2.0.0"}""",
                Detect(Path.GetFileName(selected), Path.GetFileName(other)));

            // The scanner found 2.5.0 at the newer file; the profile selects the older 1.5.0 file.
            UseInstallation(scanner, id, selected, "2.5.0");
            UseProfile(settings, id, other);
            var mismatchedItem = NewItem(projects, project, id);
            using (var mismatched = launcher.PlanLaunch(project, mismatchedItem, allowResume: false, leaseId: "closure-mismatch"))
            {
                Assert.Null(mismatched.Lease);
                Assert.False(string.Join(" ", mismatched.Spec.Arguments).Contains("--mcp-config", StringComparison.Ordinal));
                Assert.False(mismatched.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }
            Assert.Equal(0, server.GetActiveLeaseCount(mismatchedItem.Id));

            // The same selection with the version the scanner actually recorded.
            UseProfile(settings, id, selected);
            var selectedItem = NewItem(projects, project, id);
            using (var matched = launcher.PlanLaunch(project, selectedItem, allowResume: false, leaseId: "closure-match"))
            {
                Assert.NotNull(matched.Lease);
                Assert.Contains("--mcp-config", string.Join(" ", matched.Spec.Arguments), StringComparison.Ordinal);
                Assert.True(matched.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }
            Assert.Equal(0, server.GetActiveLeaseCount(selectedItem.Id));

            foreach (var (version, attaches) in new (string?, bool)[] { ("1.9.9", false), ("2.0.0", true), ("2.1.0", true), (null, false) })
            {
                UseInstallation(scanner, id, selected, version);
                var item = NewItem(projects, project, id);
                using var launch = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "closure-" + (version ?? "missing"));
                Assert.Equal(attaches, launch.Lease is not null);
                Assert.Equal(attaches, launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
                Assert.Equal(attaches, server.GetActiveLeaseCount(item.Id) == 1);
            }

            // A route without a floor keeps working when no version can be attributed to the selected file.
            const string unboundedId = "pr85-version-unbounded";
            WriteDefinition(catalog, paths, unboundedId,
                """{"mode":"claudeConfig"}""",
                Detect(Path.GetFileName(selected), Path.GetFileName(other)));
            UseInstallation(scanner, unboundedId, selected, "2.5.0");
            UseProfile(settings, unboundedId, other);
            var unboundedItem = NewItem(projects, project, unboundedId);
            using (var unbounded = launcher.PlanLaunch(project, unboundedItem, allowResume: false, leaseId: "closure-unbounded"))
            {
                Assert.NotNull(unbounded.Lease);
                Assert.Contains("--mcp-config", string.Join(" ", unbounded.Spec.Arguments), StringComparison.Ordinal);
                Assert.True(unbounded.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Version_binding_uses_the_childs_path_and_working_directory()
    {
        if (OperatingSystem.IsWindows()) return; // posix shell-script harness: inert sh forwarders are not executable on windows
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-paths-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            const string id = "pr85-version-paths";
            WriteDefinition(catalog, paths, id,
                """{"mode":"claudeConfig","minVersion":"2.0.0"}""",
                Detect("closure-bare", "closure-relative"));

            var knownDirectory = Path.Combine(root, "known");
            var shimDirectory = Path.Combine(root, "shim");
            var known = WriteInert(knownDirectory, "closure-bare");
            _ = WriteInert(shimDirectory, "closure-bare");
            var project = projects.AddProject(root);

            UseInstallation(scanner, id, known, "2.5.0");
            UseProfile(settings, id, known);
            var explicitAbsolute = NewItem(projects, project, id);
            using (var launch = launcher.PlanLaunch(project, explicitAbsolute, allowResume: false, leaseId: "paths-absolute"))
            {
                Assert.NotNull(launch.Lease);
                Assert.True(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
            }

            // On POSIX, a bare version-gated command uses conditional post-startup attestation inside the single
            // login shell; when the shell is not POSIX (or on Windows), it falls back conservatively to detached.
            if (!OperatingSystem.IsWindows())
            {
                settings.Current.Terminal.Shell = "/bin/bash";
                UseProfile(settings, id, "closure-bare");
                var bare = NewItem(projects, project, id);
                using (var launch = launcher.PlanLaunch(project, bare, allowResume: false, leaseId: "paths-bare-cond"))
                {
                    Assert.NotNull(launch.Lease);
                    var cmd = launch.Spec.Arguments[^1];
                    Assert.Contains("-ef", cmd, StringComparison.Ordinal);
                    Assert.Contains("unset _oct_p OCTOPUS_COLLAB_URL OCTOPUS_COLLAB_TOKEN OCTOPUS_ITEM_ID;", cmd, StringComparison.Ordinal);
                    Assert.DoesNotContain(launch.Spec.Environment[CollabMcpServer.TokenEnvVariable], cmd, StringComparison.Ordinal);
                }
            }

            var scannerDirectory = Path.Combine(root, "scanner-cwd");
            var childDirectory = Path.Combine(root, "child-cwd");
            var relativeKnown = WriteInert(scannerDirectory, "closure-relative");
            _ = WriteInert(childDirectory, "closure-relative");
            UseInstallation(scanner, id, relativeKnown, "2.5.0");
            UseProfile(settings, id, "./closure-relative");
            var relativeProject = projects.AddProject(childDirectory);
            var relativeItem = NewItem(projects, relativeProject, id);
            using (var launch = launcher.PlanLaunch(relativeProject, relativeItem, allowResume: false, leaseId: "paths-relative"))
            {
                Assert.Null(launch.Lease);
            }

            var matchingProject = projects.AddProject(scannerDirectory);
            var matchingItem = NewItem(projects, matchingProject, id);
            using (var launch = launcher.PlanLaunch(matchingProject, matchingItem, allowResume: false, leaseId: "paths-relative-match"))
            {
                Assert.NotNull(launch.Lease);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("stable-default")]
    [InlineData("stable-gated")]
    [InlineData("disabled")]
    [InlineData("different-env")]
    [InlineData("different-tty")]
    [InlineData("alias-target")]
    [InlineData("function-target")]
    [InlineData("absolute-gated")]
    [InlineData("relative-gated")]
    [InlineData("no-floor")]
    public async Task Gated_launch_runs_shell_startup_once_preserves_selected_binary_and_conditionally_attaches(string scenario)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        const string canary = "OCTOPUS_PR85_HOST_ONLY";
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-pty-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        var previousCanary = Environment.GetEnvironmentVariable(canary);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            if (scenario == "different-env")
            {
                Environment.SetEnvironmentVariable(canary, "host-only");
            }
            settings.Current.Terminal.Shell = "/bin/bash";
            if (scenario == "disabled")
            {
                settings.Current.Agents.Collab.EnableTerminalBridge = false;
            }
            Assert.True(server.Start());

            const string id = "pr85-pty-carrier";
            var capJson = scenario == "no-floor"
                ? """{"mode":"claudeConfig"}"""
                : """{"mode":"claudeConfig","minVersion":"2.0.0"}""";
            WriteDefinition(catalog, paths, id, capJson, Detect(id));

            string WriteCarrier(string folder)
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
                var file = Path.Combine(dir, id);
                File.WriteAllText(file, "#!/bin/sh\n"
                    + "printf '%s\\0' \"$@\" > \"$PR85_OUT/argv.bin\"\n"
                    + "printf '%s\\n' \"$0\" > \"$PR85_OUT/child.log\"\n"
                    + "if [ -n \"$OCTOPUS_COLLAB_TOKEN\" ] && [ -n \"$OCTOPUS_COLLAB_URL\" ]; then echo attached; else echo detached; fi >> \"$PR85_OUT/child.log\"\n");
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return file;
            }

            var current = WriteCarrier("current");
            var previous = WriteCarrier("previous");
            var currentDir = Path.GetDirectoryName(current)!;
            var previousDir = Path.GetDirectoryName(previous)!;
            var cwd = Directory.CreateDirectory(Path.Combine(root, "working directory")).FullName;
            var home = Directory.CreateDirectory(Path.Combine(root, "login home")).FullName;
            var startupLog = Path.Combine(cwd, "startup.log");

            var startup = "tty=no; [ -t 1 ] && tty=yes\n"
                + "printf '%s|%s\\n' \"${OCTOPUS_PR85_HOST_ONLY-absent}\" \"$tty\" >> \"$PR85_OUT/startup.log\"\n"
                + "export PATH=\"$PR85_CURRENT:/usr/bin:/bin\"\n";
            if (scenario == "different-env")
            {
                startup += "if [ -z \"${OCTOPUS_PR85_HOST_ONLY-}\" ]; then export PATH=\"$PR85_PREVIOUS:$PATH\"; fi\n";
            }
            else if (scenario == "different-tty")
            {
                startup += "if [ \"$tty\" = yes ]; then export PATH=\"$PR85_PREVIOUS:$PATH\"; fi\n";
            }
            else if (scenario == "alias-target")
            {
                startup += $"alias {id}=\"FOO=1 '{previous}'\"\n";
            }
            else if (scenario == "function-target")
            {
                startup += $"{id}() {{ printf 'fn\\n' > \"$PR85_OUT/fn.log\"; '{current}' \"$@\"; }}\n";
            }
            else if (scenario is "absolute-gated" or "relative-gated" or "no-floor")
            {
                startup += "export PATH=\"$PR85_PREVIOUS:$PATH\"\n";
            }
            File.WriteAllText(Path.Combine(home, ".bash_profile"), startup);

            UseInstallation(scanner, id, current, "2.5.0");
            settings.Current.Agents.Profiles[id] = new AgentProfile
            {
                Command = scenario switch
                {
                    "stable-default" => null,
                    "absolute-gated" => current,
                    "relative-gated" => "../current/" + id,
                    _ => id,
                },
                Env = new Dictionary<string, string>
                {
                    ["HOME"] = home,
                    ["PATH"] = currentDir + ":/usr/bin:/bin",
                    ["PR85_OUT"] = cwd,
                    ["PR85_CURRENT"] = currentDir,
                    ["PR85_PREVIOUS"] = previousDir,
                },
            };

            var project = projects.AddProject(cwd);
            var item = NewItem(projects, project, id);
            var childShouldAttach = scenario is "stable-default" or "stable-gated" or "absolute-gated" or "relative-gated" or "no-floor";
            var expectedExe = scenario is "different-env" or "different-tty" or "alias-target" or "no-floor" ? previous : current;
            string? token;
            using (var plan = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "pty-" + scenario))
            {
                // PlanLaunch must never execute the user's login startup script.
                Assert.False(File.Exists(startupLog));
                token = plan.Spec.Environment.TryGetValue(CollabMcpServer.TokenEnvVariable, out var t) ? t : null;
                if (scenario == "disabled")
                {
                    Assert.Null(plan.Lease);
                    Assert.Null(token);
                    Assert.Equal(0, server.GetActiveLeaseCount(item.Id));
                }
                else
                {
                    Assert.NotNull(plan.Lease);
                    Assert.NotNull(token);
                    Assert.True(server.TryAuthenticateBearer("Bearer " + token, out var owner));
                    Assert.Equal(item.Id, owner);
                    Assert.DoesNotContain(plan.Spec.Arguments, arg => arg.Contains(token, StringComparison.Ordinal));
                }

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await using var pty = new MiniPtyConnectionFactory().Start(plan.Spec, columns: 80, rows: 24);
                await foreach (var _ in pty.ReadOutputAsync(timeout.Token)) { }
                Assert.Equal(0, (await pty.Exited.WaitAsync(timeout.Token)).ExitCode);
            }

            Assert.Equal(0, server.GetActiveLeaseCount(item.Id));
            if (token is not null)
            {
                Assert.False(server.TryAuthenticateBearer("Bearer " + token, out _));
            }
            var startupLines = File.ReadAllLines(startupLog);
            Assert.Single(startupLines);
            var childLines = File.ReadAllLines(Path.Combine(cwd, "child.log"));
            var actualExe = Path.GetFullPath(childLines[0], cwd);
            Assert.Equal(expectedExe, actualExe);
            Assert.Equal(childShouldAttach ? "attached" : "detached", childLines[1]);
            var argv = File.ReadAllText(Path.Combine(cwd, "argv.bin")).Split('\0')[..^1];
            Assert.Equal(Prompt, argv.Last());
            Assert.Equal(childShouldAttach, argv.Contains("--mcp-config"));
            if (token is not null)
            {
                Assert.DoesNotContain(argv, arg => arg.Contains(token, StringComparison.Ordinal));
            }
            if (scenario == "function-target")
            {
                Assert.True(File.Exists(Path.Combine(cwd, "fn.log")));
            }

            var cache = Path.Combine(paths.CacheDirectory, "collab-mcp");
            Assert.False(Directory.Exists(cache) && Directory.EnumerateFileSystemEntries(cache).Any());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            Environment.SetEnvironmentVariable(canary, previousCanary);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Conditional_default_account_launch_preserves_environment_and_public_evidence()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        const string userVariable = "OCT85_USER_VALUE";
        const string syntheticUserValue = "synthetic-user-profile-value-for-pty-test";
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var accountStore = AppHost.Get<IAccountStore>();
        var root = Directory.CreateTempSubdirectory("octopus-conditional-account-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = WriteInert(root, "inert-forwarder");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            settings.Current.Terminal.Shell = "/bin/bash";
            Assert.True(server.Start());

            const string stubName = "conditional-account-carrier";
            var claudeJson = JsonNode.Parse(JsonSerializer.Serialize(catalog.Find("claude")!, AgentJsonContext.Default.AgentDefinition))!.AsObject();
            claudeJson["detect"] = new JsonObject { ["executables"] = new JsonArray(stubName) };
            claudeJson["cliMcp"]!["minVersion"] = "2.4.0";
            var agentsDir = Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "agents")).FullName;
            File.WriteAllText(Path.Combine(agentsDir, "claude.json"), claudeJson.ToJsonString());
            catalog.Reload();

            var currentDir = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
            var current = Path.Combine(currentDir, stubName);
            var cwd = Directory.CreateDirectory(Path.Combine(root, "working directory")).FullName;
            var accountHome = Directory.CreateDirectory(Path.Combine(root, "account home")).FullName;
            var accountDirectory = Directory.CreateDirectory(Path.Combine(accountHome, ".claude")).FullName;
            var strayHome = Directory.CreateDirectory(Path.Combine(root, "stray home")).FullName;
            var strayConfig = Directory.CreateDirectory(Path.Combine(root, "stray config")).FullName;
            var startupLog = Path.Combine(cwd, "startup.log");
            var childLog = Path.Combine(cwd, "child.log");
            var argvLog = Path.Combine(cwd, "argv.bin");

            File.WriteAllText(current, "#!/bin/sh\n"
                + "printf '%s\\n' \"$0\" > \"$OCT85_OUT/child.log\"\n"
                + "printf 'home=%s\\n' \"$HOME\" >> \"$OCT85_OUT/child.log\"\n"
                + "if [ -z \"${CLAUDE_CONFIG_DIR+x}\" ]; then echo config=absent; else echo config=present; fi >> \"$OCT85_OUT/child.log\"\n"
                + "if [ -n \"$OCTOPUS_COLLAB_TOKEN\" ] && [ -n \"$OCTOPUS_COLLAB_URL\" ]; then echo collab=attached; else echo collab=detached; fi >> \"$OCT85_OUT/child.log\"\n"
                + "if [ \"$OCT85_USER_VALUE\" = 'synthetic-user-profile-value-for-pty-test' ]; then echo user=match; else echo user=mismatch; fi >> \"$OCT85_OUT/child.log\"\n"
                + "if env | grep -q '^OCTOPUS_PROTECTED_ENV_'; then echo protected=present; else echo protected=absent; fi >> \"$OCT85_OUT/child.log\"\n"
                + "printf '%s\\0' \"$@\" > \"$OCT85_OUT/argv.bin\"\n");
            File.SetUnixFileMode(current, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.WriteAllText(Path.Combine(accountHome, ".bash_profile"),
                "echo started >> \"$OCT85_OUT/startup.log\"\n"
                + "export HOME=\"$OCT85_STRAY_HOME\"\n"
                + "export CLAUDE_CONFIG_DIR=\"$OCT85_STRAY_CONFIG\"\n"
                + "export OCT85_USER_VALUE=startup-overridden\n"
                + "export PATH=\"$OCT85_CURRENT:/usr/bin:/bin\"\n");

            accountStore.Update(doc =>
            {
                doc.Accounts.RemoveAll(a => a.AgentId == "claude");
                doc.Accounts.Add(new()
                {
                    AgentId = "claude",
                    Id = AgentAccountRecord.DefaultId,
                    Label = "Default",
                    Directory = accountDirectory,
                    Origin = AccountOrigin.Default,
                });
            });
            UseInstallation(scanner, "claude", current, "2.5.0");
            settings.Current.Agents.Profiles["claude"] = new AgentProfile
            {
                Command = stubName,
                Env = new Dictionary<string, string>
                {
                    ["HOME"] = accountHome,
                    ["OCT85_OUT"] = cwd,
                    ["OCT85_CURRENT"] = currentDir,
                    ["OCT85_STRAY_HOME"] = strayHome,
                    ["OCT85_STRAY_CONFIG"] = strayConfig,
                    [userVariable] = syntheticUserValue,
                },
            };

            var project = projects.AddProject(cwd);
            var item = NewItem(projects, project, "claude");
            item.Launch!.AccountId = AgentAccountRecord.DefaultId;
            LaunchSpec? planned = null;
            var hadLease = false;
            var startupExistedAtPlan = false;
            string? token = null;
            int? exitCode = null;
            using (var plan = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "conditional-account"))
            {
                planned = plan.Spec;
                hadLease = plan.Lease is not null;
                startupExistedAtPlan = File.Exists(startupLog);
                token = plan.Spec.Environment.TryGetValue(CollabMcpServer.TokenEnvVariable, out var value) ? value : null;

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await using var pty = new MiniPtyConnectionFactory().Start(plan.Spec, columns: 80, rows: 24);
                await foreach (var _ in pty.ReadOutputAsync(timeout.Token)) { }
                exitCode = (await pty.Exited.WaitAsync(timeout.Token)).ExitCode;
            }

            var startupLines = File.Exists(startupLog) ? File.ReadAllLines(startupLog) : Array.Empty<string>();
            var childLines = File.Exists(childLog) ? File.ReadAllLines(childLog) : Array.Empty<string>();
            var argv = File.Exists(argvLog) ? File.ReadAllText(argvLog).Split('\0')[..^1] : Array.Empty<string>();
            var actualExe = childLines.Length > 0 ? Path.GetFullPath(childLines[0], cwd) : null;
            var actualHome = childLines.Length > 1 && childLines[1].StartsWith("home=", StringComparison.Ordinal) ? childLines[1]["home=".Length..] : null;
            var commandLine = planned?.Arguments[^1] ?? "";
            var shellArgv = planned is null ? "" : string.Join('\0', planned.Arguments);

            Assert.Multiple(
                () => Assert.False(startupExistedAtPlan),
                () => Assert.True(hadLease),
                () => Assert.NotNull(token),
                () => Assert.Equal(AgentAccountRecord.DefaultId, planned?.AccountId),
                () => Assert.Equal(AgentBackendRefs.Account(AgentAccountRecord.DefaultId), planned?.BackendRef),
                () => Assert.Equal(accountDirectory, planned?.AccountDirectory),
                () => Assert.Equal(accountHome, planned is not null && planned.Environment.TryGetValue("HOME", out var homeValue) ? homeValue : null),
                () => Assert.False(planned?.Environment.ContainsKey("CLAUDE_CONFIG_DIR") ?? true),
                () => Assert.Contains("-ef", commandLine, StringComparison.Ordinal),
                () => Assert.Contains("CLAUDE_CONFIG_DIR", commandLine, StringComparison.Ordinal),
                () => Assert.Contains("export HOME=\"${OCTOPUS_PROTECTED_ENV_", commandLine, StringComparison.Ordinal),
                () => Assert.DoesNotContain(accountHome, shellArgv, StringComparison.Ordinal),
                () => Assert.DoesNotContain(syntheticUserValue, shellArgv, StringComparison.Ordinal),
                () => Assert.DoesNotContain(token ?? "no-token", commandLine, StringComparison.Ordinal),
                () => Assert.Equal(0, exitCode),
                () => Assert.Single(startupLines),
                () => Assert.Equal(current, actualExe),
                () => Assert.Equal(accountHome, actualHome),
                () => Assert.Equal("config=absent", childLines.ElementAtOrDefault(2)),
                () => Assert.Equal("collab=attached", childLines.ElementAtOrDefault(3)),
                () => Assert.Equal("user=match", childLines.ElementAtOrDefault(4)),
                () => Assert.Equal("protected=absent", childLines.ElementAtOrDefault(5)),
                () => Assert.Equal(Prompt, argv.LastOrDefault()),
                () => Assert.Contains("--mcp-config", argv),
                () => Assert.DoesNotContain(argv, arg => token is not null && arg.Contains(token, StringComparison.Ordinal)));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public async Task Detached_gated_claude_route_preserves_signal_item_id_while_withholding_collab_credentials()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        const string userVariable = "PR85_USER_VALUE";
        const string syntheticUserValue = "synthetic-detached-user-value";
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var signalHub = AppHost.Get<ISignalHub>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-signal-detach-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = WriteInert(root, "inert-forwarder");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            settings.Current.Terminal.Shell = "/bin/bash";
            Assert.True(server.Start());
            Assert.True(signalHub.Start());

            const string stubName = "pr85-signal-carrier";
            var claudeJson = JsonNode.Parse(JsonSerializer.Serialize(catalog.Find("claude")!, AgentJsonContext.Default.AgentDefinition))!.AsObject();
            claudeJson["detect"] = new JsonObject { ["executables"] = new JsonArray(stubName) };
            claudeJson["cliMcp"]!["minVersion"] = "2.4.0";
            var agentsDir = Directory.CreateDirectory(Path.Combine(paths.DataDirectory, "agents")).FullName;
            File.WriteAllText(Path.Combine(agentsDir, "claude.json"), claudeJson.ToJsonString());
            catalog.Reload();

            string WriteClaudeStub(string folder)
            {
                var dir = Directory.CreateDirectory(Path.Combine(root, folder)).FullName;
                var file = Path.Combine(dir, stubName);
                File.WriteAllText(file, "#!/bin/sh\n"
                    + "printf '%s\\0' \"$@\" > \"$PR85_OUT/argv.bin\"\n"
                    + "printf '%s\\n%s\\n%s\\n%s\\n%s\\n%s\\n' \"$0\" \"${OCTOPUS_COLLAB_TOKEN-absent}\" \"${OCTOPUS_COLLAB_URL-absent}\" \"${OCTOPUS_ITEM_ID-absent}\" \"${OCTOPUS_SIGNAL_ENDPOINT-absent}\" \"${OCTOPUS_SIGNAL_TOKEN-absent}\" > \"$PR85_OUT/child.log\"\n"
                    + "if [ \"$PR85_USER_VALUE\" = 'synthetic-detached-user-value' ]; then echo user=match; else echo user=mismatch; fi >> \"$PR85_OUT/child.log\"\n"
                    + "if env | grep -q '^OCTOPUS_PROTECTED_ENV_'; then echo protected=present; else echo protected=absent; fi >> \"$PR85_OUT/child.log\"\n");
                File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                return file;
            }

            var current = WriteClaudeStub("current");
            var previous = WriteClaudeStub("previous");
            var currentDir = Path.GetDirectoryName(current)!;
            var previousDir = Path.GetDirectoryName(previous)!;
            var cwd = Directory.CreateDirectory(Path.Combine(root, "working directory")).FullName;
            var home = Directory.CreateDirectory(Path.Combine(root, "login home")).FullName;
            var startupLog = Path.Combine(cwd, "startup.log");

            File.WriteAllText(Path.Combine(home, ".bash_profile"),
                "echo started >> \"$PR85_OUT/startup.log\"\n"
                + "export PATH=\"$PR85_PREVIOUS:$PATH\"\n");

            UseInstallation(scanner, "claude", current, "2.5.0");
            settings.Current.Agents.Profiles["claude"] = new AgentProfile
            {
                Command = stubName,
                Env = new Dictionary<string, string>
                {
                    ["HOME"] = home,
                    ["CLAUDE_CONFIG_DIR"] = home,
                    ["PATH"] = currentDir + ":/usr/bin:/bin",
                    ["PR85_OUT"] = cwd,
                    ["PR85_PREVIOUS"] = previousDir,
                    [userVariable] = syntheticUserValue,
                },
            };

            var project = projects.AddProject(cwd);
            var item = NewItem(projects, project, "claude");
            using (var plan = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "signal-detach"))
            {
                Assert.False(File.Exists(startupLog));
                var cmd = plan.Spec.Arguments[^1];
                Assert.Contains("unset _oct_p OCTOPUS_COLLAB_URL OCTOPUS_COLLAB_TOKEN;", cmd, StringComparison.Ordinal);
                Assert.DoesNotContain("OCTOPUS_ITEM_ID;", cmd, StringComparison.Ordinal);
                Assert.DoesNotContain(syntheticUserValue, string.Join('\0', plan.Spec.Arguments), StringComparison.Ordinal);

                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await using var pty = new MiniPtyConnectionFactory().Start(plan.Spec, columns: 80, rows: 24);
                await foreach (var _ in pty.ReadOutputAsync(timeout.Token)) { }
                Assert.Equal(0, (await pty.Exited.WaitAsync(timeout.Token)).ExitCode);
            }

            Assert.Single(File.ReadAllLines(startupLog));
            var child = File.ReadAllLines(Path.Combine(cwd, "child.log"));
            Assert.Equal(previous, child[0]);
            Assert.Equal("absent", child[1]); // OCTOPUS_COLLAB_TOKEN
            Assert.Equal("absent", child[2]); // OCTOPUS_COLLAB_URL
            Assert.Equal(item.Id, child[3]);  // OCTOPUS_ITEM_ID preserved for Signal
            Assert.NotEqual("absent", child[4]); // OCTOPUS_SIGNAL_ENDPOINT
            Assert.NotEqual("absent", child[5]); // OCTOPUS_SIGNAL_TOKEN
            Assert.Equal("user=match", child[6]);
            Assert.Equal("protected=absent", child[7]);

            var argv = File.ReadAllText(Path.Combine(cwd, "argv.bin")).Split('\0')[..^1];
            Assert.Contains("--settings", argv);
            Assert.Contains("--plugin-dir", argv);
            Assert.DoesNotContain("--mcp-config", argv);
            Assert.Equal(Prompt, argv.Last());
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("lease-disposal")]
    [InlineData("restart-cleanup")]
    [InlineData("unsearchable-dir")]
    [InlineData("unreadable-index")]
    public void Cleanup_retains_ownership_records_on_delete_and_read_permission_failures(string scenario)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var server = AppHost.Get<CollabMcpServer>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-perm-").FullName;
        var indexPath = Path.Combine(paths.CacheDirectory, "collab-mcp-owners.json");
        try
        {
            Assert.True(server.Start());
            var forwarder = WriteInert(root, "forwarder");
            var claude = catalog.Find("claude")!;
            var item = new ProjectItem { Id = "review-owner", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "review-owner" };
            using var writer = new CollabCliMcpInjector(server, paths, catalog);
            var plan = writer.PlanLease(claude, item, forwarder, "claude", leaseId: "slot17");
            Assert.NotNull(plan);
            var artifact = plan!.Arguments[1];
            var privateDir = Path.GetDirectoryName(artifact)!;
            var token = plan.Environment[CollabMcpServer.TokenEnvVariable];
            Assert.True(File.Exists(artifact));
            Assert.True(File.Exists(indexPath));

            using var restartedServer = new CollabMcpServer();
            Assert.True(restartedServer.Start());
            using var restarted = new CollabCliMcpInjector(restartedServer, paths, catalog);

            var origDirMode = File.GetUnixFileMode(privateDir);
            var origIndexMode = File.GetUnixFileMode(indexPath);
            try
            {
                if (scenario == "unreadable-index")
                {
                    File.SetUnixFileMode(indexPath, UnixFileMode.None);
                    // Attempting cleanup or a new plan while the index cannot be read must not wipe the index.
                    restarted.CleanupItem("pair-slot17");
                    restarted.CleanupItem(item.Id);
                    Assert.True(File.Exists(artifact));
                }
                else
                {
                    var blockedMode = scenario == "unsearchable-dir"
                        ? UnixFileMode.None
                        : UnixFileMode.UserRead | UnixFileMode.UserExecute;
                    if (scenario != "lease-disposal")
                    {
                        server.RevokeToken(item.Id);
                    }
                    File.SetUnixFileMode(privateDir, blockedMode);
                    if (scenario == "lease-disposal")
                    {
                        plan.Lease!.Dispose();
                    }
                    else
                    {
                        restarted.CleanupItem(item.Id);
                    }
                }
            }
            finally
            {
                File.SetUnixFileMode(privateDir, origDirMode);
                File.SetUnixFileMode(indexPath, origIndexMode);
            }

            if (scenario == "lease-disposal")
            {
                Assert.False(server.TryAuthenticateBearer("Bearer " + token, out _));
            }
            // Artifact stayed on disk and its ownership marker survived for retry.
            Assert.True(File.Exists(artifact));
            Assert.True(File.Exists(indexPath));
            Assert.Contains("review-owner-slot17.json", File.ReadAllText(indexPath), StringComparison.Ordinal);

            // Retry after permissions recover removes both the artifact and the now-empty ownership index.
            restarted.CleanupItem(item.Id);
            Assert.False(File.Exists(artifact));
            Assert.False(File.Exists(indexPath));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_retains_ambiguous_unregistered_deterministic_plugin()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var projects = AppHost.Get<IProjectService>();
        var projectRoot = Directory.CreateTempSubdirectory("octopus-pr85-unreg-det-").FullName;
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
        try
        {
            var project = projects.AddProject(projectRoot);
            AddItemWithId(projects, project, "pair-slot17");
            Assert.Null(projects.FindItem("pair"));

            var ambiguous = WriteLegacyPlugin(root, "pair-slot17-plugin");
            injector.CleanupItem("pair-slot17");

            Assert.True(File.Exists(Path.Combine(ambiguous, "mcp.json")));
            Assert.True(File.Exists(Path.Combine(ambiguous, ".cursor-plugin", "plugin.json")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(projectRoot, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_uses_explicit_ownership_records_across_injector_restarts()
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-owners-").FullName;
        try
        {
            Assert.True(server.Start());
            var forwarder = WriteInert(root, "forwarder");
            var claude = catalog.Find("claude")!;
            var project = projects.AddProject(root);

            // 1. A hyphenated item's own config written by this build is recorded explicitly and cleaned after restart.
            var hyphenItem = AddItemWithId(projects, project, "pair-slot17");
            var firstInjector = new CollabCliMcpInjector(server, paths, catalog, projects);
            var ownPlan = firstInjector.Plan(claude, hyphenItem, forwarder, "claude");
            Assert.NotNull(ownPlan);
            var ownConfig = ownPlan!.Arguments[1];
            Assert.True(File.Exists(ownConfig));

            var restartedInjector = new CollabCliMcpInjector(server, paths, catalog, projects);
            restartedInjector.CleanupItem("pair-slot17");
            Assert.False(File.Exists(ownConfig));
            Assert.False(File.Exists(Path.Combine(paths.CacheDirectory, "collab-mcp-owners.json")));

            // 2. A leased config written for "pair" (lease "slot17") survives cleanup of "pair-slot17" even when
            //    "pair" is missing from the registry, and is cleaned when "pair" itself is cleaned.
            var pairItem = new ProjectItem { Id = "pair", Kind = ProjectItemKind.Agent, AgentId = "claude", Title = "pair" };
            var secondInjector = new CollabCliMcpInjector(server, paths, catalog, projects);
            var leasedPlan = secondInjector.PlanLease(claude, pairItem, forwarder, "claude", leaseId: "slot17");
            Assert.NotNull(leasedPlan);
            var leasedConfig = leasedPlan!.Arguments[1];
            Assert.Equal("pair-slot17.json", Path.GetFileName(leasedConfig));
            Assert.True(File.Exists(leasedConfig));
            // Simulate a restart where no lease is live and "pair" is absent from the project registry.
            server.RevokeToken("pair");
            Assert.Null(projects.FindItem("pair"));

            var afterRestart = new CollabCliMcpInjector(server, paths, catalog, projects);
            afterRestart.CleanupItem("pair-slot17");
            Assert.True(File.Exists(leasedConfig));

            afterRestart.CleanupItem("pair");
            Assert.False(File.Exists(leasedConfig));
            Assert.False(File.Exists(Path.Combine(paths.CacheDirectory, "collab-mcp-owners.json")));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_ignores_symlinked_ownership_file()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-owners-link-").FullName;
        var ownersPath = Path.Combine(paths.CacheDirectory, "collab-mcp-owners.json");
        try
        {
            Assert.True(server.Start());
            var target = Path.Combine(root, "outside.json");
            File.WriteAllText(target, """{"owners":{"pair-slot17-plugin":"pair-slot17"}}""");
            Directory.CreateDirectory(paths.CacheDirectory);
            File.CreateSymbolicLink(ownersPath, target);

            var project = projects.AddProject(root);
            AddItemWithId(projects, project, "pair-slot17");
            var cacheRoot = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
            var ambiguous = WriteLegacyPlugin(cacheRoot, "pair-slot17-plugin");

            var injector = new CollabCliMcpInjector(server, paths, catalog, projects);
            injector.CleanupItem("pair-slot17");

            Assert.True(File.Exists(Path.Combine(ambiguous, "mcp.json")));
            Assert.NotNull(new FileInfo(ownersPath).LinkTarget);
            Assert.Contains("pair-slot17-plugin", File.ReadAllText(target), StringComparison.Ordinal);
        }
        finally
        {
            try { if (File.Exists(ownersPath) || new FileInfo(ownersPath).LinkTarget is not null) File.Delete(ownersPath); } catch (IOException) { }
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_retains_an_unregistered_historical_lease_that_could_split_another_way()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var projects = AppHost.Get<IProjectService>();
        var projectRoot = Directory.CreateTempSubdirectory("octopus-pr85-missing-owner-").FullName;
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
        try
        {
            var project = projects.AddProject(projectRoot);
            AddItemWithId(projects, project, "pair");

            var owned = WriteLegacyPlugin(root, "pair-slot17-plugin");
            var unregisteredPeer = WriteLegacyPlugin(root, "pair-review-slot17-plugin");
            var disjoint = WriteLegacyPlugin(root, "stranger-slot17-plugin");

            injector.CleanupItem("pair");

            Assert.False(Directory.Exists(owned));
            Assert.True(Directory.Exists(unregisteredPeer));
            Assert.True(Directory.Exists(disjoint));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(projectRoot, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_retains_a_deterministic_name_that_collides_with_a_registered_lease()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var projects = AppHost.Get<IProjectService>();
        var projectRoot = Directory.CreateTempSubdirectory("octopus-pr85-name-overlap-").FullName;
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
        try
        {
            var project = projects.AddProject(projectRoot);
            AddItemWithId(projects, project, "pair");
            AddItemWithId(projects, project, "pair-slot17");

            var pairLease = WriteLegacyPlugin(root, "pair-slot17-plugin");
            injector.CleanupItem("pair-slot17");

            Assert.True(Directory.Exists(pairLease));
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(projectRoot, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_keeps_another_items_live_claude_config()
    {
        if (OperatingSystem.IsWindows()) return; // posix shell-script harness: inert sh forwarders are not executable on windows
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-live-config-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            WriteDefinition(catalog, paths, "pair", """{"mode":"claudeConfig"}""", Detect("claude"));
            UseProfile(settings, "pair", WriteInert(root, "claude"));
            var project = projects.AddProject(root);
            var live = AddItemWithId(projects, project, "pair");
            live.AgentId = "pair";
            AddItemWithId(projects, project, "pair-slot17");

            using var livePlan = launcher.PlanLaunch(project, live, allowResume: false, leaseId: "slot17");
            Assert.NotNull(livePlan.Lease);
            var arguments = string.Join(" ", livePlan.Spec.Arguments);
            Assert.Contains("--mcp-config", arguments, StringComparison.Ordinal);
            var configPath = Path.Combine(paths.CacheDirectory, "collab-mcp", "pair-slot17.json");
            Assert.True(File.Exists(configPath));

            injector.CleanupItem("pair-slot17");

            Assert.True(File.Exists(configPath));
            Assert.Equal(1, server.GetActiveLeaseCount("pair"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    private const string LegacyMcpJson = """
        {"mcpServers":{"octopus-collab":{"type":"stdio","command":"/fixture/forwarder","args":["--mcp"],"env":{"OCTOPUS_COLLAB_URL":"${env:OCTOPUS_COLLAB_URL}","OCTOPUS_COLLAB_TOKEN":"${env:OCTOPUS_COLLAB_TOKEN}","OCTOPUS_ITEM_ID":"${env:OCTOPUS_ITEM_ID}"}}}}
        """;

    private const string LegacyPluginJson = """
        {"name":"octopus-collab","version":"1.0.0","mcpServers":"./mcp.json"}
        """;

    private static string WriteLegacyPlugin(string root, string directoryName)
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, directoryName)).FullName;
        Directory.CreateDirectory(Path.Combine(directory, ".cursor-plugin"));
        File.WriteAllText(Path.Combine(directory, "mcp.json"), LegacyMcpJson);
        File.WriteAllText(Path.Combine(directory, ".cursor-plugin", "plugin.json"), LegacyPluginJson);
        return directory;
    }

    private static ProjectItem AddItemWithId(IProjectService projects, Project project, string id)
    {
        var item = new ProjectItem
        {
            Id = id,
            Kind = ProjectItemKind.Agent,
            AgentId = "cursor",
            Title = id,
            Surface = AgentSurface.Terminal,
        };
        projects.AddItem(project, item, activate: false);
        return item;
    }

    [AvaloniaFact, FreshApp]
    public void Cleanup_recovers_only_unambiguous_leased_plugins()
    {
        var paths = AppHost.Get<IAppPaths>();
        var injector = AppHost.Get<CollabCliMcpInjector>();
        var projects = AppHost.Get<IProjectService>();
        var projectRoot = Directory.CreateTempSubdirectory("octopus-pr85-cleanup-").FullName;
        var root = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "collab-mcp")).FullName;
        var external = Directory.CreateDirectory(Path.Combine(paths.CacheDirectory, "outside-target")).FullName;
        var sentinel = Path.Combine(external, "sentinel.txt");
        File.WriteAllText(sentinel, "retained");
        try
        {
            var project = projects.AddProject(projectRoot);
            AddItemWithId(projects, project, "pair");
            AddItemWithId(projects, project, "pair-review");
            AddItemWithId(projects, project, "stranger");

            var owned = WriteLegacyPlugin(root, "pair-slot17-plugin");
            var peer = WriteLegacyPlugin(root, "pair-review-slot17-plugin");
            var disjoint = WriteLegacyPlugin(root, "stranger-slot17-plugin");

            var ordinary = Path.Combine(root, "pair-ui-plugin");
            Directory.CreateDirectory(ordinary);
            File.WriteAllText(Path.Combine(ordinary, "mcp.json"), """{"mcpServers":{"fixture":{}}}""");

            var mention = Path.Combine(root, "pair-notes-plugin");
            Directory.CreateDirectory(mention);
            File.WriteAllText(Path.Combine(mention, "mcp.json"),
                """{"description":"notes for octopus-collab compatibility","mcpServers":{}}""");

            var directLink = Path.Combine(root, "pair-plugin");
            var leaseLink = Path.Combine(root, "pair-link-plugin");
            var links = !OperatingSystem.IsWindows();
            if (links)
            {
                Directory.CreateSymbolicLink(directLink, external);
                Directory.CreateSymbolicLink(leaseLink, external);
                Directory.CreateSymbolicLink(Path.Combine(owned, "nested-link"), external);
            }

            injector.CleanupItem("pair");

            Assert.False(Directory.Exists(owned));
            Assert.True(Directory.Exists(peer));
            Assert.True(Directory.Exists(disjoint));
            Assert.True(Directory.Exists(ordinary));
            Assert.True(Directory.Exists(mention));
            Assert.Equal("retained", File.ReadAllText(sentinel));
            Assert.NotNull(projects.FindItem("pair-review"));
            if (links)
            {
                Assert.Null(new DirectoryInfo(directLink).LinkTarget);
                Assert.False(Directory.Exists(directLink));
                Assert.NotNull(new DirectoryInfo(leaseLink).LinkTarget);
                Assert.True(Directory.Exists(external));
            }
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
            try { Directory.Delete(external, recursive: true); } catch (IOException) { }
            try { Directory.Delete(projectRoot, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("claude", "null")]
    [InlineData("codex", """{"executables":null}""")]
    public void Malformed_inherited_route_does_not_issue_a_credential(string id, string detectJson)
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-inherited-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            WriteDefinition(catalog, paths, id, capabilityJson: null, detectJson: detectJson);
            var definition = catalog.Find(id)!;
            Assert.True(definition.HasMalformedDetection);
            Assert.Null(definition.CliMcp);

            var project = projects.AddProject(root);
            var item = NewItem(projects, project, id);
            using var launch = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "inherited-malformed");
            Assert.Null(launch.Lease);
            Assert.False(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaFact, FreshApp]
    public void Valid_legacy_route_still_attaches()
    {
        if (OperatingSystem.IsWindows()) return; // posix shell-script harness: inert sh forwarders are not executable on windows
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-valid-legacy-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            WriteDefinition(catalog, paths, "claude", capabilityJson: null, detectJson: Detect("claude"));
            var definition = catalog.Find("claude")!;
            Assert.False(definition.HasMalformedDetection);
            Assert.Null(definition.CliMcp);

            UseProfile(settings, "claude", WriteInert(root, "claude"));
            var project = projects.AddProject(root);
            var item = NewItem(projects, project, "claude");
            using var launch = launcher.PlanLaunch(project, item, allowResume: false, leaseId: "valid-legacy");
            Assert.NotNull(launch.Lease);
            Assert.True(launch.Spec.Environment.ContainsKey(CollabMcpServer.TokenEnvVariable));
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }

    [AvaloniaTheory, FreshApp]
    [InlineData("null")]
    [InlineData("""{"executables":null}""")]
    public void Malformed_detection_plans_without_throwing_or_attaching(string detectJson)
    {
        var paths = AppHost.Get<IAppPaths>();
        var catalog = AppHost.Get<IAgentCatalog>();
        var scanner = AppHost.Get<IAgentScanner>();
        var settings = AppHost.Get<ISettingsStore>();
        var projects = AppHost.Get<IProjectService>();
        var server = AppHost.Get<CollabMcpServer>();
        var launcher = AppHost.Get<IItemLaunchService>();
        var root = Directory.CreateTempSubdirectory("octopus-pr85-malformed-").FullName;
        var previousForwarder = Environment.GetEnvironmentVariable(ItemLaunchService.ForwarderVariable);
        try
        {
            var forwarder = Path.Combine(root, "inert forwarder");
            File.WriteAllText(forwarder, "#!/bin/sh\nexit 1\n");
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, forwarder);
            Assert.True(server.Start());

            var id = "pr85-malformed-" + (detectJson.Contains("executables", StringComparison.Ordinal) ? "executables" : "detect");
            WriteDefinition(catalog, paths, id, """{"mode":"claudeConfig"}""", detectJson);
            var definition = catalog.Find(id)!;
            Assert.NotNull(definition.Detect);
            Assert.Empty(definition.Detect.Executables);

            var program = WriteInert(root, "inert-probe");
            UseProfile(settings, id, program);
            UseInstallation(scanner, id, program, "2.0.0");
            var project = projects.AddProject(root);
            var explicitItem = NewItem(projects, project, id);
            using (var explicitLaunch = launcher.PlanLaunch(project, explicitItem, allowResume: false, leaseId: "malformed-explicit"))
            {
                Assert.Null(explicitLaunch.Lease);
                Assert.False(string.Join(" ", explicitLaunch.Spec.Arguments).Contains("--mcp-config", StringComparison.Ordinal));
            }

            UseProfile(settings, id, null);
            scanner.Current.Installations.RemoveAll(i => i.AgentId == id);
            var implicitItem = NewItem(projects, project, id);
            using (var implicitLaunch = launcher.PlanLaunch(project, implicitItem, allowResume: false, leaseId: "malformed-implicit"))
            {
                Assert.Null(implicitLaunch.Lease);
                Assert.False(string.Join(" ", implicitLaunch.Spec.Arguments).Contains("--mcp-config", StringComparison.Ordinal));
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(ItemLaunchService.ForwarderVariable, previousForwarder);
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
