using Octopus.Remote.Host;
using Octopus.Remote.Protocol;

namespace Octopus.Runtime.Remote;

/// <summary>
/// Host-side cloud desktop lifecycle controller (XFCE4 + TigerVNC + visible Chromium) injected into
/// <see cref="Headless.HeadlessHostWorkspace"/> by <c>Octopus.Host</c>. Keeps <c>Octopus.Runtime</c> decoupled from
/// container-specific process management while letting remote clients attach over encrypted RFB binary streams.
/// </summary>
public interface ICloudDesktopHostService : IAsyncDisposable
{
    bool IsSupported { get; }

    Task<DesktopStatusMessage> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<DesktopStatusMessage> EnsureAsync(DesktopEnsureMessage request, CancellationToken cancellationToken = default);

    Task<IDesktopStreamAttachment> AttachAsync(
        DesktopAttachMessage request,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput,
        Action onClosed,
        CancellationToken cancellationToken = default);

    Task StopAsync(CancellationToken cancellationToken = default);

    Task<DesktopStatusMessage> OpenUrlAsync(DesktopOpenUrlMessage request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps the desktop and its browser alive for at least <paramref name="duration"/> even with no Remote Desktop pane
    /// attached, so a Bot that is mid-task (or waiting for the owner to log in) does not lose the browser to idle reclaim.
    /// Never shortens an earlier keep-alive.
    /// </summary>
    void KeepAlive(TimeSpan duration);

    /// <summary>
    /// Waits until the visible browser accepts Chrome DevTools Protocol connections and returns its HTTP endpoint,
    /// or null when it did not come up within <paramref name="timeout"/>. Used by agents (not by the remote protocol).
    /// </summary>
    Task<string?> WaitForBrowserAsync(TimeSpan timeout, CancellationToken cancellationToken = default);
}
