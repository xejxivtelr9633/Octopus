using Octopus.Platform.MacOS;

namespace Octopus.Platform.Tests;

/// <summary>
/// The real keystore: writes one item, reads it back, replaces it and deletes it. It touches the user's login keychain,
/// so it runs only when <c>OCTOPUS_KEYCHAIN_TESTS=1</c>.
/// </summary>
public class SecretStoreTests
{
    [Fact]
    public async Task The_macOS_keychain_keeps_replaces_and_forgets_a_secret()
    {
        if (!OperatingSystem.IsMacOS() || Environment.GetEnvironmentVariable("OCTOPUS_KEYCHAIN_TESTS") != "1") return;
        var ct = TestContext.Current.CancellationToken;
        var store = new MacSecretStore();
        var service = "Octopus/test." + Guid.NewGuid().ToString("N")[..8];
        try
        {
            Assert.Null(await store.GetAsync(service, "token", ct));
            await store.SetAsync(service, "token", "första ✓", ct);
            Assert.Equal("första ✓", await store.GetAsync(service, "token", ct));
            await store.SetAsync(service, "token", "second", ct);
            Assert.Equal("second", await store.GetAsync(service, "token", ct));
        }
        finally
        {
            await store.DeleteAsync(service, "token", ct);
        }
        Assert.Null(await store.GetAsync(service, "token", ct));
        await store.DeleteAsync(service, "token", ct);
    }

    [Fact]
    public async Task The_memory_store_behaves_like_a_keystore()
    {
        var ct = TestContext.Current.CancellationToken;
        var store = new MemorySecretStore();
        Assert.Null(await store.GetAsync("s", "n", ct));
        await store.SetAsync("s", "n", "v", ct);
        Assert.Equal("v", await store.GetAsync("s", "n", ct));
        Assert.Null(await store.GetAsync("other", "n", ct));
        await store.DeleteAsync("s", "n", ct);
        Assert.Null(await store.GetAsync("s", "n", ct));
    }
}

public class FileSecretStoreTests
{
    [Fact]
    public async Task The_file_store_keeps_replaces_and_forgets_a_secret_across_instances()
    {
        var ct = TestContext.Current.CancellationToken;
        var root = Path.Combine(Path.GetTempPath(), "octopus-secrets-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            var paths = new FixedAppPaths(root);
            var store = new FileSecretStore(paths);
            Assert.True(store.IsAvailable);
            Assert.Null(await store.GetAsync("s", "n", ct));
            await store.SetAsync("s", "n", "första ✓", ct);
            await store.SetAsync("s", "other", "x", ct);
            await store.SetAsync("s", "n", "second", ct);
            Assert.Equal("second", await new FileSecretStore(paths).GetAsync("s", "n", ct));
            await store.DeleteAsync("s", "n", ct);
            Assert.Null(await store.GetAsync("s", "n", ct));
            Assert.Equal("x", await store.GetAsync("s", "other", ct));
            await store.DeleteAsync("s", "n", ct);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, true);
        }
    }
}

public class FallbackSecretStoreTests
{
    private sealed class BrokenStore : ISecretStore
    {
        public bool IsAvailable => true;
        public Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default) => throw new IOException("boom");
        public Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default) => throw new IOException("boom");
        public Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default) => throw new IOException("boom");
    }

    [Fact]
    public async Task A_missing_or_failing_keystore_falls_back_to_the_second_store()
    {
        var ct = TestContext.Current.CancellationToken;
        foreach (var primary in new ISecretStore[] { new NoSecretStore(), new BrokenStore() })
        {
            var fallback = new MemorySecretStore();
            var store = new FallbackSecretStore(primary, fallback);
            Assert.True(store.IsAvailable);
            Assert.Null(await store.GetAsync("s", "n", ct));
            await store.SetAsync("s", "n", "v", ct);
            Assert.Equal("v", await store.GetAsync("s", "n", ct));
            Assert.Equal("v", await fallback.GetAsync("s", "n", ct));
            await store.DeleteAsync("s", "n", ct);
            Assert.Null(await store.GetAsync("s", "n", ct));
        }
    }

    [Fact]
    public async Task A_working_keystore_is_preferred_and_clears_the_stale_fallback_copy()
    {
        var ct = TestContext.Current.CancellationToken;
        var primary = new MemorySecretStore();
        var fallback = new MemorySecretStore();
        await fallback.SetAsync("s", "n", "old", ct);
        var store = new FallbackSecretStore(primary, fallback);
        Assert.Equal("old", await store.GetAsync("s", "n", ct));
        await store.SetAsync("s", "n", "new", ct);
        Assert.Equal("new", await primary.GetAsync("s", "n", ct));
        Assert.Null(await fallback.GetAsync("s", "n", ct));
        Assert.Equal("new", await store.GetAsync("s", "n", ct));
    }
}
