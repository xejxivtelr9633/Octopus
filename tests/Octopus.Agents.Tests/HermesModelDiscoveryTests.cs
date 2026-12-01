using Octopus.Core.Agents;
using System.Net;
using System.Text;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public sealed class HermesModelDiscoveryTests
{
    [Fact]
    public async Task Scanned_wrapper_config_path_resolves_migrated_home_and_caches_the_selected_provider_models()
    {
        using var temp = new TempDir();
        var migration = Path.Combine(temp.Path, "Hermes Migration", "data");
        Directory.CreateDirectory(migration);
        var configPath = Path.Combine(migration, "config.yaml");
        File.WriteAllText(configPath, """
            model:
              provider: cliproxy
              default: gemini-4-neon
              base_url: https://cliproxy.example/v1
            providers:
              cliproxy:
                name: CLI Proxy
                base_url: https://cliproxy.example/v1
                key_env: CLIPROXY_KEY
                api_mode: chat_completions
                model: gemini-4-neon
                discover_models: true
                models: [gemini-4-neon]
              strata:
                base_url: https://strata.example/v1
                key_env: STRATA_KEY
                models: [unrelated-model]
            """);
        File.WriteAllText(Path.Combine(migration, ".env"), "CLIPROXY_KEY=selected-provider-key\nSTRATA_KEY=other-provider-key\n");
        var executable = Path.Combine(temp.Path, "Hermes Migration", "app", "hermes.cmd");
        var runner = new PathRunner((file, arguments, timeout) =>
        {
            Assert.Equal(executable, file);
            Assert.Equal(["config", "path"], arguments);
            Assert.Equal(TimeSpan.FromSeconds(5), timeout);
            return new ProcessResult(0, "\u001b[32m" + configPath + "\u001b[0m\r\n", "", false);
        });
        var queries = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            queries++;
            Assert.Equal("https://cliproxy.example/v1/models", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer selected-provider-key", request.Headers.Authorization!.ToString());
            return Json("""{"data":[{"id":"gemini-4-neon"},{"id":"host-extra-model"}]}""");
        }));
        var discovery = new ModelDiscovery(runner, new FakeLoginEnvironment(), httpClient: http);
        var env = new Dictionary<string, string> { ["HOME"] = temp.Path, ["USERPROFILE"] = temp.Path };
        var first = await discovery.DiscoverAsync(Builtins.Get("hermes"), executable, cancellationToken: TestContext.Current.CancellationToken, environmentOverrides: env);
        var second = await discovery.DiscoverAsync(Builtins.Get("hermes"), executable, cancellationToken: TestContext.Current.CancellationToken, environmentOverrides: env);
        Assert.Equal(["gemini-4-neon", "host-extra-model"], first.Select(option => option.Id));
        Assert.Same(first, second);
        Assert.Equal(1, runner.Calls);
        Assert.Equal(1, queries);
    }

    [Theory]
    [InlineData("available", "adapter-model")]
    [InlineData("empty", "configured-model")]
    [InlineData("unsupported", "configured-model")]
    public async Task Acp_catalog_is_authoritative_and_older_adapters_use_the_selected_profile(string acpResult, string expected)
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "config.yaml"), "model: {default: configured-model}");
        var runner = new FakeRunner((_, _, _) => throw new InvalidOperationException("The selected profile already has its config path."));
        var acp = new TestAcpDiscovery(acpResult);
        var discovery = new ModelDiscovery(runner, new FakeLoginEnvironment(), acp: acp);
        var models = await discovery.DiscoverAsync(Builtins.Get("hermes"), "hermes",
            cancellationToken: TestContext.Current.CancellationToken,
            environmentOverrides: new Dictionary<string, string> { ["HERMES_HOME"] = temp.Path });
        Assert.Equal(1, acp.Calls);
        Assert.Equal(expected, Assert.Single(models).Id);
        Assert.Empty(runner.Calls);
    }

    [Fact]
    public async Task Config_path_timeout_falls_back_to_the_standard_home_without_launching_a_chat()
    {
        using var temp = new TempDir();
        var normal = Path.Combine(temp.Path, ".hermes");
        Directory.CreateDirectory(normal);
        File.WriteAllText(Path.Combine(normal, "config.yaml"), "model: {default: configured-fallback}");
        var runner = new PathRunner((_, arguments, _) =>
        {
            Assert.Equal(["config", "path"], arguments);
            return new ProcessResult(-1, "", "", true);
        });
        var result = await HermesModelDiscovery.DiscoverAsync(new Dictionary<string, string> { ["HOME"] = temp.Path },
            cancellationToken: TestContext.Current.CancellationToken, runner: runner, executable: "hermes.cmd");
        Assert.Equal("configured-fallback", Assert.Single(result).Id);
        Assert.Equal(1, runner.Calls);
    }

    [Fact]
    public async Task Real_windows_batch_wrapper_receives_both_config_path_arguments()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var temp = new TempDir();
        var data = Path.Combine(temp.Path, "migrated data");
        Directory.CreateDirectory(data);
        var configPath = Path.Combine(data, "config.yaml");
        File.WriteAllText(configPath, "model: {default: from-batch-wrapper}");
        var wrapper = Path.Combine(temp.Path, "hermes wrapper.cmd");
        File.WriteAllText(wrapper, "@echo off\r\nif not \"%~1\"==\"config\" exit /b 1\r\nif not \"%~2\"==\"path\" exit /b 1\r\necho \"" + configPath + "\"\r\n");
        var result = await HermesModelDiscovery.DiscoverAsync(new Dictionary<string, string> { ["HOME"] = temp.Path },
            cancellationToken: TestContext.Current.CancellationToken, runner: new ProcessRunner(), executable: wrapper);
        Assert.Equal("from-batch-wrapper", Assert.Single(result).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_selected_key_or_cross_origin_override_never_sends_another_providers_credentials(bool crossOrigin)
    {
        using var temp = new TempDir();
        var target = crossOrigin ? "https://other.example/v1" : "https://selected.example/v1";
        File.WriteAllText(Path.Combine(temp.Path, "config.yaml"),
            "model:\n  provider: selected\n  default: configured\n  base_url: " + target +
            "\nproviders:\n  selected:\n    base_url: https://selected.example/v1\n    key_env: SELECTED_KEY\n  other:\n    key_env: OTHER_KEY\n");
        var env = new Dictionary<string, string> { ["HERMES_HOME"] = temp.Path, ["OTHER_KEY"] = "unrelated-secret", ["OPENAI_API_KEY"] = "unrelated-openai-secret" };
        if (crossOrigin) env["SELECTED_KEY"] = "selected-secret";
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal(target + "/models", request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return Json("""{"data":[]}""");
        }));
        await HermesModelDiscovery.DiscoverAsync(env, http, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Reads_selected_custom_provider_and_its_real_model_endpoint_without_starting_Hermes_or_writing_files()
    {
        using var temp = new TempDir();
        var config = """
            model:
              default: provider/current
              provider: custom:work
            custom_providers:
            - name: unrelated
              base_url: https://unrelated.invalid/v1
              api_key: unrelated-key
            - name: work
              base_url: ${MODEL_ENDPOINT}
              key_env: WORK_KEY
              models: [provider/configured, provider/current]
            """;
        File.WriteAllText(Path.Combine(temp.Path, "config.yaml"), config);
        File.WriteAllText(Path.Combine(temp.Path, ".env"), "MODEL_ENDPOINT=https://work.example/v1\nWORK_KEY='host-only-secret'\n");
        var before = Directory.GetFiles(temp.Path).ToDictionary(path => path, File.ReadAllText);
        var runner = new FakeRunner((_, _, _) => throw new InvalidOperationException("Hermes must not be started to discover models."));
        using var http = new HttpClient(new Handler(request =>
        {
            Assert.Equal("https://work.example/v1/models", request.RequestUri!.AbsoluteUri);
            Assert.Equal("Bearer host-only-secret", request.Headers.Authorization!.ToString());
            return Json("""{"data":[{"id":"provider/live","display_name":"Live model"},{"id":"provider/current"}]}""");
        }));
        var discovery = new ModelDiscovery(runner, new FakeLoginEnvironment(), httpClient: http);
        var result = await discovery.DiscoverAsync(Builtins.Get("hermes"), "hermes", cancellationToken: TestContext.Current.CancellationToken,
            environmentOverrides: new Dictionary<string, string> { ["HERMES_HOME"] = temp.Path });
        Assert.Equal(["provider/current", "provider/configured", "provider/live"], result.Select(model => model.Id));
        Assert.Empty(runner.Calls);
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(temp.Path).Order());
        foreach (var (path, content) in before) Assert.Equal(content, File.ReadAllText(path));
    }

    [Fact]
    public async Task Provider_mapping_and_environment_override_are_isolated_between_profiles()
    {
        using var first = new TempDir();
        using var second = new TempDir();
        File.WriteAllText(Path.Combine(first.Path, "config.yaml"), """
            model: {provider: work, default: first}
            providers:
              work:
                base_url: https://work.example/v1
                key_env: WORK_KEY
                models:
                  first: {name: First model}
                  second: {}
            """);
        File.WriteAllText(Path.Combine(first.Path, ".env"), "WORK_KEY=old-file-key");
        File.WriteAllText(Path.Combine(second.Path, "config.yaml"), "model: {default: other-profile}");
        var calls = 0;
        using var http = new HttpClient(new Handler(request =>
        {
            calls++;
            Assert.Equal("Bearer profile-override", request.Headers.Authorization!.ToString());
            return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        }));
        var discovery = new ModelDiscovery(new FakeRunner((_, _, _) => throw new InvalidOperationException()), new FakeLoginEnvironment(), httpClient: http);
        var a = await discovery.DiscoverAsync(Builtins.Get("hermes"), "hermes", cancellationToken: TestContext.Current.CancellationToken,
            environmentOverrides: new Dictionary<string, string> { ["HERMES_HOME"] = first.Path, ["WORK_KEY"] = "profile-override" });
        var b = await discovery.DiscoverAsync(Builtins.Get("hermes"), "hermes", cancellationToken: TestContext.Current.CancellationToken,
            environmentOverrides: new Dictionary<string, string> { ["HERMES_HOME"] = second.Path });
        Assert.Equal(["first", "second"], a.Select(model => model.Id));
        Assert.Equal(["other-profile"], b.Select(model => model.Id));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Missing_or_unconfigured_provider_does_not_query_an_unrelated_environment_endpoint()
    {
        using var temp = new TempDir();
        File.WriteAllText(Path.Combine(temp.Path, "config.yaml"), "model:\n  provider: nous\n  default: saved-model\n");
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException("Unrelated provider must not be queried.")));
        var result = await HermesModelDiscovery.DiscoverAsync(new Dictionary<string, string>
        {
            ["HERMES_HOME"] = temp.Path,
            ["OPENAI_BASE_URL"] = "https://unrelated.invalid/v1",
            ["OPENAI_API_KEY"] = "unrelated-key",
        }, http, TestContext.Current.CancellationToken);
        Assert.Equal("saved-model", Assert.Single(result).Id);
    }

    [Fact]
    public async Task OpenCode_discovery_uses_the_selected_configuration_and_does_not_reuse_another_profiles_cache()
    {
        var runner = new FakeRunner((_, args, env) =>
        {
            Assert.Equal(["models"], args);
            return new ProcessResult(0, env!["OPENCODE_CONFIG"].Contains("one", StringComparison.Ordinal) ? "provider/one\n" : "provider/two\n", "", false);
        });
        var discovery = new ModelDiscovery(runner, new FakeLoginEnvironment());
        var first = await discovery.DiscoverAsync(Builtins.Get("opencode"), "opencode", cancellationToken: TestContext.Current.CancellationToken,
            environmentOverrides: new Dictionary<string, string> { ["OPENCODE_CONFIG"] = "one.json" });
        var second = await discovery.DiscoverAsync(Builtins.Get("opencode"), "opencode", cancellationToken: TestContext.Current.CancellationToken,
            environmentOverrides: new Dictionary<string, string> { ["OPENCODE_CONFIG"] = "two.json" });
        Assert.Equal("provider/one", Assert.Single(first).Id);
        Assert.Equal("provider/two", Assert.Single(second).Id);
        Assert.Equal(2, runner.Calls.Count);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private sealed class TestAcpDiscovery(string result) : IAcpModelDiscovery
    {
        public int Calls { get; private set; }
        public Task<IReadOnlyList<AgentOption>> DiscoverAsync(AgentDefinition definition, string executable,
            IReadOnlyDictionary<string, string> environment, CancellationToken cancellationToken)
        {
            Calls++;
            if (result == "unsupported") throw new NotSupportedException("The adapter does not support model discovery.");
            return Task.FromResult<IReadOnlyList<AgentOption>>(result == "available" ? [new AgentOption { Id = "adapter-model" }] : []);
        }
    }
    private sealed class PathRunner(Func<string, IEnumerable<string>, TimeSpan?, ProcessResult> run) : IProcessRunner
    {
        public int Calls { get; private set; }
        public Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment = null,
            string? workingDirectory = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(run(fileName, arguments, timeout));
        }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
