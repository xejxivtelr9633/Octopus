using System.Diagnostics;
using System.Text;
using Octopus.Core.Terminals;
using Octopus.Platform;
using Octopus.Platform.Unix;
using Octopus.Terminal.Avalonia.CommandBlocks;
using Octopus.Terminal.ShellIntegration;
using TKCode.Terminal.Core;
using Xunit;

namespace Octopus.Terminal.Tests;

/// <summary>Regression tests for Issue #67 (OSC 133/633 shell integration scripts, command block store, folding &amp; failed-command jump).</summary>
public sealed class TerminalShellIntegrationTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("octopus-shell-int-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    /// <summary>A fact that only runs when a real shell binary exists on a Unix host.</summary>
    private sealed class ShellFactAttribute : FactAttribute
    {
        public ShellFactAttribute(string shellPath,
            [System.Runtime.CompilerServices.CallerFilePath] string? sourceFilePath = null,
            [System.Runtime.CompilerServices.CallerLineNumber] int sourceLineNumber = -1)
            : base(sourceFilePath, sourceLineNumber)
        {
            if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux()) Skip = "Unix only";
            else if (!File.Exists(shellPath)) Skip = $"{shellPath} not installed";
        }
    }

    /// <summary>Runs a shell with a fully replaced environment, feeds stdin, returns merged output.</summary>
    private static string RunShell(string file, IEnumerable<string> args, string stdin, IReadOnlyDictionary<string, string> env)
    {
        var psi = new ProcessStartInfo(file)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var arg in args) psi.ArgumentList.Add(arg);
        psi.Environment.Clear();
        foreach (var kv in env) psi.Environment[kv.Key] = kv.Value;

        using var process = Process.Start(psi)!;
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is not null) stdout.Append(e.Data).Append('\n'); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) stderr.Append(e.Data).Append('\n'); };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        process.StandardInput.Write(stdin);
        process.StandardInput.Close();
        if (!process.WaitForExit(milliseconds: 20_000))
        {
            process.Kill();
            throw new InvalidOperationException($"shell timed out: {stderr}");
        }
        process.WaitForExit();
        return stdout.Append(stderr).ToString();
    }

    private static Dictionary<string, string> MinimalEnv(string home) => new()
    {
        ["HOME"] = home,
        ["TERM"] = "xterm",
        ["PATH"] = "/usr/bin:/bin",
    };

    [Fact]
    public void Issue67_ShellIntegrationPlanner_EnrichesZshBashFishAndPowerShell()
    {
        var baseSpec = new LaunchSpec("/bin/zsh", ["-l"], _root, new Dictionary<string, string>());

        var zsh = ShellIntegrationPlanner.Enrich(new ShellInfo("/bin/zsh", "zsh", ShellKind.Posix), baseSpec, _root);
        Assert.True(zsh.Environment.TryGetValue("ZDOTDIR", out var zdotdir));
        Assert.True(File.Exists(Path.Combine(zdotdir!, ".zshenv")));
        Assert.True(File.Exists(Path.Combine(zdotdir!, "octopus-integration.zsh")));

        var bash = ShellIntegrationPlanner.Enrich(new ShellInfo("/bin/bash", "bash", ShellKind.Posix), baseSpec, _root);
        Assert.Equal("--init-file", bash.Arguments[0]);
        Assert.True(File.Exists(bash.Arguments[1]));

        var fish = ShellIntegrationPlanner.Enrich(new ShellInfo("/usr/bin/fish", "fish", ShellKind.Fish), baseSpec, _root);
        Assert.Contains("-C", fish.Arguments);

        var pwsh = ShellIntegrationPlanner.Enrich(new ShellInfo("pwsh", "pwsh", ShellKind.PowerShell), baseSpec, _root);
        Assert.Contains("-NoExit", pwsh.Arguments);
    }

    [Fact]
    public void Issue67_CommandBlockStore_TracksOsc133AndOsc633BlocksFoldingAndFailedJump()
    {
        var store = new TerminalCommandBlockStore();
        Assert.False(store.HasBlocks);

        // Command 1: succeeds (exit 0) via OSC 133
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.PromptStart, true, null, null, null), 10);
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("133;E;echo ok"), 10);
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.OutputStart, true, null, null, null), 11);
        store.UpdateActiveEndRow(14);
        store.OnSemanticPrompt(new SemanticPromptEvent(SemanticPromptKind.CommandEnd, true, 0, null, null), 15);

        // Command 2: fails (exit 2) via OSC 633
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("633;A"), 15);
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("633;E;npm test;nonce123"), 15);
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("633;C"), 16);
        store.UpdateActiveEndRow(22);
        store.OnUnknownOsc(Encoding.UTF8.GetBytes("633;D;2"), 23);

        var blocks = store.SnapshotAll();
        Assert.Equal(2, blocks.Count);
        Assert.True(blocks[0].IsSucceeded);
        Assert.Equal("echo ok", blocks[0].CommandLine);

        Assert.True(blocks[1].IsFailed);
        Assert.Equal(2, blocks[1].ExitCode);
        Assert.Equal("npm test", blocks[1].CommandLine);

        // Toggle collapse on block 2
        Assert.True(store.ToggleCollapse(blocks[1].Id));
        Assert.True(store.FindById(blocks[1].Id)!.IsCollapsed);

        // Find previous failed command from row 30 jumps to block 2 (prompt row 15)
        var prevFailed = store.FindPreviousFailedBlock(30);
        Assert.NotNull(prevFailed);
        Assert.Equal(blocks[1].Id, prevFailed!.Id);
        Assert.Equal(15, prevFailed.PromptRow);

        // Full reset clears all blocks
        store.Clear();
        Assert.False(store.HasBlocks);
    }

    [ShellFact("/bin/bash")]
    public void Issue117_BashInitFile_DoesNotSourceBashrcTwice()
    {
        var home = Path.Combine(_root, "bash-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bash_profile"),
            ". \"$HOME/.bashrc\"\necho PROFILE >> \"$HOME/counts.txt\"\n");
        File.WriteAllText(Path.Combine(home, ".bashrc"), "echo BASHRC >> \"$HOME/counts.txt\"\n");

        var spec = ShellIntegrationPlanner.Enrich(
            new ShellInfo("/bin/bash", "bash", ShellKind.Posix),
            new LaunchSpec("/bin/bash", [], _root, MinimalEnv(home)), _root);
        RunShell("/bin/bash", spec.Arguments.Concat(["-i"]), "exit\n", spec.Environment);

        Assert.Equal(["BASHRC", "PROFILE"], File.ReadAllLines(Path.Combine(home, "counts.txt")));
    }

    [ShellFact("/bin/bash")]
    public void Issue117_BashInitFile_SourcesBashrcWhenNoLoginFile()
    {
        var home = Path.Combine(_root, "bash-home-rc-only");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bashrc"), "echo BASHRC >> \"$HOME/counts.txt\"\n");

        var spec = ShellIntegrationPlanner.Enrich(
            new ShellInfo("/bin/bash", "bash", ShellKind.Posix),
            new LaunchSpec("/bin/bash", [], _root, MinimalEnv(home)), _root);
        RunShell("/bin/bash", spec.Arguments.Concat(["-i"]), "exit\n", spec.Environment);

        Assert.Equal(["BASHRC"], File.ReadAllLines(Path.Combine(home, "counts.txt")));
    }

    [ShellFact("/bin/bash")]
    public void Issue106_Bash_PromptCommandSeesRealExitCode()
    {
        var home = Path.Combine(_root, "bash-home-pc");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bashrc"),
            "PROMPT_COMMAND='printf \"ec=%s\\n\" \"$?\" >> \"$HOME/ec.log\"'\n");

        var spec = ShellIntegrationPlanner.Enrich(
            new ShellInfo("/bin/bash", "bash", ShellKind.Posix),
            new LaunchSpec("/bin/bash", [], _root, MinimalEnv(home)), _root);
        RunShell("/bin/bash", spec.Arguments.Concat(["-i"]), "false\necho hi\nexit\n", spec.Environment);

        var codes = File.ReadAllLines(Path.Combine(home, "ec.log"));
        Assert.Contains("ec=1", codes);
        Assert.Contains("ec=0", codes);
    }

    [ShellFact("/bin/bash")]
    public void Issue106_Bash_UserDebugTrapKeepsFiring()
    {
        var home = Path.Combine(_root, "bash-home-trap");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bashrc"),
            "trap 'echo tick >> \"$HOME/trap.log\"' DEBUG\n");

        var spec = ShellIntegrationPlanner.Enrich(
            new ShellInfo("/bin/bash", "bash", ShellKind.Posix),
            new LaunchSpec("/bin/bash", [], _root, MinimalEnv(home)), _root);
        var output = RunShell("/bin/bash", spec.Arguments.Concat(["-i"]), "false\necho hi\nexit\n", spec.Environment);

        // The user's DEBUG trap must keep firing for commands after the integration installs its own.
        Assert.True(File.Exists(Path.Combine(home, "trap.log")), "user DEBUG trap never ran");
        Assert.True(File.ReadAllLines(Path.Combine(home, "trap.log")).Length >= 3);
        // The integration still reports command start/end with the real exit code.
        Assert.Contains("\u001b]133;D;1\u0007", output);
        Assert.Contains("\u001b]133;D;0\u0007", output);
    }

    [ShellFact("/bin/bash")]
    public void Issue106_Bash_PromptCommandArrayEntriesRunOnceWithTheOriginalStatus()
    {
        var bash = new UnixExecutableLocator().FindAll("bash", Environment.GetEnvironmentVariable("PATH")).FirstOrDefault() ?? "/bin/bash";
        var probe = RunShell(bash, ["-c", "echo ${BASH_VERSINFO[0]}.${BASH_VERSINFO[1]}"], "", MinimalEnv(_root));
        Assert.SkipUnless(Version.Parse(probe.Trim()) >= new Version(5, 1), "PROMPT_COMMAND arrays require Bash 5.1 or later.");

        var home = Path.Combine(_root, "bash-home-pc-array");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bashrc"),
            "PROMPT_COMMAND=('printf \"one=%s\\n\" \"$?\" >> \"$HOME/pc.log\"' 'printf \"two=%s\\n\" \"$?\" >> \"$HOME/pc.log\"')\n");

        var spec = ShellIntegrationPlanner.Enrich(
            new ShellInfo(bash, "bash", ShellKind.Posix),
            new LaunchSpec(bash, [], _root, MinimalEnv(home)), _root);
        // Discard the initial prompt so the log covers exactly three commands.
        var output = RunShell(bash, spec.Arguments.Concat(["-i"]), ": > \"$HOME/pc.log\"\nfalse\n/bin/sh -c 'exit 7'\nexit\n", spec.Environment);

        Assert.Equal(["one=0", "two=0", "one=1", "two=1", "one=7", "two=7"], File.ReadAllLines(Path.Combine(home, "pc.log")));
        Assert.Contains("\u001b]133;D;7\u0007", output);
    }

    [ShellFact("/bin/zsh")]
    public void Issue107_Zsh_ZshenvRuntimeZdotdirIsHonored()
    {
        var home = Path.Combine(_root, "zsh-home");
        var myzsh = Path.Combine(home, "myzsh");
        Directory.CreateDirectory(myzsh);
        File.WriteAllText(Path.Combine(home, ".zshenv"), "export ZDOTDIR=\"$HOME/myzsh\"\n");
        File.WriteAllText(Path.Combine(myzsh, ".zshrc"),
            "echo MYZSHRC >> \"$HOME/rc.log\"\n" +
            "__user_precmd() { printf 'user-ec=%s\\n' \"$?\" >> \"$HOME/ec.log\" }\n" +
            "precmd_functions+=(__user_precmd)\n");
        File.WriteAllText(Path.Combine(home, ".zshrc"), "echo HOMERC >> \"$HOME/rc.log\"\n");

        var spec = ShellIntegrationPlanner.Enrich(
            new ShellInfo("/bin/zsh", "zsh", ShellKind.Posix),
            new LaunchSpec("/bin/zsh", ["-l"], _root, MinimalEnv(home)), _root);
        var output = RunShell("/bin/zsh", ["-i", "+Z"], "false\necho hi\nexit\n", spec.Environment);

        // The user's real rc ran exactly once; the fallback HOME/.zshrc did not.
        Assert.Equal(["MYZSHRC"], File.ReadAllLines(Path.Combine(home, "rc.log")));
        // Integration hooks emit OSC 133 and the user's precmd still sees the real $?.
        Assert.Contains("\u001b]133;D;1\u0007", output);
        Assert.Contains("\u001b]133;E;echo hi\u0007", output);
        Assert.Contains("user-ec=1", File.ReadAllLines(Path.Combine(home, "ec.log")));
    }

    [ShellFact("/bin/zsh")]
    public void Issue107_Zsh_HistfileStaysInUserZdotdir()
    {
        var home = Path.Combine(_root, "zsh-home-hist");
        var myzsh = Path.Combine(home, "myzsh");
        Directory.CreateDirectory(myzsh);
        File.WriteAllText(Path.Combine(home, ".zshenv"), "export ZDOTDIR=\"$HOME/myzsh\"\n");
        File.WriteAllText(Path.Combine(myzsh, ".zshrc"), "echo MYZSHRC >> \"$HOME/rc.log\"\n");

        var spec = ShellIntegrationPlanner.Enrich(
            new ShellInfo("/bin/zsh", "zsh", ShellKind.Posix),
            new LaunchSpec("/bin/zsh", ["-l"], _root, MinimalEnv(home)), _root);
        var output = RunShell("/bin/zsh", ["-i", "-c", "echo \"HF=$HISTFILE\""], "", spec.Environment);

        var hf = output.Split('\n').FirstOrDefault(l => l.StartsWith("HF=", StringComparison.Ordinal));
        Assert.NotNull(hf);
        // HISTFILE must not live inside the Octopus ZDOTDIR proxy/cache directory.
        Assert.False(hf.StartsWith($"HF={spec.Environment["OCTOPUS_ZDOTDIR"]}/", StringComparison.Ordinal),
            $"HISTFILE points into the Octopus cache dir: {hf}");
        Assert.Equal(["MYZSHRC"], File.ReadAllLines(Path.Combine(home, "rc.log")));
    }

    [ShellFact("/bin/zsh")]
    public void Issue107_Zsh_EnvironmentZdotdirIsHonored()
    {
        var home = Path.Combine(_root, "zsh-home-env");
        var myzsh = Path.Combine(home, "myzsh");
        Directory.CreateDirectory(myzsh);
        File.WriteAllText(Path.Combine(myzsh, ".zshrc"), "echo MYZSHRC >> \"$HOME/rc.log\"\n");
        File.WriteAllText(Path.Combine(home, ".zshrc"), "echo HOMERC >> \"$HOME/rc.log\"\n");

        var env = MinimalEnv(home);
        env["ZDOTDIR"] = myzsh; // ZDOTDIR already in the process environment at launch
        var spec = ShellIntegrationPlanner.Enrich(
            new ShellInfo("/bin/zsh", "zsh", ShellKind.Posix),
            new LaunchSpec("/bin/zsh", ["-l"], _root, env), _root);
        Assert.Equal(myzsh, spec.Environment["OCTOPUS_ORIG_ZDOTDIR"]);

        RunShell("/bin/zsh", ["-i", "+Z"], "exit\n", spec.Environment);
        Assert.Equal(["MYZSHRC"], File.ReadAllLines(Path.Combine(home, "rc.log")));
    }
}
