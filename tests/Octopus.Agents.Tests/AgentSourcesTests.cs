using System.Net;
using Octopus.Core.Agents;
using Octopus.Platform;

namespace Octopus.Agents.Tests;

public sealed class AgentSourcesTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static AgentDefinition Agent(params string[] commands) => new()
    {
        Id = "demo",
        Name = "Demo",
        Detect = new AgentDetect { InstallHints = [.. commands.Select(c => new AgentInstallHint { Kind = c.Split(' ')[0] is "curl" ? "script" : c.Split(' ')[0], Command = c })] },
    };

    private static AgentInstallation At(string realPath, string version = "1.0.0") =>
        new() { AgentId = "demo", Path = "/home/x/.local/bin/demo", RealPath = realPath, Version = version };

    [Theory]
    [InlineData("npm i -g @acme/demo", "/opt/homebrew/lib/node_modules/@acme/demo/cli.js", AgentSourceKind.Npm, "@acme/demo",
        "npm uninstall -g @acme/demo", "npm i -g @acme/demo@1.2.3")]
    [InlineData("npm i -g demo", "/home/x/.bun/install/global/node_modules/demo/bin/demo", AgentSourceKind.Bun, "demo",
        "bun remove -g demo", "bun install -g demo@1.2.3")]
    [InlineData("uv tool install demo --python 3.12", "/home/x/.local/share/uv/tools/demo/bin/demo", AgentSourceKind.Uv, "demo",
        "uv tool uninstall demo", "uv tool install --force demo==1.2.3 --python 3.12")]
    [InlineData("pip install demo", "/home/x/.local/share/pipx/venvs/demo/bin/demo", AgentSourceKind.Pipx, "demo",
        "pipx uninstall demo", "pipx install --force demo==1.2.3")]
    [InlineData("cargo install demo", "/home/x/.cargo/bin/demo", AgentSourceKind.Cargo, "demo",
        "cargo uninstall demo", "cargo install demo --version 1.2.3 --force")]
    [InlineData("brew install acme/tap/demo", "/opt/homebrew/Cellar/demo/1.0.0/bin/demo", AgentSourceKind.Homebrew, "acme/tap/demo",
        "brew uninstall --formula acme/tap/demo", null)]
    [InlineData("curl -fsSL https://x/i.sh | bash", "/home/x/.demo/bin/demo", AgentSourceKind.Script, null, null, null)]
    public void A_source_is_recognised_and_builds_its_own_commands(
        string hint, string path, AgentSourceKind kind, string? package, string? remove, string? version)
    {
        var agent = Agent(hint);
        var source = AgentSources.Detect(agent, At(path), isWindows: false);
        Assert.Equal((kind, package), (source.Kind, source.Package));
        Assert.Equal(remove, AgentSources.RemoveCommand(source));
        Assert.Equal(version, AgentSources.VersionCommand(agent, source, "1.2.3"));
        Assert.Equal(remove is not null, source.CanRemove);
        Assert.Equal(version is not null, source.CanSwitchVersion);
    }

    [Theory]
    [InlineData("npm i -g demo", "/opt/homebrew/lib/node_modules/bundle/node_modules/demo/cli.js", AgentSourceKind.Npm)]
    [InlineData("uv tool install git+https://github.com/x/demo.git", "/home/x/.local/share/uv/tools/demo/bin/demo", AgentSourceKind.Uv)]
    public void A_package_the_definition_does_not_name_can_not_be_removed(string hint, string path, AgentSourceKind kind)
    {
        var source = AgentSources.Detect(Agent(hint), At(path), isWindows: false);
        Assert.Equal(kind, source.Kind);
        Assert.False(source.CanRemove);
        Assert.False(source.CanSwitchVersion);
        Assert.Null(AgentSources.RemoveCommand(source));
    }

    [Theory]
    [InlineData("1.0; rm -rf ~")]
    [InlineData("$(id)")]
    [InlineData("--force")]
    [InlineData("")]
    public void A_version_that_is_not_one_never_reaches_a_command(string version)
    {
        var agent = Agent("npm i -g demo");
        Assert.Null(AgentSources.VersionCommand(agent, new AgentSource(AgentSourceKind.Npm, "demo", "/x"), version));
    }

    [Fact]
    public async Task Npm_commands_use_the_npm_that_owns_the_files_and_keep_the_chosen_registry()
    {
        var installer = Installer(prefix: "/opt/homebrew", registry: () => "https://registry.npmmirror.com");
        var agent = Agent("npm i -g demo");
        var copy = At("/opt/homebrew/lib/node_modules/demo/cli.js");
        Assert.Equal("/opt/homebrew/bin/npm uninstall -g demo", (await installer.PlanRemoveAsync(agent, copy, Token))?.CommandLine);
        Assert.Equal("/opt/homebrew/bin/npm i -g demo@1.2.3 --registry=https://registry.npmmirror.com",
            (await installer.PlanVersionAsync(agent, copy, "1.2.3", Token))?.CommandLine);
        Assert.Null(await installer.PlanRemoveAsync(agent, At("/other/lib/node_modules/demo/cli.js"), Token));
    }

    [Theory]
    [InlineData("https://user:secret@host/")]
    [InlineData("https://host/ --ignore-scripts")]
    [InlineData("$(id)")]
    public async Task A_registry_that_is_not_a_plain_address_is_ignored(string registry)
    {
        var plan = await Installer("/opt/homebrew", () => registry).PlanAsync(Agent("npm i -g demo"), Token);
        Assert.Equal("npm i -g demo", plan?.CommandLine);
    }

    [Fact]
    public async Task The_user_folder_needs_no_rights_and_updates_itself_with_any_npm()
    {
        var installer = Installer(prefix: "/usr/local", writable: false);
        var agent = Agent("npm i -g demo");
        Assert.Equal(InstallElevation.Required, (await installer.PlanAsync(agent, Token))?.Elevation);

        var plan = await installer.PlanUserInstallAsync(agent, "2.0.0", Token);
        Assert.Equal(InstallElevation.None, plan?.Elevation);
        Assert.Equal("/usr/local/bin/npm i -g demo@2.0.0 --prefix '/home/x y/.octopus/npm'", plan?.CommandLine);
        Assert.Equal(["i", "-g", "demo@2.0.0", "--prefix", "/home/x y/.octopus/npm"], plan?.DirectArguments);

        var own = At("/home/x y/.octopus/npm/lib/node_modules/demo/cli.js");
        var update = await installer.PlanUpgradeAsync(agent, own, Token);
        Assert.Equal(["i", "-g", "demo@latest", "--prefix", "/home/x y/.octopus/npm"], update?.DirectArguments);
        Assert.Equal(InstallElevation.None, update?.Elevation);
        Assert.Null(await installer.PlanUserInstallAsync(Agent("curl https://x | bash"), null, Token));
    }

    [Fact]
    public async Task Options_say_what_is_missing_and_link_to_download_pages()
    {
        var options = await Installer("/usr/local").ListOptionsAsync(
            Agent("cargo install demo", "npm i -g demo", "https://example.com/releases", "irm https://x/i.ps1 | iex", "curl https://x/i.sh | bash"), Token);
        Assert.Equal([AgentSourceKind.Cargo, AgentSourceKind.Npm, AgentSourceKind.Unknown, AgentSourceKind.Script], options.Select(o => o.Source));
        Assert.Equal(("cargo", null), (options[0].MissingTool, options[0].Plan));
        Assert.NotNull(options[1].Plan);
        Assert.Equal("https://example.com/releases", options[2].Page?.AbsoluteUri);
        Assert.True(options[3].Plan?.IsScript);
    }

    [Fact]
    public async Task Uv_and_scripts_get_their_newest_version_from_the_published_list()
    {
        using var web = new Web(new()
        {
            ["https://pypi.org/pypi/demo/json"] = """
                {"releases":{"2.0.0":[{"yanked":false,"upload_time_iso_8601":"2026-12-01T08:00:00Z"}],"2.1.0":[{"yanked":true}],"3.0.0rc1":[{}],"1.0.0":[{}]}}
                """,
            ["https://api.github.com/repos/acme/demo/releases?per_page=30"] = """
                [{"tag_name":"canary","prerelease":true},{"tag_name":"v2.5.0","prerelease":false,"published_at":"2026-12-02T00:00:00Z"},{"tag_name":"v2.6.0","draft":true}]
                """,
        });
        using var releases = new AgentReleaseClient(web);
        var installer = Installer("/usr/local", releases: releases);
        var uv = await installer.CheckForUpgradeAsync(Agent("uv tool install demo"), At("/home/x/.local/share/uv/tools/demo/bin/demo"), Token);
        Assert.Equal(("2.0.0", "uv tool upgrade demo"), (uv?.AvailableVersion, uv?.Plan.CommandLine));

        var script = Agent("curl https://x/i.sh | bash");
        var copy = At("/home/x/.demo/bin/demo");
        Assert.Null(await installer.CheckForUpgradeAsync(script, copy, Token));
        script.Detect.Latest = new AgentReleaseFeed { Kind = "github", Package = "acme/demo" };
        var offer = await installer.CheckForUpgradeAsync(script, copy, Token);
        Assert.Equal("2.5.0", offer?.AvailableVersion);
        Assert.True(offer?.Plan.IsScript);
        await installer.ListReleasesAsync(script, copy, Token);
        Assert.Equal(1, web.Requests.Count(u => u.Contains("github", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Offline_means_unknown_and_never_an_error()
    {
        using var web = new Web([]);
        using var releases = new AgentReleaseClient(web);
        Assert.Null(await releases.ListAsync(new AgentReleaseFeed { Kind = "pypi", Package = "demo" }, cancellationToken: Token));
        Assert.Null(await releases.ListAsync(new AgentReleaseFeed { Kind = "github", Package = "../../x" }, cancellationToken: Token));
        Assert.Null(await releases.ListAsync(new AgentReleaseFeed { Kind = "other", Package = "demo" }, cancellationToken: Token));
        Assert.Single(web.Requests);
    }

    [Fact]
    public async Task Npm_versions_come_from_the_users_registry_without_going_past_latest()
    {
        const string view = """
            {"versions":["1.0.0","1.1.0","2.0.0-beta.1","9.9.9"],"time":{"1.1.0":"2026-12-03T00:00:00.000Z","0.9.0":"2020-01-01T00:00:00.000Z"},"dist-tags":{"latest":"1.1.0"}}
            """;
        var installer = Installer("/opt/homebrew", view: view);
        var list = await installer.ListReleasesAsync(Agent("npm i -g demo"), At("/opt/homebrew/lib/node_modules/demo/cli.js"), Token);
        Assert.Equal(["1.1.0", "1.0.0"], list?.Select(r => r.Version));
        Assert.Equal(new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero), list?[0].PublishedAt);
    }

    [Fact]
    public void Release_feeds_in_the_catalog_have_an_address()
    {
        var feeds = Builtins.All.Definitions.Where(d => d.Detect.Latest is not null).ToArray();
        Assert.NotEmpty(feeds);
        Assert.All(feeds, d => Assert.NotNull(AgentReleaseClient.AddressOf(d.Detect.Latest!, null)));
        Assert.All(feeds, d => Assert.Contains(d.Detect.InstallHints, AgentSources.IsScript));
    }

    [Fact]
    public async Task Every_working_copy_is_kept_and_the_preferred_one_comes_first()
    {
        using var dir = new TempDir();
        string? preferred = null;
        var runner = new FakeRunner((file, _, _) => file switch
        {
            "/a/demo" => new ProcessResult(0, "2.0.0", "", false),
            "/b/demo" => new ProcessResult(0, "1.0.0", "", false),
            _ => new ProcessResult(1, "", "broken", false),
        });
        var agent = new AgentDefinition { Id = "demo", Name = "demo", Detect = new AgentDetect { Executables = ["demo"] } };
        var scanner = new AgentScanner(new FixedCatalog(agent), new FakeLocator(new() { ["demo"] = ["/a/demo", "/broken/demo", "/b/demo"] }), runner,
            new FakeLoginEnvironment(), new TestPaths(dir.Path), () => [], _ => preferred);

        var result = await scanner.ScanAsync(Token);
        Assert.Equal("/a/demo", Assert.Single(result.Installations).Path);
        Assert.Equal("/b/demo", Assert.Single(result.Duplicates).Path);

        preferred = "/b/demo";
        result = await scanner.ScanAsync(Token);
        Assert.Equal("1.0.0", scanner.Find("demo")?.Version);
        Assert.Equal("/a/demo", Assert.Single(result.Duplicates).Path);

        preferred = "/gone/demo";
        await scanner.ScanAsync(Token);
        Assert.Equal("/a/demo", scanner.Find("demo")?.Path);
    }

    private static AgentInstaller Installer(string prefix, Func<string?>? registry = null, bool writable = true, AgentReleaseClient? releases = null, string view = "{}") =>
        new(new FakeRunner((_, args, _) => new ProcessResult(0, args.First() switch
        {
            "prefix" => prefix,
            "view" => view,
            _ => "",
        }, "", false)),
            new FakeLocator(new()
            {
                ["npm"] = [prefix + "/bin/npm"],
                ["uv"] = ["/bin/uv"],
                ["curl"] = ["/usr/bin/curl"],
                ["bash"] = ["/bin/bash"],
            }),
            new FakeLoginEnvironment(), () => [], isWindows: false, (_, _) => Task.FromResult(writable), releases, registry, "/home/x y/.octopus/npm");

    private sealed class Web(Dictionary<string, string> pages) : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri?.AbsoluteUri ?? "";
            Requests.Add(address);
            return pages.TryGetValue(address, out var body)
                ? Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) })
                : throw new HttpRequestException("offline");
        }
    }
}
