using System.Globalization;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Common.Icons;
using Octopus.Core.Agents;
using Octopus.Core.Settings;

namespace Octopus.App.Settings.Providers;

/// <summary>Live health/probe state for one managed provider in the Settings Providers workbench.</summary>
public enum ProviderHealthStatus
{
    Idle,
    Testing,
    Ok,
    Failed,
    MissingKey,
    Disabled,
}

/// <summary>Last recorded connectivity probe outcome for a single provider.</summary>
public sealed record ProviderProbeState(
    ProviderHealthStatus Kind,
    int LatencyMs = 0,
    string? ErrorMessage = null)
{
    public static ProviderProbeState Idle { get; } = new(ProviderHealthStatus.Idle);

    public static ProviderProbeState Testing { get; } = new(ProviderHealthStatus.Testing);

    public static ProviderProbeState Ok(int latencyMs) =>
        new(ProviderHealthStatus.Ok, Math.Max(0, latencyMs));

    public static ProviderProbeState Failed(string? error) =>
        new(ProviderHealthStatus.Failed, 0, string.IsNullOrWhiteSpace(error) ? "Connection failed" : error.Trim());
}

/// <summary>Compatible agent summary displayed in the provider detail "Applies to" section.</summary>
public sealed record CompatibleAgentBadge(
    string AgentId,
    string DisplayName,
    bool IsInstalled,
    bool IsDefaultForProvider);

/// <summary>
/// Pure, UI-free logic for the Settings → Model Providers two-pane workbench (Plan B),
/// including lossless <see cref="ModelProviderRecord"/> merging, preset creation, model catalog merging,
/// status classification, search filtering, icon resolution, and compatible-agent calculation.
/// </summary>
public static class AwProvidersWorkbenchLogic
{
    public const double NarrowBreakpointWidth = 740.0;

    /// <summary>Deep-clones a <see cref="ModelProviderRecord"/> preserving every metadata and model field.</summary>
    public static ModelProviderRecord CloneProvider(ModelProviderRecord source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new ModelProviderRecord
        {
            Id = source.Id,
            Name = source.Name,
            ModelVendor = string.IsNullOrWhiteSpace(source.ModelVendor) ? null : source.ModelVendor.Trim().ToLowerInvariant(),
            Protocol = source.Protocol,
            BaseUrl = source.BaseUrl,
            AuthEnvPreference = string.IsNullOrWhiteSpace(source.AuthEnvPreference) ? null : source.AuthEnvPreference.Trim(),
            Headers = new Dictionary<string, string>(source.Headers, StringComparer.Ordinal),
            Enabled = source.Enabled,
            IsolateConfigDir = source.IsolateConfigDir,
            AllowRemoteTunnel = source.AllowRemoteTunnel,
            EnableAutoModeServer = source.EnableAutoModeServer,
            ExternalId = source.ExternalId,
            Source = source.Source,
            CreatedAt = source.CreatedAt,
            ModelsSyncedAt = source.ModelsSyncedAt,
            Models = [.. source.Models.Select(CloneModel)],
        };
    }

    /// <summary>Deep-clones a <see cref="ManagedModelSpec"/> preserving display name, tier, efforts, and context window.</summary>
    public static ManagedModelSpec CloneModel(ManagedModelSpec source)
    {
        ArgumentNullException.ThrowIfNull(source);

        return new ManagedModelSpec
        {
            Id = source.Id,
            DisplayName = string.IsNullOrWhiteSpace(source.DisplayName) ? null : source.DisplayName.Trim(),
            Enabled = source.Enabled,
            Tier = source.Tier,
            SupportedEfforts = source.SupportedEfforts is { Count: > 0 } ? [.. source.SupportedEfforts] : null,
            ContextWindow = source.ContextWindow,
        };
    }

