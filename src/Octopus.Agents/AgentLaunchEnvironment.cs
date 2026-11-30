using Octopus.Core.Agents;

namespace Octopus.Agents;

/// <summary>
/// Environment layers shared by the ACP and terminal launch compilers and by account-selection preflight, so a
/// predicted launch cannot disagree with the process one.
/// </summary>
public static class AgentLaunchEnvironment
{
    public static bool TryGetFeatureValue(AgentFeature feature, AgentProfile profile, out string value)
    {
        value = "";
        if (!profile.Features.TryGetValue(feature.Id, out var raw) || string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }
        switch (feature.Type)
        {
            case "bool":
                if (!string.Equals(raw.Trim(), "true", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                value = string.IsNullOrEmpty(feature.EnvValue) ? "true" : feature.EnvValue;
                return true;
            case "list":
                var items = raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (items.Length == 0)
                {
                    return false;
                }
                value = string.Join(',', items);
                return true;
            default:
                value = raw;
                return true;
        }
    }

    /// <summary>
    /// The home directory a child process sees. Claude's default authentication file lives at
    /// <c>$HOME/.claude.json</c> (<c>%USERPROFILE%\.claude.json</c> on Windows); an override changes the account
    /// identity even while <c>CLAUDE_CONFIG_DIR</c> is unset.
    /// </summary>
    public static string? EffectiveHome(IReadOnlyDictionary<string, string>? environment)
    {
        // Node (and therefore Claude Code) reads USERPROFILE on Windows and HOME elsewhere; prefer the same primary
        // key the child will use, then fall back to the other spelling before the OS profile.
        var primary = OperatingSystem.IsWindows() ? "USERPROFILE" : "HOME";
        var secondary = OperatingSystem.IsWindows() ? "HOME" : "USERPROFILE";
        var home = Read(environment, primary) ?? Read(environment, secondary);
        if (!string.IsNullOrWhiteSpace(home))
        {
            return home;
        }
        var fallback = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(fallback) ? null : fallback;
    }

    /// <summary>The home directory containing a default configuration directory (<c>~/.claude</c> → <c>~</c>).</summary>
    public static string? HomeOfDirectory(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }
        var trimmed = directory.TrimEnd('/', '\\');
        var parent = Path.GetDirectoryName(trimmed);
        return string.IsNullOrWhiteSpace(parent) ? null : parent;
    }

    private static string? Read(IReadOnlyDictionary<string, string>? environment, string name)
    {
        if (environment is null)
        {
            return null;
        }
        if (environment.TryGetValue(name, out var value))
        {
            return value;
        }
        if (OperatingSystem.IsWindows())
        {
            foreach (var (key, candidate) in environment)
            {
                if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return candidate;
                }
            }
        }
        return null;
    }

    public static void ApplyFeatureEnvironment(
        IReadOnlyList<AgentFeature> features,
        AgentProfile profile,
        IDictionary<string, string> environment,
        ISet<string> protectedKeys)
    {
        foreach (var feature in features)
        {
            if (string.IsNullOrEmpty(feature.Env)
                || !TryGetFeatureValue(feature, profile, out var value))
            {
                continue;
            }
            environment[feature.Env] = value;
            protectedKeys.Add(feature.Env);
        }
    }
}
