using Octopus.Core.Agents;
using Octopus.Platform;
using Xunit;

namespace Octopus.Terminal.Tests;

public class TerminalLaunchPlannerTests
{
    private sealed class FakeResolver : IShellResolver
    {
        public static readonly ShellInfo Default = new("/bin/zsh", "zsh", ShellKind.Posix);
        public static readonly ShellInfo Fish = new("/opt/fish", "fish", ShellKind.Fish);
        public ShellInfo GetDefaultShell() => Default;
        public ShellInfo? Describe(string path) => path == Fish.Path ? Fish : null;
        public IReadOnlyList<string> GetInteractiveArguments(ShellInfo shell) => ["-l", $"--for-{shell.Name}"];
        public IReadOnlyList<string> GetCommandArguments(ShellInfo shell, string commandLine) => ["-l", "-i", "-c", commandLine];
    }

    private sealed class FakeBuilder : IShellCommandBuilder
    {
        public string Quote(string argument, ShellKind kind) => $"<{argument}>";
        public string Build(string executable, IEnumerable<string> arguments, ShellKind kind) =>
            $"{kind}:{executable} {string.Join(' ', arguments.Select(a => Quote(a, kind)))}";
        public IReadOnlyList<string> Split(string commandLine) => commandLine.Split(' ');
    }

    private sealed class FakeEnvironment : ITerminalEnvironment
    {
        public IReadOnlyDictionary<string, string> Build(IReadOnlyDictionary<string, string>? extra = null)
        {
            var result = new Dictionary<string, string> { ["TERM"] = "xterm-256color" };
            if (extra is not null) foreach (var (k, v) in extra) result[k] = v;
            return result;
        }
    }

    private static TerminalLaunchPlanner Planner() => new(new FakeResolver(), new FakeBuilder(), new FakeEnvironment());

    [Fact]
    public void PlanShell_uses_default_shell_and_interactive_arguments()
    {
        var spec = Planner().PlanShell(Path.GetTempPath());
        Assert.Equal("/bin/zsh", spec.FileName);
        Assert.Equal(["-l", "--for-zsh"], spec.Arguments);
        Assert.Equal("xterm-256color", spec.Environment["TERM"]);
        Assert.Equal(Path.GetTempPath(), spec.WorkingDirectory);
    }

    [Fact]
    public void PlanShell_uses_chosen_shell_when_it_exists_otherwise_default()
    {
        Assert.Equal("/opt/fish", Planner().PlanShell(null, "/opt/fish").FileName);
        Assert.Equal("/bin/zsh", Planner().PlanShell(null, "/does/not/exist").FileName);
    }

