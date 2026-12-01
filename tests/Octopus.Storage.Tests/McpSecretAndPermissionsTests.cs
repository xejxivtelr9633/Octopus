using System.Runtime.InteropServices;
using Octopus.Core.Agents;
using Octopus.Core.Mcp;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

[CollectionDefinition("UnixPermissions", DisableParallelization = true)]
public sealed class UnixPermissionsCollection;

[Collection("UnixPermissions")]
public sealed class McpSecretAndPermissionsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "octopus-sec-tests-" + Guid.NewGuid().ToString("N"));
    private readonly FixedAppPaths _paths;

    public McpSecretAndPermissionsTests()
    {
        _paths = new FixedAppPaths(Path.Combine(_root, "data"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void Unix_permissions_under_umask_022_are_0700_dir_and_0600_files()
    {
        if (OperatingSystem.IsWindows()) return;

        var previousUmask = umask(0x12); // 022 octal
        try
        {
            const UnixFileMode expectedDirMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            const UnixFileMode expectedFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

            // Control check: plain File.WriteAllText under umask 022 produces world-readable 0644.
            Directory.CreateDirectory(_root);
            var controlFile = Path.Combine(_root, "control.txt");
            File.WriteAllText(controlFile, "plain");
            Assert.NotEqual(UnixFileMode.None, File.GetUnixFileMode(controlFile) & (UnixFileMode.GroupRead | UnixFileMode.OtherRead));

            // Pre-create permissive 0755 data directory and 0644 settings.json to verify tightening on replace.
            var dataDir = Directory.CreateDirectory(_paths.DataDirectory).FullName;
            File.SetUnixFileMode(dataDir, expectedDirMode | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            var settingsFile = Path.Combine(dataDir, "settings.json");
            File.WriteAllText(settingsFile, "{}");
            File.SetUnixFileMode(settingsFile, expectedFileMode | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

            using (var settingsStore = new JsonSettingsStore(_paths, new MemorySecretStore()))
            {
                settingsStore.Load();
                settingsStore.Update(s => s.Appearance.Theme = "dark");
                settingsStore.Flush();
            }

            Assert.Equal(expectedDirMode, File.GetUnixFileMode(_paths.DataDirectory));
            Assert.Equal(expectedFileMode, File.GetUnixFileMode(settingsFile));

            // Verify providers.json, accounts.json, and AtomicFile helpers also enforce 0600.
            var providerStore = new JsonProviderStore(_paths);
            providerStore.Update(d => d.Providers.Add(new ModelProviderRecord { Id = "p1", Name = "Provider" }));
            Assert.Equal(expectedFileMode, File.GetUnixFileMode(Path.Combine(_paths.DataDirectory, "providers.json")));

            var accountStore = new JsonAccountStore(_paths);
            accountStore.Update(d => d.Accounts.Add(new AgentAccountRecord { AgentId = "claude", Id = "a1", Label = "Work" }));
            Assert.Equal(expectedFileMode, File.GetUnixFileMode(Path.Combine(_paths.DataDirectory, "accounts.json")));

            var textPath = Path.Combine(_paths.DataDirectory, "atomic-text.json");
            AtomicFile.WriteAllText(textPath, "{}");
            Assert.Equal(expectedFileMode, File.GetUnixFileMode(textPath));

            var bytesPath = Path.Combine(_paths.DataDirectory, "atomic-bytes.json");
            AtomicFile.WriteAllBytes(bytesPath, "{}"u8);
            Assert.Equal(expectedFileMode, File.GetUnixFileMode(bytesPath));
        }
        finally
        {
            umask(previousUmask);
        }
    }

    [Fact]
    public async Task Mcp_env_and_headers_are_stored_in_secret_store_and_not_written_as_plaintext()
    {
        var ct = TestContext.Current.CancellationToken;
        var secrets = new MemorySecretStore();

        using (var store = new JsonSettingsStore(_paths, secrets))
        {
            store.Load();
            store.Update(s =>
            {
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Id = "srv-stdio",
                    Name = "github",
                    Transport = McpTransportKinds.Stdio,
                    Command = "npx",
                    Args = ["-y", "github-mcp"],
                    Env = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["GITHUB_TOKEN"] = "ghp_super_secret_token_123",
                        ["EMPTY_VAR"] = "",
                    },
                });
                s.Agents.McpServers.Add(new McpServerRecord
                {
                    Id = "srv-http",
                    Name = "internal-api",
                    Transport = McpTransportKinds.Http,
                    Url = "https://mcp.example.com/mcp",
                    Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["Authorization"] = "Bearer header-secret-xyz",
                        ["X-Custom-Secret"] = "custom-val-999",
                    },
                });
                s.Agents.AcpMcpServers.Add(new AcpMcpServerConfig
                {
                    Name = "legacy-acp",
                    Transport = McpTransportKinds.Http,
                    Url = "https://acp.example.com/mcp",
                    Headers = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["X-Api-Key"] = "acp-key-456",
                    },
                });
            });
            store.Flush();

            // In-memory Current keeps the resolved plaintext values so synchronous callers keep working.
            Assert.Equal("ghp_super_secret_token_123", store.Current.Agents.McpServers[0].Env["GITHUB_TOKEN"]);
            Assert.Equal("Bearer header-secret-xyz", store.Current.Agents.McpServers[1].Headers["Authorization"]);
            Assert.Equal("acp-key-456", store.Current.Agents.AcpMcpServers[0].Headers["X-Api-Key"]);
        }

        var settingsPath = Path.Combine(_paths.DataDirectory, "settings.json");
        var onDisk = await File.ReadAllTextAsync(settingsPath, ct);

        Assert.DoesNotContain("ghp_super_secret_token_123", onDisk);
        Assert.DoesNotContain("header-secret-xyz", onDisk);
        Assert.DoesNotContain("custom-val-999", onDisk);
        Assert.DoesNotContain("acp-key-456", onDisk);
        Assert.Contains(McpSecretReference.Prefix, onDisk);

        Assert.Equal("ghp_super_secret_token_123",
            await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerEnv("srv-stdio", "GITHUB_TOKEN"), ct));
        Assert.Equal("Bearer header-secret-xyz",
            await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerHeader("srv-http", "Authorization"), ct));
        Assert.Equal("custom-val-999",
            await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerHeader("srv-http", "X-Custom-Secret"), ct));
        Assert.Equal("acp-key-456",
            await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForAcpHeader("legacy-acp", "X-Api-Key"), ct));

        // Reloading from disk resolves all secrets back into Current.
        using var reloaded = new JsonSettingsStore(_paths, secrets);
        reloaded.Load();
        Assert.Equal("ghp_super_secret_token_123", reloaded.Current.Agents.McpServers[0].Env["GITHUB_TOKEN"]);
        Assert.Equal("", reloaded.Current.Agents.McpServers[0].Env["EMPTY_VAR"]);
        Assert.Equal("Bearer header-secret-xyz", reloaded.Current.Agents.McpServers[1].Headers["Authorization"]);
        Assert.Equal("custom-val-999", reloaded.Current.Agents.McpServers[1].Headers["X-Custom-Secret"]);
        Assert.Equal("acp-key-456", reloaded.Current.Agents.AcpMcpServers[0].Headers["X-Api-Key"]);

        // Updating/removing keys and deleting servers cleans up obsolete entries in ISecretStore.
        reloaded.Update(s =>
        {
            s.Agents.McpServers[0].Env["GITHUB_TOKEN"] = "ghp_rotated_token";
            s.Agents.McpServers[1].Headers.Remove("X-Custom-Secret");
            s.Agents.AcpMcpServers.Clear();
        });
        reloaded.Flush();

        Assert.Equal("ghp_rotated_token",
            await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerEnv("srv-stdio", "GITHUB_TOKEN"), ct));
        Assert.Null(await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerHeader("srv-http", "X-Custom-Secret"), ct));
        Assert.Null(await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForAcpHeader("legacy-acp", "X-Api-Key"), ct));

        reloaded.Update(s => s.Agents.McpServers.RemoveAll(x => x.Id == "srv-stdio"));
        reloaded.Flush();
        Assert.Null(await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerEnv("srv-stdio", "GITHUB_TOKEN"), ct));
    }

    [Fact]
    public async Task Existing_plaintext_mcp_credentials_migrate_on_load()
    {
        var ct = TestContext.Current.CancellationToken;
        var settingsPath = Path.Combine(_paths.DataDirectory, "settings.json");
        await File.WriteAllTextAsync(settingsPath, """
            {
              "version": 1,
              "agents": {
                "mcpServers": [
                  {
                    "id": "legacy-1",
                    "name": "docs",
                    "transport": "stdio",
                    "command": "npx",
                    "env": {
                      "DOCS_TOKEN": "legacy-plaintext-env-secret"
                    }
                  },
                  {
                    "id": "legacy-2",
                    "name": "remote-mcp",
                    "transport": "http",
                    "url": "https://mcp.example.com/mcp",
                    "headers": {
                      "Authorization": "Bearer legacy-plaintext-header-secret"
                    }
                  }
                ]
              }
            }
            """, ct);

        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(settingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead);
        }

        var secrets = new MemorySecretStore();
        using var store = new JsonSettingsStore(_paths, secrets);
        store.Load();

        // Resolved in-memory values remain usable immediately.
        Assert.Equal("legacy-plaintext-env-secret", store.Current.Agents.McpServers[0].Env["DOCS_TOKEN"]);
        Assert.Equal("Bearer legacy-plaintext-header-secret", store.Current.Agents.McpServers[1].Headers["Authorization"]);

        // Secrets moved to ISecretStore and removed from settings.json on disk.
        Assert.Equal("legacy-plaintext-env-secret",
            await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerEnv("legacy-1", "DOCS_TOKEN"), ct));
        Assert.Equal("Bearer legacy-plaintext-header-secret",
            await secrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerHeader("legacy-2", "Authorization"), ct));

        var migratedOnDisk = await File.ReadAllTextAsync(settingsPath, ct);
        Assert.DoesNotContain("legacy-plaintext-env-secret", migratedOnDisk);
        Assert.DoesNotContain("legacy-plaintext-header-secret", migratedOnDisk);
        Assert.Contains(McpSecretReference.Prefix, migratedOnDisk);

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(settingsPath));
        }
    }

    [Fact]
    public async Task Migration_preserves_plaintext_when_secret_store_fails_or_is_unavailable()
    {
        var ct = TestContext.Current.CancellationToken;
        var settingsPath = Path.Combine(_paths.DataDirectory, "settings.json");
        const string legacyJson = """
            {
              "version": 1,
              "agents": {
                "mcpServers": [
                  {
                    "id": "srv-1",
                    "name": "docs",
                    "transport": "stdio",
                    "command": "npx",
                    "env": {
                      "OK_KEY": "secret-one",
                      "FAIL_KEY": "secret-two"
                    }
                  }
                ]
              }
            }
            """;
        await File.WriteAllTextAsync(settingsPath, legacyJson, ct);

        // 1. Unavailable secret store (NoSecretStore): plaintext stays intact.
        using (var noSecretStore = new JsonSettingsStore(_paths, new NoSecretStore()))
        {
            noSecretStore.Load();
            Assert.Equal("secret-one", noSecretStore.Current.Agents.McpServers[0].Env["OK_KEY"]);
            Assert.Equal("secret-two", noSecretStore.Current.Agents.McpServers[0].Env["FAIL_KEY"]);
        }
        var afterNoSecret = await File.ReadAllTextAsync(settingsPath, ct);
        Assert.Contains("secret-one", afterNoSecret);
        Assert.Contains("secret-two", afterNoSecret);

        // 2. Partial secret store failure: failed key retains its plaintext on disk, while succeeded key migrates.
        var flakySecrets = new FlakySecretStore(name => name.EndsWith("/FAIL_KEY", StringComparison.Ordinal));
        using (var flakyStore = new JsonSettingsStore(_paths, flakySecrets))
        {
            flakyStore.Load();
            Assert.Equal("secret-one", flakyStore.Current.Agents.McpServers[0].Env["OK_KEY"]);
            Assert.Equal("secret-two", flakyStore.Current.Agents.McpServers[0].Env["FAIL_KEY"]);
        }
        var afterPartial = await File.ReadAllTextAsync(settingsPath, ct);
        Assert.DoesNotContain("secret-one", afterPartial);
        Assert.Contains("secret-two", afterPartial);

        // 3. Subsequent load once secret store succeeds completes migration of the remaining key.
        flakySecrets.ShouldFail = _ => false;
        using (var recoveredStore = new JsonSettingsStore(_paths, flakySecrets))
        {
            recoveredStore.Load();
            Assert.Equal("secret-one", recoveredStore.Current.Agents.McpServers[0].Env["OK_KEY"]);
            Assert.Equal("secret-two", recoveredStore.Current.Agents.McpServers[0].Env["FAIL_KEY"]);
        }
        var afterRecovery = await File.ReadAllTextAsync(settingsPath, ct);
        Assert.DoesNotContain("secret-one", afterRecovery);
        Assert.DoesNotContain("secret-two", afterRecovery);
        Assert.Equal("secret-two",
            await flakySecrets.GetAsync(McpSecretReference.SecretServiceName, McpSecretReference.SecretNameForServerEnv("srv-1", "FAIL_KEY"), ct));
    }

    private sealed class FlakySecretStore(Func<string, bool> shouldFail) : ISecretStore
    {
        private readonly MemorySecretStore _inner = new();

        public Func<string, bool> ShouldFail { get; set; } = shouldFail;
        public bool IsAvailable => true;

        public Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default) =>
            _inner.GetAsync(service, name, cancellationToken);

        public Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default)
        {
            if (ShouldFail(name))
            {
                throw new IOException("Simulated keychain failure.");
            }
            return _inner.SetAsync(service, name, value, cancellationToken);
        }

        public Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default) =>
            _inner.DeleteAsync(service, name, cancellationToken);
    }

    [DllImport("libc", EntryPoint = "umask")]
    private static extern uint umask(uint mask);
}
