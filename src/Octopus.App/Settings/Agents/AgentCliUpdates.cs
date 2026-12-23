using System.Globalization;
using System.Text.RegularExpressions;
using Octopus.Acp.Process;
using Octopus.Agents;
using Octopus.Agents.Jobs;
using Octopus.App.Dialogs;
using Octopus.App.Localization;
using Octopus.App.Platform;
using Octopus.Core.Agents;
using Octopus.Platform;
using Octopus.Storage;
using Octopus.Terminal;

namespace Octopus.App.Settings.Agents;

public sealed record AgentCliUpdateRow(
    string? Target,
    string? Message,
    bool IsError,
    bool IsRunning,
    bool NeedsAdmin,
    bool HasPlan,
    bool CanUpdate,
    string? UpdateCommand = null,
    AgentJobState? Job = null);

/// <summary>
/// Owns local CLI version checks, automatic update scheduling, confirmation policies and user actions on top of
/// <see cref="IAgentJobQueue"/>. Lives for the lifetime of the workbench so closing Settings never loses progress.
/// </summary>
public sealed partial class AgentCliUpdates : IDisposable
{
    private static readonly TimeSpan StartupDelay = TimeSpan.FromSeconds(15);

    private readonly IAgentCatalog _catalog;
    private readonly IAgentScanner _scanner;
    private readonly IAgentInstaller _installer;
    private readonly ISettingsStore _settings;
    private readonly AwDialogCoordinator _dialogs;
    private readonly AwUiDispatcher _ui;
    private readonly TimeProvider _clock;
    private readonly AcpAdapterInstaller? _adapter;
    private readonly IAgentJobQueue _jobs;
    private readonly bool _ownsQueue;
    private readonly IAppPaths? _paths;
    private readonly Func<string, int>? _activeSessions;
    private readonly IDisposable? _sessionsSubscription;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<string, Candidate> _plans = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<OfferKey> _dismissed = [];
    private readonly HashSet<int> _adapterClearedJobs = [];
    private readonly HashSet<int> _seenJobIds = [];
    private readonly Dictionary<string, string> _autoAttemptedTarget = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _automatic;
    private ITimer? _timer;
    private DateTimeOffset? _due;
    private bool _visible;
    private bool _disposed;
    private bool _checked;

    public AgentCliUpdates(
        IAgentCatalog catalog,
        IAgentScanner scanner,
        IAgentInstaller installer,
        ISettingsStore settings,
        AwDialogCoordinator dialogs,
        AwUiDispatcher ui,
        TimeProvider clock,
        AcpAdapterInstaller? adapter = null,
        ITerminalLaunchPlanner? planner = null,
        ITerminalConnectionFactory? terminals = null,
        IAgentJobQueue? jobs = null,
        IAppPaths? paths = null,
        Func<string, int>? activeSessions = null,
        Func<Action, IDisposable>? subscribeSessions = null)
    {
        _catalog = catalog;
        _scanner = scanner;
        _installer = installer;
        _settings = settings;
        _dialogs = dialogs;
        _ui = ui;
        _clock = clock;
        _adapter = adapter;
        _paths = paths;
        _activeSessions = activeSessions;

        if (jobs is not null)
        {
            _jobs = jobs;
            _ownsQueue = false;
        }
        else
        {
            var terminal = new AwAgentJobTerminal(dialogs, settings, ui, planner, terminals);
            var history = paths is null ? null : new AgentJobHistory(paths);
            _jobs = new AgentJobQueue(installer, scanner, clock, terminal, history);
            _ownsQueue = true;
        }

        _jobs.Changed += OnJobsChanged;
        _scanner.Changed += OnInputsChanged;
        _catalog.Changed += OnInputsChanged;
        _settings.Changed += OnInputsChanged;
        AppLangResources.LanguageChanged += OnLanguageChanged;
        if (subscribeSessions is not null)
        {
            _sessionsSubscription = subscribeSessions(() => _ui.Post(OnSessionsChanged));
        }
    }

    public event EventHandler? Changed;

    public IAgentJobQueue Queue => _jobs;
    public bool IsChecking { get; private set; }
    public bool IsUpdating => ActiveJobCount > 0;
    public bool IsBusy => IsChecking || IsUpdating || _scanner.IsScanning;
    public DateTimeOffset? LastCheckedAt { get; private set; }
    public int ActiveJobCount => _jobs.Jobs.Count(static j => j.IsActive);
    public int NeedsAttentionCount => _jobs.Jobs.Count(static j => j.NeedsAttention);
    public int Count => _plans.Values.Count(IsDueUpdate);
    public int EligibleUpdateCount => _plans.Values.Count(IsEligibleForBatch);
    public bool CanUpdateAll => !IsChecking && !_scanner.IsScanning && EligibleUpdateCount > 0;
    public bool HasStatusBarIndicator => ActiveJobCount > 0 || NeedsAttentionCount > 0 || Count > 0;

    public bool ShowNotice => _visible && !IsUpdating
        && (_plans.Values.Any(p => IsDueUpdate(p) && !_dismissed.Contains(p.Key))
            || _jobs.Jobs.Any(j => j.IsFinished && j.Status != AgentJobStatus.Cancelled && !_seenJobIds.Contains(j.Id)));

    public string OffersText => AppLangResources.Format(AppLangResourceKind.AgentCliUpdateCount, Count);

