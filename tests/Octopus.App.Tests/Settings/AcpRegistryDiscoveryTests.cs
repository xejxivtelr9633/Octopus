using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Octopus.Acp.Process;
using Octopus.Acp.Protocol;
using Octopus.Agents;
using Octopus.App.Composition;
using Octopus.App.Services;
using Octopus.App.Settings.Agents;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests.Settings;

/// <summary>
/// Verifies ACP Registry discovery: listing, OS/arch and search filtering, offline/unavailable fallback,
/// conflict handling (cancel / update vs save as new), and converting/installing entries into <see cref="AgentDefinition"/>.
/// </summary>
public sealed class AcpRegistryDiscoveryTests
{
    [AvaloniaFact]
    public async Task Lists_entries_with_metadata_and_filters_by_os_arch_and_search()
    {
        using var paths = new TempAppPaths();
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);
        var opener = new RecordingOpener();

        var registryJson = JsonSerializer.Serialize(new AcpRegistryDocument
        {
            Version = "1",
            Agents =
            [
                new AcpRegistryAgent
                {
                    Id = "alpha-acp",
                    Name = "Alpha Agent",
                    Version = "1.4.2",
                    Description = "Rust coding assistant",
                    Repository = "https://github.com/example/alpha-acp",
                    Distribution = new AcpRegistryDistribution
                    {
                        Binary = new Dictionary<string, AcpRegistryBinary>
                        {
                            ["darwin-aarch64"] = new() { Archive = "https://cdn.example.com/alpha-darwin.zip", Cmd = "alpha-acp", Sha256 = "abc" },
                            ["linux-x86_64"] = new() { Archive = "https://cdn.example.com/alpha-linux.tar.gz", Cmd = "alpha-acp", Sha256 = "def" },
                        },
                    },
                },
                new AcpRegistryAgent
                {
                    Id = "linux-only-acp",
                    Name = "Linux Only",
                    Version = "0.9.0",
                    Description = "Only ships Linux x64 binary",
                    Homepage = "https://example.com/linux-only",
                    Distribution = new AcpRegistryDistribution
                    {
                        Binary = new Dictionary<string, AcpRegistryBinary>
                        {
                            ["linux-x86_64"] = new() { Archive = "https://cdn.example.com/linux-only.tar.gz", Cmd = "linux-only" },
                        },
                    },
                },
                new AcpRegistryAgent
                {
                    Id = "node-acp",
                    Name = "Node ACP",
                    Version = "2.0.0",
                    Description = "TypeScript refactoring agent",
                    Website = "https://example.com/node-acp",
                    Distribution = new AcpRegistryDistribution
                    {
                        Npx = new AcpRegistryPackage { Package = "@example/node-acp@2.0.0", Args = ["--stdio"] },
                    },
                },
                new AcpRegistryAgent
                {
                    Id = "py-acp",
                    Name = "Py ACP",
                    Version = "0.5.1",
                    Description = "Python test runner agent",
                    Url = "https://example.com/py-acp",
                    Distribution = new AcpRegistryDistribution
                    {
                        Uvx = new AcpRegistryPackage { Package = "py-acp==0.5.1" },
                    },
                },
            ],
        }, AcpJsonContext.Default.AcpRegistryDocument);

        using var http = new HttpClient(new StubHttpMessageHandler(req =>
            req.RequestUri?.ToString() == AcpRegistryClient.RegistryUrl
                ? JsonResponse(registryJson)
                : NotFound()));

        var registry = new AcpRegistryClient(paths, http);
        var installer = new AcpAdapterInstaller(paths, registry, http);
        var browser = new AcpRegistryBrowserViewModel(
            registry,
            installer,
            catalog,
            store,
            opener,
            targetKeyOverride: "darwin-aarch64");

        await browser.LoadAsync();

        Assert.True(browser.HasLoaded);
        Assert.False(browser.IsOfflineOrUnavailable);
        Assert.Equal("darwin-aarch64", browser.CurrentTargetKey);

