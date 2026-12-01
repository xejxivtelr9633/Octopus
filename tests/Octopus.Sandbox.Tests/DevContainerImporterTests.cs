using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Text;
using Octopus.Core.Projects;
using Octopus.Core.Sandboxes;
using Octopus.Platform;
using Octopus.Sandbox.DevContainer;
using Octopus.Sandbox.Providers.Docker;
using Octopus.Storage;
using Xunit;

namespace Octopus.Sandbox.Tests;

public sealed class DevContainerImporterTests
{
    [Fact]
    public void ParseJson_HandlesJsoncCommentsPortsEnvAndPostCreate()
    {
        var jsonc = """
        {
            // Node dev container with trailing commas
            "name": "Octopus App",
            "image": "mcr.microsoft.com/devcontainers/javascript-node:22",
            "workspaceFolder": "/workspaces/app",
            "forwardPorts": [3000, "5173", 3000, -1],
            "containerEnv": {
                "NODE_ENV": "development",
                "HOST_SECRET": "${localEnv:SECRET_KEY}",
            },
            "postCreateCommand": ["npm", "ci"],
        }
        """;

        var spec = DevContainerImporter.ParseJson(jsonc);

        Assert.NotNull(spec);
        Assert.Equal("Octopus App", spec.Name);
        Assert.Equal("mcr.microsoft.com/devcontainers/javascript-node:22", spec.Image);
        Assert.Equal("/workspaces/app", spec.WorkspaceFolder);
        Assert.Equal([3000, 5173], spec.ForwardPorts);
        Assert.Equal("development", spec.ContainerEnv["NODE_ENV"]);
        Assert.False(spec.ContainerEnv.ContainsKey("HOST_SECRET"));
        Assert.Equal(["npm ci"], spec.PostCreateCommands);
    }

