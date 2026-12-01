using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.Core.Agents;

namespace Octopus.App.Settings.Agents;

public enum AcpRegistryInstallKind
{
    Unsupported,
    Binary,
    Npx,
    Uvx,
}

public sealed record AcpRegistryDistributionInfo(
    bool IsCompatible,
    AcpRegistryInstallKind Kind,
    string DistributionTypeLabel,
    string RequiredRuntimeLabel,
    AcpRegistryBinary? BinaryDist);

/// <summary>
/// Inspects official ACP Registry entries for OS/architecture compatibility and converts or merges them into
/// <see cref="AgentDefinition"/> records.
/// </summary>
public static class AcpRegistryAgentConverter
{
    public static string? ResolveProjectUrl(AcpRegistryAgent entry)
    {
        string?[] candidates = [entry.Repository, entry.Homepage, entry.Website, entry.Url];
        foreach (var raw in candidates)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var trimmed = raw.Trim();
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
            {
                return trimmed;
            }
        }
        return null;
    }

    public static AcpRegistryDistributionInfo InspectDistribution(AcpRegistryAgent entry, string? targetKey)
    {
        var dist = entry.Distribution;
        if (dist?.Binary is { } binaries
            && !string.IsNullOrWhiteSpace(targetKey)
            && binaries.TryGetValue(targetKey, out var binary)
            && !string.IsNullOrWhiteSpace(binary.Archive))
        {
            return new AcpRegistryDistributionInfo(
                IsCompatible: true,
                Kind: AcpRegistryInstallKind.Binary,
                DistributionTypeLabel: AgentsRegistryStrings.DistBinary(targetKey),
                RequiredRuntimeLabel: AgentsRegistryStrings.RuntimeNone,
                BinaryDist: binary);
        }

        if (dist?.Npx is { Package.Length: > 0 })
        {
            return new AcpRegistryDistributionInfo(
                IsCompatible: true,
                Kind: AcpRegistryInstallKind.Npx,
                DistributionTypeLabel: AgentsRegistryStrings.DistNpx,
                RequiredRuntimeLabel: AgentsRegistryStrings.RuntimeNode,
                BinaryDist: null);
        }

        if (dist?.Uvx is { Package.Length: > 0 })
        {
            return new AcpRegistryDistributionInfo(
                IsCompatible: true,
                Kind: AcpRegistryInstallKind.Uvx,
                DistributionTypeLabel: AgentsRegistryStrings.DistUvx,
                RequiredRuntimeLabel: AgentsRegistryStrings.RuntimePython,
                BinaryDist: null);
        }

        if (dist?.Binary is { Count: > 0 } allBinaries)
        {
            var targets = allBinaries.Keys.Order(StringComparer.Ordinal).ToList();
            return new AcpRegistryDistributionInfo(
                IsCompatible: false,
                Kind: AcpRegistryInstallKind.Unsupported,
                DistributionTypeLabel: AgentsRegistryStrings.DistBinaryTargets(targets),
                RequiredRuntimeLabel: AgentsRegistryStrings.RuntimeUnavailableForHost(targetKey),
                BinaryDist: null);
        }

        return new AcpRegistryDistributionInfo(
            IsCompatible: false,
            Kind: AcpRegistryInstallKind.Unsupported,
            DistributionTypeLabel: AgentsRegistryStrings.DistUnsupported,
            RequiredRuntimeLabel: AgentsRegistryStrings.RuntimeUnavailableForHost(targetKey),
            BinaryDist: null);
    }

    public static AgentDefinition? FindConflict(IAgentCatalog catalog, AcpRegistryAgent entry, string candidateId)
    {
        var byId = catalog.Definitions.FirstOrDefault(d =>
            string.Equals(d.Id, candidateId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(d.Id, entry.Id, StringComparison.OrdinalIgnoreCase));
        if (byId is not null) return byId;

        if (!string.IsNullOrWhiteSpace(entry.Name))
        {
            var trimmedName = entry.Name.Trim();
            var byName = catalog.Definitions.FirstOrDefault(d =>
                string.Equals(d.Name.Trim(), trimmedName, StringComparison.OrdinalIgnoreCase));
            if (byName is not null) return byName;
        }

        return null;
    }

    public static string ResolveNewId(IAgentDefinitionStore store, IAgentCatalog catalog, string baseId, string name)
    {
        var raw = store.IsValidId(baseId) ? baseId.Trim() : store.SuggestId(name);
        if (catalog.Find(raw) is null && !store.HasUserFile(raw))
        {
            return raw;
        }
        var prefix = raw.Length > 58 ? raw[..58].TrimEnd('-', '.') : raw;
        for (var n = 2; ; n++)
        {
            var candidate = $"{prefix}-{n}";
            if (store.IsValidId(candidate) && catalog.Find(candidate) is null && !store.HasUserFile(candidate))
            {
                return candidate;
            }
        }
    }

    public static AgentDefinition ToAgentDefinition(
        AcpRegistryAgent entry,
        string agentId,
        string? targetKey = null,
        string? installedExecutablePath = null,
        string? displayNameOverride = null)
    {
        var info = InspectDistribution(entry, targetKey);
        var projectUrl = ResolveProjectUrl(entry);
        var executables = CollectExecutables(entry, agentId, info.BinaryDist, installedExecutablePath);
        var extraDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(installedExecutablePath))
        {
            var dir = Path.GetDirectoryName(installedExecutablePath);
            if (!string.IsNullOrWhiteSpace(dir)) extraDirs.Add(dir);
        }

        var installHints = BuildInstallHints(entry, info.BinaryDist, projectUrl);
        var acpEnv = MergeEnv(info.BinaryDist?.Env, entry.Distribution?.Npx?.Env, entry.Distribution?.Uvx?.Env);

        return new AgentDefinition
        {
            Schema = 1,
            Id = agentId,
            Name = string.IsNullOrWhiteSpace(displayNameOverride)
                ? (string.IsNullOrWhiteSpace(entry.Name) ? agentId : entry.Name.Trim())
                : displayNameOverride.Trim(),
            Homepage = projectUrl,
            Verified = false,
            Detect = new AgentDetect
            {
                Executables = executables,
                VersionArgs = ["--version"],
                ExtraDirs = extraDirs,
                InstallHints = installHints,
            },
            Capabilities = new AgentCapabilities
            {
                ExtraArgs = true,
                Env = new EnvCapability { AllowCustom = true },
            },
            Acp = new AgentAcpDefinition
            {
                Mode = "adapter",
                Dialect = "generic",
                Env = acpEnv,
                Adapter = new AgentAcpAdapterSpec
                {
                    RegistryId = entry.Id,
                    Executables = [.. executables],
                    Args = info.BinaryDist?.Args is { Count: > 0 } ? [.. info.BinaryDist.Args] : [],
                    NpxPackage = entry.Distribution?.Npx?.Package,
                    NpxArgs = entry.Distribution?.Npx?.Args is { Count: > 0 } ? [.. entry.Distribution.Npx.Args] : [],
                    UvxPackage = entry.Distribution?.Uvx?.Package,
                    UvxArgs = entry.Distribution?.Uvx?.Args is { Count: > 0 } ? [.. entry.Distribution.Uvx.Args] : [],
                },
            },
        };
    }

    public static AgentDefinition MergeIntoExisting(
        AgentDefinition existing,
        AcpRegistryAgent entry,
        IAgentDefinitionStore store,
        string? targetKey = null,
        string? installedExecutablePath = null)
    {
        var copy = store.Clone(existing);
        var fresh = ToAgentDefinition(entry, existing.Id, targetKey, installedExecutablePath);

        if (string.IsNullOrWhiteSpace(copy.Name)) copy.Name = fresh.Name;
        if (!string.IsNullOrWhiteSpace(fresh.Homepage)) copy.Homepage = fresh.Homepage;

        foreach (var exe in fresh.Detect.Executables)
        {
            if (!copy.Detect.Executables.Contains(exe, StringComparer.OrdinalIgnoreCase))
            {
                copy.Detect.Executables.Add(exe);
            }
        }
        foreach (var dir in fresh.Detect.ExtraDirs)
        {
            if (!copy.Detect.ExtraDirs.Contains(dir, StringComparer.OrdinalIgnoreCase))
            {
                copy.Detect.ExtraDirs.Add(dir);
            }
        }
        if (copy.Detect.InstallHints.Count == 0 && fresh.Detect.InstallHints.Count > 0)
        {
            copy.Detect.InstallHints = fresh.Detect.InstallHints;
        }

        if (copy.Acp is null)
        {
            copy.Acp = fresh.Acp;
        }
        else if (fresh.Acp is { Adapter: { } freshAdapter })
        {
            copy.Acp.Mode = "adapter";
            foreach (var (k, v) in fresh.Acp.Env)
            {
                copy.Acp.Env.TryAdd(k, v);
            }
            var adapter = copy.Acp.Adapter ??= new AgentAcpAdapterSpec();
            adapter.RegistryId = entry.Id;
            foreach (var exe in freshAdapter.Executables)
            {
                if (!adapter.Executables.Contains(exe, StringComparer.OrdinalIgnoreCase))
                {
                    adapter.Executables.Add(exe);
                }
            }
            if (freshAdapter.Args.Count > 0) adapter.Args = [.. freshAdapter.Args];
            if (!string.IsNullOrWhiteSpace(freshAdapter.NpxPackage))
            {
                adapter.NpxPackage = freshAdapter.NpxPackage;
                adapter.NpxArgs = [.. freshAdapter.NpxArgs];
            }
            if (!string.IsNullOrWhiteSpace(freshAdapter.UvxPackage))
            {
                adapter.UvxPackage = freshAdapter.UvxPackage;
                adapter.UvxArgs = [.. freshAdapter.UvxArgs];
            }
        }

        return copy;
    }

    private static List<string> CollectExecutables(
        AcpRegistryAgent entry,
        string agentId,
        AcpRegistryBinary? binaryDist,
        string? installedExecutablePath)
    {
        var list = new List<string>();
        void AddName(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate)) return;
            var fileName = Path.GetFileName(candidate.Trim().TrimStart('.', '/', '\\'));
            if (string.IsNullOrWhiteSpace(fileName)) return;
            if (!list.Contains(fileName, StringComparer.OrdinalIgnoreCase)) list.Add(fileName);
            var ext = Path.GetExtension(fileName);
            if (ext.Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase))
            {
                var bare = Path.GetFileNameWithoutExtension(fileName);
                if (!string.IsNullOrWhiteSpace(bare) && !list.Contains(bare, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(bare);
                }
            }
        }

        AddName(installedExecutablePath);
        AddName(binaryDist?.Cmd);
        AddName(ExtractPackageExecutable(entry.Distribution?.Npx?.Package));
        AddName(ExtractPackageExecutable(entry.Distribution?.Uvx?.Package));

        if (list.Count == 0 && !string.IsNullOrWhiteSpace(agentId))
        {
            list.Add(agentId);
        }
        return list;
    }

    internal static string? ExtractPackageExecutable(string? packageSpec)
    {
        if (string.IsNullOrWhiteSpace(packageSpec)) return null;
        var s = packageSpec.Trim();
        // Strip npm scope (@scope/pkg@version -> pkg@version)
        if (s.StartsWith('@'))
        {
            var slash = s.IndexOf('/');
            if (slash >= 0 && slash + 1 < s.Length)
            {
                s = s[(slash + 1)..];
            }
        }
        // Strip npm @version
        var at = s.IndexOf('@');
        if (at > 0) s = s[..at];
        // Strip python version/extras specifiers (pkg[extra]==1.0 -> pkg)
        var sep = s.IndexOfAny(['=', '<', '>', '!', '~', '[']);
        if (sep > 0) s = s[..sep];
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    private static List<AgentInstallHint> BuildInstallHints(
        AcpRegistryAgent entry,
        AcpRegistryBinary? binaryDist,
        string? projectUrl)
    {
        var hints = new List<AgentInstallHint>();
        if (binaryDist is not null && !string.IsNullOrWhiteSpace(projectUrl ?? binaryDist.Archive))
        {
            hints.Add(new AgentInstallHint { Kind = "native", Command = projectUrl ?? binaryDist.Archive });
        }
        if (entry.Distribution?.Npx is { Package.Length: > 0 } npx)
        {
            hints.Add(new AgentInstallHint { Kind = "npm", Command = $"npm install -g {npx.Package}" });
        }
        if (entry.Distribution?.Uvx is { Package.Length: > 0 } uvx)
        {
            hints.Add(new AgentInstallHint { Kind = "uv", Command = $"uv tool install {uvx.Package}" });
        }
        return hints;
    }

    private static Dictionary<string, string> MergeEnv(
        Dictionary<string, string>? primary,
        Dictionary<string, string>? secondary,
        Dictionary<string, string>? tertiary)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dict in new[] { tertiary, secondary, primary })
        {
            if (dict is null) continue;
            foreach (var (k, v) in dict)
            {
                if (!string.IsNullOrWhiteSpace(k))
                {
                    env[k] = v;
                }
            }
        }
        return env;
    }
}
