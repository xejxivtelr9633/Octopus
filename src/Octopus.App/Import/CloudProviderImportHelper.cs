using Octopus.Agents.Providers;
using Octopus.App.Remote;
using Octopus.Core.Agents;
using Octopus.Remote.Client;
using Octopus.Remote.Protocol;
using Octopus.Remote.Relay;

namespace Octopus.App.Import;

/// <summary>Result of pushing OPIP v1 provider entries to an Octopus Cloud or remote host.</summary>
public sealed record CloudProviderImportResult(
    string MachineId,
    string MachineName,
    int UpsertedCount,
    int DiscoveredModelCount);

/// <summary>
/// Shared desktop helper that builds <see cref="HostProviderUpsertMessage"/> payloads from OPIP v1
/// <see cref="ProviderImportItem"/> entries, ensures the signed-in user's Octopus Cloud machine is awake and
/// connected over the E2E encrypted tunnel, and applies the provider upsert on the remote host.
/// </summary>
public static class CloudProviderImportHelper
{
    public static List<HostProviderUpsertMessage> BuildUpsertMessages(
        IReadOnlyList<ProviderImportItem> items,
        string? source,
        IReadOnlyList<HostProviderSummaryMessage>? existingRemoteProviders,
        IReadOnlyDictionary<string, IReadOnlyList<ManagedModelSpec>>? modelsByItemKey,
        bool pinToLauncher)
    {
        ArgumentNullException.ThrowIfNull(items);

        var eligibleExisting = (existingRemoteProviders ?? [])
            .Where(static p =>
                !CoWorkProviderIds.IsCoWorkProvider(p.Id)
                && !TeamProviderIds.IsTeamProvider(p.Id)
                && !string.Equals(p.Source, TeamProviderIds.SourceTag, StringComparison.OrdinalIgnoreCase))
            .ToList();

        var upserts = new List<HostProviderUpsertMessage>(items.Count);
        foreach (var item in items)
        {
            var protocolName = ProviderProtocolNames.ToConfigName(item.Protocol);
            var matched = MatchExistingRemoteProvider(item, protocolName, eligibleExisting);

            var mergedModels = CloneModels(item.Models);
            var itemKey = KeyOf(item);
            if (modelsByItemKey is not null
                && modelsByItemKey.TryGetValue(itemKey, out var discovered)
                && discovered.Count > 0)
            {
                var seen = new HashSet<string>(mergedModels.Select(static m => m.Id), StringComparer.OrdinalIgnoreCase);
                foreach (var spec in discovered)
                {
                    if (mergedModels.Count >= ProviderImportLink.MaxModelsPerProvider)
                    {
                        break;
                    }

                    if (!string.IsNullOrWhiteSpace(spec.Id) && seen.Add(spec.Id))
                    {
                        mergedModels.Add(new ManagedModelSpec
                        {
                            Id = spec.Id,
                            DisplayName = spec.DisplayName,
                            Enabled = spec.Enabled,
                            Tier = spec.Tier,
                            SupportedEfforts = spec.SupportedEfforts is { Count: > 0 } ? [.. spec.SupportedEfforts] : null,
                            ContextWindow = spec.ContextWindow,
                        });
                    }
                }
            }

            ModelEffortInference.FillMissingEfforts(mergedModels, item.Protocol);
            if (item.Protocol == ProviderProtocol.Anthropic)
            {
                ProviderImportPlanner.InferAnthropicTiers(mergedModels);
            }

            var pinAgents = pinToLauncher ? ResolvePinAgents(item) : null;
            var baseUrl = item.Protocol == ProviderProtocol.GeminiOfficialKey
                ? ""
                : (item.BaseUrl ?? "").Trim().TrimEnd('/');

            upserts.Add(new HostProviderUpsertMessage
            {
                Id = matched?.Id,
                ExternalId = string.IsNullOrWhiteSpace(item.ExternalId) ? null : item.ExternalId.Trim(),
                Source = string.IsNullOrWhiteSpace(source) ? "deep-link" : source.Trim(),
                Name = string.IsNullOrWhiteSpace(item.Name)
                    ? (item.TargetHost ?? item.Protocol.ToString())
                    : item.Name.Trim(),
                Protocol = protocolName,
                BaseUrl = baseUrl,
                Enabled = true,
                AllowRemoteTunnel = item.AllowRemoteTunnel,
                ApiKey = string.IsNullOrWhiteSpace(item.ApiKey) ? null : item.ApiKey.Trim(),
                AuthEnvPreference = item.Protocol == ProviderProtocol.Anthropic
                    ? (item.AuthEnvPreference ?? "ANTHROPIC_AUTH_TOKEN")
                    : null,
                IsolateConfigDir = item.IsolateConfigDir,
                EnableAutoModeServer = item.Protocol == ProviderProtocol.Anthropic && item.EnableAutoModeServer,
                ReplaceModels = mergedModels.Count > 0,
                ModelIds = [.. mergedModels.Where(static m => m.Enabled).Select(static m => m.Id)],
                Models = mergedModels.Count > 0
                    ?
                    [
                        .. mergedModels.Select(static m => new HostProviderModelMessage
                        {
                            Id = m.Id,
                            DisplayName = m.DisplayName,
                            Enabled = m.Enabled,
                            Tier = m.Tier == ModelSlotTier.None ? null : m.Tier.ToString(),
                            SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                            ContextWindow = m.ContextWindow,
                        }),
                    ]
                    : null,
                PinAgents = pinAgents,
            });
        }

        return upserts;
    }

