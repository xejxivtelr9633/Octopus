using System.Text;
using Octopus.Core.Agents;
using Octopus.Core.Terminals;
using Octopus.Platform;

namespace Octopus.Terminal;

/// <summary>Plans shell and agent launches from the platform services. Pure: it starts nothing.</summary>
public sealed class TerminalLaunchPlanner(
    IShellResolver shells,
    IShellCommandBuilder commandBuilder,
    ITerminalEnvironment environment,
    IExecutableLocator? locator = null) : ITerminalLaunchPlanner
{
    private const string ProtectedEnvironmentVariablePrefix = "OCTOPUS_PROTECTED_ENV_";

    /// <inheritdoc />
    public LaunchSpec PlanShell(string? workingDirectory, string? shellPath = null) =>
        PlanShell(workingDirectory, shellPath, enableShellIntegration: false, scriptRoot: null);

    /// <inheritdoc />
    public LaunchSpec PlanShell(string? workingDirectory, string? shellPath, bool enableShellIntegration, string? scriptRoot)
    {
        var shell = ResolveShell(shellPath);
        var resolvedDirectory = ResolveDirectory(workingDirectory);
        var spec = new LaunchSpec(
            shell.Path,
            shells.GetInteractiveArguments(shell, resolvedDirectory),
            resolvedDirectory,
            environment.Build());
        if (enableShellIntegration && !string.IsNullOrWhiteSpace(scriptRoot))
        {
            spec = ShellIntegration.ShellIntegrationPlanner.Enrich(shell, spec, scriptRoot);
        }
        return spec;
    }

    /// <inheritdoc />
    public LaunchSpec PlanCommand(
        string commandLine,
        string? workingDirectory,
        IReadOnlyDictionary<string, string>? environmentOverrides = null,
        string? shellPath = null)
    {
        var shell = ResolveShell(shellPath);
        var resolvedDirectory = ResolveDirectory(workingDirectory);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var builtEnv = new Dictionary<string, string>(environment.Build(environmentOverrides), comparer);
        var wrapped = commandBuilder.WrapWorkingDirectory(commandLine, shell.Kind, resolvedDirectory);
        return new LaunchSpec(
            shell.Path,
            shells.GetCommandArguments(shell, wrapped),
            resolvedDirectory,
            builtEnv);
    }

    /// <inheritdoc />
    public LaunchSpec PlanAgent(AgentCommand command, string? workingDirectory, string? shellPath = null)
    {
        var shell = ResolveShell(shellPath);
        var resolvedDirectory = ResolveDirectory(workingDirectory);
        var commandLine = commandBuilder.Build(command.Executable, command.Arguments, shell.Kind);
        var (builtEnv, wrappedCommandLine, launchedAccountDirectory) = ApplyAgentEnvironment(command, shell, commandLine);
        // Re-apply the target folder inside the login/interactive shell so /etc/profile (Git Bash), $PROFILE
        // (PowerShell), ~/.bashrc / ~/.zshrc, or packaged shell launchers cannot leave the agent in C:\Users\...
        wrappedCommandLine = commandBuilder.WrapWorkingDirectory(wrappedCommandLine, shell.Kind, resolvedDirectory);
        return new LaunchSpec(
            shell.Path,
            shells.GetCommandArguments(shell, wrappedCommandLine),
            resolvedDirectory,
            builtEnv,
            AccountDirectory: launchedAccountDirectory);
    }

    private (IReadOnlyDictionary<string, string> Environment, string CommandLine, string? AccountDirectory) ApplyAgentEnvironment(
        AgentCommand command,
        ShellInfo shell,
        string commandLine,
        bool protectShellEnvironmentValues = false)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var builtEnv = new Dictionary<string, string>(environment.Build(command.Environment), comparer);
        var unsets = new List<string>(command.UnsetEnvironment ?? []);
        var shellSetEnv = new Dictionary<string, string>(comparer);
        var useProtectedEnvironmentReferences = protectShellEnvironmentValues && shell.Kind == ShellKind.Posix;
        var protectedShellSetEnv = useProtectedEnvironmentReferences ? new List<(string Name, string ValueVariable)>() : null;
        var protectedShellSetIndex = useProtectedEnvironmentReferences ? new Dictionary<string, int>(comparer) : null;
        var reservedShellTargetNames = new HashSet<string>(command.ForceEnvironment ?? [], comparer);
        string? launchedAccountDirectory = null;

        var defaultAccountUnset = false;
        string? defaultAccountHome = null;
        if (command.DefaultAccountEnvironment is { Length: > 0 } defaultEnv
            && command.DefaultAccountDirectory is { Length: > 0 } defaultDirectory)
        {
            // Claude reads ~/.claude.json only while CLAUDE_CONFIG_DIR is unset. An explicit default selection always
            // unsets it after startup files run, even when the inherited value names the same directory: pointing the
            // variable at ~/.claude redirects authentication to ~/.claude/.claude.json instead.
            if (!unsets.Contains(defaultEnv, comparer))
            {
                unsets.Add(defaultEnv);
            }
            defaultAccountUnset = true;
            launchedAccountDirectory = defaultDirectory;
            defaultAccountHome = HomeOfDirectory(defaultDirectory);
        }

        // Remove from the parent PTY environment AND unset/re-export inside the interactive login shell so ~/.zshrc
        // or $PROFILE cannot re-inject API keys or overwrite the isolated account directory variable.
        if (unsets.Count > 0)
        {
            var filtered = new Dictionary<string, string>(comparer);
            foreach (var (k, v) in builtEnv) filtered[k] = v;
            foreach (var name in unsets)
            {
                var resetDefaultAccount = defaultAccountUnset && comparer.Equals(name, command.DefaultAccountEnvironment);
                if (!resetDefaultAccount && command.Environment.ContainsKey(name))
                {
                    continue;
                }
                filtered.Remove(name);
            }
            builtEnv = filtered;
        }
        var environmentBeforeShellTransfers = new Dictionary<string, string>(builtEnv, comparer);
        if (unsets.Count > 0)
        {
            foreach (var (k, v) in FilterCommandLineSafeEnvironment(command.Environment))
            {
                if (defaultAccountUnset && comparer.Equals(k, command.DefaultAccountEnvironment))
                {
                    continue;
                }
                SetShellEnvironmentValue(k, v);
            }
        }
        if (command.ForceEnvironment is { Count: > 0 } forced)
        {
            // An explicit account directory is re-exported after startup files so a shell profile cannot replace it.
            // When the inherited environment has no value (absent, empty or whitespace), the compiler supplies the
            // selected account directory and this plan records the value that the shell command actually establishes.
            foreach (var name in forced)
            {
                if (defaultAccountUnset && comparer.Equals(name, command.DefaultAccountEnvironment))
                {
                    continue;
                }
                string? value = null;
                if (TryGetNonBlank(environmentBeforeShellTransfers, name, comparer, out var built))
                {
                    value = built;
                }
                else if (command.ForceEnvironmentValues is { } values
                    && TryGetNonBlank(values, name, comparer, out var forcedValue))
                {
                    value = forcedValue;
                    launchedAccountDirectory = forcedValue;
                }
                if (value is not null)
                {
                    SetShellEnvironmentValue(name, value);
                }
            }
        }
        if (defaultAccountHome is not null)
        {
            // A real interactive startup file can change HOME after the parent environment is fixed. The explicit
            // default account's auth file lives under the account home, so restore that home for the agent command;
            // otherwise the child would read a different ~/.claude.json than the receipt claims.
            var homeNames = OperatingSystem.IsWindows()
                ? new[] { "USERPROFILE", "HOME" }
                : new[] { "HOME" };
            foreach (var name in homeNames)
            {
                builtEnv[name] = defaultAccountHome;
                SetShellEnvironmentValue(name, defaultAccountHome);
            }
        }
        if (unsets.Count > 0 || shellSetEnv.Count > 0 || protectedShellSetEnv?.Count > 0)
        {
            commandLine = protectedShellSetEnv is not null
                ? WrapProtectedPosixEnvironment(commandLine, unsets, protectedShellSetEnv)
                : commandBuilder.WrapEnvironment(
                    commandLine,
                    shell.Kind,
                    unsets.Count > 0 ? unsets : null,
                    shellSetEnv.Count > 0 ? shellSetEnv : null);
        }
        return (builtEnv, commandLine, launchedAccountDirectory);

        void SetShellEnvironmentValue(string name, string value)
        {
            if (protectedShellSetEnv is null || protectedShellSetIndex is null)
            {
                shellSetEnv[name] = value;
                return;
            }
            if (!IsValidPosixEnvName(name))
            {
                return;
            }
            if (protectedShellSetIndex.TryGetValue(name, out var assignmentIndex))
            {
                builtEnv[protectedShellSetEnv[assignmentIndex].ValueVariable] = value;
                return;
            }

            var suffix = 0;
            string valueVariable;
            do
            {
                valueVariable = ProtectedEnvironmentVariablePrefix + suffix.ToString(System.Globalization.CultureInfo.InvariantCulture);
                suffix++;
            } while (builtEnv.ContainsKey(valueVariable)
                || unsets.Contains(valueVariable, comparer)
                || reservedShellTargetNames.Contains(valueVariable));
            builtEnv[valueVariable] = value;
            protectedShellSetIndex[name] = protectedShellSetEnv.Count;
            protectedShellSetEnv.Add((name, valueVariable));
        }
    }

    private static string WrapProtectedPosixEnvironment(
        string commandLine,
        IReadOnlyList<string> unsetVariables,
        IReadOnlyList<(string Name, string ValueVariable)> setVariables)
    {
        var unsets = unsetVariables.Where(IsValidPosixEnvName).Distinct(StringComparer.Ordinal).ToList();
        var sets = setVariables
            .Where(variable => IsValidPosixEnvName(variable.Name) && IsValidPosixEnvName(variable.ValueVariable))
            .ToList();
        var builder = new StringBuilder();
        if (unsets.Count > 0)
        {
            builder.Append("unset");
            foreach (var name in unsets) builder.Append(' ').Append(name);
            builder.Append("; ");
        }
        foreach (var (name, valueVariable) in sets)
        {
            builder.Append("export ").Append(name).Append("=\"${").Append(valueVariable).Append("}\"; ");
        }
        if (sets.Count > 0)
        {
            builder.Append("unset");
            foreach (var valueVariable in sets.Select(variable => variable.ValueVariable).Distinct(StringComparer.Ordinal))
            {
                builder.Append(' ').Append(valueVariable);
            }
            builder.Append("; ");
        }
        return builder.Append(commandLine).ToString();
    }

    private static string? HomeOfDirectory(string directory)
    {
        var trimmed = directory.TrimEnd('/', '\\');
        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrWhiteSpace(parent) ? null : parent;
    }

    private static bool TryGetNonBlank(
        IReadOnlyDictionary<string, string> environment,
        string name,
        StringComparer comparer,
        out string value)
    {
        if (environment.TryGetValue(name, out value!) && !string.IsNullOrWhiteSpace(value))
        {
            return true;
        }
        if (!ReferenceEquals(comparer, StringComparer.Ordinal))
        {
            foreach (var (key, candidate) in environment)
            {
                if (comparer.Equals(key, name))
                {
                    value = candidate;
                    return !string.IsNullOrWhiteSpace(candidate);
                }
            }
        }
        value = "";
        return false;
    }

    /// <inheritdoc />
    public bool SupportsConditionalAgentLaunch(string? shellPath = null) =>
        !OperatingSystem.IsWindows() && ResolveShell(shellPath).Kind == ShellKind.Posix;

    /// <inheritdoc />
    public LaunchSpec PlanConditionalAgent(
        AgentCommand attachedCommand,
        AgentCommand detachedCommand,
        string expectedExecutablePath,
        IReadOnlyList<string> detachedUnsetVariables,
        string? workingDirectory,
        string? shellPath = null)
    {
        var shell = ResolveShell(shellPath);
        if (OperatingSystem.IsWindows() || shell.Kind != ShellKind.Posix || string.IsNullOrWhiteSpace(expectedExecutablePath))
        {
            return PlanAgent(detachedCommand, workingDirectory, shellPath);
        }

        var resolvedDirectory = ResolveDirectory(workingDirectory);
        var commandLine = BuildPosixConditionalInvocation(
            attachedCommand,
            detachedCommand,
            expectedExecutablePath,
            detachedUnsetVariables);
        var (builtEnv, wrappedCommandLine, launchedAccountDirectory) = ApplyAgentEnvironment(
            attachedCommand,
            shell,
            commandLine,
            protectShellEnvironmentValues: true);
        wrappedCommandLine = commandBuilder.WrapWorkingDirectory(wrappedCommandLine, shell.Kind, resolvedDirectory);
        return new LaunchSpec(
            shell.Path,
            shells.GetCommandArguments(shell, wrappedCommandLine),
            resolvedDirectory,
            builtEnv,
            AccountDirectory: launchedAccountDirectory);
    }

    private string BuildPosixConditionalInvocation(
        AgentCommand attachedCommand,
        AgentCommand detachedCommand,
        string expectedExecutablePath,
        IReadOnlyList<string> detachedUnsetVariables)
    {
        // Evaluate what the bare command actually selects AFTER login startup, cd, and environment wrapping, inside
        // the exact same interactive login shell. Reject aliases (start with "alias "), functions/builtins (no '/'),
        // non-files, non-executables, and any file whose inode/device differs from the scanned binary.
        var exeLiteral = commandBuilder.Quote(detachedCommand.Executable, ShellKind.Posix);
        var expectedLiteral = commandBuilder.Quote(expectedExecutablePath, ShellKind.Posix);
        // Use `\command --` in the verified match branch so even a syntactic alias for the bare name cannot cause a
        // parse error in the untaken branch; keep the detached branch unmodified so aliases/functions run normally.
        var attachedExec = "\\command -- " + commandBuilder.Build(attachedCommand.Executable, attachedCommand.Arguments, ShellKind.Posix);
        var detachedExec = commandBuilder.Build(detachedCommand.Executable, detachedCommand.Arguments, ShellKind.Posix);

        var unsetNames = new List<string> { "_oct_p" };
        foreach (var name in detachedUnsetVariables)
        {
            if (IsValidPosixEnvName(name) && !unsetNames.Contains(name, StringComparer.Ordinal))
            {
                unsetNames.Add(name);
            }
        }
        var detachedUnset = "unset " + string.Join(' ', unsetNames) + "; ";

        return $"_oct_p=$(\\command -v -- {exeLiteral} 2>/dev/null || true); "
            + "case \"$_oct_p\" in alias\\ *) _oct_p='' ;; */*) ;; *) _oct_p='' ;; esac; "
            + $"if [ -n \"$_oct_p\" ] && [ -f \"$_oct_p\" ] && [ -x \"$_oct_p\" ] && [ \"$_oct_p\" -ef {expectedLiteral} ]; then "
            + $"unset _oct_p; {attachedExec}; "
            + $"else {detachedUnset}{detachedExec}; fi";
    }

    private static bool IsValidPosixEnvName(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (!(name[0] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or '_')) return false;
        for (var i = 1; i < name.Length; i++)
        {
            if (!(name[i] is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_')) return false;
        }
        return true;
    }

    /// <inheritdoc />
    public LaunchSpec PlanRemoteShell(string host, string? remoteDirectory, string? shellPath = null, IReadOnlyList<string>? sshOptions = null)
    {
        // ssh is started directly, with its arguments as they are: no shell in between, so no quoting for the shell's dialect.
        var options = sshOptions ?? [];
        var built = environment.Build();
        var ssh = FindSsh(built);
        return new LaunchSpec(
            ssh,
            [.. options, "-t", "--", host, RemoteShellCommand(remoteDirectory)],
            ResolveDirectory(null),
            built);
    }

    /// <inheritdoc />
    public LaunchSpec PlanMoshShell(string host, string? remoteDirectory)
    {
        // mosh quotes each word of the command for the host, so the script goes as one argument to sh.
        var built = environment.Build();
        return new LaunchSpec(
            FindProgram("mosh", built),
            ["--", host, "sh", "-c", RemoteShellCommand(remoteDirectory)],
            ResolveDirectory(null),
            built);
    }

    /// <inheritdoc />
    public LaunchSpec PlanTelnet(string host, int? port)
    {
        var built = environment.Build();
        return new LaunchSpec(
            FindProgram("telnet", built),
            port is { } number ? [host, number.ToString(System.Globalization.CultureInfo.InvariantCulture)] : [host],
            ResolveDirectory(null),
            built);
    }

    /// <summary>The ssh program: the one on the terminal's PATH when it can be found, otherwise "ssh" for the system to find.</summary>
    private string FindSsh(IReadOnlyDictionary<string, string> built) => FindProgram("ssh", built);

    private string FindProgram(string name, IReadOnlyDictionary<string, string> built)
    {
        var path = built.TryGetValue("PATH", out var value) ? value : null;
        return locator?.FindAll(name, path).FirstOrDefault() ?? name;
    }

    /// <summary>
    /// What ssh runs on the host: enter the folder, or say that it is missing and stay in the login folder, then start the
    /// login shell. Written for POSIX-style shells, which is what hosts run in practice.
    /// </summary>
    internal static string RemoteShellCommand(string? directory)
    {
        var enter = string.IsNullOrWhiteSpace(directory)
            ? ""
            : "cd -- " + RemotePath(directory.Trim()) + " || printf '%s\\n' 'Octopus: this folder is not on the host; the login folder is open instead.'; ";
        return enter + "exec $SHELL -l";
    }

    /// <summary>A path on the host: <c>~</c> stays for the host's shell to expand, the rest is quoted so nothing in it is read as shell syntax.</summary>
    private static string RemotePath(string path) =>
        path == "~" ? "~"
        : path.StartsWith("~/", StringComparison.Ordinal) ? "~/" + PosixQuote(path[2..])
        : PosixQuote(path);

    private static string PosixQuote(string text) => "'" + text.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    internal static IReadOnlyDictionary<string, string> FilterCommandLineSafeEnvironment(
        IReadOnlyDictionary<string, string> environment,
        StringComparer? comparer = null)
    {
        var hasSecret = false;
        foreach (var key in environment.Keys)
        {
            if (IsProcessOnlySecretVariable(key))
            {
                hasSecret = true;
                break;
            }
        }
        if (!hasSecret)
        {
            return environment;
        }
        var effectiveComparer = comparer
            ?? (OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var filtered = new Dictionary<string, string>(effectiveComparer);
        foreach (var (key, value) in environment)
        {
            if (!IsProcessOnlySecretVariable(key))
            {
                filtered[key] = value;
            }
        }
        return filtered;
    }

    private static bool IsProcessOnlySecretVariable(string name) =>
        string.Equals(name, "OCTOPUS_COLLAB_TOKEN", StringComparison.OrdinalIgnoreCase)
        || string.Equals(name, "OCTOPUS_SIGNAL_TOKEN", StringComparison.OrdinalIgnoreCase);

    private ShellInfo ResolveShell(string? shellPath) =>
        (string.IsNullOrWhiteSpace(shellPath) ? null : shells.Describe(shellPath)) ?? shells.GetDefaultShell();

    private static string ResolveDirectory(string? directory) =>
        !string.IsNullOrWhiteSpace(directory) && Directory.Exists(directory)
            ? Path.GetFullPath(directory)
            : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
}
