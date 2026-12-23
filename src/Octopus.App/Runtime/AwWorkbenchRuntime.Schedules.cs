using AwA.Arc;
using Octopus.App.Bots;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.Core.Projects;
using Octopus.Runtime.Headless;
using Octopus.Storage;

namespace Octopus.App.Runtime;

/// <summary>Schedule editor persistence, run sessions, and in-session start of the schedule timers.</summary>
public sealed partial class AwWorkbenchRuntime
{
    private const string ProjectScheduleRowPrefix = "proj:";
    private const int MaxSchedulesPerProject = 50;

    private IProjectScheduleStore? _observedScheduleStore;

    /// <summary>
    /// Saves the create/edit form of the Schedules tab. Returns false, with
    /// <see cref="AwSchedulesPanelState.FormError"/> set and the editor still open, when it cannot be saved.
    /// </summary>
    public bool SaveExplorerScheduleForm()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var state = ExplorerState.Schedules;
        if (state.TryReadForm() is not { } form)
        {
            return false;
        }

        var error = state.IsBotSchedule
            ? SaveBotScheduleForm(state.EditingId, form)
            : SaveProjectScheduleForm(state.EditingId, form);
        if (error is not null)
        {
            state.FormError = error;
            return false;
        }

        state.CancelEdit();
        EnsureSchedulersRunning();
        RefreshExplorerSchedules();
        return true;
    }

    /// <summary>Opens the session a scheduled run was executed in: a project item, or the bot chat for bot schedules.</summary>
    public bool OpenExplorerScheduleRun(AwScheduleRunRow run)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(run);
        if (string.IsNullOrWhiteSpace(run.SessionItemId))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(run.BotId))
        {
            if (_botBridge is null)
            {
                return false;
            }

            _botBridge.SetBotMode(true);
            SidebarState.IsBotMode = true;
            _botBridge.OpenChatExplicitly(run.BotId, run.SessionItemId);
            NotifyStateChanged();
            return true;
        }

        var project = _projects.FindProjectOf(run.SessionItemId);
        var item = _projects.FindItem(run.SessionItemId);
        if (project is null || item is null)
        {
            // The session was closed and removed since the run; drop the stale link from the list.
            RefreshExplorerSchedules();
            return false;
        }

        SidebarState.IsBotMode = false;
        if (!string.Equals(project.Id, _projects.Current?.Id, StringComparison.Ordinal))
        {
            SwitchCurrentProjectAndSyncExpandedGroup(project);
            SyncFromProjectService();
        }

        OpenProjectItem(project, item);
        return true;
    }

    private string? SaveProjectScheduleForm(string? editingId, AwScheduleFormResult form)
    {
        var project = _projects.Current;
        var projectId = project?.Id;
        if (EffectiveProjectScheduleStore is not { } store || project is null || string.IsNullOrWhiteSpace(projectId))
        {
            return AppLangResources.Get(AppLangResourceKind.SchedulesErrNoProject);
        }

        if (!ProjectLocation.IsOnThisComputer(project))
        {
            return AppLangResources.CurrentLanguage.StartsWith("zh", StringComparison.OrdinalIgnoreCase)
                ? "暂不支持为远程/云端项目创建本机定时任务。"
                : "Project schedules are currently supported on local projects only.";
        }

        var now = DateTimeOffset.UtcNow;
        if (editingId?.StartsWith(ProjectScheduleRowPrefix, StringComparison.Ordinal) == true)
        {
            var scheduleId = editingId[ProjectScheduleRowPrefix.Length..];
            var updated = store.TryUpdate(doc =>
            {
                var existing = doc.Schedules.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal));
                if (existing is null)
                {
                    return false;
                }

                form.ApplyTo(existing, now);
                return true;
            });
            return updated ? null : AppLangResources.Get(AppLangResourceKind.SchedulesErrNotFound);
        }

        var added = store.TryUpdate(doc =>
        {
            if (doc.Schedules.Count(s => string.Equals(s.ProjectId, projectId, StringComparison.Ordinal)) >= MaxSchedulesPerProject)
            {
                return false;
            }

            var schedule = new ProjectSchedule
            {
                Id = Guid.NewGuid().ToString("N")[..8],
                ProjectId = projectId,
                CreatedAt = now,
                CreatedBy = "ui",
                Enabled = true,
            };
            form.ApplyTo(schedule, now);
            doc.Schedules.Add(schedule);
            return true;
        });
        return added ? null : AppLangResources.Format(AppLangResourceKind.SchedulesErrLimitReached, MaxSchedulesPerProject);
    }

    private string? SaveBotScheduleForm(string? editingId, AwScheduleFormResult form)
    {
        if (_botBridge is null
            || editingId is null
            || !TrySplitBotScheduleId(editingId, out var botId, out var scheduleId)
            || Bots.FirstOrDefault(b => string.Equals(b.Id, botId, StringComparison.Ordinal))
                ?.Schedules.FirstOrDefault(s => string.Equals(s.Id, scheduleId, StringComparison.Ordinal)) is not { } existing)
        {
            return AppLangResources.Get(AppLangResourceKind.SchedulesErrNotFound);
        }

        try
        {
            _botBridge.UpdateSchedule(botId, scheduleId, form.Title, form.Prompt, form.Cron, form.RunAt, existing.Enabled);
            return null;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return e.Message;
        }
    }

    private void RefreshScheduleAgentOptions()
    {
        var scanner = _agentScanner;
        var options = _agentCatalog.Definitions
            .Where(static d => d.SupportsAcp)
            .OrderByDescending(d => scanner?.Find(d.Id) is not null)
            .Select(static d => new SelectOption(d.Id, d.Name))
            .ToList();
        ExplorerState.Schedules.AgentOptions = options;
    }

    private void ObserveScheduleStore()
    {
        if (_observedScheduleStore is not null || EffectiveProjectScheduleStore is not { } store)
        {
            return;
        }

        _observedScheduleStore = store;
        store.Changed += OnScheduleStoreChanged;
    }

    private void StopObservingScheduleStore()
    {
        if (_observedScheduleStore is { } store)
        {
            store.Changed -= OnScheduleStoreChanged;
            _observedScheduleStore = null;
        }
    }

    // Raised for edits in this app, for scheduler runs, and for `octopus schedule` changes picked up from disk.
    private void OnScheduleStoreChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        EnsureSchedulersRunning();
        RefreshExplorerSchedules();
    }

    /// <summary>
    /// Starts the schedule timers once there is something to run. They stay off for users without schedules, so
    /// this has to be repeated whenever schedules change, not only at startup. Starting twice is a no-op.
    /// </summary>
    private void EnsureSchedulersRunning()
    {
        if (_disposed || !AwAppHost.IsInitialized)
        {
            return;
        }

        try
        {
            if (EffectiveProjectScheduleStore is { } store
                && store.Current.Schedules.Any(static s => s.Enabled && !s.IsCompleted)
                && AwAppHost.TryGetExisting<HeadlessProjectScheduler>() is { IsStarted: false } projectScheduler)
            {
                projectScheduler.Start();
            }

            var hasBotSchedules = Bots.Any(static b =>
                b.LookAroundEnabled
                || b.TidyUpMemoryEnabled
                || b.Schedules.Any(static s => s.Enabled && !s.IsCompleted));
            if (hasBotSchedules && AwAppHost.TryGetExisting<BotScheduler>() is { IsStarted: false } botScheduler)
            {
                botScheduler.Start();
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or ObjectDisposedException)
        {
        }
    }
}