        // CompatibleOnly is true by default: linux-only-acp is filtered out.
        Assert.True(browser.CompatibleOnly);
        Assert.Equal(["alpha-acp", "node-acp", "py-acp"], browser.FilteredEntries.Select(e => e.Id).ToArray());

        var alpha = browser.FilteredEntries.Single(e => e.Id == "alpha-acp");
        Assert.Equal("Alpha Agent", alpha.Name);
        Assert.Equal("v1.4.2", alpha.VersionBadgeText);
        Assert.Contains("darwin-aarch64", alpha.DistributionTypeText);
        Assert.False(string.IsNullOrWhiteSpace(alpha.RequiredRuntimeText));
        Assert.Equal("https://github.com/example/alpha-acp", alpha.ProjectUrl);
        Assert.True(alpha.IsCompatible);
        Assert.True(alpha.CanAddAndInstall);

        alpha.OpenProjectUrlCommand.Execute(null);
        Assert.Equal(["https://github.com/example/alpha-acp"], opener.OpenedUrls);

        // Toggling CompatibleOnly off reveals incompatible entries with CanAddAndInstall = false.
        browser.CompatibleOnly = false;
        Assert.Equal(4, browser.FilteredEntries.Count);
        var linuxOnly = browser.FilteredEntries.Single(e => e.Id == "linux-only-acp");
        Assert.False(linuxOnly.IsCompatible);
        Assert.False(linuxOnly.CanAddAndInstall);

        // Search filters by name and description.
        browser.CompatibleOnly = true;
        browser.SearchQuery = "Alpha";
        Assert.Equal(["alpha-acp"], browser.FilteredEntries.Select(e => e.Id).ToArray());

