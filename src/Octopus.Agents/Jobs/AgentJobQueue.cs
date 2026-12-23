using System.Text.RegularExpressions;
using Octopus.Platform;

namespace Octopus.Agents.Jobs;

/// <summary>
/// Production <see cref="IAgentJobQueue"/>. Lanes run in parallel, jobs within a lane one after another in the order
/// they were added. State lives under one lock; the work itself runs on the thread pool.
/// </summary>
public sealed partial class AgentJobQueue : IAgentJobQueue, IDisposable
{
    internal const int MaxParallelJobs = 3;
    internal const int MaxLogLines = 1000;
    private static readonly TimeSpan OutputNotifyInterval = TimeSpan.FromMilliseconds(150);

    private readonly IAgentInstaller _installer;
    private readonly IAgentScanner _scanner;
    private readonly TimeProvider _clock;
    private readonly IAgentJobTerminal? _terminal;
    private readonly AgentJobHistory? _history;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Lock _gate = new();
    private readonly List<Entry> _entries = [];
    private int _nextId;
    private bool _disposed;

    public AgentJobQueue(
        IAgentInstaller installer, IAgentScanner scanner, TimeProvider clock, IAgentJobTerminal? terminal = null, AgentJobHistory? history = null)
    {
        _installer = installer;
        _scanner = scanner;
        _clock = clock;
        _terminal = terminal;
        _history = history;
    }

    public event EventHandler? Changed;

    public IReadOnlyList<AgentJobState> Jobs
    {
        get { lock (_gate) return [.. _entries.Select(e => e.State)]; }
    }

    public AgentJobState? Find(string agentId)
    {
        lock (_gate) return FindEntry(agentId)?.State;
    }

    public IReadOnlyList<string> Log(int jobId)
    {
        lock (_gate) return _entries.Find(e => e.State.Id == jobId) is { } entry ? [.. entry.Log] : [];
    }

    public IReadOnlyList<AgentJobRecord> History(string agentId) => _history?.Of(agentId) ?? [];