    public string StatusBarText
    {
        get
        {
            var active = _jobs.Jobs.Where(static j => j.IsActive).ToArray();
            if (active.Length > 0)
            {
                var first = active[0];
                var kind = FormatJobKind(first.Kind);
                var name = _catalog.Find(first.AgentId)?.Name ?? first.AgentId;
                return active.Length == 1
                    ? AppLangResources.Format(AppLangResourceKind.AgentStatusBarRunningOne, [kind, name])
                    : AppLangResources.Format(AppLangResourceKind.AgentStatusBarRunningMany, [kind, name, active.Length]);
            }
            if (NeedsAttentionCount > 0)
            {
                return AppLangResources.Format(AppLangResourceKind.AgentStatusBarAttention, NeedsAttentionCount);
            }
            return OffersText;
        }
    }

    public string NoticeText
    {
        get
        {
            var unseen = _jobs.Jobs.Where(j => j.IsFinished && j.Status != AgentJobStatus.Cancelled && !_seenJobIds.Contains(j.Id)).ToArray();
            if (unseen.Length > 0)
            {
                var done = unseen.Count(static j => j.Status == AgentJobStatus.Succeeded);
                var attention = unseen.Count(static j => j.NeedsAttention);
                var parts = new List<string>(2);
                if (done > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentJobNoticeFinished, done));
                if (attention > 0) parts.Add(AppLangResources.Format(AppLangResourceKind.AgentJobNoticeAttention, attention));
                if (parts.Count > 0) return string.Join(" · ", parts);
            }
            return OffersText;
        }
    }

    public string StatusText
    {
        get
        {
            if (IsChecking) return AppLangResources.Get(AppLangResourceKind.AgentCliUpdateChecking);
            if (_jobs.Jobs.FirstOrDefault(static j => j.IsActive) is { } running)
            {
                return AppLangResources.Format(AppLangResourceKind.AgentCliUpdateProgress,
                    [_catalog.Find(running.AgentId)?.Name ?? running.AgentId]);
            }
            if (LastCheckedAt is { } checkedAt)
            {
                return AppLangResources.Format(AppLangResourceKind.AgentLastChecked,
                    [checkedAt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)]);
            }
            return _checked ? OffersText : "";
        }
    }

    public int ActiveSessionCount(string agentId) => _activeSessions?.Invoke(agentId) ?? 0;

    public AgentJobState? Job(string agentId) => _jobs.Find(agentId);

    public IReadOnlyList<string> Log(int jobId) => _jobs.Log(jobId);

    public IReadOnlyList<AgentJobRecord> History(string agentId) => _jobs.History(agentId);

    public IReadOnlyList<AgentInstallation> GetCopies(string agentId)
    {
        var scan = _scanner.Current;
        var list = new List<AgentInstallation>();
        if (scan.Installations.Find(i => string.Equals(i.AgentId, agentId, StringComparison.OrdinalIgnoreCase)) is { } primary)
        {
            list.Add(primary);
        }
        foreach (var dup in scan.Duplicates)
        {
            if (string.Equals(dup.AgentId, agentId, StringComparison.OrdinalIgnoreCase)) list.Add(dup);
        }
        return list;
    }

    public bool IsPinned(string agentId) => _settings.Current.Agents.UpdatePolicyOf(agentId) == AgentUpdatePolicy.Pin;

    public bool HasDueUpdate(string agentId) => _plans.TryGetValue(agentId, out var c) && IsDueUpdate(c);

    public string? AvailableVersion(string agentId) => _plans.TryGetValue(agentId, out var c) ? c.Target : null;

    public string? UpdateCommand(string agentId) => _plans.TryGetValue(agentId, out var c) ? c.Plan.CommandLine : null;

    public bool IsWaitingForSessions(string agentId) =>
        _plans.TryGetValue(agentId, out var c)
        && c.Target is not null
        && _settings.Current.Agents.UpdatePolicyOf(agentId) == AgentUpdatePolicy.Auto
        && _settings.Current.Agents.DeferUpdatesWhileRunning
        && !c.Plan.IsScript
        && c.Plan.Elevation == InstallElevation.None
        && _jobs.Find(agentId) is not { IsActive: true } and not { NeedsAttention: true }
        && ActiveSessionCount(agentId) > 0;

    public AgentCliUpdateRow? Row(string id)
    {
        var plan = _plans.GetValueOrDefault(id);
        var job = _jobs.Find(id);
        if (plan is null && job is null) return null;
        var isRunning = job?.IsActive == true;
        var needsAdmin = job?.Status == AgentJobStatus.NeedsAdmin || plan?.Plan.Elevation == InstallElevation.Required;
        var message = job is null ? null : FormatJobMessage(job);
        var isError = job is { Status: AgentJobStatus.Failed or AgentJobStatus.NeedsAdmin };
        var canUpdate = plan is not null && !IsChecking && !_scanner.IsScanning && !isRunning;
        return new(plan?.Target, message, isError, isRunning, needsAdmin, plan is not null, canUpdate, plan?.Plan.CommandLine, job);
    }

    public void Dismiss()
    {
        foreach (var item in _plans.Values.Where(IsDueUpdate)) _dismissed.Add(item.Key);
        MarkJobsSeen();
        Notify();
    }

    public void MarkJobsSeen()
    {
        foreach (var job in _jobs.Jobs.Where(static j => j.IsFinished)) _seenJobIds.Add(job.Id);
    }

    public void SetWindowVisible(bool visible)
    {
        if (_disposed || _visible == visible) return;
        _visible = visible;
        if (visible)
        {
            if (CheckInterval() is not null) _due ??= _clock.GetUtcNow() + StartupDelay;
        }
        else
        {
            _automatic?.Cancel();
        }
        Notify();
    }

    public Task CheckAsync() => CheckAsync(automatic: false);

    private async Task CheckAsync(bool automatic)
    {
        if (_disposed || IsChecking || _scanner.IsScanning) return;
        IsChecking = true;
        if (automatic) _automatic = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        var ct = _automatic?.Token ?? _lifetime.Token;
        Notify();
        try
        {
            await Task.Run(() => _scanner.ScanAsync(ct), ct).ConfigureAwait(false);
            var candidates = await _ui.InvokeAsync(() => Task.FromResult(
                _catalog.Definitions.Select(d => Current(d.Id)).OfType<Identity>().ToArray()), ct).ConfigureAwait(false);
            var results = new Candidate?[candidates.Length];
            await Parallel.ForEachAsync(Enumerable.Range(0, candidates.Length),
                new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
                async (i, token) =>
                {
                    var identity = candidates[i];
                    try
                    {
                        var definition = identity.Definition;
                        var installation = identity.Installation();
                        var offer = await _installer.CheckForUpgradeAsync(definition, installation, token).ConfigureAwait(false);
                        var plan = offer?.Plan ?? await _installer.PlanUpgradeAsync(definition, installation, token).ConfigureAwait(false);
                        if (plan is not null) results[i] = new Candidate(identity, plan, offer?.AvailableVersion);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                    {
                        System.Diagnostics.Trace.TraceWarning("CLI check failed for {0} ({1}).", identity.Definition.Id, ex.GetType().Name);
                    }
                }).ConfigureAwait(false);
            await _ui.InvokeAsync(() =>
            {
                if (ct.IsCancellationRequested) return;
                InvalidateStale();
                _plans.Clear();
                foreach (var result in results.OfType<Candidate>())
                {
                    if (Current(result.Id) == result.Identity) _plans[result.Id] = result;
                }
                LastCheckedAt = _clock.GetUtcNow();
                _checked = true;
                foreach (var job in _jobs.Jobs.Where(static j => j.Status == AgentJobStatus.Succeeded).ToArray())
                {
                    if (_plans.TryGetValue(job.AgentId, out var offer) && offer.Target is not null)
                    {
                        _jobs.Dismiss(job.Id);
                    }
                }
                EvaluateAutoUpdates();
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Hiding the window leaves the check due for the next time it is shown.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            System.Diagnostics.Trace.TraceWarning("CLI scan failed ({0}).", ex.GetType().Name);
        }
        finally
        {
            await _ui.InvokeAsync(() =>
            {
                if (!ct.IsCancellationRequested)
                {
                    _due = CheckInterval() is { } interval ? _clock.GetUtcNow() + interval : null;
                }
                _automatic?.Dispose();
                _automatic = null;
                IsChecking = false;
                Notify();
            }).ConfigureAwait(false);
        }
    }

    public Task<IReadOnlyList<AgentInstallOption>> ListOptionsAsync(string agentId, CancellationToken cancellationToken = default) =>
        _catalog.Find(agentId) is { } definition
            ? _installer.ListOptionsAsync(definition, cancellationToken)
            : Task.FromResult<IReadOnlyList<AgentInstallOption>>([]);

    public Task<IReadOnlyList<AgentRelease>?> ListReleasesAsync(string agentId, CancellationToken cancellationToken = default) =>
        _catalog.Find(agentId) is { } definition && _scanner.Find(agentId) is { } installation
            ? _installer.ListReleasesAsync(definition, installation, cancellationToken)
            : Task.FromResult<IReadOnlyList<AgentRelease>?>(null);

    public async Task<bool> CanMoveToUserDirectoryAsync(string agentId, CancellationToken cancellationToken = default) =>
        _catalog.Find(agentId) is { } definition
        && await _installer.PlanUserInstallAsync(definition, cancellationToken: cancellationToken).ConfigureAwait(false) is not null;

    /// <summary>Installs an agent through the shared job queue. Package managers run directly; scripts ask first.</summary>
    public async Task<int?> InstallAsync(string agentId, AgentInstallPlan? explicitPlan = null, CancellationToken cancellationToken = default)
    {
        if (_disposed || _catalog.Find(agentId) is not { } definition) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var ct = linked.Token;
        var plan = explicitPlan ?? await _installer.PlanAsync(definition, ct).ConfigureAwait(false);
        if (plan is null) return null;

        if (plan.IsScript)
        {
            var alternative = await FindNonScriptAlternativeAsync(definition, ct).ConfigureAwait(false);
            if (!await ConfirmScriptAsync(definition, AgentJobKind.Install, plan, alternative, ct).ConfigureAwait(false))
            {
                return null;
            }
        }

        return _jobs.Enqueue(new AgentJobRequest(definition, AgentJobKind.Install, plan));
    }

    public async Task<int?> UpdateAllAsync()
    {
        if (_disposed || !CanUpdateAll) return null;
        var eligible = _plans.Values.Where(IsEligibleForBatch)
            .OrderBy(c => c.Identity.Definition.Name, StringComparer.CurrentCulture)
            .ToArray();
        int? lastId = null;
        foreach (var candidate in eligible)
        {
            lastId = EnqueueUpdate(candidate, elevated: false);
        }
        return await Task.FromResult(lastId).ConfigureAwait(false);
    }

    public async Task<int?> UpdateOneAsync(string id)
    {
        if (_disposed || IsChecking || _scanner.IsScanning || !_plans.TryGetValue(id, out var candidate)) return null;
        var ct = _lifetime.Token;
        var existingJob = _jobs.Find(id);
        if (existingJob?.IsActive == true) return existingJob.Id;

        var needsAdmin = existingJob?.Status == AgentJobStatus.NeedsAdmin
            || candidate.Plan.Elevation == InstallElevation.Required;
        if (needsAdmin)
        {
            if (!await ConfirmElevationAsync(candidate.Identity.Definition, AgentJobKind.Update, candidate.Plan, candidate.Target, candidate.Identity.Version, ct)
                .ConfigureAwait(false))
            {
                return null;
            }
            return EnqueueUpdate(candidate, elevated: true);
        }

        if (candidate.Plan.IsScript)
        {
            var alternative = await FindNonScriptAlternativeAsync(candidate.Identity.Definition, ct).ConfigureAwait(false);
            if (!await ConfirmScriptAsync(candidate.Identity.Definition, AgentJobKind.Update, candidate.Plan, alternative, ct)
                .ConfigureAwait(false))
            {
                return null;
            }
        }

        return EnqueueUpdate(candidate, elevated: false);
    }

    public async Task<int?> SwitchVersionAsync(string agentId, string version, CancellationToken cancellationToken = default)
    {
        if (_disposed || _catalog.Find(agentId) is not { } definition || _scanner.Find(agentId) is not { } installation) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var ct = linked.Token;
        var plan = await _installer.PlanVersionAsync(definition, installation, version, ct).ConfigureAwait(false);
        if (plan is null) return null;

        var usesAdapter = string.Equals(definition.Acp?.Mode, "adapter", StringComparison.OrdinalIgnoreCase);
        return _jobs.Enqueue(new AgentJobRequest(definition, AgentJobKind.Switch, plan)
        {
            Installation = installation.Clone(),
            TargetVersion = version,
            Completed = async (_, token) =>
            {
                await _ui.InvokeAsync(() =>
                {
                    _settings.Update(s =>
                    {
                        if (!s.Agents.Profiles.TryGetValue(agentId, out var profile))
                        {
                            profile = new AgentProfile();
                            s.Agents.Profiles[agentId] = profile;
                        }
                        profile.UpdatePolicy = AgentUpdatePolicy.Pin;
                    });
                }, token).ConfigureAwait(false);
                if (usesAdapter && _adapter?.ClearCachedAdapter(agentId) == true)
                {
                    if (_jobs.Find(agentId) is { } currentJob) _adapterClearedJobs.Add(currentJob.Id);
                }
            },
        });
    }

    public async Task<int?> RemoveAsync(string agentId, AgentInstallation? specificCopy = null, CancellationToken cancellationToken = default)
    {
        if (_disposed || _catalog.Find(agentId) is not { } definition) return null;
        var active = _scanner.Find(agentId);
        var target = specificCopy ?? active;
        if (target is null) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var ct = linked.Token;
        var plan = await _installer.PlanRemoveAsync(definition, target, ct).ConfigureAwait(false);
        if (plan is null) return null;

        var isDuplicate = specificCopy is not null && active is not null && !string.Equals(specificCopy.Path, active.Path, StringComparison.Ordinal);
        if (!await ConfirmRemoveAsync(definition, target, active, plan, isDuplicate, ct).ConfigureAwait(false)) return null;

        var targetPath = target.Path;
        return _jobs.Enqueue(new AgentJobRequest(definition, AgentJobKind.Remove, plan)
        {
            Installation = target.Clone(),
            Completed = async (_, token) =>
            {
                await _ui.InvokeAsync(() =>
                {
                    if (_settings.Current.Agents.Profiles.TryGetValue(agentId, out var profile)
                        && string.Equals(profile.PreferredPath, targetPath, StringComparison.Ordinal))
                    {
                        _settings.Update(s =>
                        {
                            if (s.Agents.Profiles.TryGetValue(agentId, out var p)) p.PreferredPath = null;
                        });
                    }
                }, token).ConfigureAwait(false);
            },
        });
    }

    /// <summary>Resolves a paused <see cref="AgentJobStatus.NeedsAdmin"/> job by moving to the user npm folder or elevating.</summary>
    public async Task<int?> ResolveNeedsAdminAsync(string agentId, bool moveToUserDirectory, CancellationToken cancellationToken = default)
    {
        if (_disposed || _catalog.Find(agentId) is not { } definition) return null;
        var job = _jobs.Find(agentId);
        if (job is null) return null;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
        var ct = linked.Token;

        if (moveToUserDirectory)
        {
            var userPlan = await _installer.PlanUserInstallAsync(definition, job.Request.TargetVersion, ct).ConfigureAwait(false);
            if (userPlan is null) return null;
            var userDir = _paths is not null ? AgentSearchPaths.UserPrefix(_paths.DataDirectory) : null;
            return _jobs.Enqueue(new AgentJobRequest(definition, AgentJobKind.Install, userPlan)
            {
                TargetVersion = job.Request.TargetVersion,
                Directory = userDir,
                Completed = async (installed, token) =>
                {
                    if (installed is null) return;
                    await _ui.InvokeAsync(() =>
                    {
                        _settings.Update(s =>
                        {
                            if (!s.Agents.Profiles.TryGetValue(agentId, out var profile))
                            {
                                profile = new AgentProfile();
                                s.Agents.Profiles[agentId] = profile;
                            }
                            profile.PreferredPath = installed.Path;
                        });
                    }, token).ConfigureAwait(false);
                    await _scanner.ScanForUpgradeAsync(agentId, token).ConfigureAwait(false);
                },
            });
        }

        if (!await ConfirmElevationAsync(definition, job.Kind, job.Request.Plan, job.Request.TargetVersion, job.FromVersion, ct)
            .ConfigureAwait(false))
        {
            return null;
        }
        return _jobs.Enqueue(job.Request with { Elevated = true });
    }

    public async Task UseCopyAsync(string agentId, string path, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(agentId) || string.IsNullOrWhiteSpace(path)) return;
        await _ui.InvokeAsync(() =>
        {
            _settings.Update(s =>
            {
                if (!s.Agents.Profiles.TryGetValue(agentId, out var profile))
                {
                    profile = new AgentProfile();
                    s.Agents.Profiles[agentId] = profile;
                }
                profile.PreferredPath = path;
            });
            _plans.Remove(agentId);
        }, cancellationToken).ConfigureAwait(false);
        await _scanner.ScanForUpgradeAsync(agentId, cancellationToken).ConfigureAwait(false);
    }

    public Task<int?> RetryJobAsync(int jobId)
    {
        if (_disposed || _jobs.Jobs.FirstOrDefault(j => j.Id == jobId) is not { } job) return Task.FromResult<int?>(null);
        var req = job.Request;
        return req.Kind switch
        {
            AgentJobKind.Update when _plans.ContainsKey(job.AgentId) => UpdateOneAsync(job.AgentId),
            AgentJobKind.Switch when req.TargetVersion is { } v => SwitchVersionAsync(job.AgentId, v),
            AgentJobKind.Remove => RemoveAsync(job.AgentId, req.Installation),
            _ => Task.FromResult<int?>(_jobs.Enqueue(req)),
        };
    }

    public void CancelJob(int jobId) => _jobs.Cancel(jobId);

    public void DismissJob(int jobId)
    {
        _seenJobIds.Add(jobId);
        _jobs.Dismiss(jobId);
    }

    public void OnSessionsChanged()
    {
        if (_disposed) return;
        EvaluateAutoUpdates();
        Notify();
    }

    private int EnqueueUpdate(Candidate candidate, bool elevated)
    {
        var id = candidate.Id;
        var installation = candidate.Identity.Installation();
        return _jobs.Enqueue(new AgentJobRequest(candidate.Identity.Definition, AgentJobKind.Update, candidate.Plan)
        {
            Installation = installation,
            TargetVersion = candidate.Target,
            Elevated = elevated,
            Prepare = async ct =>
            {
                await _scanner.ScanForUpgradeAsync(id, ct).ConfigureAwait(false);
                if (!await MatchesAsync(candidate, ct).ConfigureAwait(false)) return null;
                var definition = candidate.Identity.Definition;
                var fresh = candidate.Target is null
                    ? null
                    : await _installer.CheckForUpgradeAsync(definition, installation, ct).ConfigureAwait(false);
                var plan = candidate.Target is null
                    ? await _installer.PlanUpgradeAsync(definition, installation, ct).ConfigureAwait(false)
                    : fresh?.Plan;
                if (plan is null || fresh?.AvailableVersion != candidate.Target || !SamePlan(plan, candidate.Plan)
                    || !await MatchesAsync(candidate, ct).ConfigureAwait(false))
                {
                    return null;
                }
                return plan;
            },
            Completed = async (installed, ct) =>
            {
                if (installed is null) return;
                if (candidate.UsesAdapter && _adapter?.ClearCachedAdapter(id) == true)
                {
                    if (_jobs.Find(id) is { } running) _adapterClearedJobs.Add(running.Id);
                }
                await _ui.InvokeAsync(() =>
                {
                    if (Current(id) != candidate.Identity) _plans.Remove(id);
                }, ct).ConfigureAwait(false);
            },
        });
    }

    private void EvaluateAutoUpdates()
    {
        if (_disposed || IsChecking || _scanner.IsScanning) return;
        foreach (var candidate in _plans.Values.ToArray())
        {
            if (candidate.Target is null) continue;
            if (_settings.Current.Agents.UpdatePolicyOf(candidate.Id) != AgentUpdatePolicy.Auto) continue;
            if (candidate.Plan.IsScript || candidate.Plan.Elevation != InstallElevation.None) continue;
            if (_jobs.Find(candidate.Id) is { IsActive: true } or { NeedsAttention: true }) continue;
            if (_settings.Current.Agents.DeferUpdatesWhileRunning && ActiveSessionCount(candidate.Id) > 0) continue;
            if (_autoAttemptedTarget.TryGetValue(candidate.Id, out var attempted)
                && string.Equals(attempted, candidate.Target, StringComparison.Ordinal))
            {
                continue;
            }
            _autoAttemptedTarget[candidate.Id] = candidate.Target;
            EnqueueUpdate(candidate, elevated: false);
        }
    }

    private bool IsDueUpdate(Candidate item) => item.Target is not null && !IsPinned(item.Id);

    private bool IsEligibleForBatch(Candidate item) => IsDueUpdate(item)
        && item.Plan is { IsScript: false, Elevation: InstallElevation.None }
        && _jobs.Find(item.Id) is not { IsActive: true } and not { Status: AgentJobStatus.NeedsAdmin };

    private async Task<AgentInstallOption?> FindNonScriptAlternativeAsync(AgentDefinition definition, CancellationToken ct)
    {
        var options = await _installer.ListOptionsAsync(definition, ct).ConfigureAwait(false);
        return options.FirstOrDefault(static o => o.Plan is { IsScript: false });
    }

    private Task<bool> ConfirmScriptAsync(
        AgentDefinition definition, AgentJobKind kind, AgentInstallPlan plan, AgentInstallOption? alternative, CancellationToken ct)
    {
        if (_dialogs.IsOpen) return Task.FromResult(false);
        var host = ExtractScriptHost(plan.CommandLine);
        var title = host is not null
            ? AppLangResources.Format(AppLangResourceKind.AgentConfirmScriptTitle, [host])
            : AppLangResources.Format(AppLangResourceKind.AgentConfirmScriptTitleGeneric, [definition.Name]);
        var body = AppLangResources.Format(AppLangResourceKind.AgentConfirmScriptBody, [definition.Name, plan.CommandLine]);
        if (alternative is not null)
        {
            body += "\n\n" + AppLangResources.Format(AppLangResourceKind.AgentConfirmScriptAltNote,
                [$"{FormatSourceKind(alternative.Source)}: {alternative.Hint.Command}"]);
        }
        if (kind == AgentJobKind.Update)
        {
            var usesAdapter = string.Equals(definition.Acp?.Mode, "adapter", StringComparison.OrdinalIgnoreCase);
            body += "\n\n" + AppLangResources.Get(usesAdapter
                ? AppLangResourceKind.SettingsUpdateSessionsAndAdapterNote
                : AppLangResourceKind.SettingsUpdateSessionsNote);
        }
        return _dialogs.ShowLongTextAsync(title, body, AppLangResources.Get(AppLangResourceKind.AgentConfirmScriptAction), ct);
    }

    private Task<bool> ConfirmElevationAsync(
        AgentDefinition definition, AgentJobKind kind, AgentInstallPlan plan, string? targetVersion, string? fromVersion, CancellationToken ct)
    {
        if (_dialogs.IsOpen) return Task.FromResult(false);
        var terminal = !_installer.CanElevateInBackground;
        var command = terminal ? _installer.BuildTerminalCommand(plan, elevated: true).Arguments[^1] : plan.CommandLine;
        var description = terminal
            ? AppLangResourceKind.SettingsInstallSudoDescription
            : AppLangResourceKind.SettingsInstallUacDescription;
        var version = targetVersion is null || fromVersion is null ? "" : $"{fromVersion} → {targetVersion}\n\n";
        var title = kind == AgentJobKind.Install
            ? AppLangResources.Format(AppLangResourceKind.SettingsInstallAgentTitle, [definition.Name])
            : AppLangResources.Format(AppLangResourceKind.SettingsUpdateAgentTitle, [definition.Name]);
        var action = kind == AgentJobKind.Install
            ? AppLangResources.Get(AppLangResourceKind.SettingsInstallAsAdmin)
            : AppLangResources.Get(AppLangResourceKind.SettingsUpdateAsAdmin);
        return _dialogs.ShowLongTextAsync(title, version + AppLangResources.Format(description, [command]), action, ct);
    }

    private Task<bool> ConfirmRemoveAsync(
        AgentDefinition definition, AgentInstallation target, AgentInstallation? active, AgentInstallPlan plan, bool isDuplicate, CancellationToken ct)
    {
        if (_dialogs.IsOpen) return Task.FromResult(false);
        if (isDuplicate)
        {
            var title = AppLangResources.Format(AppLangResourceKind.AgentConfirmRemoveCopyTitle,
                [definition.Name, target.Version ?? target.Path]);
            var body = AppLangResources.Format(AppLangResourceKind.AgentConfirmRemoveCopyBody,
                [active?.Version ?? active?.Path ?? "", plan.CommandLine]);
            return _dialogs.ShowLongTextAsync(title, body, AppLangResources.Get(AppLangResourceKind.AgentConfirmDeleteCopyAction), ct);
        }
        var sessions = ActiveSessionCount(definition.Id);
        var warn = sessions > 0 ? AppLangResources.Format(AppLangResourceKind.AgentConfirmRemoveSessionsWarn, sessions) : "";
        var removeTitle = AppLangResources.Format(AppLangResourceKind.AgentConfirmRemoveTitle, [definition.Name]);
        var removeBody = warn + AppLangResources.Format(AppLangResourceKind.AgentConfirmRemoveBody, [plan.CommandLine]);
        return _dialogs.ShowLongTextAsync(removeTitle, removeBody, AppLangResources.Get(AppLangResourceKind.AgentConfirmRemoveAction), ct);
    }

    public string FormatJobMessage(AgentJobState job) => job.Status switch
    {
        AgentJobStatus.NeedsAdmin => AppLangResources.Get(AppLangResourceKind.AgentCliUpdateNeedsAdmin),
        AgentJobStatus.Failed => FormatJobFailure(job),
        AgentJobStatus.Succeeded => job.Kind switch
        {
            AgentJobKind.Update when job.ResultVersion is { } v => AppLangResources.Format(
                _adapterClearedJobs.Contains(job.Id)
                    ? AppLangResourceKind.SettingsUpdateSucceededWithAdapter
                    : AppLangResourceKind.SettingsUpdateSucceeded, [v]),
            _ when job.ResultVersion is { } v => AppLangResources.Format(AppLangResourceKind.AgentJobSucceededVersion, [FormatJobKind(job.Kind), v]),
            _ => AppLangResources.Format(AppLangResourceKind.AgentJobSucceededSimple, [FormatJobKind(job.Kind)]),
        },
        _ => "",
    };

    public static string FormatJobFailure(AgentJobState job) => job.Failure switch
    {
        AgentJobFailure.Changed => AppLangResources.Get(AppLangResourceKind.AgentCliUpdateChanged),
        AgentJobFailure.VersionUnavailable => AppLangResources.Get(AppLangResourceKind.AgentCliUpdateVersionUnavailable),
        AgentJobFailure.NoIncrease => AppLangResources.Format(AppLangResourceKind.AgentCliUpdateNoIncrease, [job.FromVersion ?? ""]),
        AgentJobFailure.BelowTarget => AppLangResources.Format(AppLangResourceKind.AgentCliUpdateBelowTarget,
            [job.ResultVersion ?? "", job.Request.TargetVersion ?? ""]),
        AgentJobFailure.Network => AppLangResources.Get(AppLangResourceKind.AgentJobFailureNetwork),
        AgentJobFailure.TimedOut => AppLangResources.Get(AppLangResourceKind.AgentJobFailureTimedOut),
        AgentJobFailure.NotFound => AppLangResources.Get(AppLangResourceKind.AgentJobFailureNotFound),
        AgentJobFailure.WrongVersion => AppLangResources.Format(AppLangResourceKind.AgentJobFailureWrongVersion,
            [job.ResultVersion ?? "?", job.Request.TargetVersion ?? "?"]),
        AgentJobFailure.StillPresent => AppLangResources.Get(AppLangResourceKind.AgentJobFailureStillPresent),
        _ when job.ExitCode is { } code => AppLangResources.Format(AppLangResourceKind.AccountLoginStatusExited, code),
        _ => AppLangResources.Format(AppLangResourceKind.SettingsUpdateAgentFailed, [job.Detail ?? ""]),
    };

    public static string FormatJobKind(AgentJobKind kind) => kind switch
    {
        AgentJobKind.Install => AppLangResources.Get(AppLangResourceKind.AgentJobKindInstall),
        AgentJobKind.Update => AppLangResources.Get(AppLangResourceKind.AgentJobKindUpdate),
        AgentJobKind.Switch => AppLangResources.Get(AppLangResourceKind.AgentJobKindSwitch),
        AgentJobKind.Remove => AppLangResources.Get(AppLangResourceKind.AgentJobKindRemove),
        _ => kind.ToString(),
    };

    public static string FormatSourceKind(AgentSourceKind kind) => kind switch
    {
        AgentSourceKind.Script => AppLangResources.Get(AppLangResourceKind.AgentSourceScript),
        AgentSourceKind.Npm => AppLangResources.Get(AppLangResourceKind.AgentSourceNpm),
        AgentSourceKind.Bun => AppLangResources.Get(AppLangResourceKind.AgentSourceBun),
        AgentSourceKind.Homebrew => AppLangResources.Get(AppLangResourceKind.AgentSourceHomebrew),
        AgentSourceKind.HomebrewCask => AppLangResources.Get(AppLangResourceKind.AgentSourceHomebrewCask),
        AgentSourceKind.Uv => AppLangResources.Get(AppLangResourceKind.AgentSourceUv),
        AgentSourceKind.Pipx => AppLangResources.Get(AppLangResourceKind.AgentSourcePipx),
        AgentSourceKind.Cargo => AppLangResources.Get(AppLangResourceKind.AgentSourceCargo),
        _ => AppLangResources.Get(AppLangResourceKind.AgentSourceUnknown),
    };

    public static string FormatReleaseFeed(AgentDefinition definition, AgentSource source) => source.Kind switch
    {
        AgentSourceKind.Npm or AgentSourceKind.Bun => "npm registry",
        AgentSourceKind.Homebrew or AgentSourceKind.HomebrewCask => "brew outdated",
        AgentSourceKind.Uv or AgentSourceKind.Pipx => "PyPI",
        AgentSourceKind.Cargo => "crates.io",
        AgentSourceKind.Script => definition.Detect.Latest?.Kind switch
        {
            "github" => "GitHub Releases",
            "npm" => "npm registry",
            "pypi" => "PyPI",
            "crates" => "crates.io",
            _ => AppLangResources.Get(AppLangResourceKind.AgentDetailReleaseFeedBlind),
        },
        _ => "—",
    };

    private TimeSpan? CheckInterval()
    {
        var hours = _settings.Current.Agents.UpdateCheckHours;
        return hours <= 0 ? null : TimeSpan.FromHours(Math.Clamp(hours, 1, 168));
    }

    private Task<bool> MatchesAsync(Candidate entry, CancellationToken cancellationToken) =>
        _ui.InvokeAsync(() => Task.FromResult(Current(entry.Id) == entry.Identity), cancellationToken);

    private static bool SamePlan(AgentInstallPlan first, AgentInstallPlan second) => first.ToolPath == second.ToolPath
        && first.Shell == second.Shell && first.Elevation == second.Elevation && first.IsScript == second.IsScript
        && first.CommandLine == second.CommandLine && first.Tool == second.Tool
        && first.ShellArguments.SequenceEqual(second.ShellArguments, StringComparer.Ordinal);

    private Identity? Current(string id)
    {
        if (_catalog.Find(id) is not { } definition || _scanner.Find(id) is not { } item) return null;
        if (_settings.Current.Agents.Profiles.TryGetValue(id, out var profile) && !string.IsNullOrWhiteSpace(profile.Command)
            && !AgentExecutables.IsSameExecutable(item.Path, profile.Command))
        {
            return null;
        }
        return new Identity(definition, item.Path, item.RealPath, item.Version, item.FileLength, item.LastWriteUtcTicks,
            string.Join('\n', (definition.Detect?.InstallHints ?? []).Select(hint => hint.Kind + " " + hint.Command)));
    }

    private void InvalidateStale()
    {
        foreach (var (id, plan) in _plans.ToArray())
        {
            if (_jobs.Find(id)?.IsActive == true) continue;
            if (Current(id) != plan.Identity) _plans.Remove(id);
        }
        foreach (var job in _jobs.Jobs.Where(static j => !j.IsActive).ToArray())
        {
            if (job.Status == AgentJobStatus.Succeeded
                && job.ResultVersion is { } resultVersion
                && Current(job.AgentId) is { } current
                && !string.Equals(current.Version, resultVersion, StringComparison.Ordinal))
            {
                _jobs.Dismiss(job.Id);
            }
            else if (job.Kind is AgentJobKind.Update or AgentJobKind.Switch
                && _settings.Current.Agents.Profiles.TryGetValue(job.AgentId, out var profile)
                && !string.IsNullOrWhiteSpace(profile.Command)
                && Current(job.AgentId) is null)
            {
                _jobs.Dismiss(job.Id);
            }
        }
        _dismissed.RemoveWhere(key => Current(key.Identity.Definition.Id) != key.Identity);
    }

    private void OnJobsChanged(object? sender, EventArgs e) => _ui.Post(() =>
    {
        if (_disposed) return;
        foreach (var job in _jobs.Jobs)
        {
            if (job.Status == AgentJobStatus.Failed && job.Failure == AgentJobFailure.Changed) _plans.Remove(job.AgentId);
            if (job.Status == AgentJobStatus.Failed && job.Failure == AgentJobFailure.BelowTarget
                && _plans.TryGetValue(job.AgentId, out var plan) && Current(job.AgentId) is { } current)
            {
                _plans[job.AgentId] = plan with { Identity = current };
            }
            if (job.Status == AgentJobStatus.Succeeded) _plans.Remove(job.AgentId);
        }
        InvalidateStale();
        Notify();
    });

    private void OnInputsChanged(object? sender, EventArgs e) => _ui.Post(() =>
    {
        if (_disposed) return;
        var beforePlans = _plans.Count;
        InvalidateStale();
        if (ReferenceEquals(sender, _settings))
        {
            if (CheckInterval() is null) _due = null;
            else if (_visible && _due is null) _due = _clock.GetUtcNow() + CheckInterval()!.Value;
            EvaluateAutoUpdates();
        }
        if (!ReferenceEquals(sender, _settings) || beforePlans != _plans.Count || _settings.Current.Agents.UpdateCheckHours <= 0)
        {
            Notify();
        }
    });

    private void OnLanguageChanged(object? sender, string language) => _ui.Post(Notify);

    private void Notify()
    {
        if (_disposed) return;
        _timer?.Dispose();
        _timer = null;
        if (_visible && !IsBusy && CheckInterval() is not null && _due is { } next)
        {
            var delay = next - _clock.GetUtcNow();
            _timer = _clock.CreateTimer(_ => _ui.Post(StartAutomaticCheck), null,
                delay > TimeSpan.Zero ? delay : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void StartAutomaticCheck()
    {
        if (_visible && CheckInterval() is not null && _due <= _clock.GetUtcNow()) _ = CheckAsync(automatic: true);
    }

    private static string? ExtractScriptHost(string command)
    {
        var match = ScriptUrl().Match(command);
        return match.Success && Uri.TryCreate(match.Value, UriKind.Absolute, out var uri) ? uri.Host : null;
    }

    [GeneratedRegex(@"https?://[^\s'""|]+", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptUrl();

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _sessionsSubscription?.Dispose();
        _jobs.Changed -= OnJobsChanged;
        _scanner.Changed -= OnInputsChanged;
        _catalog.Changed -= OnInputsChanged;
        _settings.Changed -= OnInputsChanged;
        AppLangResources.LanguageChanged -= OnLanguageChanged;
        _timer?.Dispose();
        _lifetime.Cancel();
        _lifetime.Dispose();
        if (_ownsQueue && _jobs is IDisposable disposable) disposable.Dispose();
    }

    private sealed record Identity(
        AgentDefinition Definition, string Path, string? RealPath, string? Version, long? Length, long? Timestamp, string Recipe)
    {
        public AgentInstallation Installation() => new()
        {
            AgentId = Definition.Id,
            Path = Path,
            RealPath = RealPath,
            Version = Version,
            FileLength = Length,
            LastWriteUtcTicks = Timestamp,
        };
    }

    private sealed record Candidate(Identity Identity, AgentInstallPlan Plan, string? Target)
    {
        public string Id => Identity.Definition.Id;
        public bool UsesAdapter => string.Equals(Identity.Definition.Acp?.Mode, "adapter", StringComparison.OrdinalIgnoreCase);
        public OfferKey Key => new(Identity, Target, Plan.CommandLine, Plan.Elevation, Plan.ToolPath);
    }

    private sealed record OfferKey(Identity Identity, string? Target, string Command, InstallElevation Elevation, string? ToolPath);
}
