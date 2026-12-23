using System.Text;
using AwAUI;
using AwAUI.UI;
using Octopus.Agents;
using Octopus.Agents.Providers;
using Octopus.App.Settings;
using Octopus.App.Settings.Providers;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Xunit;

namespace Octopus.App.Tests;

public sealed class ProvidersWorkbenchTests
{
    [Fact]
    public void SaveProvider_updating_existing_record_preserves_model_metadata_and_advanced_settings()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        var createdAt = new DateTimeOffset(2026, 1, 15, 8, 30, 0, TimeSpan.Zero);
        var syncedAt = new DateTimeOffset(2026, 2, 10, 12, 0, 0, TimeSpan.Zero);

        providerStore.Update(doc => doc.Providers.Add(new ModelProviderRecord
        {
            Id = "prov-rich",
            Name = "Original Anthropic",
            ModelVendor = "anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://old.example.test",
            AuthEnvPreference = "ANTHROPIC_API_KEY",
            Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-Team"] = "core" },
            Enabled = false,
            IsolateConfigDir = false,
            AllowRemoteTunnel = true,
            EnableAutoModeServer = true,
            ExternalId = "ext-42",
            Source = "new-api",
            CreatedAt = createdAt,
            ModelsSyncedAt = syncedAt,
            Models =
            [
                new ManagedModelSpec
                {
                    Id = "claude-opus-5-6",
                    DisplayName = "Claude Opus 5.6",
                    Enabled = false,
                    Tier = ModelSlotTier.Flagship,
                    SupportedEfforts = ["low", "high", "max"],
                    ContextWindow = 1_000_000,
                },
            ],
        }));

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
        };

        using var handle = session.MountNode(page, new Size(1040, 720));

        var ok = page.SaveProvider(
            name: "Renamed Anthropic",
            protocol: ProviderProtocol.Anthropic,
            baseUrl: "https://new.example.test",
            apiKey: null,
            modelsCsv: "claude-opus-5-6, claude-haiku-5-5",
            allowRemoteTunnel: false,
            existingId: "prov-rich");

        Assert.True(ok);
        session.PumpFrames(2);

        var saved = Assert.Single(providerStore.Current.Providers);
        Assert.Equal("prov-rich", saved.Id);
        Assert.Equal("Renamed Anthropic", saved.Name);
        Assert.Equal("https://new.example.test", saved.BaseUrl);
        Assert.False(saved.AllowRemoteTunnel);

        // Existing metadata must NOT be reset to defaults.
        Assert.Equal("anthropic", saved.ModelVendor);
        Assert.Equal("ANTHROPIC_API_KEY", saved.AuthEnvPreference);
        Assert.False(saved.Enabled);
        Assert.False(saved.IsolateConfigDir);
        Assert.True(saved.EnableAutoModeServer);
        Assert.Equal("ext-42", saved.ExternalId);
        Assert.Equal("new-api", saved.Source);
        Assert.Equal(createdAt, saved.CreatedAt);
        Assert.Equal(syncedAt, saved.ModelsSyncedAt);
        Assert.Equal("core", saved.Headers["X-Team"]);

        // Existing model preserves DisplayName, Enabled=false, Tier, SupportedEfforts, ContextWindow.
        Assert.Equal(2, saved.Models.Count);
        var opus = saved.Models[0];
        Assert.Equal("claude-opus-5-6", opus.Id);
        Assert.Equal("Claude Opus 5.6", opus.DisplayName);
        Assert.False(opus.Enabled);
        Assert.Equal(ModelSlotTier.Flagship, opus.Tier);
        Assert.Equal(["low", "high", "max"], opus.SupportedEfforts);
        Assert.Equal(1_000_000, opus.ContextWindow);

        var haiku = saved.Models[1];
        Assert.Equal("claude-haiku-5-5", haiku.Id);
        Assert.True(haiku.Enabled);
    }

    [Fact]
    public void Workbench_logic_merges_fetched_models_and_resolves_vendor_icons_and_status()
    {
        var existing = new List<ManagedModelSpec>
        {
            new()
            {
                Id = "claude-opus-5-6",
                DisplayName = "My Opus",
                Enabled = false,
                Tier = ModelSlotTier.Flagship,
                SupportedEfforts = ["high", "max"],
            },
        };

        var fetched = new List<ManagedModelSpec>
        {
            new()
            {
                Id = "claude-opus-5-6",
                DisplayName = "Claude Opus 5.6",
                Enabled = true,
                Tier = ModelSlotTier.None,
                ContextWindow = 1_000_000,
            },
            new()
            {
                Id = "claude-sonnet-5-6",
                DisplayName = "Claude Sonnet 5.6",
                Enabled = true,
                ContextWindow = 1_000_000,
            },
        };

        var merged = AwProvidersWorkbenchLogic.MergeFetchedModels(existing, fetched);
        Assert.Equal(2, merged.Count);
        Assert.Equal("My Opus", merged[0].DisplayName);
        Assert.False(merged[0].Enabled);
        Assert.Equal(ModelSlotTier.Flagship, merged[0].Tier);
        Assert.Equal(["high", "max"], merged[0].SupportedEfforts);
        Assert.Equal(1_000_000, merged[0].ContextWindow);
        Assert.Equal("claude-sonnet-5-6", merged[1].Id);
        Assert.True(merged[1].Enabled);

        // Vendor-specific Anthropic-compatible endpoints resolve to their own brand icon, not Claude.
        var deepseekAnthropic = new ModelProviderRecord
        {
            Id = "deepseek-anthropic",
            Name = "DeepSeek (Anthropic)",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.deepseek.com/anthropic",
        };
        Assert.Equal("deepseek", AwProvidersWorkbenchLogic.ResolveIconKey(deepseekAnthropic));

        var genericCorp = new ModelProviderRecord
        {
            Id = "corp",
            Name = "Internal Gateway",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "https://llm.corp.internal/v1",
        };
        Assert.Null(AwProvidersWorkbenchLogic.ResolveIconKey(genericCorp));

        // Loopback Ollama does not require an API key, while remote providers do.
        var ollama = new ModelProviderRecord
        {
            Id = "ollama-local",
            Name = "Local Ollama",
            Protocol = ProviderProtocol.OpenAIChat,
            BaseUrl = "http://127.0.0.1:11434/v1",
            Enabled = true,
        };
        Assert.False(AwProvidersWorkbenchLogic.RequiresApiKey(ollama));
        Assert.Equal(ProviderHealthStatus.Idle, AwProvidersWorkbenchLogic.ComputeStatus(ollama, probe: null, hasSecret: false));

        Assert.True(AwProvidersWorkbenchLogic.RequiresApiKey(deepseekAnthropic));
        Assert.Equal(ProviderHealthStatus.MissingKey, AwProvidersWorkbenchLogic.ComputeStatus(deepseekAnthropic, probe: null, hasSecret: false));
        Assert.True(AwProvidersWorkbenchLogic.NeedsAttention(deepseekAnthropic, probe: null, hasSecret: false));
        Assert.Equal("1M", AwProvidersWorkbenchLogic.FormatContextWindow(1_000_000));
        Assert.Equal("200K", AwProvidersWorkbenchLogic.FormatContextWindow(200_000));
    }

    [Fact]
    public void Two_pane_workbench_supports_presets_per_row_model_editing_per_provider_probe_and_narrow_mode()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        var fakeService = new FakeProviderService(providerStore, secretStore);
        var catalog = new AgentCatalog(session.Paths);

        var page = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            ModelProviderService = fakeService,
            AgentCatalog = catalog,
        };

        using var handle = session.MountNode(page, new Size(1040, 720));

        // 1. Add from preset -> immediately created, selected, and grouped under Needs Attention (missing key).
        var deepseekPreset = ProviderPresets.All.First(static p => p.Id == "deepseek-anthropic");
        var created = page.AddFromPreset(deepseekPreset);
        session.PumpFrames(2);

        Assert.Equal(1, page.ProviderCount);
        Assert.Equal(created.Id, page.CurrentSelectedProviderId);
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-detail"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "providers-group-attention"));
        Assert.NotNull(FindBySlot(handle.Root.RootElement, "provider-status-alert"));

        // Mark this provider as Claude Code's default backend -> compatible agents section shows it.
        session.Settings.Update(s =>
        {
            s.Agents.Profiles["claude"] = new AgentProfile { DefaultBackend = AgentBackendRefs.Provider(created.Id) };
        });

        // 2. Per-row model editing persists immediately without wiping other model metadata.
        page.ToggleModelEnabled(created.Id, "deepseek-chat", false);
        page.UpdateModelTier(created.Id, "deepseek-reasoner", ModelSlotTier.Balanced);
        Assert.True(page.AddModel(created.Id, "deepseek-v4", "DeepSeek V4", ModelSlotTier.Flagship));
        page.UpdateProviderFlag(created.Id, r => r.IsolateConfigDir = false);
        session.PumpFrames(2);

        var updated = Assert.Single(providerStore.Current.Providers);
        Assert.False(updated.IsolateConfigDir);
        Assert.Equal(3, updated.Models.Count);
        Assert.Equal(ModelSlotTier.Balanced, updated.Models.First(m => m.Id == "deepseek-reasoner").Tier);
        Assert.False(updated.Models.First(m => m.Id == "deepseek-chat").Enabled);
        Assert.Equal("DeepSeek V4", updated.Models.First(m => m.Id == "deepseek-v4").DisplayName);
        Assert.Equal(ModelSlotTier.Flagship, updated.Models.First(m => m.Id == "deepseek-v4").Tier);

        page.RemoveModel(created.Id, "deepseek-v4");
        session.PumpFrames(2);
        Assert.Equal(2, providerStore.Current.Providers[0].Models.Count);

        // 3. Add local Ollama preset (no key required) + run per-provider connection probes.
        var ollamaPreset = ProviderPresets.All.First(static p => p.Id == "ollama-local");
        var ollama = page.AddFromPreset(ollamaPreset);
        fakeService.NextResults[ollama.Id] = new ProviderTestResult(true, 18);
        fakeService.NextResults[created.Id] = new ProviderTestResult(false, 0, "HTTP 401 Unauthorized");

        // Save key for DeepSeek so probe failure drives its status rather than MissingKey.
        Assert.True(page.SaveProvider(
            updated.Name,
            updated.Protocol,
            updated.BaseUrl,
            apiKey: "sk-test-key",
            modelsCsv: null,
            allowRemoteTunnel: updated.AllowRemoteTunnel,
            existingId: created.Id));

        var t1 = page.TestProviderAsync(ollama.Id);
        var t2 = page.TestProviderAsync(created.Id);
        Assert.True(t1.IsCompletedSuccessfully);
        Assert.True(t2.IsCompletedSuccessfully);
        session.PumpFrames(2);

        // Verify per-provider latency/failure status renders directly on rows and detail pane.
        page.SelectProvider(ollama.Id);
        session.PumpFrames(2);
        var ollamaDetailStatus = FindBySlot(handle.Root.RootElement, "provider-detail-status");
        Assert.NotNull(ollamaDetailStatus);
        Assert.Equal("ok", ollamaDetailStatus!.GetAttribute("data-status"));
        Assert.Contains("18 ms", CollectText(ollamaDetailStatus), StringComparison.Ordinal);

        page.SelectProvider(created.Id);
        session.PumpFrames(2);
        var failedDetailStatus = FindBySlot(handle.Root.RootElement, "provider-detail-status");
        Assert.NotNull(failedDetailStatus);
        Assert.Equal("fail", failedDetailStatus!.GetAttribute("data-status"));
        var alert = FindBySlot(handle.Root.RootElement, "provider-status-alert");
        Assert.NotNull(alert);
        Assert.Contains("HTTP 401 Unauthorized", CollectText(alert!), StringComparison.Ordinal);

        // 4. Narrow viewport activates responsive drill-down mode.
        var narrowPage = new AwProvidersPageView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
        };
        using var narrowHandle = session.MountNode(narrowPage, new Size(680, 720));
        session.PumpFrames(2);
        var narrowRoot = FindBySlot(narrowHandle.Root.RootElement, "settings-providers-page");
        Assert.NotNull(narrowRoot);
        Assert.Equal("True", narrowRoot!.GetAttribute("data-narrow"));

        var narrowLeftBefore = FindBySlot(narrowHandle.Root.RootElement, "providers-left-pane");
        var narrowRightBefore = FindBySlot(narrowHandle.Root.RootElement, "providers-right-pane");
        Assert.NotNull(narrowLeftBefore);
        Assert.NotNull(narrowRightBefore);
        Assert.True(narrowLeftBefore!.GetBoundingRect().Width >= 660.0);
        Assert.Equal(0.0, narrowRightBefore!.GetBoundingRect().Width);

        narrowPage.SelectProvider(created.Id, drillIn: true);
        session.PumpFrames(2);
        var narrowLeftAfter = FindBySlot(narrowHandle.Root.RootElement, "providers-left-pane");
        var narrowRightAfter = FindBySlot(narrowHandle.Root.RootElement, "providers-right-pane");
        Assert.Equal(0.0, narrowLeftAfter!.GetBoundingRect().Width);
        Assert.True(narrowRightAfter!.GetBoundingRect().Width >= 660.0);
    }

    [Fact]
    public void Settings_view_hosts_providers_page_full_bleed_with_side_by_side_panes()
    {
        using var session = AwTestApp.Fresh();
        var providerStore = new InMemoryProviderStore();
        var secretStore = new MemorySecretStore();
        providerStore.Update(doc => doc.Providers.Add(new ModelProviderRecord
        {
            Id = "anthropic",
            Name = "Anthropic",
            Protocol = ProviderProtocol.Anthropic,
            BaseUrl = "https://api.anthropic.com",
            Enabled = true,
            Models =
            [
                new ManagedModelSpec { Id = "claude-opus-5-6", DisplayName = "Claude Opus 5.6", Enabled = true, Tier = ModelSlotTier.Flagship, ContextWindow = 1_000_000 },
            ],
        }));

        var settingsView = new AwSettingsView
        {
            Settings = session.Settings,
            ProviderStore = providerStore,
            SecretStore = secretStore,
            InitialSection = "providers",
        };

        using var handle = session.MountNode(settingsView, new Size(1240, 780));
        session.PumpFrames(3);

        var workbench = FindBySlot(handle.Root.RootElement, "settings-providers-page");
        var leftPane = FindBySlot(handle.Root.RootElement, "providers-left-pane");
        var rightPane = FindBySlot(handle.Root.RootElement, "providers-right-pane");
        var cowork = FindBySlot(handle.Root.RootElement, "providers-cowork-strip");
        var detail = FindBySlot(handle.Root.RootElement, "provider-detail");

        Assert.NotNull(workbench);
        Assert.NotNull(leftPane);
        Assert.NotNull(rightPane);
        Assert.NotNull(cowork);
        Assert.NotNull(detail);

        var wbRect = workbench!.GetBoundingRect();
        var leftRect = leftPane!.GetBoundingRect();
        var rightRect = rightPane!.GetBoundingRect();
        var coworkRect = cowork!.GetBoundingRect();

        // Breaks out of the 920px centered container and fills the full right side of Settings (1240 - 196 = 1044).
        Assert.True(wbRect.Width >= 1000.0, $"Expected full-bleed width >= 1000, got {wbRect.Width}");
        Assert.True(wbRect.Height >= 740.0, $"Expected full-bleed height >= 740, got {wbRect.Height}");

        // Left pane is ~268px wide, right pane occupies the rest side-by-side without overlap.
        Assert.InRange(leftRect.Width, 260.0, 276.0);
        Assert.True(rightRect.Width >= 700.0, $"Expected right pane width >= 700, got {rightRect.Width}");
        Assert.True(leftRect.X + leftRect.Width <= rightRect.X + 1.0, "Left and right panes must not overlap");

        // CoWork strip is anchored at the bottom of the left pane.
        Assert.True(coworkRect.Y > leftRect.Y + leftRect.Height - 120.0, "CoWork strip should sit at bottom of left pane");
    }

    private static Element? FindBySlot(Element? root, string slot)
    {
        if (root is null)
        {
            return null;
        }

        if (string.Equals(root.GetAttribute("data-slot"), slot, StringComparison.Ordinal))
        {
            return root;
        }

        foreach (var child in root.Children)
        {
            var found = FindBySlot(child, slot);
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private static string CollectText(Element root)
    {
        var sb = new StringBuilder();
        Collect(root, sb);
        return sb.ToString();

        static void Collect(Element node, StringBuilder acc)
        {
            if (!string.IsNullOrWhiteSpace(node.TextContent))
            {
                acc.Append(node.TextContent).Append(' ');
            }

            foreach (var child in node.Children)
            {
                Collect(child, acc);
            }
        }
    }

    private sealed class FakeProviderService(IProviderStore store, ISecretStore secrets) : IModelProviderService
    {
        public Dictionary<string, ProviderTestResult> NextResults { get; } = new(StringComparer.Ordinal);

        public event EventHandler? Changed
        {
            add => store.Changed += value;
            remove => store.Changed -= value;
        }

        public IReadOnlyList<ModelProviderRecord> ListProviders() => store.Current.Providers;

        public IReadOnlyList<ModelProviderRecord> ListCompatibleProviders(AgentDefinition definition, bool requireRemoteTunnel = false) =>
            store.Current.Providers;

        public ModelProviderRecord? Find(string providerId) =>
            store.Current.Providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));

        public IReadOnlyList<PinnedLaunchPreset> ListPinnedPresets() => store.Current.PinnedPresets;

        public async Task<ModelProviderRecord> SaveAsync(ModelProviderRecord record, string? newApiKey = null, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(newApiKey))
            {
                await secrets.SetAsync(ModelProviderService.SecretServiceName, record.Id, newApiKey, cancellationToken).ConfigureAwait(false);
            }

            store.Update(doc =>
            {
                var idx = doc.Providers.FindIndex(p => string.Equals(p.Id, record.Id, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    doc.Providers[idx] = record;
                }
                else
                {
                    doc.Providers.Add(record);
                }
            });
            return record;
        }

        public async Task RemoveAsync(string providerId, CancellationToken cancellationToken = default)
        {
            await secrets.DeleteAsync(ModelProviderService.SecretServiceName, providerId, cancellationToken).ConfigureAwait(false);
            store.Update(doc => doc.Providers.RemoveAll(p => string.Equals(p.Id, providerId, StringComparison.Ordinal)));
        }

        public void SetEnabled(string providerId, bool enabled) =>
            store.Update(doc =>
            {
                var target = doc.Providers.FirstOrDefault(p => string.Equals(p.Id, providerId, StringComparison.Ordinal));
                target?.Enabled = enabled;
            });

        public async Task<bool> HasSecretAsync(string providerId, CancellationToken cancellationToken = default) =>
            !string.IsNullOrWhiteSpace(await ReadSecretAsync(providerId, cancellationToken).ConfigureAwait(false));

        public Task<string?> ReadSecretAsync(string providerId, CancellationToken cancellationToken = default) =>
            secrets.GetAsync(ModelProviderService.SecretServiceName, providerId, cancellationToken);

        public Task<ProviderTestResult> TestConnectionAsync(ModelProviderRecord record, string? overrideApiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(NextResults.TryGetValue(record.Id, out var res) ? res : new ProviderTestResult(true, 42));

        public Task<IReadOnlyList<ManagedModelSpec>> FetchRemoteModelsAsync(ModelProviderRecord record, string? overrideApiKey = null, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ManagedModelSpec>>([]);

        public PinnedLaunchPreset PinPreset(PinnedLaunchPreset preset) => preset;

        public void UnpinPreset(string presetId) { }
    }
}
