using System.Text.Json;
using System.Text.RegularExpressions;
using Octopus.Core.Agents;

namespace Octopus.Agents;

/// <summary>Everything besides the plain install: install options, removing, other versions and the user folder.</summary>
public sealed partial class AgentInstaller
{
    public async Task<IReadOnlyList<AgentInstallOption>> ListOptionsAsync(AgentDefinition definition, CancellationToken cancellationToken = default)
    {
        var options = new List<AgentInstallOption>();
        foreach (var hint in definition.Detect.InstallHints)
        {
            var command = hint.Command.Trim();
            var source = AgentSources.KindOf(hint);
            if (Uri.TryCreate(command, UriKind.Absolute, out var page) && (page.Scheme == Uri.UriSchemeHttps || page.Scheme == Uri.UriSchemeHttp))
            {
                options.Add(new AgentInstallOption(hint, source, null, null, page));
            }
            // A hint for another OS (PowerShell here, bash on Windows) is not an option at all.
            else if (ShellFor(hint) is not null)
            {
                var plan = await PlanAsync(definition.Id, [hint], cancellationToken).ConfigureAwait(false);
                options.Add(new AgentInstallOption(hint, source, plan, plan is null ? FirstWord(command) : null, null));
            }
        }
        return options;
    }

    public async Task<AgentInstallPlan?> PlanRemoveAsync(
        AgentDefinition definition, AgentInstallation installation, CancellationToken cancellationToken = default)
    {
        var source = AgentSources.Detect(definition, installation, _isWindows);
        return AgentSources.RemoveCommand(source) is { } command
            ? await PlanForSourceAsync(definition, installation, command, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task<AgentInstallPlan?> PlanVersionAsync(
        AgentDefinition definition, AgentInstallation installation, string version, CancellationToken cancellationToken = default)
    {
        var source = AgentSources.Detect(definition, installation, _isWindows);
        return AgentSources.VersionCommand(definition, source, version) is { } command
            ? await PlanForSourceAsync(definition, installation, command, cancellationToken).ConfigureAwait(false)
            : null;
    }

    public async Task<AgentInstallPlan?> PlanUserInstallAsync(
        AgentDefinition definition, string? version = null, CancellationToken cancellationToken = default)
    {
        if (_userPrefix is null) return null;
        var package = definition.Detect.InstallHints.Where(hint => AgentSources.KindOf(hint) == AgentSourceKind.Npm)
            .Select(AgentSources.PackageOf).FirstOrDefault(name => name is not null);
        if (package is null) return null;
        var source = new AgentSource(AgentSourceKind.Npm, package, _userPrefix);
        if (AgentSources.VersionCommand(definition, source, version ?? "latest") is not { } command) return null;
        var hint = new AgentInstallHint { Kind = "npm", Command = command };
        return await PlanManagedUpgradeAsync(definition.Id, new AgentUpgradeSource(AgentUpgradeManager.Npm, hint, package, _userPrefix), cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AgentRelease>?> ListReleasesAsync(
        AgentDefinition definition, AgentInstallation installation, CancellationToken cancellationToken = default)
    {
        try
        {
            if (AgentUpgradePlanner.FindSource(definition, installation, _isWindows) is { Manager: AgentUpgradeManager.Npm } npm)
            {
                // Ask npm rather than the public registry: the user may work against a mirror or a company registry.
                if (await FindUpgradeToolAsync(npm, cancellationToken).ConfigureAwait(false) is not { } tool) return null;
                string[] arguments = ["view", npm.Package, "versions", "time", "dist-tags", "--json",
                    .. Words(npm.Hint.Command).Where(IsRegistryOption)];
                var result = await RunPackageProbeAsync(tool, arguments, cancellationToken).ConfigureAwait(false);
                if (!result.Succeeded) return null;
                using var document = JsonDocument.Parse(result.StandardOutput);
                return AgentReleaseClient.Newest(AgentReleaseClient.ReadNpm(document.RootElement));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or JsonException)
        {
            return null;
        }

        var feed = AgentSources.FeedOf(definition, AgentSources.Detect(definition, installation, _isWindows));
        return feed is null || _releases is null
            ? null
            : await _releases.ListAsync(feed, NpmRegistry(), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The offer of an installation whose package manager cannot tell the newest version itself.</summary>
    private async Task<AgentUpgradeOffer?> CheckReleaseFeedAsync(
        AgentDefinition definition, AgentInstallation installation, CancellationToken cancellationToken)
    {
        if (_releases is null
            || AgentSources.FeedOf(definition, AgentSources.Detect(definition, installation, _isWindows)) is not { } feed
            || await _releases.ListAsync(feed, NpmRegistry(), cancellationToken).ConfigureAwait(false) is not [var newest, ..]
            || !AgentUpgradePlanner.IsNewerVersion(installation.Version, newest.Version))
        {
            return null;
        }
        var plan = await PlanUpgradeAsync(definition, installation, cancellationToken).ConfigureAwait(false);
        return plan is null ? null : new AgentUpgradeOffer(plan, newest.Version);
    }

    /// <summary>
    /// Plans a command for the package manager that owns <paramref name="installation"/>. For npm and Homebrew that is
    /// the very executable whose prefix holds the files, not the first one on PATH.
    /// </summary>
    private async Task<AgentInstallPlan?> PlanForSourceAsync(
        AgentDefinition definition, AgentInstallation installation, string command, CancellationToken cancellationToken)
    {
        if (AgentUpgradePlanner.FindSource(definition, installation, _isWindows) is { } managed)
        {
            var hint = new AgentInstallHint { Kind = managed.Hint.Kind, Command = command };
            return await PlanManagedUpgradeAsync(definition.Id, managed with { Hint = hint }, cancellationToken).ConfigureAwait(false);
        }
        return await PlanCommandAsync(definition.Id, command, cancellationToken).ConfigureAwait(false);
    }

    private Task<AgentInstallPlan?> PlanCommandAsync(string id, string command, CancellationToken cancellationToken) =>
        PlanAsync(id, [new AgentInstallHint { Kind = FirstWord(command), Command = command }], cancellationToken);

    private bool IsUserPrefix(string prefix) => _userPrefix is not null
        && string.Equals(prefix, _userPrefix, _isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>Points an npm command at the user folder. The path may contain spaces, so it is one argument, not text.</summary>
    private AgentInstallPlan? WithUserPrefix(AgentInstallPlan plan, string command, string[] arguments)
    {
        if (_userPrefix is not { } prefix) return null;
        if (_isWindows && prefix.AsSpan().IndexOfAny(UnsafeWindowsPathCharacters) >= 0) return null;
        command += " --prefix " + (_isWindows ? '"' + prefix + '"' : ShellQuote(prefix));
        return plan with
        {
            Hint = new AgentInstallHint { Kind = plan.Hint.Kind, Command = command },
            ShellArguments = [.. plan.ShellArguments.Take(plan.ShellArguments.Count - 1), command],
            DirectArguments = [.. arguments, "--prefix", prefix],
            Elevation = InstallElevation.None,
        };
    }

    /// <summary>Names the chosen registry in the command itself: the user sees it, and sudo does not drop it.</summary>
    private AgentInstallHint WithNpmRegistry(AgentInstallHint hint, IReadOnlyList<string> words) =>
        IsNpmGlobalInstall(words) && words[1] != "uninstall" && !words.Any(IsRegistryOption) && NpmRegistry() is { } registry
            ? new AgentInstallHint { Kind = hint.Kind, Command = hint.Command.Trim() + " --registry=" + registry }
            : hint;

    /// <summary>The chosen registry, or null. Anything but a plain web address is ignored: it ends up on a command line.</summary>
    private string? NpmRegistry() => _npmRegistry?.Invoke() is { Length: > 0 } registry && RegistryAddress().IsMatch(registry) ? registry : null;

    [GeneratedRegex(@"\Ahttps?://[A-Za-z0-9.-]+(?::[0-9]+)?(?:/[A-Za-z0-9./_-]*)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegistryAddress();
}