    [Fact]
    public void Missing_directory_falls_back_to_home()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Equal(home, Planner().PlanShell("/no/such/dir/at/all").WorkingDirectory);
        Assert.Equal(home, Planner().PlanShell(null).WorkingDirectory);
    }

    [Fact]
    public void PlanAgent_runs_quoted_command_through_shell_with_agent_environment()
    {
        var command = new AgentCommand("claude", ["--model", "x y"], new Dictionary<string, string> { ["FOO"] = "bar" });
        var spec = Planner().PlanAgent(command, Path.GetTempPath(), "/opt/fish");
        Assert.Equal("/opt/fish", spec.FileName);
        Assert.Equal(["-l", "-i", "-c", "Fish:claude <--model> <x y>"], spec.Arguments);
        Assert.Equal("bar", spec.Environment["FOO"]);
        Assert.Equal("xterm-256color", spec.Environment["TERM"]);
        Assert.Equal(Path.GetTempPath(), spec.WorkingDirectory);
    }

    [Fact]
    public void PlanAgent_falls_back_to_home_for_missing_directory()
    {
        var command = new AgentCommand("codex", [], new Dictionary<string, string>());
        var spec = Planner().PlanAgent(command, "/no/such/dir");
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), spec.WorkingDirectory);
        Assert.Equal("Posix:codex ", spec.Arguments[^1]);
    }

    [Fact]
    public void PlanRemoteShell_runs_ssh_with_the_host_alias_through_the_shell_in_the_local_home()
    {
        var spec = Planner().PlanRemoteShell("prod-web", "/srv/app", "/opt/fish");

        Assert.Equal("ssh", spec.FileName);
        Assert.Equal(["-t", "--", "prod-web", TerminalLaunchPlanner.RemoteShellCommand("/srv/app")], spec.Arguments);
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), spec.WorkingDirectory);
    }

    [Fact]
    public void RemoteShellCommand_enters_the_folder_quoted_and_starts_the_login_shell()
    {
        Assert.Equal(
            "cd -- '/srv/my app' || printf '%s\\n' 'Octopus: this folder is not on the host; the login folder is open instead.'; exec $SHELL -l",
            TerminalLaunchPlanner.RemoteShellCommand("/srv/my app"));
    }

    [Theory]
    [InlineData("~", "cd -- ~ || ")]
    [InlineData("~/code/app", "cd -- ~/'code/app' || ")]
    [InlineData("/srv/it's", "cd -- '/srv/it'\\''s' || ")]
    public void RemoteShellCommand_keeps_tilde_for_the_host_and_quotes_quotes(string directory, string start) =>
        Assert.StartsWith(start, TerminalLaunchPlanner.RemoteShellCommand(directory));

    [Fact]
    public void RemoteShellCommand_without_a_folder_only_starts_the_login_shell()
    {
        Assert.Equal("exec $SHELL -l", TerminalLaunchPlanner.RemoteShellCommand(null));
        Assert.Equal("exec $SHELL -l", TerminalLaunchPlanner.RemoteShellCommand("  "));
    }

    [Fact]
    public void PlanRemoteShell_puts_the_shared_connection_options_before_the_host()
    {
        var spec = Planner().PlanRemoteShell("prod-web", null, "/opt/fish", ["-o", "ControlMaster=auto"]);

        Assert.Equal(["-o", "ControlMaster=auto", "-t", "--", "prod-web", TerminalLaunchPlanner.RemoteShellCommand(null)], spec.Arguments);
    }

    [Fact]
    public void PlanMoshShell_runs_mosh_with_the_script_as_one_argument()
    {
        var spec = Planner().PlanMoshShell("盒子", "/srv/app");

        Assert.Equal("mosh", spec.FileName);
        Assert.Equal(["--", "盒子", "sh", "-c", TerminalLaunchPlanner.RemoteShellCommand("/srv/app")], spec.Arguments);
    }

    [Fact]
    public void PlanTelnet_runs_telnet_with_the_host_and_the_port_when_there_is_one()
    {
        Assert.Equal(["10.0.0.1", "2323"], Planner().PlanTelnet("10.0.0.1", 2323).Arguments);
        Assert.Equal(["10.0.0.1"], Planner().PlanTelnet("10.0.0.1", null).Arguments);
        Assert.Equal("telnet", Planner().PlanTelnet("10.0.0.1", null).FileName);
    }

    [Fact]
    public void PlanAgent_strips_unset_variables_from_env_and_wraps_the_login_shell_command()
    {
        var env = new DirtyEnvironment();
        var planner = new TerminalLaunchPlanner(new FakeResolver(), new ShellCommandBuilder(), env);
        var command = new AgentCommand(
            "claude",
            ["--model", "opus"],
            new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = "/tmp/acc1" },
            ["ANTHROPIC_API_KEY", "CLAUDE_CONFIG_DIR"]);

        var spec = planner.PlanAgent(command, Path.GetTempPath());
        var expectedDir = new ShellCommandBuilder().Quote(Path.GetFullPath(Path.GetTempPath()), ShellKind.Posix);

        // ANTHROPIC_API_KEY was removed from LaunchSpec.Environment, while CLAUDE_CONFIG_DIR (present in command.Environment) stayed.
        Assert.False(spec.Environment.ContainsKey("ANTHROPIC_API_KEY"));
        Assert.Equal("/tmp/acc1", spec.Environment["CLAUDE_CONFIG_DIR"]);
        Assert.Equal(
            $"cd -- {expectedDir}; unset ANTHROPIC_API_KEY CLAUDE_CONFIG_DIR; export CLAUDE_CONFIG_DIR=/tmp/acc1; claude --model opus",
            spec.Arguments[^1]);
    }

    [Fact]
    public void PlanAgent_with_unset_environment_keeps_session_tokens_out_of_shell_command_arguments()
    {
        var env = new DirtyEnvironment();
        var planner = new TerminalLaunchPlanner(new FakeResolver(), new ShellCommandBuilder(), env);
        const string syntheticCollabToken = "synthetic-collab-token-value";
        const string syntheticSignalToken = "synthetic-signal-token-value";
        var command = new AgentCommand(
            "codex",
            ["-c", "mcp_servers.octopus_collab.env_vars=[\"OCTOPUS_COLLAB_TOKEN\"]"],
            new Dictionary<string, string>
            {
                ["CODEX_HOME"] = "/tmp/codex-account",
                ["OCTOPUS_COLLAB_URL"] = "http://127.0.0.1:45678/mcp",
                ["OCTOPUS_COLLAB_TOKEN"] = syntheticCollabToken,
                ["OCTOPUS_SIGNAL_TOKEN"] = syntheticSignalToken,
                ["OCTOPUS_ITEM_ID"] = "item-1",
            },
            ["OPENAI_API_KEY"]);

        var spec = planner.PlanAgent(command, Path.GetTempPath());

        Assert.Equal(syntheticCollabToken, spec.Environment["OCTOPUS_COLLAB_TOKEN"]);
        Assert.Equal(syntheticSignalToken, spec.Environment["OCTOPUS_SIGNAL_TOKEN"]);
        Assert.Equal("/tmp/codex-account", spec.Environment["CODEX_HOME"]);
        Assert.False(spec.Environment.ContainsKey("OPENAI_API_KEY"));

        var commandLine = spec.Arguments[^1];
        Assert.Contains("unset OPENAI_API_KEY;", commandLine, StringComparison.Ordinal);
        Assert.Contains("export CODEX_HOME=/tmp/codex-account;", commandLine, StringComparison.Ordinal);
        Assert.DoesNotContain(syntheticCollabToken, commandLine, StringComparison.Ordinal);
        Assert.DoesNotContain(syntheticSignalToken, commandLine, StringComparison.Ordinal);
        Assert.DoesNotContain("export OCTOPUS_COLLAB_TOKEN=", commandLine, StringComparison.Ordinal);
        Assert.DoesNotContain("export OCTOPUS_SIGNAL_TOKEN=", commandLine, StringComparison.Ordinal);
    }

    [Fact]
    public void FilterCommandLineSafeEnvironment_preserves_windows_case_insensitive_comparer_and_strips_mixed_case_tokens()
    {
        var input = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Codex_Home"] = "/tmp/codex-win",
            ["octopus_collab_token"] = "synthetic-mixed-collab",
            ["Octopus_Signal_Token"] = "synthetic-mixed-signal",
            ["OCTOPUS_ITEM_ID"] = "item-win",
        };

        var filtered = TerminalLaunchPlanner.FilterCommandLineSafeEnvironment(input, StringComparer.OrdinalIgnoreCase);

        Assert.False(filtered.ContainsKey("OCTOPUS_COLLAB_TOKEN"));
        Assert.False(filtered.ContainsKey("octopus_collab_token"));
        Assert.False(filtered.ContainsKey("OCTOPUS_SIGNAL_TOKEN"));
        Assert.True(filtered.TryGetValue("CODEX_HOME", out var codexHome));
        Assert.Equal("/tmp/codex-win", codexHome);
        Assert.True(filtered.TryGetValue("octopus_item_id", out var itemId));
        Assert.Equal("item-win", itemId);
    }

    [Fact]
    public void PlanAgent_wraps_working_directory_inside_shell_command_for_powershell()
    {
        var pwshResolver = new PowerShellFakeResolver();
        var planner = new TerminalLaunchPlanner(pwshResolver, new ShellCommandBuilder(), new FakeEnvironment());
        var dir = Path.GetFullPath(Path.GetTempPath());
        var command = new AgentCommand("claude", ["--model", "opus"], new Dictionary<string, string>());

        var spec = planner.PlanAgent(command, dir);

        Assert.Equal(dir, spec.WorkingDirectory);
        Assert.StartsWith($"Set-Location -LiteralPath '{dir.Replace("'", "''")}'; ", spec.Arguments[^1]);
        Assert.EndsWith("& claude --model opus", spec.Arguments[^1]);
    }

    [Fact]
    public void PlanConditionalAgent_keeps_arbitrary_user_environment_values_out_of_shell_argv()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        const string userVariable = "USER_SUPPLIED_PLAIN_VALUE";
        const string syntheticUserValue = "synthetic-user-profile-value-for-argv-test";
        var planner = new TerminalLaunchPlanner(new FakeResolver(), new ShellCommandBuilder(), new DirtyEnvironment());
        var home = Path.Combine(Path.GetTempPath(), "conditional user env home");
        var accountDirectory = Path.Combine(home, ".claude");
        var environment = new Dictionary<string, string>
        {
            [userVariable] = syntheticUserValue,
        };
        var attached = new AgentCommand(
            "claude",
            ["--mcp-config", "/tmp/attached.json"],
            environment,
            DefaultAccountEnvironment: "CLAUDE_CONFIG_DIR",
            DefaultAccountDirectory: accountDirectory);
        var detached = new AgentCommand(
            "claude",
            [],
            environment,
            DefaultAccountEnvironment: "CLAUDE_CONFIG_DIR",
            DefaultAccountDirectory: accountDirectory);

        var spec = planner.PlanConditionalAgent(attached, detached, "/tmp/scanned-claude", [], Path.GetTempPath());
        var shellArgv = string.Join('\0', spec.Arguments);

        Assert.Equal(syntheticUserValue, spec.Environment[userVariable]);
        Assert.Contains("unset CLAUDE_CONFIG_DIR;", spec.Arguments[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(syntheticUserValue, shellArgv, StringComparison.Ordinal);
    }

    [Fact]
    public void PlanConditionalAgent_reserves_forced_protected_target_names_from_transfer_copies()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        const string forcedTarget = "OCTOPUS_PROTECTED_ENV_0";
        var accountDirectory = Path.Combine(Path.GetTempPath(), "conditional forced protected account");
        var planner = new TerminalLaunchPlanner(new FakeResolver(), new ShellCommandBuilder(), new FakeEnvironment());
        var environment = new Dictionary<string, string>
        {
            ["ROUNDTRIP_TARGET"] = "synthetic ordinary value",
        };
        var attached = new AgentCommand(
            "claude",
            ["--mcp-config", "/tmp/attached.json"],
            environment,
            UnsetEnvironment: ["UNUSED_PROCESS_VARIABLE"],
            ForceEnvironment: [forcedTarget],
            ForceEnvironmentValues: new Dictionary<string, string> { [forcedTarget] = accountDirectory });
        var detached = new AgentCommand(
            "claude",
            [],
            environment,
            UnsetEnvironment: ["UNUSED_PROCESS_VARIABLE"],
            ForceEnvironment: [forcedTarget],
            ForceEnvironmentValues: new Dictionary<string, string> { [forcedTarget] = accountDirectory });

        var spec = planner.PlanConditionalAgent(attached, detached, "/tmp/scanned-claude", [], Path.GetTempPath());
        var commandLine = spec.Arguments[^1];
        var assignments = System.Text.RegularExpressions.Regex.Matches(
            commandLine,
            "export\\s+([A-Za-z_][A-Za-z0-9_]*)=\"\\$\\{(OCTOPUS_PROTECTED_ENV_[0-9]+)\\}\"");
        var transferNames = assignments.Select(match => match.Groups[2].Value).ToList();
        var forcedAssignment = assignments.Single(match => match.Groups[1].Value == forcedTarget);
        var forcedTransferName = forcedAssignment.Groups[2].Value;

        Assert.DoesNotContain(forcedTarget, transferNames);
        Assert.True(spec.Environment.TryGetValue(forcedTransferName, out var forcedCopyValue));
        Assert.Equal(accountDirectory, forcedCopyValue);
        Assert.DoesNotContain(accountDirectory, string.Join('\0', spec.Arguments), StringComparison.Ordinal);
    }

    [Fact]
    public void PlanConditionalAgent_preserves_default_account_environment_and_evidence()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var planner = new TerminalLaunchPlanner(new FakeResolver(), new ShellCommandBuilder(), new DirtyEnvironment());
        var home = Path.Combine(Path.GetTempPath(), "conditional account home");
        var accountDirectory = Path.Combine(home, ".claude");
        var attached = new AgentCommand(
            "claude",
            ["--mcp-config", "/tmp/attached.json"],
            new Dictionary<string, string>(),
            DefaultAccountEnvironment: "CLAUDE_CONFIG_DIR",
            DefaultAccountDirectory: accountDirectory);
        var detached = new AgentCommand(
            "claude",
            [],
            new Dictionary<string, string>(),
            DefaultAccountEnvironment: "CLAUDE_CONFIG_DIR",
            DefaultAccountDirectory: accountDirectory);

        var spec = planner.PlanConditionalAgent(attached, detached, "/tmp/scanned-claude", [], Path.GetTempPath());
        var ordinary = planner.PlanAgent(attached, Path.GetTempPath());
        var actualHome = spec.Environment.TryGetValue("HOME", out var homeValue) ? homeValue : null;

        Assert.Equal(ordinary.AccountDirectory, spec.AccountDirectory);
        Assert.Equal(accountDirectory, spec.AccountDirectory);
        Assert.Equal(home, actualHome);
        Assert.Contains("unset CLAUDE_CONFIG_DIR;", spec.Arguments[^1], StringComparison.Ordinal);
        Assert.Contains("export HOME=\"${OCTOPUS_PROTECTED_ENV_", spec.Arguments[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(home, spec.Arguments[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void PlanConditionalAgent_preserves_forced_account_environment_and_evidence()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }
        var planner = new TerminalLaunchPlanner(new FakeResolver(), new ShellCommandBuilder(), new FakeEnvironment());
        var accountDirectory = Path.Combine(Path.GetTempPath(), "conditional work account");
        var forcedValues = new Dictionary<string, string> { ["CLAUDE_CONFIG_DIR"] = accountDirectory };
        var attached = new AgentCommand(
            "claude",
            ["--mcp-config", "/tmp/attached.json"],
            new Dictionary<string, string>(),
            ForceEnvironment: ["CLAUDE_CONFIG_DIR"],
            ForceEnvironmentValues: forcedValues);
        var detached = new AgentCommand(
            "claude",
            [],
            new Dictionary<string, string>(),
            ForceEnvironment: ["CLAUDE_CONFIG_DIR"],
            ForceEnvironmentValues: forcedValues);

        var spec = planner.PlanConditionalAgent(attached, detached, "/tmp/scanned-claude", [], Path.GetTempPath());
        var ordinary = planner.PlanAgent(attached, Path.GetTempPath());

        Assert.Equal(ordinary.AccountDirectory, spec.AccountDirectory);
        Assert.Equal(accountDirectory, spec.AccountDirectory);
        Assert.Contains("export CLAUDE_CONFIG_DIR=\"${OCTOPUS_PROTECTED_ENV_", spec.Arguments[^1], StringComparison.Ordinal);
        Assert.DoesNotContain(accountDirectory, spec.Arguments[^1], StringComparison.Ordinal);
    }

    [Fact]
    public void PlanConditionalAgent_keeps_secrets_out_of_command_line_and_falls_back_on_non_posix_shells()
    {
        const string secret = "synthetic-conditional-token";
        var attached = new AgentCommand(
            "claude",
            ["--mcp-config", "/tmp/cfg.json", "hello world"],
            new Dictionary<string, string>
            {
                ["OCTOPUS_COLLAB_URL"] = "http://127.0.0.1:1234/mcp",
                ["OCTOPUS_COLLAB_TOKEN"] = secret,
                ["OCTOPUS_ITEM_ID"] = "item-1",
            },
            ["ANTHROPIC_API_KEY"]);
        var detached = new AgentCommand("claude", ["hello world"], new Dictionary<string, string>(), ["ANTHROPIC_API_KEY"]);
        var unsetVars = new[] { "OCTOPUS_COLLAB_URL", "OCTOPUS_COLLAB_TOKEN", "OCTOPUS_ITEM_ID" };

        if (!OperatingSystem.IsWindows())
        {
            var posixPlanner = new TerminalLaunchPlanner(new FakeResolver(), new ShellCommandBuilder(), new DirtyEnvironment());
            Assert.True(posixPlanner.SupportsConditionalAgentLaunch());
            Assert.False(posixPlanner.SupportsConditionalAgentLaunch("/opt/fish"));
            var spec = posixPlanner.PlanConditionalAgent(attached, detached, "/opt/bin/claude", unsetVars, Path.GetTempPath());
            var cmd = spec.Arguments[^1];
            Assert.Contains("\\command -v -- claude", cmd, StringComparison.Ordinal);
            Assert.Contains("-ef /opt/bin/claude", cmd, StringComparison.Ordinal);
            Assert.Contains("unset _oct_p OCTOPUS_COLLAB_URL OCTOPUS_COLLAB_TOKEN OCTOPUS_ITEM_ID;", cmd, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, cmd, StringComparison.Ordinal);
            Assert.Equal(secret, spec.Environment["OCTOPUS_COLLAB_TOKEN"]);

            var fishFallback = posixPlanner.PlanConditionalAgent(attached, detached, "/opt/bin/claude", unsetVars, Path.GetTempPath(), "/opt/fish");
            Assert.False(fishFallback.Environment.ContainsKey("OCTOPUS_COLLAB_TOKEN"));
            Assert.DoesNotContain("--mcp-config", fishFallback.Arguments[^1], StringComparison.Ordinal);
        }

        var pwshPlanner = new TerminalLaunchPlanner(new PowerShellFakeResolver(), new ShellCommandBuilder(), new FakeEnvironment());
        Assert.False(pwshPlanner.SupportsConditionalAgentLaunch());
        var fallback = pwshPlanner.PlanConditionalAgent(attached, detached, "/opt/bin/claude", unsetVars, Path.GetTempPath());
        Assert.False(fallback.Environment.ContainsKey("OCTOPUS_COLLAB_TOKEN"));
        Assert.DoesNotContain("--mcp-config", fallback.Arguments[^1], StringComparison.Ordinal);
    }

    private sealed class PowerShellFakeResolver : IShellResolver
    {
        private static readonly ShellInfo Pwsh = new(@"C:\Program Files\PowerShell\7\pwsh.exe", "pwsh", ShellKind.PowerShell);
        public ShellInfo GetDefaultShell() => Pwsh;
        public ShellInfo? Describe(string path) => null;
        public IReadOnlyList<string> GetInteractiveArguments(ShellInfo shell) => ["-NoLogo"];
        public IReadOnlyList<string> GetCommandArguments(ShellInfo shell, string commandLine) => ["-NoLogo", "-Command", commandLine];
    }

    private sealed class DirtyEnvironment : ITerminalEnvironment
    {
        public IReadOnlyDictionary<string, string> Build(IReadOnlyDictionary<string, string>? extra = null)
        {
            var result = new Dictionary<string, string>
            {
                ["TERM"] = "xterm-256color",
                ["ANTHROPIC_API_KEY"] = "sk-ant-from-process",
                ["CLAUDE_CONFIG_DIR"] = "/stray/dir",
            };
            if (extra is not null) foreach (var (k, v) in extra) result[k] = v;
            return result;
        }
    }
}
