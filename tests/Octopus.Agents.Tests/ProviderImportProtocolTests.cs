using System.IO.Compression;
using System.Net;
using System.Text;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Common;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class ProviderImportProtocolTests : IDisposable
{
    private readonly string _tempDir;
    private readonly TestAppPaths _paths;
    private readonly InMemorySecretStore _secrets;
    private readonly JsonProviderStore _store;
    private readonly IAgentCatalog _catalog;

    public ProviderImportProtocolTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "octopus-provider-import-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _paths = new TestAppPaths(_tempDir);
        _secrets = new InMemorySecretStore();
        _store = new JsonProviderStore(_paths);
        _catalog = new AgentCatalog(_paths);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void DeepLinkRedactor_strips_queries_and_fragments_from_octopus_uris()
    {
        const string secret = "sk-ant-top-secret-99887766";
        var raw = $"octopus://provider/import?v=1&baseUrl=https://relay.example.com&apiKey={secret}";

        var redactedUri = DeepLinkRedactor.RedactUri(new Uri(raw));
        Assert.Equal("octopus://provider/import?[REDACTED]", redactedUri);
        Assert.DoesNotContain(secret, redactedUri);

        var redactedArg = DeepLinkRedactor.RedactArgument(raw);
        Assert.Equal("octopus://provider/import?[REDACTED]", redactedArg);

        var logLine = $"Forwarded uri={raw} and fragment=octopus://pair#secret123 ok";
        var redactedLine = DeepLinkRedactor.RedactText(logLine);
        Assert.DoesNotContain(secret, redactedLine);
        Assert.DoesNotContain("secret123", redactedLine);
        Assert.Contains("octopus://provider/import?[REDACTED]", redactedLine);
        Assert.Contains("octopus://pair#[REDACTED]", redactedLine);

        // Non-sensitive args & payload-free URIs remain readable.
        Assert.Equal("octopus://auth-done", DeepLinkRedactor.RedactArgument("octopus://auth-done"));
        Assert.Equal("--cleanup-hooks", DeepLinkRedactor.RedactArgument("--cleanup-hooks"));
    }

    [Fact]
    public void TryParse_new_api_flat_query_handles_unencoded_url_plus_in_key_and_auto_fanout()
    {
        const string keyWithPlus = "sk-abc+def/123=xyz";
        var uri = new Uri($"octopus://provider/import?v=1&baseUrl=https://relay.example.com/&apiKey={keyWithPlus}&name=My+Relay&source=new-api");

        Assert.True(ProviderImportLink.TryParse(uri, out var payload, out var error), error);
        Assert.NotNull(payload);
        Assert.Equal("new-api", payload!.Source);
        Assert.True(payload.IsAutoProtocolFanOut);
        Assert.Equal(4, payload.Items.Count);

        var anthropic = payload.Items.Single(i => i.Protocol == ProviderProtocol.Anthropic);
        var responses = payload.Items.Single(i => i.Protocol == ProviderProtocol.OpenAIResponses);
        var chat = payload.Items.Single(i => i.Protocol == ProviderProtocol.OpenAIChat);
        var gemini = payload.Items.Single(i => i.Protocol == ProviderProtocol.Gemini);

        // Default selection covers Claude Code + Codex CLI; others available but unchecked.
        Assert.True(anthropic.SelectedByDefault);
        Assert.True(responses.SelectedByDefault);
        Assert.False(chat.SelectedByDefault);
        Assert.False(gemini.SelectedByDefault);

        // '+' in API key must never be mangled into a space; display name keeps space.
        Assert.Equal(keyWithPlus, anthropic.ApiKey);
        Assert.Equal("My Relay (Anthropic)", anthropic.Name);

        // Protocol-aware BaseUrl normalization.
        Assert.Equal("https://relay.example.com", anthropic.BaseUrl);
        Assert.Equal("https://relay.example.com/v1", responses.BaseUrl);
        Assert.Equal("https://relay.example.com/v1", chat.BaseUrl);
        Assert.Equal("https://relay.example.com", gemini.BaseUrl);
    }

    [Fact]
    public void TryParse_strips_v1_for_anthropic_and_narrows_auto_selection_on_anthropic_path_hint()
    {
        var withV1 = new Uri("octopus://provider/import?v=1&baseUrl=https://relay.example.com/v1&protocol=anthropic,openaiResponses");
        Assert.True(ProviderImportLink.TryParse(withV1, out var p1, out var err1), err1);
        Assert.Equal("https://relay.example.com", p1!.Items[0].BaseUrl);
        Assert.Equal("https://relay.example.com/v1", p1.Items[1].BaseUrl);

        var anthropicHint = new Uri("octopus://provider/import?v=1&baseUrl=https://api.deepseek.com/anthropic");
        Assert.True(ProviderImportLink.TryParse(anthropicHint, out var p2, out var err2), err2);
        var selected = p2!.Items.Where(i => i.SelectedByDefault).ToList();
        var only = Assert.Single(selected);
        Assert.Equal(ProviderProtocol.Anthropic, only.Protocol);
        Assert.Equal("https://api.deepseek.com/anthropic", only.BaseUrl);
    }

    [Fact]
    public void TryParse_supports_plain_base64url_json_gzip_json_cherry_config_and_share_roundtrip()
    {
        var json = """
        {
          "version": 1,
          "source": "portal",
          "providers": [
            {
              "externalId": "gw-1",
              "name": "Internal Claude",
              "protocol": "anthropic",
              "baseUrl": "https://gw.corp.example",
              "headers": { "X-Team": "core" },
              "models": [
                { "id": "claude-sonnet-4-6", "displayName": "Sonnet 4.6", "tier": "balanced", "efforts": ["low", "high"] }
              ],
              "pinAgents": ["claude"]
            }
          ]
        }
        """;

        var plainB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var plainUri = new Uri($"octopus://provider/import?v=1&data={plainB64}&apiKey=sk-overlay-key");
        Assert.True(ProviderImportLink.TryParse(plainUri, out var parsed, out var err), err);
        var item = Assert.Single(parsed!.Items);
        Assert.Equal("Internal Claude", item.Name);
        Assert.Equal("sk-overlay-key", item.ApiKey);
        Assert.Equal("core", item.Headers["X-Team"]);
        Assert.Equal(ModelSlotTier.Balanced, item.Models.Single().Tier);
        Assert.Equal(["claude"], item.PinAgents);

        // Cherry Studio {cherryConfig} compatibility.
        var cherryJson = """{"id":"newapi","baseUrl":"https://cherry-relay.example.com","apiKey":"sk-cherry-123"}""";
        var cherryB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(cherryJson));
        var cherryUri = new Uri($"octopus://provider/import?v=1&cherry={Uri.EscapeDataString(cherryB64)}&source=new-api");
        Assert.True(ProviderImportLink.TryParse(cherryUri, out var cherryParsed, out var cherryErr), cherryErr);
        Assert.True(cherryParsed!.IsAutoProtocolFanOut);
        Assert.All(cherryParsed.Items, i => Assert.Equal("sk-cherry-123", i.ApiKey));

        // BuildShareUri round-trip MUST never embed any secret.
        var record = new ModelProviderRecord
        {
            Id = "abc12345",
            ExternalId = "gw-1",
            Name = "Team Gateway",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://gw.corp.example",
            Headers = new Dictionary<string, string> { ["X-Env"] = "prod" },
            Models = [new ManagedModelSpec { Id = "claude-opus-4-6", Tier = ModelSlotTier.Flagship, SupportedEfforts = ["high"] }],
        };
        var shareUri = ProviderImportLink.BuildShareUri(record, compress: true);
        Assert.True(ProviderImportLink.TryParseString(shareUri, out var roundTripped, out var rtErr), rtErr);
        var rtItem = Assert.Single(roundTripped!.Items);
        Assert.Null(rtItem.ApiKey);
        Assert.Equal("Team Gateway", rtItem.Name);
        Assert.Equal("prod", rtItem.Headers["X-Env"]);
        Assert.Equal(ModelSlotTier.Flagship, rtItem.Models.Single().Tier);
    }

    [Fact]
    public void TryParse_enforces_security_validations_and_zip_bomb_cap()
    {
        Assert.False(ProviderImportLink.TryParse(new Uri("octopus://provider/import?v=2&baseUrl=https://a.example"), out _, out var vErr));
        Assert.Contains("v2", vErr, StringComparison.OrdinalIgnoreCase);

        Assert.False(ProviderImportLink.TryParse(new Uri("octopus://provider/import?v=1&baseUrl=file:///etc/passwd"), out _, out _));
        Assert.False(ProviderImportLink.TryParse(new Uri("octopus://provider/import?v=1&baseUrl=https://user:pass@evil.example"), out _, out _));

        // Plaintext HTTP flags IsInsecureHttp for non-loopback, but not for 127.0.0.1.
        Assert.True(ProviderImportLink.TryParse(new Uri("octopus://provider/import?v=1&protocol=openaiChat&baseUrl=http://10.0.0.5:3000/v1"), out var httpPayload, out _));
        Assert.True(httpPayload!.Items[0].IsInsecureHttp);
        Assert.True(ProviderImportLink.TryParse(new Uri("octopus://provider/import?v=1&protocol=openaiChat&baseUrl=http://127.0.0.1:11434/v1"), out var localPayload, out _));
        Assert.False(localPayload!.Items[0].IsInsecureHttp);

        // Forbidden header rejection.
        var badHeaderJson = """{"version":1,"providers":[{"name":"Bad","protocol":"anthropic","baseUrl":"https://ok.example","headers":{"Host":"evil.example"}}]}""";
        Assert.False(ProviderImportLink.TryParseString(badHeaderJson, out _, out var hdrErr));
        Assert.Contains("Host", hdrErr, StringComparison.OrdinalIgnoreCase);

        // Zip bomb (> 64 KiB decompressed) rejection.
        var hugePayload = new byte[ProviderImportLink.MaxDecompressedBytes + 1024];
        Array.Fill(hugePayload, (byte)'a');
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Optimal, leaveOpen: true))
        {
            gz.Write(hugePayload, 0, hugePayload.Length);
        }
        var bombB64 = Convert.ToBase64String(ms.ToArray()).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        Assert.False(ProviderImportLink.TryParse(new Uri($"octopus://provider/import?v=1&data={bombB64}"), out _, out var bombErr));
        Assert.Contains("safety limit", bombErr, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Planner_detects_conflicts_never_overwrites_silently_or_touches_cowork_and_infers_claude_tiers()
    {
        var mockHttp = new HttpClient(new StubHttpHandler("""
        {
          "data": [
            { "id": "claude-opus-4-6" },
            { "id": "claude-sonnet-4-6" },
            { "id": "claude-haiku-4-5" }
          ]
        }
        """));
        var service = new ModelProviderService(_store, _secrets, mockHttp);

        // Seed a built-in CoWork provider and a user provider with the same URL.
        await service.SaveAsync(new ModelProviderRecord
        {
            Id = CoWorkProviderIds.Anthropic,
            Name = "CoWork (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://relay.example.com",
        }, "cowork-key");

        var existingUser = await service.SaveAsync(new ModelProviderRecord
        {
            Name = "Existing Relay",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://relay.example.com",
            ExternalId = "ext-1",
        }, "old-key");

        var uri = new Uri("octopus://provider/import?v=1&protocol=anthropic&baseUrl=https://relay.example.com&apiKey=sk-new-secret-key&name=Existing%20Relay&externalId=ext-1&source=new-api");
        Assert.True(ProviderImportLink.TryParse(uri, out var payload, out var err), err);

        var plan = ProviderImportPlanner.BuildPlan(payload!, service.ListProviders());
        var row = Assert.Single(plan);
        Assert.Equal(existingUser.Id, row.MatchedExisting?.Id);
        // Default must be CreateNew, never silent overwrite.
        Assert.Equal(ProviderImportConflictAction.CreateNew, row.ConflictAction);

        // Commit as CreateNew -> creates a distinct provider with unique name, fetches models, infers Claude tiers, stores secret only in ISecretStore.
        var result = await ProviderImportPlanner.CommitAsync(
            plan,
            service,
            _catalog,
            installedAgentIds: ["claude"],
            sourceTag: payload!.Source,
            fetchRemoteModels: true,
            pinToLauncher: true);

        var imported = Assert.Single(result.Imported);
        Assert.False(imported.WasUpdated);
        Assert.NotEqual(existingUser.Id, imported.SavedRecord.Id);
        Assert.Equal("Existing Relay (2)", imported.SavedRecord.Name);
        Assert.Equal(3, imported.SavedRecord.Models.Count);
        Assert.Equal(ModelSlotTier.Flagship, imported.SavedRecord.Models.Single(m => m.Id == "claude-opus-4-6").Tier);
        Assert.Equal(ModelSlotTier.Balanced, imported.SavedRecord.Models.Single(m => m.Id == "claude-sonnet-4-6").Tier);
        Assert.Equal(ModelSlotTier.Fast, imported.SavedRecord.Models.Single(m => m.Id == "claude-haiku-4-5").Tier);
        Assert.Equal("sk-new-secret-key", await service.ReadSecretAsync(imported.SavedRecord.Id));
        Assert.Single(service.ListPinnedPresets());

        var providersJson = await File.ReadAllTextAsync(Path.Combine(_tempDir, "providers.json"));
        Assert.DoesNotContain("sk-new-secret-key", providersJson);

        // Now opt into UpdateExisting explicitly -> updates existingUser without touching CoWork.
        row.ConflictAction = ProviderImportConflictAction.UpdateExisting;
        row.ApiKey = "sk-rotated-key";
        var updatedResult = await ProviderImportPlanner.CommitAsync(
            plan,
            service,
            _catalog,
            fetchRemoteModels: false,
            pinToLauncher: false);
        var updated = Assert.Single(updatedResult.Imported);
        Assert.True(updated.WasUpdated);
        Assert.Equal(existingUser.Id, updated.SavedRecord.Id);
        Assert.Equal("sk-rotated-key", await service.ReadSecretAsync(existingUser.Id));
        Assert.Equal("cowork-key", await service.ReadSecretAsync(CoWorkProviderIds.Anthropic));
    }

    [Fact]
    public void TryParse_supports_target_and_cloud_machine_id_in_query_and_json()
    {
        var cloudUri = new Uri("octopus://provider/import?v=1&target=cloud&cloudMachineId=cm-123&baseUrl=https://api.routin.ai&apiKey=sk-test&protocol=anthropic");
        Assert.True(ProviderImportLink.TryParse(cloudUri, out var cloudPayload, out var err1), err1);
        Assert.NotNull(cloudPayload);
        Assert.Equal(ProviderImportTarget.Cloud, cloudPayload!.Target);
        Assert.Equal("cm-123", cloudPayload.CloudMachineId);

        var bothUri = new Uri("octopus://provider/import?v=1&target=both&baseUrl=https://api.routin.ai&protocol=anthropic");
        Assert.True(ProviderImportLink.TryParse(bothUri, out var bothPayload, out var err2), err2);
        Assert.Equal(ProviderImportTarget.Both, bothPayload!.Target);

        var commaUri = new Uri("octopus://provider/import?v=1&target=local,cloud&baseUrl=https://api.routin.ai&protocol=anthropic");
        Assert.True(ProviderImportLink.TryParse(commaUri, out var commaPayload, out var err3), err3);
        Assert.Equal(ProviderImportTarget.Both, commaPayload!.Target);

        var json = """
        {
          "version": 1,
          "source": "routin-ai",
          "target": "cloud",
          "cloudMachineId": "cm-json",
          "providers": [
            {
              "externalId": "routin-ai:plan:anthropic",
              "name": "Routin.ai Plan (Claude)",
              "protocol": "anthropic",
              "baseUrl": "https://api.routin.ai/plan",
              "apiKey": "plan-secret"
            }
          ]
        }
        """;
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var jsonUri = new Uri($"octopus://provider/import?v=1&data={encoded}");
        Assert.True(ProviderImportLink.TryParse(jsonUri, out var jsonPayload, out var err4), err4);
        Assert.Equal(ProviderImportTarget.Cloud, jsonPayload!.Target);
        Assert.Equal("cm-json", jsonPayload.CloudMachineId);

        // Top-level query target overrides JSON target when both are present.
        var overrideUri = new Uri($"octopus://provider/import?v=1&target=both&data={encoded}");
        Assert.True(ProviderImportLink.TryParse(overrideUri, out var overridePayload, out var err5), err5);
        Assert.Equal(ProviderImportTarget.Both, overridePayload!.Target);

        // Invalid target fails cleanly.
        var badUri = new Uri("octopus://provider/import?v=1&target=mars&baseUrl=https://api.routin.ai");
        Assert.False(ProviderImportLink.TryParse(badUri, out _, out var err6));
        Assert.Contains("Unsupported import target", err6);

        // BuildQueryUri roundtrip with target & cloudMachineId.
        var built = ProviderImportLink.BuildQueryUri(
            "https://api.routin.ai",
            apiKey: "sk-1",
            name: "Routin",
            protocol: "anthropic",
            source: "routin-ai",
            target: ProviderImportTarget.Cloud,
            cloudMachineId: "cm-9");
        Assert.Contains("target=cloud", built);
        Assert.Contains("cloudMachineId=cm-9", built);
    }

    private sealed class StubHttpHandler(string responseBody) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responseBody, Encoding.UTF8, "application/json"),
            });
    }

    private sealed class TestAppPaths(string dir) : IAppPaths
    {
        public string DataDirectory => dir;
        public string CacheDirectory => dir;
        public string LogDirectory => dir;
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        private readonly Dictionary<(string Service, string Key), string> _map = [];
        public bool IsAvailable => true;

        public Task<string?> GetAsync(string service, string key, CancellationToken cancellationToken = default) =>
            Task.FromResult(_map.GetValueOrDefault((service, key)));

        public Task SetAsync(string service, string key, string secret, CancellationToken cancellationToken = default)
        {
            _map[(service, key)] = secret;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string key, CancellationToken cancellationToken = default)
        {
            _map.Remove((service, key));
            return Task.CompletedTask;
        }
    }
}
