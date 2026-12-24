using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
using Octopus.Remote.Host;
using Octopus.Remote.Protocol;
using Octopus.Runtime.Remote;

namespace Octopus.Host;

/// <summary>
/// Manages the on-demand lightweight desktop environment (TigerVNC <c>Xvnc</c> + XFCE4 + visible Chromium with CDP
/// on <c>127.0.0.1:9222</c>) inside an Octopus Cloud sandbox. Lazily starts processes on first client attach,
/// bridges RFB/ODP sockets over the encrypted remote channel (metered through normal relay/cloud traffic), and
/// reclaims idle desktop memory.
/// </summary>
internal sealed class CloudDesktopManager : ICloudDesktopHostService
{
    public const int VncPort = 5901;
    public const int CdpPort = 9222;
    private const string DisplayName = ":1";
    private const string XvncBinary = "/usr/bin/Xvnc";
    private const string XstartupScript = "/usr/local/bin/octopus-desktop-xstartup";
    private const string ChromeWrapper = "/usr/local/bin/octopus-chrome";
    private static readonly TimeSpan IdleReclaimTimeout = TimeSpan.FromMinutes(15);
    private static readonly HttpClient CdpProbeHttp = new() { Timeout = TimeSpan.FromSeconds(1) };

    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly ConcurrentDictionary<string, IDesktopStreamAttachment> _attachments = new(StringComparer.Ordinal);
    private readonly Timer _idleTimer;

    private Process? _xvncProcess;
    private Process? _sessionProcess;
    private Process? _chromeProcess;
    private int _width = 1280;
    private int _height = 800;
    private DateTimeOffset _lastAttachmentActivityUtc = DateTimeOffset.UtcNow;
    private long _keepAliveUntilTicks;
    private int _disposed;

    public CloudDesktopManager()
    {
        _idleTimer = new Timer(_ => _ = ReclaimIfIdleAsync(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public bool IsSupported => OperatingSystem.IsLinux() && File.Exists(XvncBinary);

    public Task<DesktopStatusMessage> GetStatusAsync(CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return Task.FromResult(new DesktopStatusMessage { Supported = false, Entitled = false, Reason = "desktop_unsupported" });
        }

        return Task.FromResult(BuildStatus(entitled: true, reason: null));
    }

    public async Task<DesktopStatusMessage> EnsureAsync(DesktopEnsureMessage request, CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            return new DesktopStatusMessage { Supported = false, Entitled = false, Reason = "desktop_unsupported" };
        }

        await EnsureProcessesRunningAsync(request.Width, request.Height, request.LaunchChrome, request.InitialUrl, cancellationToken).ConfigureAwait(false);
        return BuildStatus(entitled: true, reason: null);
    }

    public async Task<IDesktopStreamAttachment> AttachAsync(
        DesktopAttachMessage request,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput,
        Action onClosed,
        CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "desktop_unsupported");
        }

        await EnsureProcessesRunningAsync(request.Width, request.Height, request.LaunchChrome, request.InitialUrl, cancellationToken).ConfigureAwait(false);

        var sessionId = "desk_" + Guid.NewGuid().ToString("N")[..12];
        var chromeRunning = await IsPortOpenAsync(CdpPort, cancellationToken).ConfigureAwait(false);

        // Prefer RDP-inspired ODP v2 (X11 XDamage + 64x64 Tile Cache + FrameAck + UTF-8/PNG Clipboard) when requested.
        if (OperatingSystem.IsLinux()
            && string.Equals(request.PreferredProtocol, "odp2", StringComparison.OrdinalIgnoreCase))
        {
            var odpAttachment = X11OdpCaptureAttachment.TryCreate(
                sessionId,
                DisplayName,
                chromeRunning,
                onOutput,
                () =>
                {
                    _attachments.TryRemove(sessionId, out _);
                    _lastAttachmentActivityUtc = DateTimeOffset.UtcNow;
                    onClosed();
                },
                () => _lastAttachmentActivityUtc = DateTimeOffset.UtcNow);
            if (odpAttachment is not null)
            {
                _attachments[sessionId] = odpAttachment;
                _lastAttachmentActivityUtc = DateTimeOffset.UtcNow;
                odpAttachment.Start();
                return odpAttachment;
            }
        }