    public static async Task<int> PushItemsToRemoteClientAsync(
        RemoteHostClient client,
        IReadOnlyList<ProviderImportItem> items,
        string? source,
        IReadOnlyDictionary<string, IReadOnlyList<ManagedModelSpec>>? modelsByItemKey,
        bool pinToLauncher,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return 0;
        }

        IReadOnlyList<HostProviderSummaryMessage>? existingProviders = null;
        try
        {
            var snapshot = await client.GetHostSettingsAsync(cancellationToken).ConfigureAwait(false);
            existingProviders = snapshot.Providers;
        }
        catch (Exception ex) when (ex is IOException or RemoteException or InvalidOperationException)
        {
            // Fall back to server-side ExternalId/Name matching if snapshot read fails.
        }

        var upserts = BuildUpsertMessages(items, source, existingProviders, modelsByItemKey, pinToLauncher);
        if (upserts.Count == 0)
        {
            return 0;
        }

        _ = await client.UpdateHostSettingsAsync(
            new UpdateHostSettingsMessage { UpsertProviders = upserts },
            cancellationToken).ConfigureAwait(false);
        return upserts.Count;
    }

    public static async Task<(RemoteHostClient Client, CloudMachineInfo Machine)> EnsureCloudConnectedAsync(
        RelayAccess relay,
        RemoteClientRuntime clientRuntime,
        string? requestedMachineId,
        Action<string>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(relay);
        ArgumentNullException.ThrowIfNull(clientRuntime);

        await relay.LoadAsync().ConfigureAwait(false);
        var endpoint = await relay.GetAsync().ConfigureAwait(false)
            ?? throw new InvalidOperationException("Please sign in to your Octopus account first.");

        var list = await RelayCloudClient.ListMachinesAsync(endpoint, cancellationToken).ConfigureAwait(false);
        if (list is null || !list.Enabled)
        {
            throw new InvalidOperationException("Octopus Cloud is not enabled on the signed-in server.");
        }

        var machine = (!string.IsNullOrWhiteSpace(requestedMachineId)
            ? list.Machines.FirstOrDefault(m => string.Equals(m.Id, requestedMachineId.Trim(), StringComparison.OrdinalIgnoreCase))
              ?? list.Machines.FirstOrDefault()
            : list.Machines.FirstOrDefault())
            ?? throw new InvalidOperationException("No Octopus Cloud machine found for the signed-in account. Create one in Settings -> Account & Cloud first.");

        if (!string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(machine.State, "hibernated", StringComparison.OrdinalIgnoreCase)
                || string.Equals(machine.State, "stopped", StringComparison.OrdinalIgnoreCase)
                || string.Equals(machine.State, "paused", StringComparison.OrdinalIgnoreCase))
            {
                onProgress?.Invoke("waking");
                machine = await RelayCloudClient.StartMachineAsync(endpoint, machine.Id, cancellationToken).ConfigureAwait(false);
            }

            if (!string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrWhiteSpace(machine.DeviceId))
            {
                onProgress?.Invoke("starting");
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1500));
                for (var attempt = 0; attempt < 60 && await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false); attempt++)
                {
                    machine = await RelayCloudClient.GetMachineAsync(endpoint, machine.Id, cancellationToken).ConfigureAwait(false);
                    if (string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase)
                        && !string.IsNullOrWhiteSpace(machine.DeviceId))
                    {
                        break;
                    }

                    if (string.Equals(machine.State, "error", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(machine.State, "failed", StringComparison.OrdinalIgnoreCase))
                    {
                        throw new InvalidOperationException($"Octopus Cloud machine '{machine.Name}' failed to start.");
                    }
                }
            }
        }

        if (!string.Equals(machine.State, "running", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(machine.DeviceId))
        {
            throw new InvalidOperationException($"Octopus Cloud machine '{machine.Name}' did not become ready in time.");
        }

        var client = clientRuntime.ClientOf(machine.DeviceId);
        if (client is null)
        {
            onProgress?.Invoke("connecting");
            await clientRuntime.ConnectCloudAsync(machine.DeviceId, cancellationToken).ConfigureAwait(false);
            client = clientRuntime.ClientOf(machine.DeviceId);
        }

        if (client is null)
        {
            throw new InvalidOperationException($"Could not establish an encrypted connection to Octopus Cloud machine '{machine.Name}'.");
        }

        return (client, machine);
    }

    public static string KeyOf(ProviderImportItem item) =>
        $"{item.Protocol}:{item.BaseUrl}:{item.Name}";

    private static HostProviderSummaryMessage? MatchExistingRemoteProvider(
        ProviderImportItem item,
        string protocolName,
        List<HostProviderSummaryMessage> existing)
    {
        if (!string.IsNullOrWhiteSpace(item.ExternalId))
        {
            var ext = item.ExternalId.Trim();
            var byExt = existing.FirstOrDefault(p =>
                string.Equals(p.Protocol, protocolName, StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.ExternalId, ext, StringComparison.Ordinal));
            if (byExt is not null)
            {
                return byExt;
            }
        }

        return null;
    }

    private static List<string> ResolvePinAgents(ProviderImportItem item)
    {
        if (item.PinAgents.Count > 0)
        {
            return [.. item.PinAgents.Where(static a => !string.IsNullOrWhiteSpace(a)).Select(static a => a.Trim())];
        }

        return item.Protocol switch
        {
            ProviderProtocol.Anthropic => ["claude"],
            ProviderProtocol.Gemini or ProviderProtocol.GeminiOfficialKey => ["gemini"],
            _ => ["codex"],
        };
    }

    private static List<ManagedModelSpec> CloneModels(List<ManagedModelSpec> models) =>
        [
            .. models.Select(static m => new ManagedModelSpec
            {
                Id = m.Id,
                DisplayName = m.DisplayName,
                Enabled = m.Enabled,
                Tier = m.Tier,
                SupportedEfforts = m.SupportedEfforts is { Count: > 0 } ? [.. m.SupportedEfforts] : null,
                ContextWindow = m.ContextWindow,
            }),
        ];
}
