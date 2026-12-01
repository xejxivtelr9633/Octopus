namespace Octopus.Core.Agents;

/// <summary>Conflict resolution mode chosen by the user when an imported provider matches an existing one.</summary>
public enum ProviderImportConflictAction
{
    CreateNew,
    UpdateExisting,
}

/// <summary>
/// Decoded payload of an <c>octopus://provider/import</c> (OPIP v1) deep link or pasted JSON bundle
/// (design/25-提供商深链导入协议.md).
/// </summary>
public sealed class ProviderImportPayload
{
    public int Version { get; init; } = 1;
    public string? Source { get; init; }
    public string? HomepageUrl { get; init; }

    /// <summary>
    /// True when the incoming link omitted <c>protocol</c> or set <c>protocol=auto</c>, indicating a multi-protocol
    /// gateway fan-out where the user picks which protocol endpoints to create from one API key.
    /// </summary>
    public bool IsAutoProtocolFanOut { get; init; }

    public IReadOnlyList<ProviderImportItem> Items { get; init; } = [];
}

/// <summary>One candidate managed model provider parsed from an OPIP v1 deep link.</summary>
public sealed class ProviderImportItem
{
    public string? ExternalId { get; init; }
    public string Name { get; init; } = "";
    public ProviderProtocol Protocol { get; init; } = ProviderProtocol.Anthropic;
    public string BaseUrl { get; init; } = "";
    public string? ApiKey { get; init; }
    public string? AuthEnvPreference { get; init; }
    public Dictionary<string, string> Headers { get; init; } = [];
    public bool IsolateConfigDir { get; init; } = true;
    public bool AllowRemoteTunnel { get; init; } = true;
    public bool EnableAutoModeServer { get; init; }
    public string? PresetId { get; init; }
    public bool SelectedByDefault { get; init; } = true;
    public bool IsInsecureHttp { get; init; }
    public string? TargetHost { get; init; }
    public List<ManagedModelSpec> Models { get; init; } = [];
    public List<string> PinAgents { get; init; } = [];
}
