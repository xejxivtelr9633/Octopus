namespace Octopus.Platform;

/// <summary>
/// The OS keystore first, a second store (the data-folder file) when the keystore is missing or fails: so saving a
/// provider key never ends in "no keystore" just because the Credential Manager, Keychain or Secret Service is
/// unavailable or misbehaves. Reads look in the keystore, then in the fallback; a write that reaches the keystore
/// removes the stale copy in the fallback.
/// </summary>
public sealed class FallbackSecretStore(ISecretStore primary, ISecretStore fallback) : ISecretStore
{
    public bool IsAvailable => true;

    public async Task<string?> GetAsync(string service, string name, CancellationToken cancellationToken = default)
    {
        if (primary.IsAvailable)
        {
            try
            {
                if (await primary.GetAsync(service, name, cancellationToken).ConfigureAwait(false) is { } value) return value;
            }
            catch (Exception ex) when (IsStoreFailure(ex, cancellationToken)) { }
        }
        return await fallback.GetAsync(service, name, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetAsync(string service, string name, string value, CancellationToken cancellationToken = default)
    {
        if (primary.IsAvailable)
        {
            try
            {
                await primary.SetAsync(service, name, value, cancellationToken).ConfigureAwait(false);
                await TryAsync(() => fallback.DeleteAsync(service, name, cancellationToken), cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (Exception ex) when (IsStoreFailure(ex, cancellationToken)) { }
        }
        await fallback.SetAsync(service, name, value, cancellationToken).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string service, string name, CancellationToken cancellationToken = default)
    {
        var primaryFailed = false;
        if (primary.IsAvailable)
        {
            try { await primary.DeleteAsync(service, name, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (IsStoreFailure(ex, cancellationToken)) { primaryFailed = true; }
        }
        try { await fallback.DeleteAsync(service, name, cancellationToken).ConfigureAwait(false); }
        catch (Exception ex) when (IsStoreFailure(ex, cancellationToken) && !primaryFailed) { }
    }

    private static async Task TryAsync(Func<Task> action, CancellationToken cancellationToken)
    {
        try { await action().ConfigureAwait(false); }
        catch (Exception ex) when (IsStoreFailure(ex, cancellationToken)) { }
    }

    private static bool IsStoreFailure(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested && ex is not OperationCanceledException;
}
