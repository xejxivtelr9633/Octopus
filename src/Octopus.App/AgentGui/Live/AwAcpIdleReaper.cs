using Octopus.Storage;

namespace Octopus.App.AgentGui.Live;

/// <summary>
/// Centralized background reaper that periodically scans live <see cref="AwAcpSessionController"/> instances
/// and suspends inactive ACP child processes after the configured idle timeout without creating per-tab timers (#431).
/// Evaluates wall-clock <see cref="AwAcpSessionController.LastActivityAt"/> so OS sleep/wake intervals are accounted for accurately.
/// </summary>
public sealed class AwAcpIdleReaper : IDisposable
{
    public static readonly TimeSpan DefaultScanInterval = TimeSpan.FromMinutes(5);

    private readonly ISettingsStore _settings;
    private readonly Func<IEnumerable<AwAcpSessionController>> _sessionsProvider;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _scanInterval;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sweepGate = new(1, 1);
    private Task? _loopTask;
    private bool _disposed;

    public AwAcpIdleReaper(
        ISettingsStore settings,
        Func<IEnumerable<AwAcpSessionController>> sessionsProvider,
        TimeProvider? timeProvider = null,
        TimeSpan? scanInterval = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _sessionsProvider = sessionsProvider ?? throw new ArgumentNullException(nameof(sessionsProvider));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _scanInterval = scanInterval is { Ticks: > 0 } interval ? interval : DefaultScanInterval;

        _settings.Changed += OnSettingsChanged;
    }

    /// <summary>Starts the single shared background periodic sweep loop.</summary>
    public void Start()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_loopTask is not null)
        {
            return;
        }

        _loopTask = Task.Run(() => RunLoopAsync(_cts.Token), CancellationToken.None);
    }

    /// <summary>
    /// Runs one sweep across all live controllers and returns the count of sessions suspended in this pass.
    /// Safe to invoke concurrently or directly from tests with a fake <see cref="TimeProvider"/>.
    /// </summary>
    public async Task<int> SweepOnceAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return 0;
        }

        var timeout = _settings.Current.Terminal.EffectiveAgentIdleDisconnectTimeout();
        if (timeout is not { } threshold || threshold <= TimeSpan.Zero)
        {
            return 0;
        }

        if (!await _sweepGate.WaitAsync(0, cancellationToken).ConfigureAwait(false))
        {
            return 0;
        }

        try
        {
            var suspended = 0;
            var snapshot = _sessionsProvider().ToList();
            foreach (var controller in snapshot)
            {
                if (_disposed || cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    if (await controller.TrySuspendForIdleAsync(threshold, cancellationToken).ConfigureAwait(false))
                    {
                        suspended++;
                    }
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    System.Diagnostics.Debug.WriteLine($"[AwAcpIdleReaper] Failed to suspend {controller.ItemId}: {ex.Message}");
                }
            }

            return suspended;
        }
        finally
        {
            _sweepGate.Release();
        }
    }

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        // React immediately when the user shortens the timeout (e.g. 7 days -> 3 days).
        if (_settings.Current.Terminal.EffectiveAgentIdleDisconnectTimeout() is not null)
        {
            _ = Task.Run(() => SweepOnceAsync(_cts.Token), CancellationToken.None);
        }
    }

    private async Task RunLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_scanInterval, _timeProvider);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                await SweepOnceAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _settings.Changed -= OnSettingsChanged;
        try
        {
            _cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _cts.Dispose();
        _sweepGate.Dispose();
    }
}
