using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents;

/// <summary>Reads Hermes' selected provider without running its interactive model selector or changing its files.</summary>
internal static partial class HermesModelDiscovery
{
    private const int MaxFileBytes = 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(4) };

    public static async Task<IReadOnlyList<AgentOption>> DiscoverAsync(IReadOnlyDictionary<string, string> environment,
        HttpClient? httpClient = null, CancellationToken cancellationToken = default, IProcessRunner? runner = null, string? executable = null)
    {
        var env = new Dictionary<string, string>(environment, OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var home = Value(env, "HOME") ?? Value(env, "USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var configPath = await ResolveConfigPathAsync(env, home, runner, executable, cancellationToken).ConfigureAwait(false);
        var hermesHome = Path.GetDirectoryName(configPath)!;
        ReadEnvironment(Path.Combine(hermesHome, ".env"), env);
        var root = ReadConfig(configPath);
        if (root is null) return [];
        var model = root["model"] as JsonObject;
        var selectedProvider = Expand(Text(model, "provider") ?? Text(root, "provider") ?? "", env);
        var providerName = selectedProvider.StartsWith("custom:", StringComparison.OrdinalIgnoreCase) ? selectedProvider[7..] : selectedProvider;
        var provider = (root["providers"] as JsonObject)?[providerName] as JsonObject;
        var modelBase = Expand(Text(model, "base_url", "api_base") ?? Text(root, "base_url", "api_base") ?? "", env);
        if (provider is null && root["custom_providers"] is JsonArray customs)
        {
            provider = customs.OfType<JsonObject>().FirstOrDefault(item => Text(item, "name") == providerName)
                ?? customs.OfType<JsonObject>().FirstOrDefault(item => modelBase.Length > 0 && Expand(Text(item, "base_url") ?? "", env).TrimEnd('/') == modelBase.TrimEnd('/'));
        }

        var options = new List<AgentOption>();
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        void Add(string? id, string? label = null)
        {
            id = Expand(id ?? "", env).Trim();
            if (id.Length > 0 && !id.Any(char.IsWhiteSpace) && !id.Contains("${", StringComparison.Ordinal) && seen.Add(id))
                options.Add(new AgentOption { Id = id, Label = label });
        }
        Add(model is null ? Scalar(root["model"]) : Text(model, "default", "model", "name"));
        Add(Text(provider, "model", "default_model", "defaultModel"));
        if (provider?["models"] is JsonObject configured)
        {
            foreach (var (id, details) in configured)
                if (!id.StartsWith("__", StringComparison.Ordinal)) Add(id, Text(details as JsonObject, "name", "label", "display_name"));
        }
        else if (provider?["models"] is JsonArray listed)
        {
            foreach (var item in listed) Add(item is JsonObject obj ? Text(obj, "id", "model") : Scalar(item), Text(item as JsonObject, "name", "label"));
        }

        var providerBase = Expand(Text(provider, "base_url", "baseUrl", "api", "url") ?? "", env);
        var baseUrl = First(modelBase, providerBase);
        var modelKeyName = Text(model, "key_env");
        var modelKey = Text(model, "api_key");
        // A model-level endpoint override may point at another service: only explicitly associated
        // credentials can follow it. Missing key_env never falls back to another provider's key.
        var mayUseProviderKey = modelBase.Length == 0 || providerBase.Length == 0 || SameOrigin(modelBase, providerBase);
        var keyName = modelKeyName ?? (modelKey is null && mayUseProviderKey ? Text(provider, "key_env", "keyEnv", "api_key_env", "apiKeyEnv") : null);
        var token = keyName is not null ? Value(env, keyName)
            : Expand(modelKey ?? (mayUseProviderKey ? Text(provider, "api_key", "apiKey") : null) ?? "", env);
        var apiMode = Text(model, "api_mode") ?? Text(provider, "api_mode", "apiMode") ?? "";
        // Only infer credentials for the selected built-in route. Never send a key from another provider.
        if (selectedProvider is "custom" or "openai" || (selectedProvider is "" or "auto" && Value(env, "OPENAI_BASE_URL") is not null))
        {
            baseUrl = First(baseUrl, Value(env, "OPENAI_BASE_URL"));
            if (keyName is null && mayUseProviderKey) token = First(token, Value(env, "OPENAI_API_KEY"));
        }
        else if (selectedProvider == "anthropic")
        {
            baseUrl = First(baseUrl, Value(env, "ANTHROPIC_BASE_URL"));
            if (keyName is null && mayUseProviderKey) token = First(token, Value(env, "ANTHROPIC_API_KEY"));
            apiMode = "anthropic";
        }
        if (string.IsNullOrWhiteSpace(baseUrl) || baseUrl.Contains("${", StringComparison.Ordinal)
            || !Uri.TryCreate(baseUrl.TrimEnd('/') + "/models", UriKind.Absolute, out var endpoint)
            || endpoint.Scheme is not ("http" or "https") || endpoint.UserInfo.Length > 0)
        {
            return options;
        }
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (apiMode.StartsWith("anthropic", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(token)) request.Headers.TryAddWithoutValidation("x-api-key", token);
                request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            }
            else if (!string.IsNullOrEmpty(token))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            using var response = await (httpClient ?? Http).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode || response.Content.Headers.ContentLength > MaxFileBytes * 2) return options;
            await response.Content.LoadIntoBufferAsync(MaxFileBytes * 2, timeout.Token).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            foreach (var option in ThirdPartyModelDiscovery.ParseGatewayModelsJson(json)) Add(option.Id, option.Label);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException or FormatException) { }
        return options;
    }

    private static async Task<string> ResolveConfigPathAsync(IReadOnlyDictionary<string, string> environment, string home,
        IProcessRunner? runner, string? executable, CancellationToken cancellationToken)
    {
        var explicitHome = Value(environment, "HERMES_HOME");
        if (!string.IsNullOrWhiteSpace(explicitHome))
        {
            var expanded = Expand(explicitHome, environment);
            if (expanded.StartsWith("~/", StringComparison.Ordinal) || expanded.StartsWith("~\\", StringComparison.Ordinal)) expanded = Path.Combine(home, expanded[2..]);
            var explicitPath = Path.Combine(expanded, "config.yaml");
            if (File.Exists(explicitPath)) return explicitPath;
        }
        if (runner is not null && !string.IsNullOrWhiteSpace(executable))
        {
            // The scanned executable may be a .cmd wrapper that sets HERMES_HOME itself. The
            // existing process runner handles batch quoting; these are fixed read-only arguments.
            var result = await runner.RunAsync(executable, ["config", "path"], environment,
                timeout: TimeSpan.FromSeconds(5), cancellationToken: cancellationToken).ConfigureAwait(false);
            if (result.Succeeded)
            {
                foreach (var raw in AnsiEscape().Replace(result.StandardOutput, "").Split('\n'))
                {
                    var path = raw.Trim().Trim('"', '\'');
                    if (Path.IsPathFullyQualified(path) && path.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase) && File.Exists(path)) return path;
                }
            }
        }
        return Path.Combine(home, ".hermes", "config.yaml");
    }

    private static bool SameOrigin(string left, string right) => Uri.TryCreate(left, UriKind.Absolute, out var a)
        && Uri.TryCreate(right, UriKind.Absolute, out var b) && a.Scheme == b.Scheme && a.Host == b.Host && a.Port == b.Port;

    private static string? First(params string?[] values) => values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    private static string? Value(IReadOnlyDictionary<string, string> env, string key) => env.TryGetValue(key, out var value) ? value : null;
    private static string Expand(string value, IReadOnlyDictionary<string, string> env) => EnvironmentReference().Replace(value, match => Value(env, match.Groups[1].Value) ?? match.Value);
    private static string? Scalar(JsonNode? node) => node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    private static string? Text(JsonObject? node, params string[] keys) => node is null ? null : keys.Select(key => Scalar(node[key])).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));

    private static void ReadEnvironment(string path, Dictionary<string, string> env)
    {
        var text = ReadSmallFile(path);
        if (text is null) return;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("export ", StringComparison.Ordinal)) line = line[7..].TrimStart();
            var equals = line.IndexOf('=');
            if (equals <= 0 || line.StartsWith('#')) continue;
            var key = line[..equals].Trim();
            if (!EnvironmentName().IsMatch(key)) continue;
            env.TryAdd(key, Unquote(WithoutComment(line[(equals + 1)..]).Trim()));
        }
    }

    private static string? ReadSmallFile(string path)
    {
        try { return File.Exists(path) && new FileInfo(path).Length <= MaxFileBytes ? File.ReadAllText(path) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // Hermes writes ordinary scalar mappings/lists. Read just that data shape; never evaluate tags,
    // anchors, commands or arbitrary YAML objects. JSON (also valid YAML) is supported directly.
    private static JsonObject? ReadConfig(string path)
    {
        var text = ReadSmallFile(path);
        if (text is null) return null;
        try
        {
            if (text.TrimStart().StartsWith('{')) return JsonNode.Parse(text) as JsonObject;
            var lines = text.Split('\n').Select(raw => (Indent: raw.TakeWhile(c => c == ' ').Count(), Text: WithoutComment(raw).Trim()))
                .Where(line => line.Text.Length > 0 && line.Text != "---").ToArray();
            var index = 0;
            return lines.Length == 0 ? new JsonObject() : ReadBlock(lines, ref index, lines[0].Indent) as JsonObject;
        }
        catch (Exception e) when (e is JsonException or FormatException or InvalidOperationException or ArgumentException) { return null; }
    }

    private static JsonNode ReadBlock((int Indent, string Text)[] lines, ref int index, int indent)
    {
        if (lines[index].Text.StartsWith("- ", StringComparison.Ordinal))
        {
            var array = new JsonArray();
            while (index < lines.Length && lines[index].Indent == indent && lines[index].Text.StartsWith("- ", StringComparison.Ordinal))
            {
                var value = lines[index++].Text[2..].Trim();
                var colon = FindSeparator(value, ':');
                if (colon >= 0 && (colon + 1 == value.Length || char.IsWhiteSpace(value[colon + 1])))
                {
                    var entry = new JsonObject { [Unquote(value[..colon].Trim())] = Inline(value[(colon + 1)..].Trim()) };
                    if (index < lines.Length && lines[index].Indent > indent && ReadBlock(lines, ref index, lines[index].Indent) is JsonObject extra)
                        foreach (var pair in extra) entry[pair.Key] = pair.Value?.DeepClone();
                    array.Add((JsonNode)entry);
                }
                else
                {
                    array.Add(Inline(value));
                }
            }
            return array;
        }
        var map = new JsonObject();
        while (index < lines.Length && lines[index].Indent == indent && !lines[index].Text.StartsWith("- ", StringComparison.Ordinal))
        {
            var line = lines[index++].Text;
            var colon = FindSeparator(line, ':');
            if (colon < 0) throw new FormatException();
            var key = Unquote(line[..colon].Trim());
            var value = line[(colon + 1)..].Trim();
            if (value.Length == 0 && index < lines.Length && (lines[index].Indent > indent
                || (lines[index].Indent == indent && lines[index].Text.StartsWith("- ", StringComparison.Ordinal))))
            {
                map[key] = ReadBlock(lines, ref index, lines[index].Indent);
            }
            else
            {
                map[key] = Inline(value);
                // Multiline prose elsewhere in config is not model metadata.
                while (index < lines.Length && lines[index].Indent > indent) index++;
            }
        }
        return map;
    }

    private static JsonNode? Inline(string value)
    {
        if (value.Length == 0 || value is "null" or "~") return null;
        if (value.StartsWith('!') || value.StartsWith('&') || value.StartsWith('*')) throw new FormatException();
        if (value.StartsWith('[') && value.EndsWith(']'))
        {
            var array = new JsonArray();
            foreach (var part in SplitFlow(value[1..^1])) array.Add(Inline(part.Trim()));
            return array;
        }
        if (value.StartsWith('{') && value.EndsWith('}'))
        {
            var map = new JsonObject();
            foreach (var part in SplitFlow(value[1..^1]))
            {
                var colon = FindSeparator(part, ':');
                if (colon < 0) throw new FormatException();
                map[Unquote(part[..colon].Trim())] = Inline(part[(colon + 1)..].Trim());
            }
            return map;
        }
        return JsonValue.Create(Unquote(value));
    }

    private static IEnumerable<string> SplitFlow(string value)
    {
        while (value.Length > 0)
        {
            var comma = FindSeparator(value, ',');
            if (comma < 0) { yield return value; yield break; }
            yield return value[..comma];
            value = value[(comma + 1)..];
        }
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') return value[1..^1].Replace("''", "'", StringComparison.Ordinal);
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') return JsonNode.Parse(value)?.GetValue<string>() ?? "";
        return value;
    }

    private static string WithoutComment(string value)
    {
        var index = FindSeparator(value, '#');
        return index >= 0 && (index == 0 || char.IsWhiteSpace(value[index - 1])) ? value[..index] : value;
    }

    private static int FindSeparator(string text, char separator)
    {
        var quote = '\0';
        var depth = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (quote != '\0')
            {
                if (ch == '\\' && quote == '"') { i++; continue; }
                if (ch == quote) quote = '\0';
            }
            else if (ch is '\'' or '"')
            {
                quote = ch;
            }
            else if (ch == separator && depth == 0)
            {
                return i;
            }
            else if (ch is '[' or '{')
            {
                depth++;
            }
            else if (ch is ']' or '}')
            {
                depth--;
            }
        }
        return -1;
    }

    [GeneratedRegex(@"\$\{([A-Za-z_][A-Za-z0-9_]*)\}")]
    private static partial Regex EnvironmentReference();
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex EnvironmentName();
    [GeneratedRegex("\u001b\\[[0-9;?]*[ -/]*[@-~]")]
    private static partial Regex AnsiEscape();
}
