using System.Text.RegularExpressions;
using Octopus.Core.Agents;

namespace Octopus.Agents;

internal enum AgentUpgradeManager
{
    Npm,
    HomebrewFormula,
    HomebrewCask,
}

internal sealed record AgentUpgradeSource(AgentUpgradeManager Manager, AgentInstallHint Hint, string Package, string Prefix)
{
    public string BrewMode => Manager == AgentUpgradeManager.HomebrewCask ? "--cask" : "--formula";
}

public static partial class AgentUpgradePlanner
{
    internal static AgentUpgradeSource? FindSource(AgentDefinition definition, AgentInstallation installation, bool isWindows)
    {
        if (definition.Detect is null) return null;
        if (isWindows) return FindWindowsNpmSource(definition, installation);
        var realPath = Normalize(installation.RealPath ?? installation.Path);
        const string npmRoot = "/lib/node_modules/";
        const string brewRoot = "/Cellar/";
        const string caskRoot = "/Caskroom/";
        var npmIndex = realPath.IndexOf(npmRoot, StringComparison.Ordinal);
        var brewIndex = realPath.IndexOf(brewRoot, StringComparison.Ordinal);
        var caskIndex = realPath.IndexOf(caskRoot, StringComparison.Ordinal);
        if (npmIndex > 0)
        {
            return MatchSource(definition, AgentUpgradeManager.Npm, realPath[..npmIndex], realPath[(npmIndex + npmRoot.Length)..]);
        }
        if (brewIndex > 0)
        {
            return MatchSource(definition, AgentUpgradeManager.HomebrewFormula, realPath[..brewIndex], realPath[(brewIndex + brewRoot.Length)..]);
        }
        return caskIndex > 0
            ? MatchSource(definition, AgentUpgradeManager.HomebrewCask, realPath[..caskIndex], realPath[(caskIndex + caskRoot.Length)..])
            : null;
    }

    private static AgentUpgradeSource? FindWindowsNpmSource(AgentDefinition definition, AgentInstallation installation)
    {
        var path = installation.RealPath ?? installation.Path;
        if (!path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) || Path.GetDirectoryName(path) is not { } prefix)
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 16384) return null;
            using var reader = new StreamReader(stream);
            var buffer = new char[16385];
            var length = reader.ReadBlock(buffer);
            if (length == buffer.Length) return null;
            var body = Normalize(new string(buffer, 0, length));
            var matches = definition.Detect.InstallHints
                .Select(hint => (Hint: hint, Package: SupportedPackage(definition.Id, AgentUpgradeManager.Npm, hint.Command)))
                .Where(hint => hint.Package is not null && body.Contains(
                    "%dp0%/node_modules/" + hint.Package + "/", StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return matches.Length == 1 && matches[0].Package is { } package
                ? new AgentUpgradeSource(AgentUpgradeManager.Npm, ToUpgradeHint(matches[0].Hint), package, Normalize(prefix))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static AgentUpgradeSource? MatchSource(AgentDefinition definition, AgentUpgradeManager manager, string prefix, string relativePath)
    {
        var matches = definition.Detect.InstallHints
            .Select(hint => (Hint: hint, Package: SupportedPackage(definition.Id, manager, hint.Command)))
            .Where(hint => hint.Package is not null && relativePath.StartsWith(
                (manager == AgentUpgradeManager.Npm ? hint.Package : hint.Package.Split('/')[^1]) + "/", StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1 || matches[0].Package is not { } package) return null;

        var hint = ToUpgradeHint(matches[0].Hint);
        if (manager != AgentUpgradeManager.Npm)
        {
            var mode = manager == AgentUpgradeManager.HomebrewCask ? "--cask" : "--formula";
            hint = new AgentInstallHint { Kind = hint.Kind, Command = $"brew upgrade {mode} {package}" };
        }
        return new AgentUpgradeSource(manager, hint, package, prefix);
    }

    private static string? SupportedPackage(string id, AgentUpgradeManager manager, string command)
    {
        if (manager == AgentUpgradeManager.Npm)
        {
            command = command.Trim();
            var npm = NpmUpgradeHint().Match(command);
            if (!npm.Success) return null;
            // Only ship extra registry/script options from a reviewed built-in recipe. A custom prefix
            // or registry would invalidate the association between the probe and the executable.
            if (npm.Groups[2].Success && AgentCatalog.FindBuiltInDefinition(id)?.Detect.InstallHints
                .Any(hint => hint.Kind == "npm" && hint.Command == command) != true)
            {
                return null;
            }
            return npm.Groups[1].Value;
        }
        var brew = BrewUpgradeHint().Match(command.Trim());
        var mode = manager == AgentUpgradeManager.HomebrewCask ? "--cask" : "--formula";
        return brew.Success && (!brew.Groups[1].Success || brew.Groups[1].Value == mode) ? brew.Groups[2].Value : null;
    }

    internal static IReadOnlyList<AgentInstallHint> ManualUpgradeHints(AgentDefinition definition, AgentInstallation installation)
    {
        var path = Normalize(installation.RealPath ?? installation.Path);
        if (path.Contains("/Caskroom/", StringComparison.OrdinalIgnoreCase)) return [];
        var kind = InferPreferredKind(path) ?? InferPreferredKind(installation.Path);
        if (kind is "npm" or "brew") return [];
        // Native installers require a dedicated confirmation and remain available on the individual row.
        var hints = definition.Detect?.InstallHints ?? [];
        if (kind is not null)
        {
            return [.. hints.Where(hint => string.Equals(AgentInstaller.FirstWord(hint.Command), kind, StringComparison.Ordinal)).Select(ToUpgradeHint)];
        }
        return [.. hints.Where(hint => hint.Kind is "script" or "native").Select(ToUpgradeHint)];
    }

    internal static string Normalize(string path) => path.Replace('\\', '/').TrimEnd('/');

    [GeneratedRegex(@"\A(?:sudo )?npm (?:i|install|add) (?:-g|--global) ((?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*)(?:@latest)?" +
        @"((?: --[a-z-]+(?:=[a-zA-Z0-9@.,:/_-]+)?)+)?\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex NpmUpgradeHint();

    [GeneratedRegex(@"\Abrew install (?:(--cask|--formula) )?((?:[a-zA-Z0-9][a-zA-Z0-9._-]*/[a-zA-Z0-9][a-zA-Z0-9._-]*/)?[a-zA-Z0-9][a-zA-Z0-9._-]*)\z",
        RegexOptions.CultureInvariant)]
    private static partial Regex BrewUpgradeHint();

    [GeneratedRegex(@"\A(?:v)?[0-9]+\.[0-9]+\.[0-9]+(?:\+[0-9A-Za-z.-]+)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex StableReleasePattern();

    internal static bool IsStableRelease(string candidate) =>
        StableReleasePattern().IsMatch(candidate) && TryParseSemver(candidate, out _);
}
