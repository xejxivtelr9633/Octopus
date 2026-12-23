using System.Buffers;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace Octopus.Core.Agents;

/// <summary>
/// Parses and builds <c>octopus://provider/import</c> (OPIP v1) deep links (design/25-提供商深链导入协议.md).
/// Supports flat query templates (New API / One-API), multi-protocol fan-out, Base64Url JSON / GZip+Base64Url JSON
/// payloads, and Cherry Studio <c>{cherryConfig}</c> compatibility. Uses <see cref="JsonDocument"/> and
/// <see cref="Utf8JsonWriter"/> so it stays 100% NativeAOT-compatible without reflection.
/// </summary>
public static class ProviderImportLink
{
    public const string Scheme = "octopus";
    public const string Host = "provider";
    public const string Path = "/import";
    public const int CurrentVersion = 1;

    public const int MaxUriLength = 32 * 1024;
    public const int MaxDecompressedBytes = 64 * 1024;
    public const int MaxProviders = 10;
    public const int MaxModelsPerProvider = 200;
    public const int MaxHeaders = 16;
    public const int MaxNameLength = 128;
    public const int MaxExternalIdLength = 128;

    private static readonly HashSet<string> ForbiddenHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Host",
        "Content-Length",
        "Transfer-Encoding",
        "Connection",
        "Keep-Alive",
        "Proxy-Authenticate",
        "Proxy-Authorization",
        "TE",
        "Trailer",
        "Upgrade",
    };

    private static readonly ProviderProtocol[] FanOutOrder =
    [
        ProviderProtocol.Anthropic,
        ProviderProtocol.OpenAIResponses,
        ProviderProtocol.OpenAIChat,
        ProviderProtocol.Gemini,
    ];

    public static bool IsProviderImportUri(Uri? uri) =>
        uri is not null
        && string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase)
        && string.Equals(uri.AbsolutePath.TrimEnd('/'), Path, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses either an <c>octopus://provider/import?...</c> deep link OR a raw OPIP v1 JSON string pasted by the user.
    /// </summary>
    public static bool TryParseString(string? text, out ProviderImportPayload? payload, out string? error)
    {
        payload = null;
        error = null;
        if (string.IsNullOrWhiteSpace(text))
        {
            error = "Empty provider import input.";
            return false;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            return TryParseJson(Encoding.UTF8.GetBytes(trimmed), queryOverrides: null, out payload, out error);
        }

        if (trimmed.Length > MaxUriLength)
        {
            error = $"Import link exceeds maximum allowed length ({MaxUriLength} characters).";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            error = "Invalid URI or JSON format.";
            return false;
        }

        return TryParse(uri, out payload, out error);
    }

    public static bool TryParse(Uri? uri, out ProviderImportPayload? payload, out string? error)
    {
        payload = null;
        error = null;
        if (!IsProviderImportUri(uri) || uri is null)
        {
            error = "Not an octopus://provider/import link.";
            return false;
        }

        if (uri.OriginalString.Length > MaxUriLength)
        {
            error = $"Import link exceeds maximum allowed length ({MaxUriLength} characters).";
            return false;
        }

        var query = ParseQuery(uri.Query);

        // Version check (default 1; reject higher major versions so we never misinterpret breaking changes).
        var rawVersion = GetFirst(query, "v", "version");
        var version = CurrentVersion;
        if (!string.IsNullOrWhiteSpace(rawVersion))
        {
            if (!int.TryParse(rawVersion.Trim(), out version) || version < 1)
            {
                error = $"Invalid protocol version '{rawVersion}'.";
                return false;
            }
            if (version > CurrentVersion)
            {
                error = $"Unsupported protocol version v{version}. Please update Octopus.";
                return false;
            }
        }

        var encodedData = GetFirst(query, "data");
        if (!string.IsNullOrWhiteSpace(encodedData))
        {
            if (!TryDecodePayloadBytes(encodedData, out var jsonBytes, out error))
            {
                return false;
            }
            return TryParseJson(jsonBytes, query, out payload, out error);
        }

        var cherryEncoded = GetFirst(query, "cherry", "cherryConfig");
        if (!string.IsNullOrWhiteSpace(cherryEncoded))
        {
            if (!TryDecodePayloadBytes(cherryEncoded, out var jsonBytes, out error))
            {
                return false;
            }
            return TryParseJson(jsonBytes, query, out payload, out error);
        }

        return TryParseFlatQuery(query, version, out payload, out error);
    }

    /// <summary>
    /// Encodes a <see cref="ModelProviderRecord"/> into a shareable <c>octopus://provider/import?v=1&amp;data=...</c>
    /// deep link. Strictly omits any API key or secret.
    /// </summary>
    public static string BuildShareUri(ModelProviderRecord record, bool compress = true)
    {
        ArgumentNullException.ThrowIfNull(record);

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("version", CurrentVersion);
            writer.WriteString("source", "octopus-share");
            writer.WritePropertyName("providers");
            writer.WriteStartArray();
            writer.WriteStartObject();

            if (!string.IsNullOrWhiteSpace(record.ExternalId))
            {
                writer.WriteString("externalId", record.ExternalId.Trim());
            }
            writer.WriteString("name", SanitizeSingleLine(record.Name, MaxNameLength));
            writer.WriteString("protocol", ProviderProtocolNames.ToConfigName(record.Protocol));
            if (!string.IsNullOrWhiteSpace(record.BaseUrl))
            {
                writer.WriteString("baseUrl", record.BaseUrl.Trim().TrimEnd('/'));
            }
            if (record.Protocol == ProviderProtocol.Anthropic && !string.IsNullOrWhiteSpace(record.AuthEnvPreference))
            {
                writer.WriteString("authEnv", record.AuthEnvPreference.Trim());
            }
            if (record.Headers.Count > 0)
            {
                writer.WritePropertyName("headers");
                writer.WriteStartObject();
                foreach (var (k, v) in record.Headers)
                {
                    if (!string.IsNullOrWhiteSpace(k) && !ForbiddenHeaders.Contains(k))
                    {
                        writer.WriteString(k.Trim(), v ?? "");
                    }
                }
                writer.WriteEndObject();
            }
            writer.WriteBoolean("isolateConfigDir", record.IsolateConfigDir);
            writer.WriteBoolean("allowRemoteTunnel", record.AllowRemoteTunnel);
            if (record.Protocol == ProviderProtocol.Anthropic && record.EnableAutoModeServer)
            {
                writer.WriteBoolean("enableAutoModeServer", true);
            }
            if (record.Models.Count > 0)
            {
                writer.WritePropertyName("models");
                writer.WriteStartArray();
                foreach (var model in record.Models.Take(MaxModelsPerProvider))
                {
                    if (string.IsNullOrWhiteSpace(model.Id)) continue;
                    writer.WriteStartObject();
                    writer.WriteString("id", model.Id.Trim());
                    if (!string.IsNullOrWhiteSpace(model.DisplayName))
                    {
                        writer.WriteString("displayName", model.DisplayName.Trim());
                    }
                    if (!model.Enabled)
                    {
                        writer.WriteBoolean("enabled", false);
                    }
                    if (model.Tier != ModelSlotTier.None)
                    {
                        writer.WriteString("tier", model.Tier.ToString().ToLowerInvariant());
                    }
                    if (model.SupportedEfforts is { Count: > 0 })
                    {
                        writer.WritePropertyName("efforts");
                        writer.WriteStartArray();
                        foreach (var effort in model.SupportedEfforts)
                        {
                            if (!string.IsNullOrWhiteSpace(effort))
                            {
                                writer.WriteStringValue(effort.Trim().ToLowerInvariant());
                            }
                        }
                        writer.WriteEndArray();
                    }
                    if (model.ContextWindow is > 0)
                    {
                        writer.WriteNumber("contextWindow", model.ContextWindow.Value);
                    }
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        var jsonBytes = buffer.WrittenSpan.ToArray();
        byte[] encodedBytes;
        if (compress)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                gzip.Write(jsonBytes, 0, jsonBytes.Length);
            }
            encodedBytes = output.ToArray();
        }
        else
        {
            encodedBytes = jsonBytes;
        }

        return $"{Scheme}://{Host}{Path}?v={CurrentVersion}&data={ToBase64Url(encodedBytes)}";
    }

    /// <summary>Builds a flat query <c>octopus://provider/import</c> URI.</summary>
    public static string BuildQueryUri(
        string? baseUrl,
        string? apiKey = null,
        string? name = null,
        string? protocol = null,
        string? source = null,
        IEnumerable<string>? models = null,
        ProviderImportTarget target = ProviderImportTarget.Local,
        string? cloudMachineId = null)
    {
        var parts = new List<string> { $"v={CurrentVersion}" };
        if (target != ProviderImportTarget.Local) parts.Add($"target={FormatTarget(target)}");
        if (!string.IsNullOrWhiteSpace(cloudMachineId)) parts.Add($"cloudMachineId={Uri.EscapeDataString(cloudMachineId.Trim())}");
        if (!string.IsNullOrWhiteSpace(name)) parts.Add($"name={Uri.EscapeDataString(name.Trim())}");
        if (!string.IsNullOrWhiteSpace(protocol)) parts.Add($"protocol={Uri.EscapeDataString(protocol.Trim())}");
        if (!string.IsNullOrWhiteSpace(baseUrl)) parts.Add($"baseUrl={Uri.EscapeDataString(baseUrl.Trim())}");
        if (!string.IsNullOrWhiteSpace(apiKey)) parts.Add($"apiKey={Uri.EscapeDataString(apiKey.Trim())}");
        if (models is not null)
        {
            var joined = string.Join(",", models.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()));
            if (joined.Length > 0) parts.Add($"models={Uri.EscapeDataString(joined)}");
        }
        if (!string.IsNullOrWhiteSpace(source)) parts.Add($"source={Uri.EscapeDataString(source.Trim())}");
        return $"{Scheme}://{Host}{Path}?{string.Join("&", parts)}";
    }

    /// <summary>Formats <see cref="ProviderImportTarget"/> to its canonical OPIP v1 token (<c>local</c>, <c>cloud</c>, or <c>both</c>).</summary>
    public static string FormatTarget(ProviderImportTarget target) => target switch
    {
        ProviderImportTarget.Cloud => "cloud",
        ProviderImportTarget.Both => "both",
        _ => "local",
    };

    /// <summary>Parses a target token (<c>local</c>, <c>cloud</c>, <c>both</c>, or comma-separated combinations).</summary>
    public static bool TryParseTarget(string? raw, out ProviderImportTarget target, out string? error)
    {
        target = ProviderImportTarget.Local;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            return true;
        }

        ProviderImportTarget combined = 0;
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "local":
                case "desktop":
                case "client":
                    combined |= ProviderImportTarget.Local;
                    break;
                case "cloud":
                case "octopus-cloud":
                case "octopus_cloud":
                    combined |= ProviderImportTarget.Cloud;
                    break;
                case "both":
                case "all":
                    combined |= ProviderImportTarget.Both;
                    break;
                default:
                    error = $"Unsupported import target '{part}'. Expected local, cloud, or both.";
                    return false;
            }
        }

        target = combined == 0 ? ProviderImportTarget.Local : combined;
        return true;
    }

    /// <summary>
    /// Normalizes <paramref name="rawBaseUrl"/> for <paramref name="protocol"/> when fanning out one gateway root URL
    /// across multiple protocols (design/25-提供商深链导入协议.md §3.3).
    /// </summary>
    public static string NormalizeBaseUrlForProtocol(string rawBaseUrl, ProviderProtocol protocol, bool isMultiProtocolFanOut)
    {
        if (protocol == ProviderProtocol.GeminiOfficialKey)
        {
            return "https://generativelanguage.googleapis.com";
        }

        var trimmed = (rawBaseUrl ?? "").Trim().TrimEnd('/');
        if (trimmed.Length == 0 || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            return trimmed;
        }

        var path = uri.AbsolutePath.TrimEnd('/');
        if (protocol is ProviderProtocol.OpenAIResponses or ProviderProtocol.OpenAIChat)
        {
            if (string.IsNullOrEmpty(path))
            {
                return trimmed + "/v1";
            }
            return trimmed;
        }

        if (protocol is ProviderProtocol.Anthropic or ProviderProtocol.Gemini)
        {
            if (string.Equals(path, "/v1", StringComparison.OrdinalIgnoreCase))
            {
                return uri.GetLeftPart(UriPartial.Authority);
            }
            if (isMultiProtocolFanOut && path.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) && path.Length > 3)
            {
                var strippedPath = path[..^3];
                return uri.GetLeftPart(UriPartial.Authority) + strippedPath;
            }
            return trimmed;
        }

        return trimmed;
    }

    /// <summary>Validates an upstream endpoint URL against OPIP v1 security constraints.</summary>
    public static bool TryValidateEndpointUrl(
        string? rawUrl,
        out Uri? parsedUri,
        out bool isInsecureHttp,
        out string? error)
    {
        parsedUri = null;
        isInsecureHttp = false;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Missing baseUrl.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (ContainsControlChars(trimmed))
        {
            error = "baseUrl contains invalid control characters.";
            return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            error = "baseUrl must be a valid absolute URL (e.g. https://api.example.com).";
            return false;
        }

        if (uri.Scheme is not ("https" or "http"))
        {
            error = $"Unsupported URL scheme '{uri.Scheme}'. Only https:// and http:// are allowed.";
            return false;
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            error = "baseUrl must not contain embedded userinfo credentials.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(uri.Host))
        {
            error = "baseUrl is missing a valid host.";
            return false;
        }

        parsedUri = uri;
        isInsecureHttp = string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) && !uri.IsLoopback;
        return true;
    }

    public static bool TryParseProtocolToken(string? raw, out ProviderProtocol protocol)
    {
        protocol = ProviderProtocol.Anthropic;
        if (string.IsNullOrWhiteSpace(raw)) return false;

        var normalized = raw.Trim().ToLowerInvariant().Replace("_", "").Replace("-", "");
        switch (normalized)
        {
            case "anthropic" or "claude" or "anthropicmessages":
                protocol = ProviderProtocol.Anthropic;
                return true;
            case "openairesponses" or "responses" or "codex":
                protocol = ProviderProtocol.OpenAIResponses;
                return true;
            case "openaichat" or "openai" or "chat" or "openaicompatible" or "openaicompletions":
                protocol = ProviderProtocol.OpenAIChat;
                return true;
            case "gemini" or "gemininative" or "google":
                protocol = ProviderProtocol.Gemini;
                return true;
            case "geminiofficialkey" or "geminiofficial" or "aistudio":
                protocol = ProviderProtocol.GeminiOfficialKey;
                return true;
            default:
                return false;
        }
    }

    private static bool TryParseFlatQuery(
        Dictionary<string, string> query,
        int version,
        out ProviderImportPayload? payload,
        out string? error)
    {
        payload = null;
        error = null;

        var rawBaseUrl = GetFirst(query, "baseUrl", "endpoint", "url", "host", "apiHost");
        var rawApiKey = SanitizeApiKey(GetFirst(query, "apiKey", "key", "token"));
        var rawName = DecodeDisplayValue(GetFirst(query, "name", "title", "provider"));
        var rawProtocol = GetFirst(query, "protocol", "protocols", "apiFormat", "type");
        var rawModels = GetFirst(query, "models", "model");
        var opusModel = SanitizeSingleLine(GetFirst(query, "opus", "flagshipModel", "flagship"), 160);
        var sonnetModel = SanitizeSingleLine(GetFirst(query, "sonnet", "balancedModel", "balanced"), 160);
        var haikuModel = SanitizeSingleLine(GetFirst(query, "haiku", "fastModel", "fast"), 160);
        var authEnv = NormalizeAuthEnv(GetFirst(query, "authEnv", "authType"));
        var presetId = SanitizeSingleLine(GetFirst(query, "preset", "template"), 80);
        var isolate = ParseBool(GetFirst(query, "isolate", "isolateConfigDir"), defaultValue: true);
        var tunnel = ParseBool(GetFirst(query, "tunnel", "allowRemoteTunnel"), defaultValue: true);
        var autoModeServer = ParseBool(GetFirst(query, "autoModeServer", "enableAutoModeServer"), defaultValue: false);
        var pinAgents = ParseCsv(GetFirst(query, "pin", "pinAgents"), maxCount: 8);
        var externalId = SanitizeSingleLine(GetFirst(query, "externalId", "id"), MaxExternalIdLength);
        var source = SanitizeSingleLine(GetFirst(query, "source", "from"), 64);
        var homepage = ValidateOptionalHomepage(GetFirst(query, "docsUrl", "homepage"));
        var rawTarget = GetFirst(query, "target", "destination", "scope");
        var cloudMachineId = SanitizeSingleLine(GetFirst(query, "cloudMachineId", "machineId", "cloudId"), 128);

        if (!TryParseTarget(rawTarget, out var target, out error))
        {
            return false;
        }

        if (!TryResolveProtocols(rawProtocol, out var protocols, out var isAutoFanOut, out error))
        {
            return false;
        }

        var baseModels = BuildModelsFromCsvAndTiers(rawModels, opusModel, sonnetModel, haikuModel);
        if (baseModels.Count > MaxModelsPerProvider)
        {
            baseModels = baseModels.Take(MaxModelsPerProvider).ToList();
        }

        var items = new List<ProviderImportItem>();
        var isSingleGeminiOfficial = !isAutoFanOut && protocols.Count == 1 && protocols[0] == ProviderProtocol.GeminiOfficialKey;

        Uri? validatedBaseUri = null;
        var isInsecureHttp = false;
        if (!isSingleGeminiOfficial)
        {
            if (!TryValidateEndpointUrl(rawBaseUrl, out validatedBaseUri, out isInsecureHttp, out error))
            {
                return false;
            }
        }
        else if (!string.IsNullOrWhiteSpace(rawBaseUrl))
        {
            if (!TryValidateEndpointUrl(rawBaseUrl, out validatedBaseUri, out isInsecureHttp, out error))
            {
                return false;
            }
        }

        var baseName = SanitizeSingleLine(rawName, MaxNameLength);
        if (string.IsNullOrWhiteSpace(baseName))
        {
            baseName = isSingleGeminiOfficial
                ? "Google AI Studio"
                : (validatedBaseUri?.Host ?? "Imported Provider");
        }

        IReadOnlyList<ProviderProtocol> fanOutProtocols = isAutoFanOut ? FanOutOrder : protocols;
        var defaultSelection = isAutoFanOut
            ? ResolveAutoFanOutDefaultSelection(validatedBaseUri)
            : null;
        var isMulti = fanOutProtocols.Count > 1;

        foreach (var proto in fanOutProtocols)
        {
            var effectiveBaseUrl = proto == ProviderProtocol.GeminiOfficialKey
                ? "https://generativelanguage.googleapis.com"
                : NormalizeBaseUrlForProtocol(rawBaseUrl ?? "", proto, isMultiProtocolFanOut: isMulti);
            var targetHost = Uri.TryCreate(effectiveBaseUrl, UriKind.Absolute, out var u) ? u.Host : validatedBaseUri?.Host;
            var itemName = isMulti
                ? SanitizeSingleLine($"{baseName} ({ProviderProtocolNames.DisplayLabel(proto)})", MaxNameLength)
                : baseName;
            var itemExternalId = string.IsNullOrWhiteSpace(externalId)
                ? null
                : (isMulti ? SanitizeSingleLine($"{externalId}:{ProviderProtocolNames.ToConfigName(proto)}", MaxExternalIdLength) : externalId);

            items.Add(new ProviderImportItem
            {
                ExternalId = itemExternalId,
                Name = itemName,
                Protocol = proto,
                BaseUrl = effectiveBaseUrl,
                ApiKey = rawApiKey,
                AuthEnvPreference = proto == ProviderProtocol.Anthropic ? (authEnv ?? "ANTHROPIC_AUTH_TOKEN") : null,
                IsolateConfigDir = isolate,
                AllowRemoteTunnel = tunnel,
                EnableAutoModeServer = proto == ProviderProtocol.Anthropic && autoModeServer,
                PresetId = string.IsNullOrWhiteSpace(presetId) ? null : presetId,
                SelectedByDefault = defaultSelection?.Contains(proto) ?? true,
                IsInsecureHttp = proto != ProviderProtocol.GeminiOfficialKey && isInsecureHttp,
                TargetHost = targetHost,
                Models = CloneModels(baseModels),
                PinAgents = [.. pinAgents],
            });
        }

        if (items.Count == 0 || items.Count > MaxProviders)
        {
            error = $"Provider count must be between 1 and {MaxProviders}.";
            return false;
        }

        payload = new ProviderImportPayload
        {
            Version = version,
            Source = string.IsNullOrWhiteSpace(source) ? null : source,
            HomepageUrl = homepage,
            Target = target,
            CloudMachineId = string.IsNullOrWhiteSpace(cloudMachineId) ? null : cloudMachineId,
            IsAutoProtocolFanOut = isAutoFanOut,
            Items = items,
        };
        return true;
    }

    private static bool TryParseJson(
        byte[] jsonBytes,
        Dictionary<string, string>? queryOverrides,
        out ProviderImportPayload? payload,
        out string? error)
    {
        payload = null;
        error = null;

        try
        {
            using var doc = JsonDocument.Parse(jsonBytes, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 16,
            });

            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Provider import JSON root must be an object.";
                return false;
            }

            var version = CurrentVersion;
            if (TryGetInt(root, out var parsedVersion, "version", "v"))
            {
                if (parsedVersion < 1 || parsedVersion > CurrentVersion)
                {
                    error = $"Unsupported protocol version v{parsedVersion}.";
                    return false;
                }
                version = parsedVersion;
            }

            var topSource = SanitizeSingleLine(
                GetString(root, "source", "from")
                ?? (queryOverrides is not null ? GetFirst(queryOverrides, "source", "from") : null),
                64);
            var topHomepage = ValidateOptionalHomepage(
                GetString(root, "homepage", "docsUrl")
                ?? (queryOverrides is not null ? GetFirst(queryOverrides, "docsUrl", "homepage") : null));

            var rawTarget = (queryOverrides is not null ? GetFirst(queryOverrides, "target", "destination", "scope") : null)
                ?? GetString(root, "target", "destination", "scope");
            if (!TryParseTarget(rawTarget, out var topTarget, out error))
            {
                return false;
            }

            var topCloudMachineId = SanitizeSingleLine(
                (queryOverrides is not null ? GetFirst(queryOverrides, "cloudMachineId", "machineId", "cloudId") : null)
                ?? GetString(root, "cloudMachineId", "machineId", "cloudId"),
                128);

            var queryApiKey = queryOverrides is not null ? SanitizeApiKey(GetFirst(queryOverrides, "apiKey", "key", "token")) : null;
            var queryBaseUrl = queryOverrides is not null ? GetFirst(queryOverrides, "baseUrl", "endpoint", "url", "host", "apiHost") : null;
            var queryName = queryOverrides is not null ? DecodeDisplayValue(GetFirst(queryOverrides, "name", "title", "provider")) : null;

            var itemElements = new List<JsonElement>();
            if (root.TryGetProperty("providers", out var providersEl) && providersEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in providersEl.EnumerateArray())
                {
                    if (entry.ValueKind == JsonValueKind.Object)
                    {
                        itemElements.Add(entry);
                    }
                }
            }
            else
            {
                // Single-provider JSON object shorthand (also matches Cherry Studio {cherryConfig} payload).
                itemElements.Add(root);
            }

            if (itemElements.Count == 0)
            {
                error = "No provider entries found in payload.";
                return false;
            }

            if (itemElements.Count > MaxProviders)
            {
                error = $"Payload contains too many providers (max {MaxProviders}).";
                return false;
            }

            var items = new List<ProviderImportItem>();
            var anyAutoFanOut = false;

            foreach (var entry in itemElements)
            {
                var rawBaseUrl = GetString(entry, "baseUrl", "endpoint", "url", "apiHost", "host") ?? queryBaseUrl;
                var rawApiKey = SanitizeApiKey(GetString(entry, "apiKey", "key", "token")) ?? queryApiKey;
                var rawName = GetString(entry, "name", "title", "provider") ?? queryName;
                var rawProtocol = GetString(entry, "protocol", "protocols", "apiFormat", "type");
                var authEnv = NormalizeAuthEnv(GetString(entry, "authEnv", "authEnvPreference", "authType"));
                var presetId = SanitizeSingleLine(GetString(entry, "preset", "template"), 80);
                var externalId = SanitizeSingleLine(GetString(entry, "externalId", "id"), MaxExternalIdLength);
                var isolate = GetBool(entry, defaultValue: true, "isolateConfigDir", "isolate");
                var tunnel = GetBool(entry, defaultValue: true, "allowRemoteTunnel", "tunnel");
                var autoModeServer = GetBool(entry, defaultValue: false, "enableAutoModeServer", "autoModeServer");

                if (!TryParseHeaders(entry, out var headers, out error))
                {
                    return false;
                }

                var models = ParseJsonModels(entry);
                var pinAgents = ParseJsonStringList(entry, "pinAgents", "pin", maxCount: 8);

                if (!TryResolveProtocols(rawProtocol, out var protocols, out var isAutoFanOut, out error))
                {
                    return false;
                }

                // If the JSON comes from Cherry Studio ({ id, baseUrl, apiKey }) without explicit protocol, treat as auto fan-out.
                var isSingleGeminiOfficial = !isAutoFanOut && protocols.Count == 1 && protocols[0] == ProviderProtocol.GeminiOfficialKey;
                Uri? validatedBaseUri = null;
                var isInsecureHttp = false;
                if (!isSingleGeminiOfficial)
                {
                    if (!TryValidateEndpointUrl(rawBaseUrl, out validatedBaseUri, out isInsecureHttp, out error))
                    {
                        return false;
                    }
                }
                else if (!string.IsNullOrWhiteSpace(rawBaseUrl))
                {
                    if (!TryValidateEndpointUrl(rawBaseUrl, out validatedBaseUri, out isInsecureHttp, out error))
                    {
                        return false;
                    }
                }

                var baseName = SanitizeSingleLine(rawName, MaxNameLength);
                if (string.IsNullOrWhiteSpace(baseName))
                {
                    baseName = isSingleGeminiOfficial
                        ? "Google AI Studio"
                        : (validatedBaseUri?.Host ?? "Imported Provider");
                }

                if (isAutoFanOut) anyAutoFanOut = true;
                IReadOnlyList<ProviderProtocol> fanOutProtocols = isAutoFanOut ? FanOutOrder : protocols;
                var defaultSelection = isAutoFanOut ? ResolveAutoFanOutDefaultSelection(validatedBaseUri) : null;
                var isMulti = fanOutProtocols.Count > 1;

                foreach (var proto in fanOutProtocols)
                {
                    var effectiveBaseUrl = proto == ProviderProtocol.GeminiOfficialKey
                        ? "https://generativelanguage.googleapis.com"
                        : (isMulti
                            ? NormalizeBaseUrlForProtocol(rawBaseUrl ?? "", proto, isMultiProtocolFanOut: true)
                            : (rawBaseUrl ?? "").Trim().TrimEnd('/'));
                    var targetHost = Uri.TryCreate(effectiveBaseUrl, UriKind.Absolute, out var u) ? u.Host : validatedBaseUri?.Host;
                    var itemName = isMulti
                        ? SanitizeSingleLine($"{baseName} ({ProviderProtocolNames.DisplayLabel(proto)})", MaxNameLength)
                        : baseName;
                    var itemExternalId = string.IsNullOrWhiteSpace(externalId)
                        ? null
                        : (isMulti ? SanitizeSingleLine($"{externalId}:{ProviderProtocolNames.ToConfigName(proto)}", MaxExternalIdLength) : externalId);

                    items.Add(new ProviderImportItem
                    {
                        ExternalId = itemExternalId,
                        Name = itemName,
                        Protocol = proto,
                        BaseUrl = effectiveBaseUrl,
                        ApiKey = rawApiKey,
                        AuthEnvPreference = proto == ProviderProtocol.Anthropic ? (authEnv ?? "ANTHROPIC_AUTH_TOKEN") : null,
                        Headers = new Dictionary<string, string>(headers, StringComparer.Ordinal),
                        IsolateConfigDir = isolate,
                        AllowRemoteTunnel = tunnel,
                        EnableAutoModeServer = proto == ProviderProtocol.Anthropic && autoModeServer,
                        PresetId = string.IsNullOrWhiteSpace(presetId) ? null : presetId,
                        SelectedByDefault = defaultSelection?.Contains(proto) ?? true,
                        IsInsecureHttp = proto != ProviderProtocol.GeminiOfficialKey && isInsecureHttp,
                        TargetHost = targetHost,
                        Models = CloneModels(models),
                        PinAgents = [.. pinAgents],
                    });
                }
            }

            if (items.Count == 0 || items.Count > MaxProviders)
            {
                error = $"Expanded provider count must be between 1 and {MaxProviders}.";
                return false;
            }

            payload = new ProviderImportPayload
            {
                Version = version,
                Source = string.IsNullOrWhiteSpace(topSource) ? null : topSource,
                HomepageUrl = topHomepage,
                Target = topTarget,
                CloudMachineId = string.IsNullOrWhiteSpace(topCloudMachineId) ? null : topCloudMachineId,
                IsAutoProtocolFanOut = anyAutoFanOut && itemElements.Count == 1,
                Items = items,
            };
            return true;
        }
        catch (JsonException ex)
        {
            error = $"Invalid JSON payload: {ex.Message}";
            return false;
        }
    }

    private static bool TryResolveProtocols(
        string? rawProtocol,
        out List<ProviderProtocol> protocols,
        out bool isAutoFanOut,
        out string? error)
    {
        protocols = [];
        isAutoFanOut = false;
        error = null;

        if (string.IsNullOrWhiteSpace(rawProtocol))
        {
            isAutoFanOut = true;
            return true;
        }

        var trimmed = rawProtocol.Trim();
        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
        {
            isAutoFanOut = true;
            return true;
        }

        if (string.Equals(trimmed, "all", StringComparison.OrdinalIgnoreCase))
        {
            protocols.AddRange(FanOutOrder);
            return true;
        }

        var seen = new HashSet<ProviderProtocol>();
        foreach (var part in trimmed.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, "auto", StringComparison.OrdinalIgnoreCase))
            {
                isAutoFanOut = true;
                return true;
            }
            if (string.Equals(part, "all", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var p in FanOutOrder)
                {
                    if (seen.Add(p)) protocols.Add(p);
                }
                continue;
            }
            if (!TryParseProtocolToken(part, out var parsed))
            {
                error = $"Unsupported protocol '{part}'.";
                return false;
            }
            if (seen.Add(parsed))
            {
                protocols.Add(parsed);
            }
        }

        if (protocols.Count == 0)
        {
            isAutoFanOut = true;
        }
        return true;
    }

    private static HashSet<ProviderProtocol> ResolveAutoFanOutDefaultSelection(Uri? baseUri)
    {
        if (baseUri is not null)
        {
            var path = baseUri.AbsolutePath.TrimEnd('/').ToLowerInvariant();
            if (path.EndsWith("/anthropic", StringComparison.Ordinal) || path.Contains("/anthropic/", StringComparison.Ordinal))
            {
                return [ProviderProtocol.Anthropic];
            }
            if (path.Contains("compatible-mode", StringComparison.Ordinal) || path.EndsWith("/api/v1", StringComparison.Ordinal))
            {
                return [ProviderProtocol.OpenAIChat];
            }
            if (baseUri.Host.Contains("generativelanguage.googleapis.com", StringComparison.OrdinalIgnoreCase))
            {
                return [ProviderProtocol.Gemini];
            }
        }

        // Default multi-protocol fan-out covers flagship coding agents (Claude Code + Codex CLI).
        return [ProviderProtocol.Anthropic, ProviderProtocol.OpenAIResponses];
    }

    private static bool TryDecodePayloadBytes(string encoded, out byte[] jsonBytes, out string? error)
    {
        jsonBytes = [];
        error = null;

        var trimmed = encoded.Trim();
        if (trimmed.Length > MaxUriLength)
        {
            error = "Encoded payload exceeds maximum allowed size.";
            return false;
        }

        byte[] raw;
        try
        {
            raw = FromBase64Flexible(trimmed);
        }
        catch (FormatException)
        {
            error = "Payload is not valid Base64/Base64Url.";
            return false;
        }

        if (raw.Length == 0)
        {
            error = "Payload is empty.";
            return false;
        }

        // Detect GZip magic bytes (0x1F 0x8B) and stream-decompress with strict cap against zip bombs.
        if (raw.Length >= 2 && raw[0] == 0x1F && raw[1] == 0x8B)
        {
            try
            {
                using var input = new MemoryStream(raw);
                using var gzip = new GZipStream(input, CompressionMode.Decompress);
                using var output = new MemoryStream();
                var buffer = new byte[4096];
                int read;
                while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
                {
                    if (output.Length + read > MaxDecompressedBytes)
                    {
                        error = $"Decompressed payload exceeds safety limit ({MaxDecompressedBytes} bytes).";
                        return false;
                    }
                    output.Write(buffer, 0, read);
                }
                jsonBytes = output.ToArray();
                return true;
            }
            catch (InvalidDataException ex)
            {
                error = $"Invalid GZip payload: {ex.Message}";
                return false;
            }
        }

        if (raw.Length > MaxDecompressedBytes)
        {
            error = $"Decoded payload exceeds safety limit ({MaxDecompressedBytes} bytes).";
            return false;
        }

        jsonBytes = raw;
        return true;
    }

    private static bool TryParseHeaders(JsonElement entry, out Dictionary<string, string> headers, out string? error)
    {
        headers = [with(StringComparer.Ordinal)];
        error = null;

        if (!entry.TryGetProperty("headers", out var headersEl) || headersEl.ValueKind != JsonValueKind.Object)
        {
            return true;
        }

        foreach (var prop in headersEl.EnumerateObject())
        {
            if (headers.Count >= MaxHeaders)
            {
                error = $"Too many custom headers (max {MaxHeaders}).";
                return false;
            }

            var key = prop.Name.Trim();
            if (string.IsNullOrWhiteSpace(key) || ContainsControlChars(key))
            {
                error = "Custom header name is invalid.";
                return false;
            }
            if (ForbiddenHeaders.Contains(key))
            {
                error = $"Custom header '{key}' is not allowed.";
                return false;
            }

            var val = prop.Value.ValueKind == JsonValueKind.String ? (prop.Value.GetString() ?? "") : prop.Value.ToString();
            if (ContainsControlChars(val))
            {
                error = $"Custom header '{key}' contains invalid control characters.";
                return false;
            }

            headers[key] = val.Trim();
        }
        return true;
    }

    private static List<ManagedModelSpec> ParseJsonModels(JsonElement entry)
    {
        var result = new List<ManagedModelSpec>();
        HashSet<string> seen = [with(StringComparer.Ordinal)];

        if (entry.TryGetProperty("models", out var modelsEl))
        {
            if (modelsEl.ValueKind == JsonValueKind.String)
            {
                foreach (var id in ParseCsv(modelsEl.GetString(), MaxModelsPerProvider))
                {
                    if (seen.Add(id))
                    {
                        result.Add(new ManagedModelSpec { Id = id, Enabled = true });
                    }
                }
            }
            else if (modelsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in modelsEl.EnumerateArray())
                {
                    if (result.Count >= MaxModelsPerProvider) break;

                    if (item.ValueKind == JsonValueKind.String)
                    {
                        var id = SanitizeSingleLine(item.GetString(), 160);
                        if (!string.IsNullOrWhiteSpace(id) && seen.Add(id))
                        {
                            result.Add(new ManagedModelSpec { Id = id, Enabled = true });
                        }
                    }
                    else if (item.ValueKind == JsonValueKind.Object)
                    {
                        var id = SanitizeSingleLine(GetString(item, "id", "model"), 160);
                        if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;

                        var displayName = SanitizeSingleLine(GetString(item, "displayName", "name"), 160);
                        var enabled = GetBool(item, defaultValue: true, "enabled");
                        var tier = ParseTier(GetString(item, "tier"));
                        var efforts = ParseJsonStringList(item, "efforts", "supportedEfforts", maxCount: 8)
                            .Select(e => e.ToLowerInvariant())
                            .Distinct(StringComparer.Ordinal)
                            .ToList();
                        int? contextWindow = TryGetInt(item, out var cw, "contextWindow") && cw > 0 ? cw : null;

                        result.Add(new ManagedModelSpec
                        {
                            Id = id,
                            DisplayName = string.IsNullOrWhiteSpace(displayName) ? null : displayName,
                            Enabled = enabled,
                            Tier = tier,
                            SupportedEfforts = efforts.Count > 0 ? efforts : null,
                            ContextWindow = contextWindow,
                        });
                    }
                }
            }
        }

        // Also support shorthand single "model" or Anthropic tier fields in JSON objects.
        var singleModel = SanitizeSingleLine(GetString(entry, "model"), 160);
        if (!string.IsNullOrWhiteSpace(singleModel) && seen.Add(singleModel) && result.Count < MaxModelsPerProvider)
        {
            result.Add(new ManagedModelSpec { Id = singleModel, Enabled = true });
        }

        ApplyTierShortcut(result, seen, SanitizeSingleLine(GetString(entry, "opus", "flagshipModel", "flagship"), 160), ModelSlotTier.Flagship);
        ApplyTierShortcut(result, seen, SanitizeSingleLine(GetString(entry, "sonnet", "balancedModel", "balanced"), 160), ModelSlotTier.Balanced);
        ApplyTierShortcut(result, seen, SanitizeSingleLine(GetString(entry, "haiku", "fastModel", "fast"), 160), ModelSlotTier.Fast);

        return result;
    }

    private static List<ManagedModelSpec> BuildModelsFromCsvAndTiers(
        string? rawModels,
        string? opusModel,
        string? sonnetModel,
        string? haikuModel)
    {
        var result = new List<ManagedModelSpec>();
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        foreach (var id in ParseCsv(rawModels, MaxModelsPerProvider))
        {
            if (seen.Add(id))
            {
                result.Add(new ManagedModelSpec { Id = id, Enabled = true });
            }
        }
        ApplyTierShortcut(result, seen, opusModel, ModelSlotTier.Flagship);
        ApplyTierShortcut(result, seen, sonnetModel, ModelSlotTier.Balanced);
        ApplyTierShortcut(result, seen, haikuModel, ModelSlotTier.Fast);
        return result;
    }

    private static void ApplyTierShortcut(
        List<ManagedModelSpec> list,
        HashSet<string> seen,
        string? modelId,
        ModelSlotTier tier)
    {
        if (string.IsNullOrWhiteSpace(modelId)) return;
        var existing = list.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.Ordinal));
        if (existing is not null)
        {
            existing.Tier = tier;
            existing.Enabled = true;
        }
        else if (list.Count < MaxModelsPerProvider && seen.Add(modelId))
        {
            list.Add(new ManagedModelSpec { Id = modelId, Enabled = true, Tier = tier });
        }
    }

    private static ModelSlotTier ParseTier(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ModelSlotTier.None;
        return raw.Trim().ToLowerInvariant() switch
        {
            "flagship" or "opus" => ModelSlotTier.Flagship,
            "balanced" or "sonnet" => ModelSlotTier.Balanced,
            "fast" or "haiku" => ModelSlotTier.Fast,
            _ => ModelSlotTier.None,
        };
    }

    private static string? NormalizeAuthEnv(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "anthropic_api_key" or "apikey" or "api_key" or "api-key" => "ANTHROPIC_API_KEY",
            "anthropic_auth_token" or "token" or "auth_token" or "auth-token" => "ANTHROPIC_AUTH_TOKEN",
            _ => null,
        };
    }

    private static string? ValidateOptionalHomepage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (ContainsControlChars(trimmed)) return null;
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
            && string.IsNullOrEmpty(uri.UserInfo))
        {
            return uri.AbsoluteUri;
        }
        return null;
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        Dictionary<string, string> map = [with(StringComparer.OrdinalIgnoreCase)];
        if (string.IsNullOrEmpty(query)) return map;
        var span = query.StartsWith('?') ? query[1..] : query;
        foreach (var pair in span.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0) continue;
            // Preserve '+' literally so Base64 / API tokens are never corrupted into spaces.
            var key = SafeUnescape(pair[..eq]);
            var val = SafeUnescape(pair[(eq + 1)..]);
            if (!string.IsNullOrEmpty(key) && !map.ContainsKey(key))
            {
                map[key] = val;
            }
        }
        return map;
    }

    private static string SafeUnescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }

    private static string? DecodeDisplayValue(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Replace('+', ' ').Trim();

    private static string? GetFirst(Dictionary<string, string> map, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (map.TryGetValue(key, out var val) && !string.IsNullOrWhiteSpace(val))
            {
                return val;
            }
        }
        return null;
    }

    private static string? GetString(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(obj, key, out var el) && el.ValueKind == JsonValueKind.String)
            {
                var value = el.GetString();
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        return null;
    }

    private static bool TryGetInt(JsonElement obj, out int value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(obj, key, out var el))
            {
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out value)) return true;
                if (el.ValueKind == JsonValueKind.String && int.TryParse(el.GetString(), out value)) return true;
            }
        }
        value = 0;
        return false;
    }

    private static bool GetBool(JsonElement obj, bool defaultValue, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(obj, key, out var el))
            {
                if (el.ValueKind == JsonValueKind.True) return true;
                if (el.ValueKind == JsonValueKind.False) return false;
                if (el.ValueKind == JsonValueKind.String) return ParseBool(el.GetString(), defaultValue);
                if (el.ValueKind == JsonValueKind.Number && el.TryGetInt32(out var n)) return n != 0;
            }
        }
        return defaultValue;
    }

    private static List<string> ParseJsonStringList(JsonElement obj, string primaryKey, string fallbackKey, int maxCount)
    {
        var list = new List<string>();
        if (!TryGetPropertyIgnoreCase(obj, primaryKey, out var el)
            && !TryGetPropertyIgnoreCase(obj, fallbackKey, out el))
        {
            return list;
        }

        if (el.ValueKind == JsonValueKind.String)
        {
            return ParseCsv(el.GetString(), maxCount);
        }

        if (el.ValueKind == JsonValueKind.Array)
        {
            HashSet<string> seen = [with(StringComparer.OrdinalIgnoreCase)];
            foreach (var item in el.EnumerateArray())
            {
                if (list.Count >= maxCount) break;
                if (item.ValueKind != JsonValueKind.String) continue;
                var val = SanitizeSingleLine(item.GetString(), 80);
                if (!string.IsNullOrWhiteSpace(val) && seen.Add(val))
                {
                    list.Add(val);
                }
            }
        }
        return list;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value)) return true;
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static bool ParseBool(string? raw, bool defaultValue)
    {
        if (string.IsNullOrWhiteSpace(raw)) return defaultValue;
        return raw.Trim().ToLowerInvariant() switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => defaultValue,
        };
    }

    private static List<string> ParseCsv(string? raw, int maxCount)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        foreach (var part in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (list.Count >= maxCount) break;
            var clean = SanitizeSingleLine(part, 160);
            if (!string.IsNullOrWhiteSpace(clean) && seen.Add(clean))
            {
                list.Add(clean);
            }
        }
        return list;
    }

    private static string? SanitizeApiKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        return ContainsControlChars(trimmed) ? null : trimmed;
    }

    private static string SanitizeSingleLine(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var sb = new StringBuilder(Math.Min(value.Length, maxLength));
        foreach (var ch in value.Trim())
        {
            if (char.IsControl(ch)) continue;
            sb.Append(ch);
            if (sb.Length >= maxLength) break;
        }
        return sb.ToString().Trim();
    }

    private static bool ContainsControlChars(string value)
    {
        foreach (var ch in value)
        {
            if (char.IsControl(ch)) return true;
        }
        return false;
    }

    private static List<ManagedModelSpec> CloneModels(List<ManagedModelSpec> models) =>
        models.Select(m => new ManagedModelSpec
        {
            Id = m.Id,
            DisplayName = m.DisplayName,
            Enabled = m.Enabled,
            Tier = m.Tier,
            SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
            ContextWindow = m.ContextWindow,
        }).ToList();

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');

    private static byte[] FromBase64Flexible(string value)
    {
        var cleaned = value.Replace('-', '+').Replace('_', '/').Replace(" ", "+");
        var mod = cleaned.Length % 4;
        if (mod == 2) cleaned += "==";
        else if (mod == 3) cleaned += "=";
        else if (mod == 1) throw new FormatException("Invalid base64 length.");
        return Convert.FromBase64String(cleaned);
    }
}
