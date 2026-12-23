using System.Text.RegularExpressions;
using Octopus.Core.Agents;

namespace Octopus.Agents;

/// <summary>Which tool put an installed agent on this machine.</summary>
public enum AgentSourceKind
{
    Unknown,
    /// <summary>The vendor's install script. It left no record of how to remove it or go back to another version.</summary>
    Script,
    Npm,
    Bun,
    Homebrew,
    HomebrewCask,
    Uv,
    Pipx,
    Cargo,
}

/// <summary>
/// Where an installation came from. <see cref="Package"/> is set only when the package on disk is one the agent's
/// definition names, so that a command built from it cannot touch another program that merely bundles the agent.
/// </summary>
public sealed record AgentSource(AgentSourceKind Kind, string? Package = null, string? Prefix = null)
{
    public static readonly AgentSource Unknown = new(AgentSourceKind.Unknown);

    /// <summary>The package manager can remove it.</summary>
    public bool CanRemove => Package is not null && Kind is not (AgentSourceKind.Unknown or AgentSourceKind.Script);

    /// <summary>The package manager can install any published version. Homebrew only has the current one.</summary>
    public bool CanSwitchVersion => Package is not null
        && Kind is AgentSourceKind.Npm or AgentSourceKind.Bun or AgentSourceKind.Uv or AgentSourceKind.Pipx or AgentSourceKind.Cargo;
}

/// <summary>Recognises the source of an installation from where its files are, and builds that source's commands.</summary>
public static partial class AgentSources
{
    private const string UvTools = "/uv/tools/";
    private const string PipxVenvs = "/pipx/venvs/";
    private const string BunModules = "/.bun/install/global/node_modules/";

    public static AgentSource Detect(AgentDefinition definition, AgentInstallation installation) =>
        Detect(definition, installation, OperatingSystem.IsWindows());

    internal static AgentSource Detect(AgentDefinition definition, AgentInstallation installation, bool isWindows)
    {
        if (definition.Detect is null) return AgentSource.Unknown;
        var path = AgentUpgradePlanner.Normalize(installation.RealPath ?? installation.Path);
        if (After(path, BunModules) is { } bun) return new(AgentSourceKind.Bun, Known(definition, NodePackage(bun), "npm", "bun"));
        if (AgentUpgradePlanner.FindSource(definition, installation, isWindows) is { } managed)
        {
            return new(managed.Manager switch
            {
                AgentUpgradeManager.Npm => AgentSourceKind.Npm,
                AgentUpgradeManager.HomebrewCask => AgentSourceKind.HomebrewCask,
                _ => AgentSourceKind.Homebrew,
            }, managed.Package, managed.Prefix);
        }
        // Known managers whose package the definition does not list: the kind is still worth showing.
        if (path.Contains("/node_modules/", StringComparison.Ordinal)) return new(AgentSourceKind.Npm);
        if (path.Contains("/Caskroom/", StringComparison.Ordinal)) return new(AgentSourceKind.HomebrewCask);
        if (path.Contains("/Cellar/", StringComparison.Ordinal)) return new(AgentSourceKind.Homebrew);
        if (After(path, UvTools) is { } uv) return new(AgentSourceKind.Uv, Known(definition, FirstSegment(uv), "uv", "pip", "pipx"));
        if (After(path, PipxVenvs) is { } pipx) return new(AgentSourceKind.Pipx, Known(definition, FirstSegment(pipx), "pipx", "pip", "uv"));
        if (path.Contains("/.cargo/bin/", StringComparison.Ordinal))
        {
            return new(AgentSourceKind.Cargo, PackagesOf(definition, ["cargo"]).FirstOrDefault());
        }
        return definition.Detect.InstallHints.Any(IsScript) ? new(AgentSourceKind.Script) : AgentSource.Unknown;
    }

    /// <summary>The kind of source <paramref name="hint"/> installs from; Unknown for a download page.</summary>
    public static AgentSourceKind KindOf(AgentInstallHint hint) => IsScript(hint) ? AgentSourceKind.Script
        : AgentInstaller.FirstWord(hint.Command.Trim().StartsWith("sudo ", StringComparison.Ordinal) ? hint.Command.Trim()[5..] : hint.Command) switch
        {
            "npm" => AgentSourceKind.Npm,
            "bun" => AgentSourceKind.Bun,
            "brew" => hint.Command.Contains("--cask", StringComparison.Ordinal) ? AgentSourceKind.HomebrewCask : AgentSourceKind.Homebrew,
            "uv" => AgentSourceKind.Uv,
            "pipx" => AgentSourceKind.Pipx,
            "cargo" => AgentSourceKind.Cargo,
            _ => AgentSourceKind.Unknown,
        };

    /// <summary>Where the releases of this installation are published; null when nobody publishes a list.</summary>
    internal static AgentReleaseFeed? FeedOf(AgentDefinition definition, AgentSource source) => (source.Kind, source.Package) switch
    {
        (AgentSourceKind.Npm or AgentSourceKind.Bun, { } package) => new AgentReleaseFeed { Kind = "npm", Package = package },
        (AgentSourceKind.Uv or AgentSourceKind.Pipx, { } package) => new AgentReleaseFeed { Kind = "pypi", Package = package },
        (AgentSourceKind.Cargo, { } package) => new AgentReleaseFeed { Kind = "crates", Package = package },
        (AgentSourceKind.Script, _) => definition.Detect.Latest,
        _ => null,
    };

    internal static string? UpgradeCommand(AgentSource source) => (source.Kind, source.Package) switch
    {
        (AgentSourceKind.Bun, { } package) => $"bun install -g {package}@latest",
        (AgentSourceKind.Uv, { } package) => $"uv tool upgrade {package}",
        (AgentSourceKind.Pipx, { } package) => $"pipx upgrade {package}",
        (AgentSourceKind.Cargo, { } package) => $"cargo install {package}",
        _ => null,
    };

