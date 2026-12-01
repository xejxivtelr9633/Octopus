using Octopus.Core.Agents;

namespace Octopus.App.Settings.Providers;

/// <summary>One prefilled provider draft sent from the deep-link import modal to the Settings provider editor.</summary>
public sealed record ProviderEditorDraftRequest(
    ModelProviderRecord Record,
    string? InitialApiKey,
    bool IsNew);

/// <summary>
/// Singleton hand-off channel between <see cref="ProviderDeepLinkImporter"/> and <see cref="ProvidersSettingsViewModel"/>
/// so clicking "Edit in Settings…" works whether the Settings overlay is freshly opened or already visible.
/// </summary>
public sealed class ProviderImportDraftBridge
{
    private readonly Lock _gate = new();
    private ProviderEditorDraftRequest? _pending;

    public event EventHandler<ProviderEditorDraftRequest>? DraftRequested;

    public void Publish(ProviderEditorDraftRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        EventHandler<ProviderEditorDraftRequest>? handlers;
        lock (_gate)
        {
            handlers = DraftRequested;
            if (handlers is null)
            {
                _pending = request;
            }
        }
        handlers?.Invoke(this, request);
    }

    public ProviderEditorDraftRequest? TakePending()
    {
        lock (_gate)
        {
            var pending = _pending;
            _pending = null;
            return pending;
        }
    }
}
