using System.Net;
using System.Text;
using System.Text.Json;
using Octopus.Agents.Providers;
using Octopus.Core.Agents;
using Octopus.Core.Usage;
using Octopus.Platform;
using Octopus.Storage;

namespace Octopus.Agents.Tests;

public sealed class PromptEnhancerTests
{
    [Fact]
    public void BuildPromptEnhancePrompts_include_rules_and_context_while_preserving_draft_tokens()
    {
        var request = new PromptEnhanceRequest(
            Prompt: "帮我修复 @src/Octopus.App/AgentGui/AwAgentComposerView.awaui 里的 /review 问题",
            ProjectPath: "/repo/Octopus",
            AgentName: "Claude Code",
            LanguageHint: "zh-CN");

        var systemPrompt = InlineAiClient.BuildPromptEnhanceSystemPrompt(request);
        var userPrompt = InlineAiClient.BuildPromptEnhanceUserPrompt(request);

        Assert.Contains("Preserve the user's original language", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("@mention", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("/slash", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("file path", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("ONLY the enhanced prompt", systemPrompt, StringComparison.Ordinal);
        Assert.Contains("zh-CN", systemPrompt, StringComparison.Ordinal);

        Assert.Contains("Target agent: Claude Code", userPrompt, StringComparison.Ordinal);
        Assert.Contains("Project path: /repo/Octopus", userPrompt, StringComparison.Ordinal);
        Assert.Contains("@src/Octopus.App/AgentGui/AwAgentComposerView.awaui", userPrompt, StringComparison.Ordinal);
        Assert.Contains("/review", userPrompt, StringComparison.Ordinal);
        Assert.Contains("<draft>", userPrompt, StringComparison.Ordinal);
        Assert.Contains("</draft>", userPrompt, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("```markdown\nRewrite @src/Foo.cs cleanly.\n```", "Rewrite @src/Foo.cs cleanly.")]
    [InlineData("```\nFix /deploy on src/app.ts\n```", "Fix /deploy on src/app.ts")]
    [InlineData("  \"Refactor ParseTokens in src/Lexer.cs without changing behavior.\"  ", "Refactor ParseTokens in src/Lexer.cs without changing behavior.")]
    [InlineData("“请优化 @src/Main.cs 的错误处理，不要改动公共 API。”", "请优化 @src/Main.cs 的错误处理，不要改动公共 API。")]
    [InlineData("Keep \"quoted\" literal inside the prompt.", "Keep \"quoted\" literal inside the prompt.")]
    [InlineData("   ", "")]
    public void NormalizeEnhancedPrompt_strips_outer_wrappers_only(string raw, string expected)
    {
        Assert.Equal(expected, InlineAiResponseParser.NormalizeEnhancedPrompt(raw));
    }

    [Fact]
    public async Task EnhancePromptAsync_streams_openai_response_strips_fences_and_reports_tokens()
    {
        var ct = TestContext.Current.CancellationToken;
        var providers = await CreateOpenAiProvidersAsync(ct);
        var budget = new TestBudgetGuard();
        string? capturedBody = null;

        var sse = string.Join("\n",
        [
            "data: {\"choices\":[{\"delta\":{\"content\":\"```markdown\\n\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"请排查 @src/Octopus.App/Runtime/AwWorkbenchRuntime.cs 中 /sync 的空指针问题，并补充单元测试。\"}}]}",
            "data: {\"choices\":[{\"delta\":{\"content\":\"\\n```\"}}]}",
            "data: {\"choices\":[],\"usage\":{\"prompt_tokens\":80,\"completion_tokens\":35,\"total_tokens\":115}}",
            "data: [DONE]",
            "",
        ]);

        using var http = new HttpClient(new StubHandler((req, token) =>
        {
            capturedBody = req.Content!.ReadAsStringAsync(token).GetAwaiter().GetResult();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            });
        }));

        var client = new InlineAiClient(providers, budgetGuard: budget, httpClient: http);
        var enhanced = await client.EnhancePromptAsync(new PromptEnhanceRequest(
            Prompt: "修下 @src/Octopus.App/Runtime/AwWorkbenchRuntime.cs 的 /sync bug",
            ProjectPath: "/repo/Octopus",
            AgentName: "Codex",
            LanguageHint: "zh-CN"), ct);

        Assert.Equal(
            "请排查 @src/Octopus.App/Runtime/AwWorkbenchRuntime.cs 中 /sync 的空指针问题，并补充单元测试。",
            enhanced);
        Assert.Equal(1, budget.CheckCalls);
        Assert.False(budget.LastIsBackground);
        Assert.Equal([115L], budget.ReportedTokens);

        Assert.NotNull(capturedBody);
        using var doc = JsonDocument.Parse(capturedBody);
        var messages = doc.RootElement.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Contains("Preserve the user's original language", messages[0].GetProperty("content").GetString(), StringComparison.Ordinal);
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Contains("@src/Octopus.App/Runtime/AwWorkbenchRuntime.cs", messages[1].GetProperty("content").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnhancePromptAsync_throws_unavailable_when_no_provider_configured()
    {
        var ct = TestContext.Current.CancellationToken;
        var providers = new ModelProviderService(new InMemoryProviderStore(), new TestSecretStore());
        var client = new InlineAiClient(providers);

        await Assert.ThrowsAsync<InlineAiUnavailableException>(() =>
            client.EnhancePromptAsync(new PromptEnhanceRequest("Fix bug in src/foo.cs"), ct));
    }

    [Fact]
    public async Task EnhancePromptAsync_throws_budget_blocked_before_http_call()
    {
        var ct = TestContext.Current.CancellationToken;
        var providers = await CreateOpenAiProvidersAsync(ct);
        var budget = new TestBudgetGuard
        {
            Decision = new UsageBudgetDecision(Allowed: false, BlockedReason: "Daily budget exceeded"),
        };

        var httpCalled = false;
        using var http = new HttpClient(new StubHandler((_, _) =>
        {
            httpCalled = true;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }));

        var client = new InlineAiClient(providers, budgetGuard: budget, httpClient: http);
        var ex = await Assert.ThrowsAsync<InlineAiBudgetBlockedException>(() =>
            client.EnhancePromptAsync(new PromptEnhanceRequest("Fix bug in src/foo.cs"), ct));

        Assert.Contains("Daily budget exceeded", ex.Message, StringComparison.Ordinal);
        Assert.False(httpCalled);
    }

    [Fact]
    public async Task EnhancePromptAsync_throws_when_model_returns_empty_text()
    {
        var ct = TestContext.Current.CancellationToken;
        var providers = await CreateOpenAiProvidersAsync(ct);

        using var http = new HttpClient(new StubHandler((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    "{\"choices\":[{\"message\":{\"content\":\"   \"}}],\"usage\":{\"total_tokens\":10}}",
                    Encoding.UTF8,
                    "application/json"),
            })));

        var client = new InlineAiClient(providers, httpClient: http);
        await Assert.ThrowsAsync<InlineAiException>(() =>
            client.EnhancePromptAsync(new PromptEnhanceRequest("Improve tests"), ct));
    }

    [Fact]
    public async Task EnhancePromptAsync_default_interface_method_throws_unavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        IInlineAiClient legacyClient = new LegacyInlineAiClient();

        await Assert.ThrowsAsync<InlineAiUnavailableException>(() =>
            legacyClient.EnhancePromptAsync(new PromptEnhanceRequest("Hello"), ct));
    }

    [Fact]
    public async Task EnhancePromptAsync_rejects_blank_draft_prompt()
    {
        var ct = TestContext.Current.CancellationToken;
        var providers = new ModelProviderService(new InMemoryProviderStore(), new TestSecretStore());
        var client = new InlineAiClient(providers);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            client.EnhancePromptAsync(new PromptEnhanceRequest("   "), ct));
    }

    private static async Task<ModelProviderService> CreateOpenAiProvidersAsync(CancellationToken ct)
    {
        var providers = new ModelProviderService(new InMemoryProviderStore(), new TestSecretStore());
        await providers.SaveAsync(new ModelProviderRecord
        {
            Id = "openai-enhance",
            Name = "OpenAI Enhance",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://api.example.test/v1",
            Enabled = true,
            Models = [new ManagedModelSpec { Id = "gpt-4o-mini", Enabled = true }],
        }, newApiKey: "sk-enhance-test", cancellationToken: ct);
        return providers;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class LegacyInlineAiClient : IInlineAiClient
    {
        public Task<InlineAiResolvedBackend?> ResolveBackendAsync(
            string? preferredProviderId = null,
            string? preferredModelId = null,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<InlineAiResolvedBackend?>(null);

        public async IAsyncEnumerable<InlineAiStreamChunk> StreamAsync(
            InlineAiRequest request,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield break;
        }
    }

    private sealed class TestBudgetGuard : IUsageBudgetGuard
    {
        public UsageBudgetDecision Decision { get; init; } = UsageBudgetDecision.Permit;
        public int CheckCalls { get; private set; }
        public bool LastIsBackground { get; private set; }
        public List<long> ReportedTokens { get; } = [];

        public UsageBudgetSettings CurrentSettings { get; } = new();
        public UsageBudgetStatus CurrentStatus { get; } = new(false, false, null, null, 0, 0, UsageBudgetActions.PauseAllAgents, 0, 0, 0, 0, false, 0, null, null, null);
        public UsageSpendSnapshot CurrentSpend { get; } = new(0, 0, 0);

#pragma warning disable CS0067
        public event EventHandler<UsageBudgetStatus>? Changed;
        public event EventHandler<UsageBudgetStatus>? Tripped;
#pragma warning restore CS0067

        public void UpdateSettings(UsageBudgetSettings settings) { }
        public void ReportSpend(UsageSpendSnapshot snapshot) { }
        public void ReportTurnTokens(long totalTokens) => ReportedTokens.Add(totalTokens);

        public UsageBudgetDecision CheckLaunch(string? agentId = null, string? projectPath = null, bool isBackground = false, bool consumeOneTimeBypass = false)
        {
            CheckCalls++;
            LastIsBackground = isBackground;
            return Decision;
        }

        public void GrantOneTimeBypass(int runs = 1) { }
        public void GrantTemporaryBypass(TimeSpan duration) { }
        public void ResetBypass() { }
        public void ClearSpikeAlert() { }
    }

    private sealed class TestSecretStore : ISecretStore
    {
        private readonly Dictionary<string, string> _values = new(StringComparer.Ordinal);
        public bool IsAvailable => true;
        public string BackendName => "memory";

        public Task<string?> GetAsync(string service, string account, CancellationToken cancellationToken = default) =>
            Task.FromResult(_values.TryGetValue($"{service}:{account}", out var value) ? value : null);

        public Task SetAsync(string service, string account, string value, CancellationToken cancellationToken = default)
        {
            _values[$"{service}:{account}"] = value;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(string service, string account, CancellationToken cancellationToken = default)
        {
            _values.Remove($"{service}:{account}");
            return Task.CompletedTask;
        }
    }
}
