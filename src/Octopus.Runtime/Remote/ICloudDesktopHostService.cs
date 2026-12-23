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
}