        browser.SearchQuery = "Python";
        Assert.Equal(["py-acp"], browser.FilteredEntries.Select(e => e.Id).ToArray());
    }

    [AvaloniaFact]
    public async Task Offline_registry_shows_fallback_and_cached_entries_while_custom_agent_creation_still_works()
    {
        SettingsTestSupport.Reset();
        using var paths = new TempAppPaths();
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);
        var dialogs = new FakeDialogService();
        var opener = new RecordingOpener();

        using var offlineHttp = new HttpClient(new StubHttpMessageHandler(_ =>
            throw new HttpRequestException("Network unreachable")));

        var offlineRegistry = new AcpRegistryClient(paths, offlineHttp);
        var offlineInstaller = new AcpAdapterInstaller(paths, offlineRegistry, offlineHttp);

        using var page = new AgentsSettingsViewModel(
            AppHost.Get<ISettingsStore>(),
            catalog,
            new SettingsTestSupport.FakeScanner("claude"),
            AppHost.Get<IAgentCommandCompiler>(),
            AppHost.Get<IModelDiscovery>(),
            opener,
            new StoragePathPicker(),
            store,
            dialogs,
            registryClient: offlineRegistry,
            acpAdapterInstaller: offlineInstaller);

        await page.OpenRegistryCommand.ExecuteAsync(null);

        Assert.True(page.IsRegistryExpanded);
        Assert.True(page.RegistryBrowser.HasLoaded);
        Assert.True(page.RegistryBrowser.IsOfflineOrUnavailable);
        Assert.False(page.RegistryBrowser.IsUsingCachedFallback);
        Assert.True(page.RegistryBrowser.HasStatusBanner);
        Assert.Empty(page.RegistryBrowser.FilteredEntries);

        // Custom agent creation still works while registry is offline.
        dialogs.AgentEditor = m =>
        {
            m.Name = "Offline Custom Bot";
            m.Executables = "offline-bot";
            return true;
        };
        await page.AddAgentCommand.ExecuteAsync(null);
        Assert.NotNull(catalog.Find("offline-custom-bot"));

        // When disk cache exists, offline client falls back to cached entries cleanly.
        Directory.CreateDirectory(paths.CacheDirectory);
        var cachedJson = JsonSerializer.Serialize(new AcpRegistryDocument
        {
            Version = "1",
            Agents =
            [
                new AcpRegistryAgent
                {
                    Id = "cached-acp",
                    Name = "Cached Agent",
                    Version = "1.0.0",
                    Distribution = new AcpRegistryDistribution
                    {
                        Npx = new AcpRegistryPackage { Package = "@example/cached-acp" },
                    },
                },
            ],
        }, AcpJsonContext.Default.AcpRegistryDocument);
        await File.WriteAllTextAsync(Path.Combine(paths.CacheDirectory, "acp-registry.json"), cachedJson);

        var cachedOfflineRegistry = new AcpRegistryClient(paths, offlineHttp);
        var cachedBrowser = new AcpRegistryBrowserViewModel(
            cachedOfflineRegistry,
            new AcpAdapterInstaller(paths, cachedOfflineRegistry, offlineHttp),
            catalog,
            store,
            opener);

        await cachedBrowser.LoadAsync();

        Assert.True(cachedBrowser.IsOfflineOrUnavailable);
        Assert.True(cachedBrowser.IsUsingCachedFallback);
        Assert.True(cachedBrowser.HasStatusBanner);
        Assert.Single(cachedBrowser.FilteredEntries);
        Assert.Equal("cached-acp", cachedBrowser.FilteredEntries[0].Id);
    }

    [AvaloniaFact]
    public async Task Add_and_install_downloads_verifies_sha256_and_saves_agent_definition()
    {
        var targetKey = AcpRegistryClient.CurrentTargetKey();
        Assert.NotNull(targetKey);

        using var paths = new TempAppPaths();
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);
        var opener = new RecordingOpener();

        var binaryName = OperatingSystem.IsWindows() ? "sample-acp.exe" : "sample-acp";
        var zipBytes = CreateZipArchive(binaryName, "#!/bin/sh\necho 1.0.0\n");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        const string archiveUrl = "https://cdn.example.com/sample-acp.zip";
        var registryJson = JsonSerializer.Serialize(new AcpRegistryDocument
        {
            Version = "1",
            Agents =
            [
                new AcpRegistryAgent
                {
                    Id = "sample-acp",
                    Name = "Sample ACP",
                    Version = "3.1.0",
                    Description = "Sample binary ACP agent",
                    Repository = "https://github.com/example/sample-acp",
                    Distribution = new AcpRegistryDistribution
                    {
                        Binary = new Dictionary<string, AcpRegistryBinary>
                        {
                            [targetKey!] = new()
                            {
                                Archive = archiveUrl,
                                Cmd = binaryName,
                                Args = ["--acp"],
                                Sha256 = sha256,
                            },
                        },
                    },
                },
            ],
        }, AcpJsonContext.Default.AcpRegistryDocument);

        using var http = new HttpClient(new StubHttpMessageHandler(req => req.RequestUri?.ToString() switch
        {
            AcpRegistryClient.RegistryUrl => JsonResponse(registryJson),
            archiveUrl => BytesResponse(zipBytes),
            _ => NotFound(),
        }));

        var registry = new AcpRegistryClient(paths, http);
        var installer = new AcpAdapterInstaller(paths, registry, http);
        var browser = new AcpRegistryBrowserViewModel(registry, installer, catalog, store, opener, new FakeDialogService());

        await browser.LoadAsync();
        var entry = Assert.Single(browser.FilteredEntries);

        await entry.AddAndInstallCommand.ExecuteAsync(null);

        Assert.False(entry.HasInstallError, entry.InstallError);
        Assert.True(entry.IsAdded);

        var saved = catalog.Find("sample-acp");
        Assert.NotNull(saved);
        Assert.Equal("Sample ACP", saved!.Name);
        Assert.Equal("https://github.com/example/sample-acp", saved.Homepage);
        Assert.NotNull(saved.Acp);
        Assert.Equal("adapter", saved.Acp!.Mode);
        Assert.Equal("sample-acp", saved.Acp.Adapter!.RegistryId);
        Assert.Equal(["--acp"], saved.Acp.Adapter.Args);
        Assert.Contains(Path.Combine(installer.AdapterRoot("sample-acp"), "bin"), saved.Detect.ExtraDirs);

        var cachedExe = installer.FindCachedExecutable("sample-acp", saved.Acp.Adapter);
        Assert.NotNull(cachedExe);
        Assert.True(File.Exists(cachedExe));
    }

    [AvaloniaFact]
    public async Task Add_and_install_rejects_sha256_mismatch_without_bypassing_verification()
    {
        var targetKey = AcpRegistryClient.CurrentTargetKey();
        Assert.NotNull(targetKey);

        using var paths = new TempAppPaths();
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);
        var opener = new RecordingOpener();

        var binaryName = OperatingSystem.IsWindows() ? "tampered-acp.exe" : "tampered-acp";
        var zipBytes = CreateZipArchive(binaryName, "tampered-payload");

        const string archiveUrl = "https://cdn.example.com/tampered-acp.zip";
        var registryJson = JsonSerializer.Serialize(new AcpRegistryDocument
        {
            Version = "1",
            Agents =
            [
                new AcpRegistryAgent
                {
                    Id = "tampered-acp",
                    Name = "Tampered ACP",
                    Version = "1.0.0",
                    Distribution = new AcpRegistryDistribution
                    {
                        Binary = new Dictionary<string, AcpRegistryBinary>
                        {
                            [targetKey!] = new()
                            {
                                Archive = archiveUrl,
                                Cmd = binaryName,
                                Sha256 = new string('0', 64),
                            },
                        },
                    },
                },
            ],
        }, AcpJsonContext.Default.AcpRegistryDocument);

        using var http = new HttpClient(new StubHttpMessageHandler(req => req.RequestUri?.ToString() switch
        {
            AcpRegistryClient.RegistryUrl => JsonResponse(registryJson),
            archiveUrl => BytesResponse(zipBytes),
            _ => NotFound(),
        }));

        var registry = new AcpRegistryClient(paths, http);
        var installer = new AcpAdapterInstaller(paths, registry, http);
        var browser = new AcpRegistryBrowserViewModel(registry, installer, catalog, store, opener, new FakeDialogService());

        await browser.LoadAsync();
        var entry = Assert.Single(browser.FilteredEntries);

        await entry.AddAndInstallCommand.ExecuteAsync(null);

        Assert.True(entry.HasInstallError);
        Assert.Contains("SHA-256", entry.InstallError, StringComparison.OrdinalIgnoreCase);
        Assert.Null(catalog.Find("tampered-acp"));
        Assert.Null(installer.FindCachedExecutable("tampered-acp", new AgentAcpAdapterSpec { Executables = [binaryName] }));
    }

    [AvaloniaFact]
    public async Task Conflict_handling_prompts_and_supports_cancel_update_and_save_as_new()
    {
        var targetKey = AcpRegistryClient.CurrentTargetKey();
        Assert.NotNull(targetKey);

        using var paths = new TempAppPaths();
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);
        var dialogs = new FakeDialogService();
        var opener = new RecordingOpener();

        // Pre-existing custom agent definition with same ID & Name.
        store.Save(new AgentDefinition
        {
            Id = "conflict-acp",
            Name = "Conflict Agent",
            Detect = new AgentDetect { Executables = ["existing-bin"] },
            Capabilities = new AgentCapabilities
            {
                BaseArgs = ["--keep-my-arg"],
                BaseEnv = new Dictionary<string, string> { ["KEEP_ENV"] = "yes" },
            },
        });

        var binaryName = OperatingSystem.IsWindows() ? "conflict-acp.exe" : "conflict-acp";
        var zipBytes = CreateZipArchive(binaryName, "#!/bin/sh\necho 1.0.0\n");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        const string archiveUrl = "https://cdn.example.com/conflict-acp.zip";
        var registryJson = JsonSerializer.Serialize(new AcpRegistryDocument
        {
            Version = "1",
            Agents =
            [
                new AcpRegistryAgent
                {
                    Id = "conflict-acp",
                    Name = "Conflict Agent",
                    Version = "2.0.0",
                    Repository = "https://github.com/example/conflict-acp",
                    Distribution = new AcpRegistryDistribution
                    {
                        Binary = new Dictionary<string, AcpRegistryBinary>
                        {
                            [targetKey!] = new()
                            {
                                Archive = archiveUrl,
                                Cmd = binaryName,
                                Args = ["--acp-serve"],
                                Sha256 = sha256,
                            },
                        },
                    },
                },
            ],
        }, AcpJsonContext.Default.AcpRegistryDocument);

        using var http = new HttpClient(new StubHttpMessageHandler(req => req.RequestUri?.ToString() switch
        {
            AcpRegistryClient.RegistryUrl => JsonResponse(registryJson),
            archiveUrl => BytesResponse(zipBytes),
            _ => NotFound(),
        }));

        var registry = new AcpRegistryClient(paths, http);
        var installer = new AcpAdapterInstaller(paths, registry, http);
        var browser = new AcpRegistryBrowserViewModel(registry, installer, catalog, store, opener, dialogs);

        await browser.LoadAsync();
        var entry = Assert.Single(browser.FilteredEntries);
        Assert.True(entry.IsAdded);

        // 1. Cancel: leaves existing definition unchanged and skips download.
        dialogs.AcpRegistryConflictAnswer = AcpRegistryConflictResolution.Cancel;
        await entry.AddAndInstallCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.AcpRegistryConflictAsked);
        Assert.Null(catalog.Find("conflict-acp")!.Acp);
        Assert.Null(catalog.Find("conflict-acp-2"));

        // 2. Save as new: creates conflict-acp-2 without touching original conflict-acp.
        dialogs.AcpRegistryConflictAnswer = AcpRegistryConflictResolution.SaveAsNew;
        await entry.AddAndInstallCommand.ExecuteAsync(null);
        Assert.Equal(2, dialogs.AcpRegistryConflictAsked);
        Assert.Null(catalog.Find("conflict-acp")!.Acp);
        var savedNew = catalog.Find("conflict-acp-2");
        Assert.NotNull(savedNew);
        Assert.Equal("conflict-acp", savedNew!.Acp!.Adapter!.RegistryId);
        Assert.NotNull(installer.FindCachedExecutable("conflict-acp-2", savedNew.Acp.Adapter));

        // 3. Update existing: merges registry adapter into existing conflict-acp while preserving BaseArgs/BaseEnv.
        dialogs.AcpRegistryConflictAnswer = AcpRegistryConflictResolution.UpdateExisting;
        await entry.AddAndInstallCommand.ExecuteAsync(null);
        Assert.Equal(3, dialogs.AcpRegistryConflictAsked);
        var updated = catalog.Find("conflict-acp");
        Assert.NotNull(updated);
        Assert.Equal(["--keep-my-arg"], updated!.Capabilities.BaseArgs);
        Assert.Equal("yes", updated.Capabilities.BaseEnv["KEEP_ENV"]);
        Assert.Equal("conflict-acp", updated.Acp!.Adapter!.RegistryId);
        Assert.Equal(["--acp-serve"], updated.Acp.Adapter.Args);
        Assert.Contains("existing-bin", updated.Detect.Executables);
        Assert.NotNull(installer.FindCachedExecutable("conflict-acp", updated.Acp.Adapter));
    }

    [AvaloniaFact]
    public async Task Conflict_handling_also_detects_matching_name_with_different_id_and_view_binds_cleanly()
    {
        SettingsTestSupport.Reset();
        var targetKey = AcpRegistryClient.CurrentTargetKey();
        Assert.NotNull(targetKey);

        using var paths = new TempAppPaths();
        var catalog = new AgentCatalog(paths);
        var store = new AgentDefinitionStore(paths, catalog);
        var dialogs = new FakeDialogService();
        var opener = new RecordingOpener();

        store.Save(new AgentDefinition
        {
            Id = "existing-custom-id",
            Name = "Shared Display Name",
            Detect = new AgentDetect { Executables = ["shared-cli"] },
        });

        var binaryName = OperatingSystem.IsWindows() ? "shared-acp.exe" : "shared-acp";
        var zipBytes = CreateZipArchive(binaryName, "#!/bin/sh\necho 1.0.0\n");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(zipBytes));

        const string archiveUrl = "https://cdn.example.com/shared-acp.zip";
        var registryJson = JsonSerializer.Serialize(new AcpRegistryDocument
        {
            Version = "1",
            Agents =
            [
                new AcpRegistryAgent
                {
                    Id = "different-registry-id",
                    Name = "Shared Display Name",
                    Version = "1.0.0",
                    Repository = "https://github.com/example/shared-acp",
                    Distribution = new AcpRegistryDistribution
                    {
                        Binary = new Dictionary<string, AcpRegistryBinary>
                        {
                            [targetKey!] = new()
                            {
                                Archive = archiveUrl,
                                Cmd = binaryName,
                                Sha256 = sha256,
                            },
                        },
                    },
                },
            ],
        }, AcpJsonContext.Default.AcpRegistryDocument);

        using var http = new HttpClient(new StubHttpMessageHandler(req => req.RequestUri?.ToString() switch
        {
            AcpRegistryClient.RegistryUrl => JsonResponse(registryJson),
            archiveUrl => BytesResponse(zipBytes),
            _ => NotFound(),
        }));

        var registry = new AcpRegistryClient(paths, http);
        var installer = new AcpAdapterInstaller(paths, registry, http);

        using var page = new AgentsSettingsViewModel(
            AppHost.Get<ISettingsStore>(),
            catalog,
            new SettingsTestSupport.FakeScanner(),
            AppHost.Get<IAgentCommandCompiler>(),
            AppHost.Get<IModelDiscovery>(),
            opener,
            new StoragePathPicker(),
            store,
            dialogs,
            registryClient: registry,
            acpAdapterInstaller: installer);

        var view = new AgentsPageView { DataContext = page };
        Assert.NotNull(view);

        await page.OpenRegistryCommand.ExecuteAsync(null);
        var entry = Assert.Single(page.RegistryBrowser.FilteredEntries);
        Assert.True(entry.IsAdded);

        // Save as new on name collision creates distinct id and distinct display name.
        dialogs.AcpRegistryConflictAnswer = AcpRegistryConflictResolution.SaveAsNew;
        await entry.AddAndInstallCommand.ExecuteAsync(null);
        Assert.Equal(1, dialogs.AcpRegistryConflictAsked);
        Assert.Equal("existing-custom-id", dialogs.LastConflictExistingId);

        var added = catalog.Find("different-registry-id");
        Assert.NotNull(added);
        Assert.Equal("Shared Display Name (different-registry-id)", added!.Name);
        Assert.Equal("different-registry-id", added.Acp!.Adapter!.RegistryId);
        Assert.NotNull(installer.FindCachedExecutable("different-registry-id", added.Acp.Adapter));
    }

    private static byte[] CreateZipArchive(string entryName, string content)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = archive.CreateEntry(entryName);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }
        return ms.ToArray();
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage BytesResponse(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes),
    };

    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class RecordingOpener : IFileOpener
    {
        public List<string> OpenedUrls { get; } = [];
        public void Open(string path) { }
        public void Reveal(string path) { }
        public bool OpenUrl(string url)
        {
            OpenedUrls.Add(url);
            return true;
        }
    }

    private sealed class TempAppPaths : IAppPaths, IDisposable
    {
        private readonly string _root = Directory.CreateTempSubdirectory("octopus-registry-test-").FullName;
        public string DataDirectory => Path.Combine(_root, "data");
        public string CacheDirectory => Path.Combine(_root, "cache");
        public void Dispose()
        {
            try { Directory.Delete(_root, true); } catch { }
        }
    }
}
