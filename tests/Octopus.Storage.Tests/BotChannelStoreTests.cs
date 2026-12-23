using System.Text.Json;
using Octopus.Core.Bots;
using Octopus.Core.Bots.Channels;
using Octopus.Platform;
using Xunit;

namespace Octopus.Storage.Tests;

public sealed class BotChannelStoreTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), "octo-ch-store-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly TestAppPaths _paths;

    public BotChannelStoreTests()
    {
        Directory.CreateDirectory(_tempDir);
        _paths = new TestAppPaths(_tempDir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { }
    }

    [Fact]
    public void ChannelStore_ImmediateWritePersistsPendingOutboundAndPluginState()
    {
        using var store = new JsonBotChannelStore(_paths);
        var bindingId = BotChannelBinding.NewId();

        store.Update(bindingId, doc =>
        {
            doc.Conversations.Add(new ChannelConversation
            {
                Key = "tg:12345",
                Type = "dm",
                Title = "Alice",
                ChatId = "chat-1",
            });
            doc.PendingOutbound.Add(new ChannelPendingOutbound
            {
                OperationId = "op-1",
                ConversationKey = "tg:12345",
                Text = "Final response",
            });
            doc.PluginState["offset"] = JsonSerializer.SerializeToElement(42);
        }, immediate: true);

        // Immediately readable from a brand-new store instance without waiting for debounce.
        var filePath = Path.Combine(_tempDir, "bot-channels", $"{bindingId}.json");
        Assert.True(File.Exists(filePath));

        using var store2 = new JsonBotChannelStore(_paths);
        var reloaded = store2.Read(bindingId);
        Assert.Single(reloaded.Conversations);
        Assert.Equal("chat-1", reloaded.Conversations[0].ChatId);
        Assert.Single(reloaded.PendingOutbound);
        Assert.Equal("op-1", reloaded.PendingOutbound[0].OperationId);
        Assert.Equal(42, reloaded.PluginState["offset"].GetInt32());
    }

    [Fact]
    public void ChannelStore_DedupEnforces24hWindowAnd5000Cap()
    {
        using var store = new JsonBotChannelStore(_paths);
        var bindingId = "ch_dedup001";
        var t0 = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

        Assert.True(store.TryMarkSeen(bindingId, "msg-1", t0));
        Assert.False(store.TryMarkSeen(bindingId, "msg-1", t0.AddHours(1)));
        // After 24h, same message id is expired from dedup window.
        Assert.True(store.TryMarkSeen(bindingId, "msg-1", t0.AddHours(25)));

        // Cap at 5000 entries.
        var tCap = DateTimeOffset.UtcNow;
        store.Update(bindingId, doc =>
        {
            doc.DedupEntries.Clear();
            for (var i = 0; i < 5100; i++)
            {
                doc.DedupEntries.Add(new ChannelDedupEntry { Id = $"m-{i}", SeenAt = tCap });
            }
        });
        var state = store.Read(bindingId);
        Assert.Equal(JsonBotChannelStore.MaxDedupEntries, state.DedupEntries.Count);
        Assert.Equal("m-100", state.DedupEntries[0].Id);
        Assert.Equal("m-5099", state.DedupEntries[^1].Id);
    }

    [Fact]
    public void ChannelStore_AuditLogCapsAt500AndTruncatesSummaryTo80Chars()
    {
        using var store = new JsonBotChannelStore(_paths);
        var bindingId = "ch_audit001";

        store.Update(bindingId, doc =>
        {
            for (var i = 0; i < 550; i++)
            {
                doc.AuditLog.Add(new ChannelAuditEntry
                {
                    Kind = "inbound",
                    Summary = new string('x', 120),
                });
            }
        });

        var state = store.Read(bindingId);
        Assert.Equal(500, state.AuditLog.Count);
        Assert.All(state.AuditLog, a => Assert.Equal(80, a.Summary.Length));
    }

    [Fact]
    public async Task ChannelSecrets_UseExpectedServiceName()
    {
        var ct = TestContext.Current.CancellationToken;
        var secrets = new MemorySecretStore();
        await JsonBotChannelStore.SetSecretAsync(secrets, "ch_abc12345", "token", "secret-val", ct);
        Assert.Equal("Octopus/bot-channels/ch_abc12345", JsonBotChannelStore.SecretServiceName("ch_abc12345"));
        Assert.Equal("secret-val", await JsonBotChannelStore.GetSecretAsync(secrets, "ch_abc12345", "token", ct));

        await JsonBotChannelStore.DeleteSecretAsync(secrets, "ch_abc12345", "token", ct);
        Assert.Null(await JsonBotChannelStore.GetSecretAsync(secrets, "ch_abc12345", "token", ct));

        // Single-key JSON credentials bundle save / load / delete
        await JsonBotChannelStore.SaveCredentialsBundleAsync(secrets, "ch_bundle01", new Dictionary<string, string>
        {
            ["appId"] = "cli_123",
            ["appSecret"] = "sec_xyz",
        }, ct);
        var loaded = await JsonBotChannelStore.LoadCredentialsBundleAsync(secrets, "ch_bundle01", ct);
        Assert.Equal("cli_123", loaded["appId"]);
        Assert.Equal("sec_xyz", loaded["appSecret"]);
        await JsonBotChannelStore.DeleteCredentialsBundleAsync(secrets, "ch_bundle01", ct);
        Assert.Empty(await JsonBotChannelStore.LoadCredentialsBundleAsync(secrets, "ch_bundle01", ct));

        // Strict bindingId validation prevents slug collisions & path traversal
        Assert.Throws<ArgumentException>(() => JsonBotChannelStore.ValidateBindingId("../escape"));
        Assert.Throws<ArgumentException>(() => JsonBotChannelStore.ValidateBindingId("ch/bad"));

        // Audit summary redacts secrets during normalization
        using var store = new JsonBotChannelStore(_paths);
        var doc = store.Update("ch_audit01", d =>
        {
            d.AuditLog.Add(new ChannelAuditEntry
            {
                Kind = "log",
                Summary = "Failed URL https://api.telegram.org/bot123456789:AAH_abcdefghijklmnopqrstuvwxyz12345/getMe",
            });
        }, immediate: true);
        Assert.DoesNotContain("AAH_abcdef", doc.AuditLog[0].Summary);
        Assert.Contains("[REDACTED]", doc.AuditLog[0].Summary);
    }

    [Fact]
    public void BotStore_RoundTripsChannelsAndChannelChatsViaOctopusJsonContext()
    {
        using var store = new JsonBotStore(_paths);
        var binding = new BotChannelBinding
        {
            ProviderId = "octopus.channel-telegram/telegram",
            DisplayName = "My Telegram Bot",
            AccountId = "@my_bot",
            Permission = ChannelPermissions.Ask,
            Settings = new Dictionary<string, JsonElement>
            {
                ["webhook"] = JsonSerializer.SerializeToElement(false),
            },
        };

        store.Update(doc =>
        {
            doc.Bots.Add(new BotDefinition
            {
                Id = "bot-1",
                Name = "Helper",
                Slug = "helper",
                Chats =
                [
                    new BotChat
                    {
                        Id = "c-ch-1",
                        Kind = BotChatKind.Channel,
                        Title = "Telegram · Team",
                        ChannelBindingId = binding.Id,
                        ChannelConversationKey = "tg:group:99",
                    }
                ],
                Channels = [binding],
            });
        });
        store.Flush();

        using var store2 = new JsonBotStore(_paths);
        var bot = Assert.Single(store2.Current.Bots);
        var loadedBinding = Assert.Single(bot.Channels);
        Assert.Equal(binding.Id, loadedBinding.Id);
        Assert.Equal("octopus.channel-telegram/telegram", loadedBinding.ProviderId);
        Assert.Equal(ChannelPermissions.Ask, loadedBinding.Permission);
        Assert.Equal(200, loadedBinding.DailyTurnLimit);

        var chat = Assert.Single(bot.Chats);
        Assert.Equal(BotChatKind.Channel, chat.Kind);
        Assert.Equal(binding.Id, chat.ChannelBindingId);
        Assert.Equal("tg:group:99", chat.ChannelConversationKey);
    }

    private sealed class TestAppPaths(string dir) : IAppPaths
    {
        public string DataDirectory => dir;
        public string CacheDirectory => Path.Combine(dir, "cache");
        public string LogDirectory => Path.Combine(dir, "logs");
        public string ConfigDirectory => dir;
        public string TempDirectory => Path.Combine(dir, "tmp");
        public string PluginsDirectory => Path.Combine(dir, "plugins");
        public string SocketPath => Path.Combine(dir, "octo.sock");
        public string SkillsDirectory => Path.Combine(dir, "skills");
        public string BotsDirectory => Path.Combine(dir, "bots");
    }
}