    internal static string? RemoveCommand(AgentSource source) => (source.Kind, source.Package) switch
    {
        (AgentSourceKind.Npm, { } package) => $"npm uninstall -g {package}",
        (AgentSourceKind.Bun, { } package) => $"bun remove -g {package}",
        (AgentSourceKind.Homebrew, { } package) => $"brew uninstall --formula {package}",
        (AgentSourceKind.HomebrewCask, { } package) => $"brew uninstall --cask {package}",
        (AgentSourceKind.Uv, { } package) => $"uv tool uninstall {package}",
        (AgentSourceKind.Pipx, { } package) => $"pipx uninstall {package}",
        (AgentSourceKind.Cargo, { } package) => $"cargo uninstall {package}",
        _ => null,
    };

    /// <summary>
    /// The command that replaces the installed version with <paramref name="version"/>. The options of the definition's
    /// own install command (<c>--python 3.12</c>, <c>--registry=…</c>) are kept.
    /// </summary>
    internal static string? VersionCommand(AgentDefinition definition, AgentSource source, string version)
    {
        if (source.Package is not { } package || !SafeVersion().IsMatch(version)) return null;
        var command = source.Kind switch
        {
            AgentSourceKind.Npm => $"npm i -g {package}@{version}",
            AgentSourceKind.Bun => $"bun install -g {package}@{version}",
            AgentSourceKind.Uv => $"uv tool install --force {package}=={version}",
            AgentSourceKind.Pipx => $"pipx install --force {package}=={version}",
            AgentSourceKind.Cargo => $"cargo install {package} --version {version} --force",
            _ => null,
        };
        var tool = source.Kind switch { AgentSourceKind.Npm => "npm", AgentSourceKind.Uv => "uv", _ => null };
        if (command is null || tool is null) return command;
        var options = definition.Detect.InstallHints
            .Where(hint => AgentInstaller.FirstWord(hint.Command) == tool && PackageOf(hint) == package)
            .Select(hint => OptionsAfterPackage(hint.Command)).FirstOrDefault();
        return string.IsNullOrEmpty(options) ? command : command + " " + options;
    }

    internal static bool IsScript(AgentInstallHint hint) => AgentInstaller.IsInstallScript(hint.Command);

    /// <summary>The package a hint installs, without version or extras; null for scripts, pages and git addresses.</summary>
    internal static string? PackageOf(AgentInstallHint hint)
    {
        var match = InstallPackage().Match(hint.Command.Trim());
        return match.Success ? match.Groups["package"].Value : null;
    }

    private static string OptionsAfterPackage(string command)
    {
        var match = InstallPackage().Match(command.Trim());
        var rest = match.Success ? command.Trim()[(match.Index + match.Length)..].Trim() : "";
        // Only plain options: anything a shell would interpret stays out of a command that is built here.
        return PlainOptions().IsMatch(rest) ? rest : "";
    }

    private static string? Known(AgentDefinition definition, string? package, params string[] tools) =>
        package is not null && PackagesOf(definition, tools).Contains(package, StringComparer.OrdinalIgnoreCase) ? package : null;

    private static IEnumerable<string> PackagesOf(AgentDefinition definition, string[] tools)
    {
        foreach (var hint in definition.Detect.InstallHints)
        {
            var first = AgentInstaller.FirstWord(hint.Command);
            var tool = first is "python" or "python3" or "pip3" ? "pip" : first;
            if (tools.Contains(tool) && PackageOf(hint) is { } package) yield return package;
        }
        if (definition.Detect.Latest is { } feed && SafePackage().IsMatch(feed.Package)
            && ((feed.Kind == "npm" && tools.Contains("npm")) || (feed.Kind == "pypi" && tools.Contains("pip"))))
        {
            yield return feed.Package;
        }
    }

    private static string? After(string path, string marker)
    {
        var index = path.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        return index < 0 ? null : path[(index + marker.Length)..];
    }

    private static string? FirstSegment(string path) => Safe(path.Split('/')[0]);

    private static string? NodePackage(string path)
    {
        var parts = path.Split('/');
        return Safe(parts[0].StartsWith('@') && parts.Length > 1 ? parts[0] + "/" + parts[1] : parts[0]);
    }

    private static string? Safe(string package) => SafePackage().IsMatch(package) ? package : null;

    [GeneratedRegex(@"\A(?:@[A-Za-z0-9][A-Za-z0-9._-]*/)?[A-Za-z0-9][A-Za-z0-9._-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafePackage();

    [GeneratedRegex(@"\A[0-9A-Za-z][0-9A-Za-z.+_-]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex SafeVersion();

    [GeneratedRegex(@"\A(?:sudo )?(?:npm (?:i|install|add) (?:-g|--global)|bun (?:install|add) (?:-g|--global)|uv tool install|pipx install" +
        @"|(?:python3? -m )?pip3? install|cargo install) (?<package>(?:@[A-Za-z0-9][A-Za-z0-9._-]*/)?[A-Za-z0-9][A-Za-z0-9._-]*)" +
        @"(?:\[[A-Za-z0-9,._-]+\])?(?:(?:@|==)[0-9A-Za-z.+_-]+)?(?=\s|\z)", RegexOptions.CultureInvariant)]
    private static partial Regex InstallPackage();

    [GeneratedRegex(@"\A(?:--?[A-Za-z][A-Za-z-]*(?:[= ][A-Za-z0-9@.,:/_-]+)?(?: |\z))*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlainOptions();
}