        var tcp = new TcpClient
        {
            NoDelay = true,
            ReceiveBufferSize = 512 * 1024,
            SendBufferSize = 512 * 1024,
        };
        try
        {
            await tcp.ConnectAsync("127.0.0.1", VncPort, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            tcp.Dispose();
            throw new RemoteException(RemoteProtocol.InternalError, $"Could not connect to local VNC server: {ex.Message}");
        }

        var attachment = new TcpDesktopAttachment(
            sessionId,
            _width,
            _height,
            chromeRunning,
            tcp,
            onOutput,
            () =>
            {
                _attachments.TryRemove(sessionId, out _);
                _lastAttachmentActivityUtc = DateTimeOffset.UtcNow;
                onClosed();
            },
            () => _lastAttachmentActivityUtc = DateTimeOffset.UtcNow);

        _attachments[sessionId] = attachment;
        _lastAttachmentActivityUtc = DateTimeOffset.UtcNow;
        attachment.StartPump();
        return attachment;
    }

    public async Task<DesktopStatusMessage> OpenUrlAsync(DesktopOpenUrlMessage request, CancellationToken cancellationToken = default)
    {
        if (!IsSupported)
        {
            throw new RemoteException(RemoteProtocol.MethodNotFound, "desktop_unsupported");
        }

        var url = SanitizeBrowserUrl(request.Url);
        await EnsureProcessesRunningAsync(_width, _height, launchChrome: true, initialUrl: url, cancellationToken).ConfigureAwait(false);
        return BuildStatus(entitled: true, reason: null);
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var kv in _attachments)
            {
                if (_attachments.TryRemove(kv.Key, out var att))
                {
                    await att.DisposeAsync().ConfigureAwait(false);
                }
            }