    /// <summary>
    /// Builds a provider record for <c>SaveProvider</c> without wiping existing metadata or per-model fields
    /// when updating an existing provider.
    /// </summary>
    public static ModelProviderRecord MergeFromSaveProvider(
        ModelProviderRecord? existing,
        string id,
        string name,
        ProviderProtocol protocol,
        string baseUrl,
        string? modelsCsv,
        bool allowRemoteTunnel,
        Dictionary<string, string>? headersOverride = null)
    {
        var record = existing is not null
            ? CloneProvider(existing)
            : new ModelProviderRecord
            {
                Id = id,
                Enabled = true,
                IsolateConfigDir = true,
                CreatedAt = DateTimeOffset.UtcNow,
            };

        record.Id = id;
        record.Name = name;
        record.Protocol = protocol;
        record.BaseUrl = baseUrl;
        record.AllowRemoteTunnel = allowRemoteTunnel;

        if (headersOverride is not null)
        {
            record.Headers = new Dictionary<string, string>(headersOverride, StringComparer.Ordinal);
        }

        if (modelsCsv is not null)
        {
            var existingById = new Dictionary<string, ManagedModelSpec>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in record.Models)
            {
                if (!string.IsNullOrWhiteSpace(model.Id))
                {
                    existingById.TryAdd(model.Id.Trim(), model);
                }
            }

            var parsedIds = modelsCsv
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase);

            var mergedModels = new List<ManagedModelSpec>();
            foreach (var modelId in parsedIds)
            {
                if (existingById.TryGetValue(modelId, out var prev))
                {
                    mergedModels.Add(CloneModel(prev));
                }
                else
                {
                    mergedModels.Add(new ManagedModelSpec
                    {
                        Id = modelId,
                        Enabled = true,
                        SupportedEfforts = ModelEffortInference.InferEfforts(modelId, protocol),
                    });
                }
            }

