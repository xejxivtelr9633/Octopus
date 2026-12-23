using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public class AgentInstallerTests
{
    private static AgentDefinition Agent(params (string Kind, string Command)[] hints) => new()
    {
        Id = "demo",
        Name = "Demo",
        Detect = new AgentDetect { InstallHints = [.. hints.Select(h => new AgentInstallHint { Kind = h.Kind, Command = h.Command })] },
    };

    private static AgentInstaller Installer(
        Dictionary<string, string[]> tools,
        bool isWindows,
        FakeRunner? runner = null,
        Func<string, CancellationToken, Task<bool>>? isWritable = null) =>
        new(runner ?? new FakeRunner((_, _, _) => new ProcessResult(0, "", "", false)),
            new FakeLocator(tools), new FakeLoginEnvironment("/usr/bin"), () => ["/home/x/.bun/bin"], isWindows,
            isWritable ?? ((_, _) => Task.FromResult(true)));

    /// <summary>A runner where <c>npm prefix -g</c> answers <paramref name="prefix"/> and everything else succeeds.</summary>
    private static FakeRunner NpmPrefix(string prefix) => new((_, args, _) =>
        args.SequenceEqual(["prefix", "-g"]) ? new ProcessResult(0, prefix + "\n", "", false) : new ProcessResult(0, "", "", false));

    [Fact]
    public async Task Native_Claude_keeps_its_reviewed_script_without_an_npm_offer()
    {
        var installer = Installer(new()
        {
            ["curl"] = ["/usr/bin/curl"],
            ["bash"] = ["/bin/bash"],
            ["npm"] = ["/usr/bin/npm"],
        }, isWindows: false);
        var installation = new AgentInstallation
        {
            AgentId = "claude",
            Path = "/home/me/.local/bin/claude",
            RealPath = "/home/me/.local/share/claude/versions/1.0.0",
            Version = "1.0.0",
        };
        var agent = Builtins.Get("claude");
        var ct = TestContext.Current.CancellationToken;
        Assert.Null(await installer.CheckForUpgradeAsync(agent, installation, ct));
        var plan = await installer.PlanUpgradeAsync(agent, installation, ct);
        Assert.NotNull(plan);
        Assert.True(plan.IsScript);
        Assert.Equal(agent.Detect.InstallHints.Single(h => h.Kind == "native").Command, plan.CommandLine);
    }

    [Theory]
    [InlineData("minimax", "@minimax-ai/code")]
    [InlineData("doubao", "@bytedance/doubao-cli")]
    public async Task Catalog_npm_update_preserves_install_options_and_probes_the_matching_registry(string id, string package)
    {
        var definition = Builtins.Get(id);
        var hint = definition.Detect.InstallHints.Single(h => h.Kind == "npm");
        var options = hint.Command.Split(' ').Skip(4).ToArray();
        var calls = new List<string[]>();
        var runner = new FakeRunner((_, args, _) =>
        {
            calls.Add([.. args]);
            return new ProcessResult(0, args.First() == "prefix" ? "/tools" : "2.0.0", "", false);
        });
        var installer = Installer(new() { ["npm"] = ["/tools/bin/npm"], ["bash"] = ["/bin/bash"] }, isWindows: false, runner);
        var installation = new AgentInstallation
        {
            AgentId = id,
            Path = "/tools/bin/" + definition.Detect.Executables[0],
            RealPath = "/tools/lib/node_modules/" + package + "/bin/cli.js",
            Version = "1.0.0",
        };
        var ct = TestContext.Current.CancellationToken;
        var offer = await installer.CheckForUpgradeAsync(definition, installation, ct);
        Assert.NotNull(offer);
        Assert.Equal("2.0.0", offer.AvailableVersion);
        var query = Assert.Single(calls, a => a[0] == "view");
        Assert.Contains(package + "@latest", query);
        Assert.Equal(options.Where(o => o.StartsWith("--registry=", StringComparison.Ordinal)),
            query.Where(o => o.StartsWith("--", StringComparison.Ordinal)));
        Assert.True((await installer.InstallAsync(offer.Plan, ct)).Succeeded);
        Assert.Equal(["install", "-g", package + "@latest", .. options], calls[^1]);
    }

    [Theory]
    [InlineData(1, false, "2.0.0")]
    [InlineData(2, false, null)]
    [InlineData(1, true, null)]
    public async Task Named_brew_outdated_accepts_its_outdated_exit_code_only_with_valid_results(int exitCode, bool timedOut, string? expected)
    {
        var runner = new FakeRunner((_, _, _) => new ProcessResult(exitCode,
            """{"formulae":[],"casks":[{"name":"codex","installed_versions":["1.0.0"],"current_version":"2.0.0","pinned":false}]}""", "", timedOut));
        var installer = Installer(new() { ["brew"] = ["/opt/homebrew/bin/brew"], ["bash"] = ["/bin/bash"] }, isWindows: false, runner);
        var installation = new AgentInstallation
        {
            AgentId = "codex",
            Path = "/opt/homebrew/bin/codex",
            RealPath = "/opt/homebrew/Caskroom/codex/1.0.0/codex",
            Version = "1.0.0",
        };
        var offer = await installer.CheckForUpgradeAsync(Builtins.Get("codex"), installation, TestContext.Current.CancellationToken);
        Assert.Equal(expected, offer?.AvailableVersion);
    }

    [Fact]
    public async Task Picks_the_first_hint_whose_tool_exists_and_runs_it_through_bash()
    {
        var installer = Installer(new() { ["uv"] = ["/usr/bin/uv"], ["bash"] = ["/bin/bash"] }, isWindows: false);
        var plan = await installer.PlanAsync(Agent(("npm", "npm i -g demo"), ("uv", "uv tool install demo")));

        Assert.NotNull(plan);
        Assert.Equal("uv", plan.Tool);
        Assert.Equal("/bin/bash", plan.Shell);
        Assert.Equal(["-c", "uv tool install demo"], plan.ShellArguments);
        Assert.Equal(InstallElevation.None, plan.Elevation);
        Assert.False(plan.IsScript);
    }

    [Fact]
    public async Task Download_pages_and_missing_tools_give_no_plan()
    {
        var installer = Installer(new() { ["bash"] = ["/bin/bash"] }, isWindows: false);
        Assert.Null(await installer.PlanAsync(Agent(("native", "https://example.com/releases"), ("npm", "npm i -g demo"))));
        Assert.Null(await installer.PlanAsync(Agent()));
    }

    [Fact]
    public async Task Windows_skips_unix_pipe_scripts_and_uses_powershell_for_irm()
    {
        var installer = Installer(new()
        {
            ["curl"] = ["C:\\Windows\\System32\\curl.exe"],
            ["powershell"] = ["C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe"],
            ["cmd"] = ["C:\\Windows\\System32\\cmd.exe"],
            ["npm"] = ["C:\\npm\\npm.cmd"],
        }, isWindows: true);

        var plan = await installer.PlanAsync(Agent(("script", "curl -fsSL https://x/install.sh | bash"), ("npm", "npm i -g demo")));
        Assert.NotNull(plan);
        Assert.Equal("npm", plan.Tool);
        Assert.EndsWith("cmd.exe", plan.Shell);

        // irm is a PowerShell alias, not a file: the hint is still runnable when PowerShell itself exists.
        var ps = await installer.PlanAsync(Agent(("script", "irm https://x/install.ps1 | iex")));
        Assert.NotNull(ps);
        Assert.Equal("powershell", ps.Tool);
        Assert.EndsWith("powershell.exe", ps.Shell);
        Assert.Equal("irm https://x/install.ps1 | iex", ps.ShellArguments[^1]);
        Assert.True(ps.IsScript);
        Assert.Equal(InstallElevation.Possible, ps.Elevation);
    }

    [Fact]
    public void Unix_refuses_powershell_hints()
    {
        var installer = Installer([], isWindows: false);
        Assert.Null(installer.ShellFor(new AgentInstallHint { Kind = "script", Command = "irm https://x/install.ps1 | iex" }));
        Assert.Equal("bash", installer.ShellFor(new AgentInstallHint { Kind = "script", Command = "curl -fsSL https://x | bash" })!.Value.Program);
    }

    [Fact]
    public async Task Npm_into_a_folder_the_user_cannot_write_needs_admin()
    {
        var checkedDirs = new List<string>();
        var root = Directory.CreateTempSubdirectory("octopus-npm-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "lib", "node_modules"));
            var installer = Installer(
                new() { ["npm"] = ["/usr/local/bin/npm"], ["bash"] = ["/bin/bash"] },
                isWindows: false,
                NpmPrefix(root),
                (dir, _) =>
                {
                    checkedDirs.Add(dir);
                    return Task.FromResult(false);
                });

            var plan = await installer.PlanAsync(Agent(("npm", "npm i -g demo")));
            Assert.Equal(InstallElevation.Required, plan!.Elevation);
            Assert.Equal([Path.Combine(root, "lib", "node_modules")], checkedDirs);

            // Asked once per npm, not per agent.
            await installer.PlanAsync(Agent(("npm", "npm i -g other")));
            Assert.Single(checkedDirs);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task A_writable_npm_prefix_scripts_and_sudo_are_classified()
    {
        var installer = Installer(
            new() { ["npm"] = ["/home/x/.nvm/bin/npm"], ["curl"] = ["/usr/bin/curl"], ["apt"] = ["/usr/bin/apt"], ["bash"] = ["/bin/bash"] },
            isWindows: false,
            NpmPrefix(Path.GetTempPath()));

        Assert.Equal(InstallElevation.None, (await installer.PlanAsync(Agent(("npm", "npm i -g demo"))))!.Elevation);

        var script = await installer.PlanAsync(Agent(("script", "curl -fsSL https://x/install.sh | bash")));
        Assert.True(script!.IsScript);
        Assert.Equal(InstallElevation.Possible, script.Elevation);

        var sudo = await installer.PlanAsync(Agent(("apt", "sudo apt install demo")));
        Assert.Equal("apt", sudo!.Tool);
        Assert.Equal(InstallElevation.Required, sudo.Elevation);
    }

    [Fact]
    public async Task The_elevated_terminal_command_adds_sudo_with_the_full_tool_path_except_for_scripts_and_brew()
    {
        var installer = Installer(
            new() { ["npm"] = ["/usr/local/bin/npm"], ["curl"] = ["/usr/bin/curl"], ["brew"] = ["/opt/homebrew/bin/brew"], ["bash"] = ["/bin/bash"] },
            isWindows: false);

        var npm = (await installer.PlanAsync(Agent(("npm", "npm i -g demo"))))!;
        Assert.Equal(["-c", "sudo /usr/local/bin/npm i -g demo"], installer.BuildTerminalCommand(npm, elevated: true).Arguments);
        Assert.Equal(["-c", "npm i -g demo"], installer.BuildTerminalCommand(npm, elevated: false).Arguments);
        Assert.Equal("/bin/bash", installer.BuildTerminalCommand(npm, elevated: true).Executable);

        var script = (await installer.PlanAsync(Agent(("script", "curl -fsSL https://x | bash"))))!;
        Assert.Equal("curl -fsSL https://x | bash", installer.BuildTerminalCommand(script, elevated: true).Arguments[^1]);

        var brew = (await installer.PlanAsync(Agent(("brew", "brew install demo"))))!;
        Assert.Equal("brew install demo", installer.BuildTerminalCommand(brew, elevated: true).Arguments[^1]);
    }

    [Fact]
    public async Task Install_runs_with_the_extended_path_and_flags_permission_failures()
    {
        var runner = new FakeRunner((_, args, _) => args.SequenceEqual(["prefix", "-g"])
            ? new ProcessResult(1, "", "", false)
            : new ProcessResult(243, "fetching", "npm ERR! code EACCES\nnpm ERR! Error: EACCES: permission denied, mkdir '/usr/local/lib/node_modules/demo'", false));
        var installer = Installer(new() { ["npm"] = ["/usr/bin/npm"], ["bash"] = ["/bin/bash"] }, isWindows: false, runner);
        var plan = await installer.PlanAsync(Agent(("npm", "npm i -g demo")));

        var result = await installer.InstallAsync(plan!);

        Assert.False(result.Succeeded);
        Assert.True(result.NeedsAdmin);
        Assert.StartsWith("fetching\nnpm ERR! code EACCES", result.Output);
        var (_, env) = Assert.Single(runner.Calls, c => c.File == "/bin/bash");
        Assert.Equal("/usr/bin" + Path.PathSeparator + "/home/x/.bun/bin", env!["PATH"]);
    }

    [Fact]
    public async Task An_ordinary_failure_does_not_ask_for_admin()
    {
        var runner = new FakeRunner((_, _, _) => new ProcessResult(1, "", "npm ERR! 404 Not Found - GET https://registry.npmjs.org/demo", false));
        var installer = Installer(new() { ["npm"] = ["/usr/bin/npm"], ["bash"] = ["/bin/bash"] }, isWindows: false, runner);
        var result = await installer.InstallAsync((await installer.PlanAsync(Agent(("npm", "npm i -g demo"))))!);
        Assert.False(result.NeedsAdmin);
    }

    [Fact]
    public async Task Windows_elevates_through_start_process_runas()
    {
        var calls = new List<(string File, IReadOnlyList<string> Args)>();
        var runner = new FakeRunner((file, args, _) =>
        {
            calls.Add((file, args.ToList()));
            return new ProcessResult(0, "", "", false);
        });
        var installer = Installer(new()
        {
            ["npm"] = ["C:\\Program Files\\nodejs\\npm.cmd"],
            ["cmd"] = ["C:\\Windows\\System32\\cmd.exe"],
            ["powershell"] = ["C:\\Windows\\System32\\WindowsPowerShell\\v1.0\\powershell.exe"],
        }, isWindows: true, runner);
        Assert.True(installer.CanElevateInBackground);
        var plan = (await installer.PlanAsync(Agent(("npm", "npm i -g @scope/demo"))))!;

        var result = await installer.InstallElevatedAsync(plan);

        Assert.True(result.Succeeded);
        var (file, args) = calls.Last();
        Assert.EndsWith("powershell.exe", file);
        var script = args[^1];
        Assert.Contains("Start-Process -FilePath 'C:\\Windows\\System32\\cmd.exe'", script);
        Assert.Contains("-ArgumentList '/d /s /c \"npm i -g @scope/demo\"'", script);
        Assert.Contains("-Verb RunAs -Wait -PassThru", script);
        Assert.EndsWith("exit $p.ExitCode", script);
    }

    [Theory]
    [InlineData("/opt/homebrew/Cellar/demo/1.0.0/bin/demo", "brew", "2.0.0")]
    [InlineData("/opt/homebrew/lib/node_modules/demo/bin/demo.js", "npm", "2.0.0")]
    [InlineData("/opt/homebrew/bin/demo-native", null, null)]
    public async Task Automatic_offer_uses_the_manager_that_owns_the_canonical_installation(
        string realPath, string? expectedManager, string? expectedVersion)
    {
        var runner = new FakeRunner((file, args, _) => args.First() switch
        {
            "prefix" => new ProcessResult(0, "/opt/homebrew", "", false),
            "outdated" when file.EndsWith("/brew", StringComparison.Ordinal) => new ProcessResult(0,
                """{"formulae":[{"name":"demo","installed_versions":["1.0.0"],"current_version":"2.0.0","pinned":false}],"casks":[]}""", "", false),
            "view" when file.EndsWith("/npm", StringComparison.Ordinal) => new ProcessResult(0, "2.0.0", "", false),
            _ => new ProcessResult(1, "", "", false),
        });
        var installer = Installer(new()
        {
            ["npm"] = ["/opt/homebrew/bin/npm"],
            ["brew"] = ["/opt/homebrew/bin/brew"],
            ["bash"] = ["/bin/bash"],
        }, isWindows: false, runner);
        var agent = Agent(("npm", "npm i -g demo"), ("brew", "brew install demo"));
        var installation = new AgentInstallation
        {
            AgentId = "demo",
            Path = "/opt/homebrew/bin/demo",
            RealPath = realPath,
            Version = "1.0.0",
        };
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal(expectedVersion, await installer.CheckLatestVersionAsync(agent, installation, ct));
        if (expectedManager is not null)
        {
            Assert.Equal(expectedManager, (await installer.PlanUpgradeAsync(agent, installation, ct))?.Tool);
            Assert.Contains(runner.Calls, c => c.File == "/opt/homebrew/bin/" + expectedManager);
            Assert.DoesNotContain(runner.Calls, c => c.File.EndsWith(expectedManager == "brew" ? "/npm" : "/brew", StringComparison.Ordinal));
        }
        else
        {
            Assert.Empty(runner.Calls);
        }
    }

    [Fact]
    public async Task Known_brew_installation_does_not_fall_back_to_npm_when_brew_is_missing()
    {
        var installer = Installer(new() { ["npm"] = ["/usr/bin/npm"], ["bash"] = ["/bin/bash"] }, isWindows: false);
        var agent = Agent(("npm", "npm i -g demo"), ("brew", "brew install demo"));
        var install = new AgentInstallation
        {
            AgentId = "demo",
            Path = "/opt/homebrew/bin/demo",
            RealPath = "/opt/homebrew/Cellar/demo/1.0.0/bin/demo",
            Version = "1.0.0",
        };

        Assert.Null(await installer.PlanUpgradeAsync(agent, install, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("npm i -g demo@1.0.0", "/opt/homebrew/lib/node_modules/demo/bin/demo.js")]
    [InlineData("npm i -g demo --prefix=/other", "/opt/homebrew/lib/node_modules/demo/bin/demo.js")]
    [InlineData("npm i -g demo --registry=https://other.invalid/", "/opt/homebrew/lib/node_modules/demo/bin/demo.js")]
    [InlineData("npm i -g other", "/opt/homebrew/lib/node_modules/demo/bin/demo.js")]
    [InlineData("npm i -g demo", "/other-prefix/lib/node_modules/demo/bin/demo.js")]
    public async Task Pinned_or_unmatched_npm_installation_does_not_advertise_an_upgrade(string hint, string realPath)
    {
        var operations = new List<string>();
        var runner = new FakeRunner((_, args, _) =>
        {
            operations.Add(args.First());
            return new ProcessResult(0, args.First() == "prefix" ? "/opt/homebrew" : "2.0.0", "", false);
        });
        var installer = Installer(new() { ["npm"] = ["/opt/homebrew/bin/npm"], ["bash"] = ["/bin/bash"] }, isWindows: false, runner);
        var installation = new AgentInstallation { AgentId = "demo", Path = "/opt/homebrew/bin/demo", RealPath = realPath, Version = "1.0.0" };

        Assert.Null(await installer.CheckLatestVersionAsync(Agent(("npm", hint)), installation, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("view", operations);
    }

    [Fact]
    public async Task Windows_npm_offer_matches_the_actual_shim_without_writing_to_the_prefix()
    {
        using var directory = new TempDir();
        var shim = Path.Combine(directory.Path, "demo.cmd");
        var ct = TestContext.Current.CancellationToken;
        await File.WriteAllTextAsync(shim, """@echo off & node "%dp0%\node_modules\demo\bin.js" %*""", ct);

        var npm = Path.Combine(directory.Path, "npm.cmd");
        var operations = new List<string>();
        var runner = new FakeRunner((file, args, _) =>
        {
            Assert.Equal(npm, file);
            operations.Add(args.First());
            return new ProcessResult(0, args.First() == "prefix" ? directory.Path : "2.0.0", "", false);
        });
        var checkedWritable = false;
        var installer = Installer(new()
        {
            ["npm"] = [npm],
            ["cmd"] = ["C:\\Windows\\System32\\cmd.exe"],
        }, isWindows: true, runner, (_, _) =>
        {
            checkedWritable = true;
            return Task.FromResult(true);
        });
        var installation = new AgentInstallation { AgentId = "demo", Path = shim, Version = "1.0.0" };

        Assert.Equal("2.0.0", await installer.CheckLatestVersionAsync(Agent(("npm", "npm i -g demo")), installation, ct));
        Assert.False(checkedWritable);
        Assert.Equal(["prefix", "view"], operations);
    }

    [Fact]
    public async Task An_npm_on_path_with_a_different_global_prefix_does_not_own_the_upgrade()
    {
        var runner = new FakeRunner((file, args, _) =>
        {
            var right = file == "/installed/bin/npm";
            return new ProcessResult(0, args.First() == "prefix" ? (right ? "/installed" : "/other") : (right ? "2.0.0" : "9.0.0"), "", false);
        });
        var installer = Installer(new()
        {
            ["npm"] = ["/other/bin/npm", "/installed/bin/npm"],
            ["bash"] = ["/bin/bash"],
        }, isWindows: false, runner);
        var installation = new AgentInstallation
        {
            AgentId = "demo",
            Path = "/symlinks/demo",
            RealPath = "/installed/lib/node_modules/demo/bin/demo.js",
            Version = "1.0.0",
        };
        var definition = Agent(("npm", "npm i -g demo"));
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await installer.CheckLatestVersionAsync(definition, installation, ct));
        Assert.Equal("/installed/bin/npm", (await installer.PlanUpgradeAsync(definition, installation, ct))?.ToolPath);
    }

    [Fact]
    public async Task Homebrew_cask_offer_and_upgrade_use_cask_mode()
    {
        var runner = new FakeRunner((file, args, _) =>
        {
            Assert.Equal("/opt/homebrew/bin/brew", file);
            Assert.Equal(["outdated", "--json=v2", "--cask", "demo"], args);
            return new ProcessResult(0,
                """{"formulae":[],"casks":[{"name":"demo","installed_versions":"1.0.0","current_version":"2.0.0"}]}""", "", false);
        });
        var installer = Installer(new() { ["brew"] = ["/opt/homebrew/bin/brew"], ["bash"] = ["/bin/bash"] }, isWindows: false, runner);
        var installation = new AgentInstallation
        {
            AgentId = "demo",
            Path = "/opt/homebrew/bin/demo",
            RealPath = "/opt/homebrew/Caskroom/demo/1.0.0/demo",
            Version = "1.0.0",
        };
        var definition = Agent(("brew", "brew install demo"));
        var ct = TestContext.Current.CancellationToken;

        Assert.Equal("2.0.0", await installer.CheckLatestVersionAsync(definition, installation, ct));
        var plan = await installer.PlanUpgradeAsync(definition, installation, ct);
        Assert.Equal("/opt/homebrew/bin/brew upgrade --cask demo", plan?.CommandLine);
    }

    [Fact]
    public async Task Pinned_homebrew_formula_never_becomes_an_automatic_offer()
    {
        var runner = new FakeRunner((_, _, _) => new ProcessResult(0,
            """{"formulae":[{"name":"demo","installed_versions":["1.0.0"],"current_version":"2.0.0","pinned":true}],"casks":[]}""", "", false));
        var installer = Installer(new() { ["brew"] = ["/opt/homebrew/bin/brew"], ["bash"] = ["/bin/bash"] }, isWindows: false, runner);
        var installation = new AgentInstallation
        {
            AgentId = "demo",
            Path = "/opt/homebrew/bin/demo",
            RealPath = "/opt/homebrew/Cellar/demo/1.0.0/bin/demo",
            Version = "1.0.0",
        };

        var offer = await installer.CheckLatestVersionAsync(Agent(("brew", "brew install demo")), installation,
            TestContext.Current.CancellationToken);
        Assert.Null(offer);
        Assert.Single(runner.Calls);
    }

    [Theory]
    [InlineData("npm ERR! code EACCES", true)]
    [InlineData("sudo: a terminal is required to read the password", true)]
    [InlineData("error: Permission denied (os error 13)", true)]
    [InlineData("Access is denied.", true)]
    [InlineData("npm ERR! 404 Not Found", false)]
    [InlineData("", false)]
    public void Permission_errors_are_recognized(string output, bool expected) =>
        Assert.Equal(expected, AgentInstaller.LooksLikePermissionError(output));
}