    public int Enqueue(AgentJobRequest request)
    {
        Entry entry;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (FindEntry(request.Definition.Id) is { } previous)
            {
                if (previous.State.IsActive) return previous.State.Id;
                // The new decision replaces a failed job or one that waits for rights.
                _entries.Remove(previous);
                previous.Settled.TrySetResult(previous.State);
            }

            var waitsForUser = request.Plan.Elevation == InstallElevation.Required && !request.Elevated;
            entry = new Entry(new AgentJobState
            {
                Id = ++_nextId,
                Request = request,
                Status = waitsForUser ? AgentJobStatus.NeedsAdmin : AgentJobStatus.Queued,
                Lane = LaneOf(request),
                QueuedAt = _clock.GetUtcNow(),
            });
            _entries.Add(entry);
            if (waitsForUser) entry.Settled.TrySetResult(entry.State);
        }
        Notify();
        StartReady();
        return entry.State.Id;
    }

    public void Cancel(int jobId)
    {
        CancellationTokenSource? running = null;
        lock (_gate)
        {
            if (_entries.Find(e => e.State.Id == jobId) is not { } entry) return;
            switch (entry.State.Status)
            {
                case AgentJobStatus.Running:
                    // The job ends itself: the package manager may need a moment to stop.
                    running = entry.Cancellation;
                    break;
                case AgentJobStatus.Queued or AgentJobStatus.NeedsAdmin:
                    entry.State = entry.State with { Status = AgentJobStatus.Cancelled, FinishedAt = _clock.GetUtcNow() };
                    entry.Settled.TrySetResult(entry.State);
                    break;
                default:
                    return;
            }
        }
        try { running?.Cancel(); }
        catch (ObjectDisposedException) { /* it ended meanwhile */ }
        Notify();
        StartReady();
    }

    public void Dismiss(int jobId)
    {
        lock (_gate)
        {
            if (_entries.Find(e => e.State.Id == jobId) is not { State.IsActive: false } entry) return;
            _entries.Remove(entry);
            entry.Settled.TrySetResult(entry.State);
        }
        Notify();
    }

    public async Task<AgentJobState?> WaitAsync(int jobId, CancellationToken cancellationToken = default)
    {
        Task<AgentJobState> settled;
        lock (_gate)
        {
            if (_entries.Find(e => e.State.Id == jobId) is not { } entry) return null;
            settled = entry.Settled.Task;
        }
        return await settled.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    internal static string LaneOf(AgentJobRequest request)
    {
        // Only one terminal can ask for the user's attention, and what a script touches is unknown.
        if (request.Elevated || request.Plan.IsScript) return "interactive";
        return request.Plan.Tool + ":" + request.Plan.ToolPath;
    }

    private Entry? FindEntry(string agentId) =>
        _entries.Find(e => string.Equals(e.State.AgentId, agentId, StringComparison.OrdinalIgnoreCase));

    private void StartReady()
    {
        List<Entry> ready = [];
        lock (_gate)
        {
            if (_disposed) return;
            var busy = _entries.Where(e => e.State.Status == AgentJobStatus.Running).Select(e => e.State.Lane).ToHashSet(StringComparer.Ordinal);
            var free = MaxParallelJobs - _entries.Count(e => e.State.Status == AgentJobStatus.Running);
            foreach (var entry in _entries)
            {
                if (free == 0) break;
                if (entry.State.Status != AgentJobStatus.Queued || !busy.Add(entry.State.Lane)) continue;
                entry.Cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                entry.State = entry.State with { Status = AgentJobStatus.Running, Step = AgentJobStep.Checking, StartedAt = _clock.GetUtcNow() };
                ready.Add(entry);
                free--;
            }
        }
        if (ready.Count == 0) return;
        Notify();
        foreach (var entry in ready) _ = Task.Run(() => RunAsync(entry));
    }

    private async Task RunAsync(Entry entry)
    {
        var cancellation = entry.Cancellation;
        if (cancellation is null) return;
        Result result;
        try
        {
            result = await ExecuteAsync(entry, cancellation.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            result = new Result(AgentJobStatus.Cancelled);
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Nobody awaits the job: whatever went wrong has to end up in its state.
            System.Diagnostics.Trace.TraceWarning("Agent job failed for {0} ({1}).", entry.State.AgentId, e.GetType().Name);
            result = new Result(AgentJobStatus.Failed, AgentJobFailure.Unexpected, Detail: e.Message);
        }

        if (result.Status == AgentJobStatus.Cancelled && entry.CommandStarted) await RescanAfterCancelAsync(entry).ConfigureAwait(false);

        AgentJobState final;
        lock (_gate)
        {
            entry.State = final = entry.State with
            {
                Status = result.Status,
                Failure = result.Failure,
                Detail = result.Detail,
                ExitCode = result.ExitCode,
                ResultVersion = result.Version,
                FinishedAt = _clock.GetUtcNow(),
            };
            entry.Cancellation = null;
        }
        cancellation.Dispose();
        if (final.Status is AgentJobStatus.Succeeded or AgentJobStatus.Failed) _history?.Add(final);
        entry.Settled.TrySetResult(final);
        Notify();
        StartReady();
    }

    private async Task<Result> ExecuteAsync(Entry entry, CancellationToken cancellationToken)
    {
        var request = entry.State.Request;
        var plan = request.Prepare is { } prepare ? await prepare(cancellationToken).ConfigureAwait(false) : request.Plan;
        if (plan is null) return Failed(AgentJobFailure.Changed);
        cancellationToken.ThrowIfCancellationRequested();

        SetStep(entry, AgentJobStep.Running);
        entry.CommandStarted = true;
        if (!_installer.CanElevateInBackground && (request.Elevated || plan.IsScript))
        {
            var exitCode = _terminal is null
                ? null
                : await _terminal.RunAsync(entry.State, _installer.BuildTerminalCommand(plan, request.Elevated), cancellationToken).ConfigureAwait(false);
            if (exitCode is null) return new Result(AgentJobStatus.Cancelled);
            if (exitCode != 0) return Failed(AgentJobFailure.Command) with { ExitCode = exitCode };
        }
        else
        {
            Append(entry, new ProcessOutputLine("$ " + plan.CommandLine, IsTransient: false));
            var outcome = request.Elevated
                ? await _installer.InstallElevatedAsync(plan, cancellationToken).ConfigureAwait(false)
                : await _installer.InstallAsync(plan, line => Append(entry, line), cancellationToken).ConfigureAwait(false);
            if (!outcome.Succeeded)
            {
                if (outcome.NeedsAdmin && !request.Elevated) return new Result(AgentJobStatus.NeedsAdmin);
                if (outcome.TimedOut) return Failed(AgentJobFailure.TimedOut);
                return Failed(LooksLikeNetworkError(outcome.Output) ? AgentJobFailure.Network : AgentJobFailure.Command, PickErrorLine(outcome.Output));
            }
        }

        SetStep(entry, AgentJobStep.Verifying);
        return await VerifyAsync(request, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Result> VerifyAsync(AgentJobRequest request, CancellationToken cancellationToken)
    {
        var id = request.Definition.Id;
        var scan = await _scanner.ScanForUpgradeAsync(id, cancellationToken).ConfigureAwait(false);
        var copies = scan.Installations.Concat(scan.Duplicates).Where(i => string.Equals(i.AgentId, id, StringComparison.OrdinalIgnoreCase)).ToList();
        var same = request.Installation is { } before ? copies.Find(i => i.Path == before.Path) : null;
        var installed = request.Kind == AgentJobKind.Install
            ? request.Directory is { } directory ? copies.Find(i => IsBelow(i.Path, directory)) : copies.FirstOrDefault()
            : same;

        var failure = request.Kind switch
        {
            AgentJobKind.Remove => installed is null ? AgentJobFailure.None : AgentJobFailure.StillPresent,
            _ when installed is null => AgentJobFailure.NotFound,
            AgentJobKind.Update => AgentUpgradePlanner.GetVerificationFailure(request.Installation?.Version, installed.Version, request.TargetVersion) switch
            {
                AgentUpgradeVerification.Verified => AgentJobFailure.None,
                AgentUpgradeVerification.VersionUnavailable => AgentJobFailure.VersionUnavailable,
                AgentUpgradeVerification.NoIncrease => AgentJobFailure.NoIncrease,
                _ => AgentJobFailure.BelowTarget,
            },
            AgentJobKind.Switch => SameVersion(installed.Version, request.TargetVersion) ? AgentJobFailure.None : AgentJobFailure.WrongVersion,
            _ => AgentJobFailure.None,
        };
        if (failure != AgentJobFailure.None) return Failed(failure) with { Version = installed?.Version };

        if (request.Completed is { } completed) await completed(installed, cancellationToken).ConfigureAwait(false);
        return new Result(AgentJobStatus.Succeeded, Version: installed?.Version);
    }

    private static bool SameVersion(string? installed, string? target) =>
        AgentUpgradePlanner.TryParseSemver(installed, out var a) && AgentUpgradePlanner.TryParseSemver(target, out var b) && a == b;

    private static bool IsBelow(string path, string directory)
    {
        var folder = AgentUpgradePlanner.Normalize(directory) + "/";
        return AgentUpgradePlanner.Normalize(path).StartsWith(folder, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>A stopped package manager can leave the old version, the new one or nothing: show what is there.</summary>
    private async Task RescanAfterCancelAsync(Entry entry)
    {
        try
        {
            await _scanner.ScanForUpgradeAsync(entry.State.AgentId, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or IOException or UnauthorizedAccessException)
        {
            // The next scan corrects it.
        }
    }

    private void SetStep(Entry entry, AgentJobStep step)
    {
        lock (_gate) entry.State = entry.State with { Step = step };
        Notify();
    }

    private void Append(Entry entry, ProcessOutputLine line)
    {
        var text = AgentScanner.StripAnsi(line.Text).TrimEnd();
        if (text.Length == 0) return;
        lock (_gate)
        {
            // A grandchild that kept the pipe open may still write after the job has ended.
            if (entry.State.Status != AgentJobStatus.Running) return;
            if (entry.LastLineIsTransient && entry.Log.Count > 0) entry.Log.RemoveAt(entry.Log.Count - 1);
            if (entry.Log.Count == MaxLogLines) entry.Log.RemoveAt(0);
            entry.Log.Add(text);
            entry.LastLineIsTransient = line.IsTransient;
            entry.State = entry.State with { LastLine = text };
            var now = _clock.GetUtcNow();
            // Pages also refresh once a second for the elapsed time, so a skipped line shows up there.
            if (now - entry.NotifiedAt < OutputNotifyInterval) return;
            entry.NotifiedAt = now;
        }
        Notify();
    }

    private void Notify() => Changed?.Invoke(this, EventArgs.Empty);

    private static Result Failed(AgentJobFailure failure, string? detail = null) => new(AgentJobStatus.Failed, failure, detail);

    internal static bool LooksLikeNetworkError(string output) => NetworkError().IsMatch(output);

    /// <summary>
    /// The line that says what went wrong. The last line rarely does: npm ends with the path of its log file, and most
    /// tools print the cause first and advice after it.
    /// </summary>
    internal static string? PickErrorLine(string output)
    {
        var lines = AgentScanner.StripAnsi(output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => !Boilerplate().IsMatch(line)).ToArray();
        var line = Array.Find(lines, l => ErrorLine().IsMatch(l)) ?? lines.LastOrDefault();
        if (line is null) return null;
        line = NpmPrefix().Replace(line, "");
        return line.Length <= 300 ? line : line[..300] + "…";
    }

    [GeneratedRegex(@"ENOTFOUND|ETIMEDOUT|ECONNREFUSED|ECONNRESET|EAI_AGAIN|ENETUNREACH|Could not resolve host|Failed to connect to|" +
        @"Connection refused|Connection timed out|Temporary failure in name resolution|dns error|error sending request", RegexOptions.CultureInvariant)]
    private static partial Regex NetworkError();

    [GeneratedRegex(@"\A(?:npm (?:error|ERR!)(?: (?:code|errno|syscall|path|dest|command|signal|cwd)\b.*| *A complete log of this run.*)?|npm (?:notice|warn|WARN)\b.*" +
        @"|A complete log of this run.*|\d+ packages? .*)\z", RegexOptions.CultureInvariant)]
    private static partial Regex Boilerplate();

    [GeneratedRegex(@"\b(?:error|failed|failure|fatal|not found|cannot|unable|denied|unsupported|no matching)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ErrorLine();

    [GeneratedRegex(@"\Anpm (?:error|ERR!) +(?:\d{3} +)?")]
    private static partial Regex NpmPrefix();

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
        }
        _lifetime.Cancel();
        _lifetime.Dispose();
    }

    private sealed class Entry(AgentJobState state)
    {
        public AgentJobState State { get; set; } = state;
        public List<string> Log { get; } = [];
        public bool LastLineIsTransient { get; set; }
        public DateTimeOffset NotifiedAt { get; set; }
        public bool CommandStarted { get; set; }
        public CancellationTokenSource? Cancellation { get; set; }
        public TaskCompletionSource<AgentJobState> Settled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed record Result(
        AgentJobStatus Status, AgentJobFailure Failure = AgentJobFailure.None, string? Detail = null, int? ExitCode = null, string? Version = null);
}