            TerminateProcess(ref _chromeProcess);
            TerminateProcess(ref _sessionProcess);
            TerminateProcess(ref _xvncProcess);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        await _idleTimer.DisposeAsync().ConfigureAwait(false);
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
        _lifecycleGate.Dispose();
    }

    private async Task EnsureProcessesRunningAsync(
        int requestedWidth,
        int requestedHeight,
        bool launchChrome,
        string? initialUrl,
        CancellationToken cancellationToken)
    {
        var width = Math.Clamp(requestedWidth is > 0 ? requestedWidth : 1280, 640, 2560);
        var height = Math.Clamp(requestedHeight is > 0 ? requestedHeight : 800, 480, 1600);
        // Align to even pixel dimensions for Xvnc/RANDR stability.
        width -= width % 2;
        height -= height % 2;

        await _lifecycleGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var vncReady = IsProcessAlive(_xvncProcess) && await IsPortOpenAsync(VncPort, cancellationToken).ConfigureAwait(false);
            if (!vncReady)
            {
                TerminateProcess(ref _chromeProcess);
                TerminateProcess(ref _sessionProcess);
                TerminateProcess(ref _xvncProcess);

                // Clean stale X11 lock files left behind by an unclean container stop/OOM.
                TryDeleteFile("/tmp/.X1-lock");
                TryDeleteFile("/tmp/.X11-unix/X1");

                _width = width;
                _height = height;
                var geometry = string.Create(CultureInfo.InvariantCulture, $"{width}x{height}");
                var xvncPsi = new ProcessStartInfo
                {
                    FileName = XvncBinary,
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                xvncPsi.ArgumentList.Add(DisplayName);
                xvncPsi.ArgumentList.Add("-localhost");
                xvncPsi.ArgumentList.Add("yes");
                xvncPsi.ArgumentList.Add("-rfbport");
                xvncPsi.ArgumentList.Add(VncPort.ToString(CultureInfo.InvariantCulture));
                xvncPsi.ArgumentList.Add("-SecurityTypes");
                xvncPsi.ArgumentList.Add("None");
                xvncPsi.ArgumentList.Add("-AlwaysShared");
                xvncPsi.ArgumentList.Add("-AcceptSetDesktopSize=1");
                xvncPsi.ArgumentList.Add("-FrameRate=60");
                xvncPsi.ArgumentList.Add("-CompareFB=2");
                xvncPsi.ArgumentList.Add("-geometry");
                xvncPsi.ArgumentList.Add(geometry);
                xvncPsi.ArgumentList.Add("-depth");
                xvncPsi.ArgumentList.Add("24");
                xvncPsi.ArgumentList.Add("-dpi");
                xvncPsi.ArgumentList.Add("96");

                _xvncProcess = Process.Start(xvncPsi);
                DrainQuietly(_xvncProcess);

                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
                while (!await IsPortOpenAsync(VncPort, cancellationToken).ConfigureAwait(false))
                {
                    if (DateTimeOffset.UtcNow >= deadline || !IsProcessAlive(_xvncProcess))
                    {
                        throw new RemoteException(RemoteProtocol.InternalError, "Xvnc failed to start on display :1.");
                    }

                    await Task.Delay(100, cancellationToken).ConfigureAwait(false);
                }

                StartDesktopSession();
            }

            if (launchChrome && File.Exists(ChromeWrapper))
            {
                var safeUrl = SanitizeBrowserUrl(initialUrl);
                var cdpAlive = await IsPortOpenAsync(CdpPort, cancellationToken).ConfigureAwait(false);
                if (!IsProcessAlive(_chromeProcess) && !cdpAlive)
                {
                    StartChromeProcess(safeUrl);
                }
                else if (!string.IsNullOrWhiteSpace(safeUrl))
                {
                    // Reuse the running Chromium profile instance to open a new tab in the visible window.
                    StartChromeProcess(safeUrl, trackAsMain: false);
                }
            }

            _lastAttachmentActivityUtc = DateTimeOffset.UtcNow;
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private void StartDesktopSession()
    {
        var fileName = File.Exists(XstartupScript) ? XstartupScript : "/usr/bin/startxfce4";
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["DISPLAY"] = DisplayName;
        psi.Environment["XDG_SESSION_TYPE"] = "x11";
        psi.Environment["XDG_CURRENT_DESKTOP"] = "XFCE";
        _sessionProcess = Process.Start(psi);
        DrainQuietly(_sessionProcess);
    }

    private void StartChromeProcess(string? url, bool trackAsMain = true)
    {
        var psi = new ProcessStartInfo
        {
            FileName = ChromeWrapper,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        psi.Environment["DISPLAY"] = DisplayName;
        if (!string.IsNullOrWhiteSpace(url))
        {
            psi.ArgumentList.Add(url);
        }

        var proc = Process.Start(psi);
        DrainQuietly(proc);
        if (trackAsMain)
        {
            _chromeProcess = proc;
        }
    }

    public void KeepAlive(TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        var until = (DateTimeOffset.UtcNow + duration).UtcTicks;
        long current;
        // Monotonic max: a later short request must not cut an earlier long keep-alive.
        while (until > (current = Interlocked.Read(ref _keepAliveUntilTicks)))
        {
            if (Interlocked.CompareExchange(ref _keepAliveUntilTicks, until, current) == current) break;
        }
    }

    public async Task<string?> WaitForBrowserAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            if (await IsPortOpenAsync(CdpPort, cancellationToken).ConfigureAwait(false))
            {
                return $"http://127.0.0.1:{CdpPort.ToString(CultureInfo.InvariantCulture)}";
            }

            if (DateTimeOffset.UtcNow >= deadline) return null;
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task ReclaimIfIdleAsync()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        if (!IsProcessAlive(_xvncProcess)) return;
        if (!_attachments.IsEmpty) return;
        if (DateTimeOffset.UtcNow - _lastAttachmentActivityUtc < IdleReclaimTimeout) return;
        if (DateTimeOffset.UtcNow.UtcTicks < Interlocked.Read(ref _keepAliveUntilTicks)) return;

        // Avoid killing Chromium while an agent is actively driving CDP.
        if (await HasActiveCdpClientAsync().ConfigureAwait(false)) return;

        Console.WriteLine("[octopus-host] reclaiming idle cloud desktop processes to free memory");
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<bool> HasActiveCdpClientAsync()
    {
        if (!await IsPortOpenAsync(CdpPort, CancellationToken.None).ConfigureAwait(false)) return false;
        try
        {
            var json = await CdpProbeHttp.GetStringAsync($"http://127.0.0.1:{CdpPort}/json/list").ConfigureAwait(false);
            return json.Contains("\"attached\":true", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException)
        {
            return false;
        }
    }

    private DesktopStatusMessage BuildStatus(bool entitled, string? reason) => new()
    {
        Supported = IsSupported,
        Entitled = entitled,
        Running = IsProcessAlive(_xvncProcess),
        ChromeRunning = IsProcessAlive(_chromeProcess),
        Width = _width,
        Height = _height,
        Reason = reason,
    };

    private static string? SanitizeBrowserUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (string.Equals(trimmed, "about:blank", StringComparison.OrdinalIgnoreCase))
        {
            return "about:blank";
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            return uri.AbsoluteUri;
        }

        return null;
    }

    private static bool IsProcessAlive(Process? proc)
    {
        if (proc is null) return false;
        try { return !proc.HasExited; }
        catch (InvalidOperationException) { return false; }
    }

    private static void TerminateProcess(ref Process? proc)
    {
        var current = Interlocked.Exchange(ref proc, null);
        if (current is null) return;
        try
        {
            if (!current.HasExited)
            {
                current.Kill(entireProcessTree: true);
                current.WaitForExit(3000);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
        }
        finally
        {
            current.Dispose();
        }
    }

    private static void DrainQuietly(Process? proc)
    {
        if (proc is null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.WhenAll(
                    proc.StandardOutput.ReadToEndAsync(),
                    proc.StandardError.ReadToEndAsync()).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
            }
        });
    }

    private static async Task<bool> IsPortOpenAsync(int port, CancellationToken cancellationToken)
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(150);
            await socket.ConnectAsync("127.0.0.1", port, timeoutCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException)
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private sealed class TcpDesktopAttachment(
        string sessionId,
        int width,
        int height,
        bool chromeRunning,
        TcpClient tcp,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> onOutput,
        Action onClosed,
        Action onActivity) : IDesktopStreamAttachment
    {
        private readonly NetworkStream _stream = tcp.GetStream();
        private readonly CancellationTokenSource _cts = new();
        private int _disposed;

        public string SessionId => sessionId;
        public int Width => width;
        public int Height => height;
        public bool ChromeRunning => chromeRunning;

        public void StartPump() => _ = Task.Run(PumpOutputAsync);

        public async ValueTask WriteInputAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            if (data.IsEmpty || Volatile.Read(ref _disposed) != 0) return;
            onActivity();
            await _stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        }

        private async Task PumpOutputAsync()
        {
            var buffer = ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var read = await _stream.ReadAsync(buffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                    if (read <= 0) break;
                    await onOutput(buffer.AsMemory(0, read), _cts.Token).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                await DisposeAsync().ConfigureAwait(false);
                onClosed();
            }
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;
            _cts.Cancel();
            try { tcp.Close(); } catch (SocketException) { }
            tcp.Dispose();
            _cts.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