            record.Models = mergedModels;
        }

        return record;
    }

    /// <summary>Creates a new provider record pre-populated from a built-in <see cref="ProviderPreset"/>.</summary>
    public static ModelProviderRecord CreateFromPreset(
        ProviderPreset preset,
        IReadOnlyList<ModelProviderRecord> existing,
        bool isChinese)
    {
        ArgumentNullException.ThrowIfNull(preset);

        var (id, suffix) = AllocateUniqueId(preset.Id, existing);
        var baseName = isChinese ? preset.NameZh : preset.Name;
        var name = suffix <= 1 ? baseName : $"{baseName} {suffix}";

        return new ModelProviderRecord
        {
            Id = id,
            Name = name,
            Protocol = preset.Protocol,
            BaseUrl = preset.BaseUrl,
            AuthEnvPreference = preset.AuthEnvPreference,
            Enabled = true,
            IsolateConfigDir = true,
            AllowRemoteTunnel = preset.Category != ProviderPresetCategory.Local,
            EnableAutoModeServer = false,
            Models = [.. preset.DefaultModels.Select(CloneModel)],
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>Creates a blank custom provider record for arbitrary gateways.</summary>
    public static ModelProviderRecord CreateCustomProvider(
        IReadOnlyList<ModelProviderRecord> existing,
        bool isChinese)
    {
        var (id, suffix) = AllocateUniqueId("custom-gateway", existing);
        var baseName = isChinese ? "自定义网关" : "Custom Gateway";
        var name = suffix <= 1 ? baseName : $"{baseName} {suffix}";

        return new ModelProviderRecord
        {
            Id = id,
            Name = name,
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "",
            Enabled = true,
            IsolateConfigDir = true,
            AllowRemoteTunnel = true,
            EnableAutoModeServer = false,
            Models = [],
            CreatedAt = DateTimeOffset.UtcNow,
        };
    }

    /// <summary>
    /// Merges remote <c>/models</c> results into an existing provider's model list, preserving user-chosen
    /// enabled toggles, role tiers, custom display names, and existing effort/context metadata.
    /// </summary>
    public static List<ManagedModelSpec> MergeFetchedModels(
        IReadOnlyList<ManagedModelSpec> existingModels,
        IReadOnlyList<ManagedModelSpec> fetchedModels)
    {
        var existingById = new Dictionary<string, ManagedModelSpec>(StringComparer.OrdinalIgnoreCase);
        foreach (var model in existingModels)
        {
            if (!string.IsNullOrWhiteSpace(model.Id))
            {
                existingById.TryAdd(model.Id.Trim(), model);
            }
        }

        var result = new List<ManagedModelSpec>(fetchedModels.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fetched in fetchedModels)
        {
            if (string.IsNullOrWhiteSpace(fetched.Id))
            {
                continue;
            }

            var id = fetched.Id.Trim();
            if (!seen.Add(id))
            {
                continue;
            }

            if (existingById.TryGetValue(id, out var prev))
            {
                var merged = CloneModel(prev);
                if (string.IsNullOrWhiteSpace(merged.DisplayName) && !string.IsNullOrWhiteSpace(fetched.DisplayName))
                {
                    merged.DisplayName = fetched.DisplayName.Trim();
                }

                if (merged.SupportedEfforts is not { Count: > 0 } && fetched.SupportedEfforts is { Count: > 0 })
                {
                    merged.SupportedEfforts = [.. fetched.SupportedEfforts];
                }

                if (merged.ContextWindow is null && fetched.ContextWindow is > 0)
                {
                    merged.ContextWindow = fetched.ContextWindow;
                }

                result.Add(merged);
            }
            else
            {
                result.Add(CloneModel(fetched));
            }
        }

        return result;
    }

    /// <summary>Returns false for local loopback services and CoWork/Team managed gateways that do not need a manual API key.</summary>
    public static bool RequiresApiKey(ModelProviderRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (CoWorkProviderIds.IsCoWorkProvider(record.Id)
            || TeamProviderIds.IsTeamProvider(record.Id))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(record.BaseUrl)
            && Uri.TryCreate(record.BaseUrl.Trim(), UriKind.Absolute, out var uri)
            && uri.IsLoopback)
        {
            return false;
        }

        return true;
    }

    public static bool IsManagedGateway(ModelProviderRecord record) =>
        CoWorkProviderIds.IsCoWorkProvider(record.Id) || TeamProviderIds.IsTeamProvider(record.Id);

    public static ProviderHealthStatus ComputeStatus(
        ModelProviderRecord record,
        ProviderProbeState? probe,
        bool hasSecret)
    {
        if (probe is { Kind: ProviderHealthStatus.Testing })
        {
            return ProviderHealthStatus.Testing;
        }

        if (!record.Enabled)
        {
            return ProviderHealthStatus.Disabled;
        }

        if (RequiresApiKey(record) && !hasSecret)
        {
            return ProviderHealthStatus.MissingKey;
        }

        return probe?.Kind switch
        {
            ProviderHealthStatus.Ok => ProviderHealthStatus.Ok,
            ProviderHealthStatus.Failed => ProviderHealthStatus.Failed,
            _ => ProviderHealthStatus.Idle,
        };
    }

    public static bool NeedsAttention(
        ModelProviderRecord record,
        ProviderProbeState? probe,
        bool hasSecret)
    {
        if (!record.Enabled)
        {
            return false;
        }

        var status = ComputeStatus(record, probe, hasSecret);
        return status is ProviderHealthStatus.MissingKey or ProviderHealthStatus.Failed;
    }

    public static bool MatchesSearch(ModelProviderRecord record, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return true;
        }

        var q = query.Trim();
        if (Contains(record.Name, q)
            || Contains(record.Id, q)
            || Contains(record.BaseUrl, q)
            || Contains(ProviderProtocolNames.DisplayLabel(record.Protocol), q))
        {
            return true;
        }

        foreach (var model in record.Models)
        {
            if (Contains(model.Id, q) || Contains(model.DisplayName, q))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Resolves a LobeHub icon key for a provider from its name, URL, vendor, or models; returns null for generic gateways.</summary>
    public static string? ResolveIconKey(ModelProviderRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        if (ResolveKnownHostOrNameKey(record.BaseUrl) is { } byHost)
        {
            return byHost;
        }

        if (ResolveKnownHostOrNameKey(record.Name) is { } byName)
        {
            return byName;
        }

        if (!string.IsNullOrWhiteSpace(record.ModelVendor)
            && ModelIcons.KeyFor(record.ModelVendor) is { } byVendor)
        {
            return byVendor;
        }

        if (ModelIcons.KeyFor(record.Name) is { } byModelName)
        {
            return byModelName;
        }

        var firstModel = record.Models.FirstOrDefault(static m => m.Enabled && !string.IsNullOrWhiteSpace(m.Id))
            ?? record.Models.FirstOrDefault(static m => !string.IsNullOrWhiteSpace(m.Id));
        if (firstModel is not null)
        {
            return ModelIcons.KeyFor(firstModel.Id, firstModel.DisplayName);
        }

        return null;
    }

    public static string? ResolvePresetIconKey(ProviderPreset preset)
    {
        ArgumentNullException.ThrowIfNull(preset);

        if (preset.Category == ProviderPresetCategory.Custom)
        {
            return null;
        }

        if (ResolveKnownHostOrNameKey(preset.BaseUrl) is { } byHost)
        {
            return byHost;
        }

        if (ResolveKnownHostOrNameKey(preset.Id) is { } byId)
        {
            return byId;
        }

        if (ResolveKnownHostOrNameKey(preset.Name) is { } byName)
        {
            return byName;
        }

        var first = preset.DefaultModels.FirstOrDefault();
        return first is not null ? ModelIcons.KeyFor(first.Id, first.DisplayName) : null;
    }

    /// <summary>Returns a concise, safe template title for the starter grid (avoiding fake-row seed phrases in tests).</summary>
    public static string PresetStarterTitle(ProviderPreset preset, bool isChinese)
    {
        if (isChinese)
        {
            return preset.NameZh;
        }

        return preset.Id switch
        {
            "anthropic-official" => "Anthropic",
            "openai-official" => "OpenAI",
            _ => preset.Name,
        };
    }

    public static string FormatContextWindow(int? contextWindow)
    {
        if (contextWindow is not > 0)
        {
            return "";
        }

        var value = contextWindow.Value;
        if (value >= 1_000_000)
        {
            var m = value / 1_000_000.0;
            return Math.Abs(m - Math.Round(m)) < 0.05
                ? string.Create(CultureInfo.InvariantCulture, $"{Math.Round(m):0}M")
                : string.Create(CultureInfo.InvariantCulture, $"{m:0.#}M");
        }

        if (value >= 1_000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{value / 1_000}K");
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    public static string FormatHeadersText(IReadOnlyDictionary<string, string>? headers)
    {
        if (headers is not { Count: > 0 })
        {
            return "";
        }

        return string.Join('\n', headers.Select(static kv => $"{kv.Key}={kv.Value}"));
    }

    public static Dictionary<string, string> ParseKeyValueLines(string? raw)
    {
        var dict = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return dict;
        }

        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var eq = line.IndexOf('=');
            if (eq > 0)
            {
                var k = line[..eq].Trim();
                var v = line[(eq + 1)..].Trim();
                if (k.Length > 0)
                {
                    dict[k] = v;
                }
            }
        }

        return dict;
    }

    public static (int TotalCompatible, IReadOnlyList<CompatibleAgentBadge> ShownAgents) GetCompatibleAgents(
        ProviderProtocol protocol,
        string providerId,
        IAgentCatalog? catalog,
        IAgentScanner? scanner,
        AppSettingsModel? settings)
    {
        if (catalog is null)
        {
            return (0, []);
        }

        var profiles = settings?.Agents.Profiles;
        var hasScan = scanner is { Current.Installations.Count: > 0 };
        var providerRef = AgentBackendRefs.Provider(providerId);

        var total = 0;
        var installedList = new List<CompatibleAgentBadge>();
        var allCompatible = new List<CompatibleAgentBadge>();

        foreach (var def in catalog.Definitions)
        {
            if (def.ProviderSupport is not { } support || !support.SupportsProtocol(protocol))
            {
                continue;
            }

            total++;
            AgentProfile? profile = null;
            profiles?.TryGetValue(def.Id, out profile);
            var isInstalled = scanner?.Find(def.Id) is not null || !string.IsNullOrWhiteSpace(profile?.Command);
            var isDefault = string.Equals(profile?.DefaultBackend, providerRef, StringComparison.Ordinal);

            var badge = new CompatibleAgentBadge(def.Id, def.Name, isInstalled, isDefault);
            allCompatible.Add(badge);
            if (isInstalled || !hasScan)
            {
                installedList.Add(badge);
            }
        }

        var shown = hasScan ? installedList : allCompatible.Take(12).ToList();
        return (total, shown);
    }

    private static (string Id, int Suffix) AllocateUniqueId(string baseSlug, IReadOnlyList<ModelProviderRecord> existing)
    {
        var existingIds = new HashSet<string>(
            existing.Select(static p => p.Id),
            StringComparer.OrdinalIgnoreCase);

        if (!existingIds.Contains(baseSlug))
        {
            return (baseSlug, 1);
        }

        var suffix = 2;
        while (existingIds.Contains($"{baseSlug}-{suffix}"))
        {
            suffix++;
        }

        return ($"{baseSlug}-{suffix}", suffix);
    }

    private static string? ResolveKnownHostOrNameKey(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var s = text.ToLowerInvariant();
        if (s.Contains("openrouter", StringComparison.Ordinal))
        {
            return "openrouter";
        }

        if (s.Contains("deepseek", StringComparison.Ordinal))
        {
            return "deepseek";
        }

        if (s.Contains("bigmodel", StringComparison.Ordinal) || s.Contains("zhipu", StringComparison.Ordinal) || s.Contains("智谱", StringComparison.Ordinal))
        {
            return "zhipu";
        }

        if (s.Contains("moonshot", StringComparison.Ordinal) || s.Contains("kimi", StringComparison.Ordinal))
        {
            return "kimi";
        }

        if (s.Contains("minimaxi", StringComparison.Ordinal) || s.Contains("minimax", StringComparison.Ordinal))
        {
            return "minimax";
        }

        if (s.Contains("dashscope", StringComparison.Ordinal) || s.Contains("qwen", StringComparison.Ordinal) || s.Contains("百炼", StringComparison.Ordinal))
        {
            return "qwen";
        }

        if (s.Contains("volces", StringComparison.Ordinal) || s.Contains("volcengine", StringComparison.Ordinal) || s.Contains("doubao", StringComparison.Ordinal) || s.Contains("火山", StringComparison.Ordinal))
        {
            return "doubao";
        }

        if (s.Contains("ollama", StringComparison.Ordinal) || s.Contains(":11434", StringComparison.Ordinal))
        {
            return "ollama";
        }

        if (s.Contains("generativelanguage", StringComparison.Ordinal) || s.Contains("gemini", StringComparison.Ordinal) || s.Contains("google-ai-studio", StringComparison.Ordinal))
        {
            return "gemini";
        }

        if (s.Contains("anthropic", StringComparison.Ordinal) || s.Contains("claude", StringComparison.Ordinal))
        {
            return "claude";
        }

        if (s.Contains("openai", StringComparison.Ordinal))
        {
            return "openai";
        }

        return null;
    }

    private static bool Contains(string? haystack, string needle) =>
        !string.IsNullOrWhiteSpace(haystack)
        && haystack.Contains(needle, StringComparison.OrdinalIgnoreCase);
}