    [Fact]
    public void TryLoadFromDirectory_FindsNestedAndRootFiles()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-dc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".devcontainer"));
        try
        {
            File.WriteAllText(
                Path.Combine(dir, ".devcontainer", "devcontainer.json"),
                """{"image":"ubuntu:24.04","forwardPorts":[8080],"postCreateCommand":"echo ready"}""");

            var spec = DevContainerImporter.TryLoadFromDirectory(dir);
            Assert.NotNull(spec);
            Assert.Equal("ubuntu:24.04", spec.Image);
            Assert.Equal([8080], spec.ForwardPorts);
            Assert.Equal(["echo ready"], spec.PostCreateCommands);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void TryLoadFromDirectory_ParsesBuildDockerfileArgsContextAndFeatures()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-dc-build-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".devcontainer"));
        try
        {
            File.WriteAllText(Path.Combine(dir, ".devcontainer", "Dockerfile"), "FROM alpine:3.20\n");
            File.WriteAllText(
                Path.Combine(dir, ".devcontainer", "devcontainer.json"),
                """
                {
                    "name": "Custom Build",
                    "build": {
                        "dockerfile": "Dockerfile",
                        "context": "..",
                        "args": {
                            "VARIANT": "22",
                            "INSTALL_ZSH": true,
                            "HOST_TOKEN": "${localEnv:TOKEN}"
                        }
                    },
                    "features": {
                        "ghcr.io/devcontainers/features/node:1": {}
                    }
                }
                """);

            var spec = DevContainerImporter.TryLoadFromDirectory(dir);
            Assert.NotNull(spec);
            Assert.True(spec.HasDockerfile);
            Assert.Equal(Path.GetFullPath(Path.Combine(dir, ".devcontainer", "Dockerfile")), spec.DockerfilePath);
            Assert.Equal(Path.GetFullPath(dir), spec.BuildContextPath);
            Assert.Equal(".devcontainer/Dockerfile", DevContainerImporter.GetDockerfileRelativeToContext(spec));
            Assert.NotNull(spec.BuildArgs);
            Assert.Equal("22", spec.BuildArgs["VARIANT"]);
            Assert.Equal("true", spec.BuildArgs["INSTALL_ZSH"]);
            Assert.False(spec.BuildArgs.ContainsKey("HOST_TOKEN"));
            Assert.NotNull(spec.Features);
            Assert.Contains("ghcr.io/devcontainers/features/node:1", spec.Features);

            var tag = DevContainerImporter.BuildDeterministicImageTag("proj-1", spec);
            Assert.StartsWith("octopus-dc-", tag);
            Assert.EndsWith(":latest", tag);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task DockerEngineClient_BuildImageAsync_PacksContextTarSkippingGitAndNodeModules()
    {
        var dir = Path.Combine(Path.GetTempPath(), "octopus-dc-tar-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, ".devcontainer"));
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        Directory.CreateDirectory(Path.Combine(dir, "node_modules", "pkg"));
        try
        {
            File.WriteAllText(Path.Combine(dir, ".devcontainer", "Dockerfile"), "FROM alpine:3.20\n");
            File.WriteAllText(Path.Combine(dir, "README.md"), "hello");
            File.WriteAllText(Path.Combine(dir, ".git", "HEAD"), "ref: refs/heads/main");
            File.WriteAllText(Path.Combine(dir, "node_modules", "pkg", "index.js"), "module.exports = 1;");

            string? capturedUrl = null;
            var entries = new List<string>();
            var handler = new BuildCaptureHandler(async req =>
            {
                capturedUrl = req.RequestUri?.PathAndQuery;
                await using var body = await req.Content!.ReadAsStreamAsync();
                await using var gzip = new GZipStream(body, CompressionMode.Decompress);
                await using var tar = new TarReader(gzip);
                while (await tar.GetNextEntryAsync() is { } entry)
                {
                    entries.Add(entry.Name);
                }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"stream\":\"Step 1/1 : FROM alpine:3.20\\n\"}\n{\"stream\":\"Successfully tagged octopus-dc-test:latest\\n\"}\n", Encoding.UTF8),
                };
            });

            var progress = new List<string>();
            using var client = new DockerEngineClient(handler);
            await client.BuildImageAsync(
                dir,
                ".devcontainer/Dockerfile",
                "octopus-dc-test:latest",
                new Dictionary<string, string> { ["NODE_VER"] = "22" },
                progress.Add,
                CancellationToken.None);

            Assert.NotNull(capturedUrl);
            Assert.Contains("/v1.43/build?", capturedUrl);
            Assert.Contains("t=octopus-dc-test%3Alatest", capturedUrl);
            Assert.Contains("dockerfile=.devcontainer%2FDockerfile", capturedUrl);
            Assert.Contains("buildargs=", capturedUrl);
            Assert.Contains(".devcontainer/Dockerfile", entries);
            Assert.Contains("README.md", entries);
            Assert.DoesNotContain(entries, e => e.StartsWith(".git/", StringComparison.Ordinal));
            Assert.DoesNotContain(entries, e => e.StartsWith("node_modules/", StringComparison.Ordinal));
            Assert.Contains(progress, p => p.Contains("Step 1/1", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ParseJson_And_TryLoadFromDirectory_RejectBuildContextAndDockerfileEscapingProjectRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-dc-escape-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(root, "project");
        var dcDir = Path.Combine(projectDir, ".devcontainer");
        var dcPath = Path.Combine(dcDir, "devcontainer.json");
        Directory.CreateDirectory(dcDir);

        try
        {
            File.WriteAllText(Path.Combine(dcDir, "Dockerfile"), "FROM alpine:3.20\n");

            // Traversal via "context": "../../.."
            var traversalContextJson = """{"build":{"dockerfile":"Dockerfile","context":"../../.."}}""";
            File.WriteAllText(dcPath, traversalContextJson);
            Assert.Throws<InvalidOperationException>(() =>
                DevContainerImporter.ParseJson(traversalContextJson, dcPath, projectDir));
            Assert.Null(DevContainerImporter.TryLoadFromDirectory(projectDir));

            // Traversal via "dockerfile"
            var traversalDockerfileJson = """{"build":{"dockerfile":"../../../etc/passwd","context":".."}}""";
            File.WriteAllText(dcPath, traversalDockerfileJson);
            Assert.Throws<InvalidOperationException>(() =>
                DevContainerImporter.ParseJson(traversalDockerfileJson, dcPath, projectDir));
            Assert.Null(DevContainerImporter.TryLoadFromDirectory(projectDir));

            // Absolute context outside project root
            var outsideDir = Path.Combine(root, "outside");
            Directory.CreateDirectory(outsideDir);
            var escapedOutside = outsideDir.Replace("\\", "\\\\");
            var absContextJson = "{\"build\":{\"dockerfile\":\"Dockerfile\",\"context\":\"" + escapedOutside + "\"}}";
            File.WriteAllText(dcPath, absContextJson);
            Assert.Throws<InvalidOperationException>(() =>
                DevContainerImporter.ParseJson(absContextJson, dcPath, projectDir));
            Assert.Null(DevContainerImporter.TryLoadFromDirectory(projectDir));

            // Unrooted ParseJson traversal
            Assert.Throws<InvalidOperationException>(() =>
                DevContainerImporter.ParseJson("""{"build":{"dockerfile":"Dockerfile","context":"../../.."}}"""));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ParseJson_And_TryLoadFromDirectory_RejectSymlinkEscapesInContextAndDockerfile()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-dc-sym-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(root, "project");
        var dcDir = Path.Combine(projectDir, ".devcontainer");
        var outsideDir = Path.Combine(root, "outside-ssh");
        var dcPath = Path.Combine(dcDir, "devcontainer.json");
        Directory.CreateDirectory(dcDir);
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "id_rsa"), "SECRET");

        try
        {
            // Symlinked build.context pointing outside project root
            var contextLink = Path.Combine(projectDir, "escape-ctx");
            Directory.CreateSymbolicLink(contextLink, outsideDir);
            File.WriteAllText(Path.Combine(dcDir, "Dockerfile"), "FROM alpine:3.20\n");
            var symContextJson = """{"build":{"dockerfile":"Dockerfile","context":"../escape-ctx"}}""";
            File.WriteAllText(dcPath, symContextJson);
            Assert.Throws<InvalidOperationException>(() =>
                DevContainerImporter.ParseJson(symContextJson, dcPath, projectDir));
            Assert.Null(DevContainerImporter.TryLoadFromDirectory(projectDir));

            // Symlinked Dockerfile pointing outside project root
            File.Delete(Path.Combine(dcDir, "Dockerfile"));
            File.CreateSymbolicLink(Path.Combine(dcDir, "Dockerfile"), Path.Combine(outsideDir, "id_rsa"));
            var symDockerfileJson = """{"build":{"dockerfile":"Dockerfile","context":"."}}""";
            File.WriteAllText(dcPath, symDockerfileJson);
            Assert.Throws<InvalidOperationException>(() =>
                DevContainerImporter.ParseJson(symDockerfileJson, dcPath, projectDir));
            Assert.Null(DevContainerImporter.TryLoadFromDirectory(projectDir));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void TryLoadFromDirectory_AllowsValidRelativeContextInsideProject()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-dc-valid-rel-" + Guid.NewGuid().ToString("N"));
        var dcDir = Path.Combine(root, ".devcontainer");
        var subDir = Path.Combine(root, "services", "api");
        Directory.CreateDirectory(dcDir);
        Directory.CreateDirectory(subDir);

        try
        {
            File.WriteAllText(Path.Combine(subDir, "Dockerfile"), "FROM alpine:3.20\n");
            File.WriteAllText(
                Path.Combine(dcDir, "devcontainer.json"),
                """{"build":{"dockerfile":"../services/api/Dockerfile","context":"../services/api"}}""");

            var spec = DevContainerImporter.TryLoadFromDirectory(root);
            Assert.NotNull(spec);
            Assert.True(spec.HasDockerfile);
            Assert.Equal(Path.GetFullPath(subDir), spec.BuildContextPath);
            Assert.Equal("Dockerfile", DevContainerImporter.GetDockerfileRelativeToContext(spec));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DockerEngineClient_CreateBuildContextTarGzAsync_SkipsSymlinksAndRejectsSymlinkedRoot()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-dc-tar-sym-" + Guid.NewGuid().ToString("N"));
        var contextDir = Path.Combine(root, "project");
        var outsideDir = Path.Combine(root, "secret-ssh");
        var symlinkContext = Path.Combine(root, "symlink-ctx");
        Directory.CreateDirectory(Path.Combine(contextDir, "src"));
        Directory.CreateDirectory(outsideDir);
        File.WriteAllText(Path.Combine(outsideDir, "id_ed25519"), "PRIVATE_KEY");
        File.WriteAllText(Path.Combine(contextDir, "src", "app.txt"), "safe");

        try
        {
            File.CreateSymbolicLink(Path.Combine(contextDir, "src", "leak-file"), Path.Combine(outsideDir, "id_ed25519"));
            Directory.CreateSymbolicLink(Path.Combine(contextDir, "leak-dir"), outsideDir);
            Directory.CreateSymbolicLink(symlinkContext, outsideDir);

            await using var tarStream = await DockerEngineClient.CreateBuildContextTarGzAsync(contextDir, CancellationToken.None);
            await using var gzip = new GZipStream(tarStream, CompressionMode.Decompress);
            await using var tar = new TarReader(gzip);
            var entries = new List<string>();
            while (await tar.GetNextEntryAsync() is { } entry)
            {
                entries.Add(entry.Name);
            }

            Assert.Contains("src/app.txt", entries);
            Assert.DoesNotContain(entries, e => e.Contains("leak-file", StringComparison.Ordinal) || e.Contains("leak-dir", StringComparison.Ordinal) || e.Contains("id_ed25519", StringComparison.Ordinal));

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                DockerEngineClient.CreateBuildContextTarGzAsync(symlinkContext, CancellationToken.None));

            using var client = new DockerEngineClient(new BuildCaptureHandler(_ =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK))));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                client.BuildImageAsync(contextDir, "../../etc/passwd", "test:latest", null, null, CancellationToken.None));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SandboxManager_BuildDevContainerImageAsync_RejectsEscapingSpec()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-dc-mgr-" + Guid.NewGuid().ToString("N"));
        var projectDir = Path.Combine(root, "project");
        var outsideDir = Path.Combine(root, "outside");
        Directory.CreateDirectory(projectDir);
        Directory.CreateDirectory(outsideDir);

        try
        {
            var store = new InMemorySandboxStore(new SandboxesDocument
            {
                DefaultProfileId = "docker",
                Profiles = [new SandboxProfile { Id = "docker", Name = "Docker", ProviderKind = SandboxProviderKind.Docker }],
            });
            using var manager = new SandboxManager(store, new MemorySecretStore(), [new DockerSandboxProvider()]);
            var project = new Project { Id = "p1", Name = "demo", Path = projectDir };
            var escapingSpec = new DevContainerSpec(
                SourcePath: Path.Combine(projectDir, ".devcontainer", "devcontainer.json"),
                Name: "evil",
                Image: null,
                WorkspaceFolder: null,
                ForwardPorts: [],
                ContainerEnv: new Dictionary<string, string>(),
                PostCreateCommands: [],
                DockerfilePath: Path.Combine(outsideDir, "Dockerfile"),
                BuildContextPath: outsideDir);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                manager.BuildDevContainerImageAsync(project, escapingSpec));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CreateBuildContextTarGzAsync_HonorsDockerIgnoreAndNegations()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-dc-dockerignore-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "logs"));
        Directory.CreateDirectory(Path.Combine(root, "src", "obj-ish"));
        try
        {
            File.WriteAllText(Path.Combine(root, "keep.txt"), "keep");
            File.WriteAllText(Path.Combine(root, "secret.txt"), "secret");
            File.WriteAllText(Path.Combine(root, "logs", "app.log"), "log");
            File.WriteAllText(Path.Combine(root, "logs", "important.log"), "important");
            File.WriteAllText(Path.Combine(root, "src", "code.cs"), "code");
            File.WriteAllText(Path.Combine(root, ".dockerignore"), """
                # comment line
                secret.txt
                **/*.log
                !**/important.log
                """);

            var entries = await PackEntriesAsync(root);

            Assert.Contains("keep.txt", entries);
            Assert.Contains("src/code.cs", entries);
            Assert.Contains("logs/important.log", entries);
            Assert.DoesNotContain("secret.txt", entries);
            Assert.DoesNotContain("logs/app.log", entries);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CreateBuildContextTarGzAsync_NeverPacksCredentialDirectories()
    {
        var root = Path.Combine(Path.GetTempPath(), "octopus-dc-creds-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, ".ssh"));
        Directory.CreateDirectory(Path.Combine(root, "sub", ".aws"));
        Directory.CreateDirectory(Path.Combine(root, "src"));
        try
        {
            File.WriteAllText(Path.Combine(root, ".ssh", "id_rsa"), "KEY");
            File.WriteAllText(Path.Combine(root, "sub", ".aws", "credentials"), "AWS");
            File.WriteAllText(Path.Combine(root, "src", "ok.txt"), "ok");

            var entries = await PackEntriesAsync(root);

            Assert.Contains("src/ok.txt", entries);
            Assert.DoesNotContain(entries, e => e.Contains("id_rsa", StringComparison.Ordinal)
                || e.Contains("credentials", StringComparison.Ordinal)
                || e.Contains(".ssh", StringComparison.Ordinal)
                || e.Contains(".aws", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void DockerIgnoreMatcher_MatchesDockerSemantics()
    {
        var matcher = DockerIgnoreMatcher.Parse(["*.md", "!README.md", "build", "docs/**/temp"]);
        Assert.True(matcher.IsExcluded("notes.md"));
        Assert.False(matcher.IsExcluded("README.md"));
        Assert.True(matcher.IsExcluded("build"));
        Assert.True(matcher.IsExcluded("build/output.bin"));
        Assert.True(matcher.IsExcluded("docs/a/b/temp"));
        Assert.False(matcher.IsExcluded("docs/a/b/temperature"));
        Assert.False(matcher.IsExcluded("src/notes.mdx"));
        Assert.True(matcher.HasNegations);

        var rootOnly = DockerIgnoreMatcher.Parse(["/*.md"]);
        Assert.True(rootOnly.IsExcluded("top.md"));
        Assert.False(rootOnly.IsExcluded("sub/top.md"));

        var star = DockerIgnoreMatcher.Parse(["*.md"]);
        Assert.False(star.IsExcluded("sub/deep.md"));
    }

    private static async Task<List<string>> PackEntriesAsync(string contextDir)
    {
        await using var tarStream = await DockerEngineClient.CreateBuildContextTarGzAsync(contextDir, CancellationToken.None);
        await using var gzip = new GZipStream(tarStream, CompressionMode.Decompress);
        await using var tar = new TarReader(gzip);
        var entries = new List<string>();
        while (await tar.GetNextEntryAsync() is { } entry)
        {
            entries.Add(entry.Name);
        }
        return entries;
    }

    private sealed class BuildCaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            respond(request);
    }
}
