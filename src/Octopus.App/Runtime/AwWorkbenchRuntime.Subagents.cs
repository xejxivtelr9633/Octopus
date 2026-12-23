using Octopus.Agents.Subagents;
using Octopus.App.Activity;
using Octopus.App.AgentGui;
using Octopus.App.Composition;
using Octopus.App.Explorer;
using Octopus.App.Localization;
using Octopus.App.Sidebar;

namespace Octopus.App.Runtime;

/// <summary>Subagents under the sidebar's session rows and the right-panel subagent inspector.</summary>
public sealed partial class AwWorkbenchRuntime
{
    private ISubagentService? _subagents;

    private void SubscribeSubagents()
    {
        _subagents = AwAppHost.TryGetExisting<ISubagentService>();
        _subagents?.Changed += OnSubagentsChanged;
        _subagents?.Tick += OnSubagentsTick;
        SidebarState.SubagentActivated += OnSidebarSubagentActivated;
        ExplorerState.Subagent.OnSelectSibling = OnSubagentSiblingSelected;
        ExplorerState.Subagent.OnClosed = OnSubagentPanelClosed;
        ExplorerState.Subagent.OnStop = StopSubagent;
        ExplorerState.Subagent.OnCopyText = text => _ = _platformServices.Clipboard.SetTextAsync(text);
        ExplorerState.Subagent.OnQuote = (parentItemId, quote) =>
            FindAgentSession(parentItemId)?.State.Composer.AddQuote(quote.SourceRole, quote.Text);
        ExplorerState.Subagent.OnLinkClicked = (target, workingDirectory) => HandleAgentLinkClicked(target, workingDirectory);
        ExplorerState.Subagent.OnOpenDiff = step =>
        {
            if (!string.IsNullOrWhiteSpace(step.DiffFilePath) && step.DiffOriginal is not null && step.DiffModified is not null)
            {
                OpenDiffTab(step.DiffFilePath, step.DiffOriginal, step.DiffModified);
            }
        };
    }

    private void UnsubscribeSubagents()
    {
        _subagents?.Changed -= OnSubagentsChanged;
        _subagents?.Tick -= OnSubagentsTick;
        SidebarState.SubagentActivated -= OnSidebarSubagentActivated;
        ExplorerState.Subagent.OnSelectSibling = null;
        ExplorerState.Subagent.OnClosed = null;
        ExplorerState.Subagent.OnStop = null;
        ExplorerState.Subagent.OnCopyText = null;
        ExplorerState.Subagent.OnQuote = null;
        ExplorerState.Subagent.OnLinkClicked = null;
        ExplorerState.Subagent.OnOpenDiff = null;
    }

    /// <summary>Mirrors the subagents of a GUI session into the shared service, which also keeps the machine awake for them.</summary>
    private void PublishSubagents(string itemId, AwAgentGuiTabState state)
    {
        if (_subagents is not { } service)
        {
            return;
        }

        state.ActivityTray.Subagents.CollectionChanged += (_, _) => Publish();
        if (state.ActivityTray.Subagents.Count > 0)
        {
            Publish();
        }

        void Publish()
        {
            if (_disposed)
            {
                return;
            }

            var runs = state.ActivityTray.Subagents.Select(static s => s.ToSubagentRun()).ToList();
            if (runs.SequenceEqual(service.Of(itemId), SubagentRunComparer.Instance))
            {
                // Streamed text changes nothing the sidebar shows, only what the inspector does.
                RefreshSubagentInspector(itemId);
                return;
            }

            service.ReportExternal(itemId, runs);
        }
    }

    /// <summary>Compares what the sidebar and the inspector's switcher show of a run.</summary>
    private sealed class SubagentRunComparer : IEqualityComparer<SubagentRun>
    {
        public static SubagentRunComparer Instance { get; } = new();

        public bool Equals(SubagentRun? x, SubagentRun? y) =>
            ReferenceEquals(x, y) || (x is not null && y is not null && Key(x) == Key(y));

        public int GetHashCode(SubagentRun obj) => Key(obj).GetHashCode();

        private static (string, string, string?, SubagentState, DateTimeOffset, DateTimeOffset?, int, string?, bool) Key(SubagentRun run) =>
            (run.Id, run.Type, run.Description, run.State, run.StartedAt, run.EndedAt, run.ToolCount, run.LastAction, run.Background);
    }

    private List<AwSubagentItem>? BuildSubagentItems(string itemId)
    {
        var runs = _subagents?.Of(itemId) ?? [];
        if (runs.Count == 0)
        {
            return null;
        }

        var now = DateTimeOffset.Now;
        return runs.Select(run => new AwSubagentItem(
            Id: run.Id,
            Type: run.Type,
            Title: run.Description ?? string.Empty,
            Detail: run.State switch
            {
                SubagentState.Running => run.LastAction ?? AppLangResources.Get(AppLangResourceKind.SubagentStarting),
                SubagentState.Done => AppLangResources.Get(AppLangResourceKind.SubagentDone),
                SubagentState.Failed => AppLangResources.Get(AppLangResourceKind.SubagentFailed),
                _ => AppLangResources.Get(AppLangResourceKind.SubagentInterrupted),
            },
            Status: run.State switch
            {
                SubagentState.Running => AwSubagentStatus.Running,
                SubagentState.Done => AwSubagentStatus.Done,
                SubagentState.Failed => AwSubagentStatus.Failed,
                _ => AwSubagentStatus.Interrupted,
            },
            ToolCalls: run.ToolCount,
            Elapsed: FormatSubagentElapsed((run.EndedAt ?? now) - run.StartedAt))).ToList();
    }

    /// <summary><c>42s</c>, <c>1m 12s</c>, <c>1h 05m</c>.</summary>
    internal static string FormatSubagentElapsed(TimeSpan span) => AwSubagentActivityItem.FormatElapsed(span);

    private void OnSubagentsChanged(object? sender, string itemId) => RunOnUi(() =>
    {
        RefreshSubagentRow(itemId);
        RefreshSubagentInspector(itemId);
    });

    private void OnSubagentsTick(object? sender, EventArgs e) => RunOnUi(() =>
    {
        // Only elapsed times move here, so a collapsed list costs no sidebar render.
        foreach (var item in _projects.Projects.SelectMany(static p => p.Items).ToList())
        {
            if (SidebarState.AreSubagentsExpanded(item.Id) && _subagents?.Of(item.Id).Any(static r => !r.IsFinished) == true)
            {
                RefreshSubagentRow(item.Id);
            }
        }

        if (ExplorerState.Subagent is { IsActive: true, ParentItemId: { } parentId })
        {
            RefreshSubagentInspector(parentId);
        }
    });

    /// <summary>Updates the open inspector when it shows a subagent of this session; the panel renders itself.</summary>
    private void RefreshSubagentInspector(string itemId)
    {
        var inspector = ExplorerState.Subagent;
        if (_disposed || inspector.SubagentId is not { } subagentId || !string.Equals(inspector.ParentItemId, itemId, StringComparison.Ordinal))
        {
            return;
        }

        var tab = (inspector.TabTooltip, inspector.Siblings.Count);
        // Only the explorer's tab strip (tooltip and badge) lies outside the panel.
        if (SyncSubagentInspector(itemId, subagentId) && tab != (inspector.TabTooltip, inspector.Siblings.Count))
        {
            NotifyStateChanged();
        }
    }

    private void StopSubagent(string parentItemId, string subagentId)
    {
        if (!_disposed)
        {
            FindAgentSession(parentItemId)?.Bridge.StopSubagent(subagentId);
        }
    }

    private void RefreshSubagentRow(string itemId)
    {
        if (!_disposed && _projects.FindProjectOf(itemId) is { } project)
        {
            _ = SidebarState.TryUpdateSessionSubagents(project.Id, itemId, BuildSubagentItems(itemId));
        }
    }

    private void OnSidebarSubagentActivated(object? sender, AwSubagentActivation activation)
    {
        if (_disposed)
        {
            return;
        }

        OnSidebarSessionActivated(sender, activation.Session);
        if (FindAgentSession(activation.Session.Id)?.State is { } state
            && state.ActivityTray.Subagents.Any(s => string.Equals(s.Id, activation.Subagent.Id, StringComparison.Ordinal)))
        {
            state.SelectedSubagentId = activation.Subagent.Id;
        }

        OpenSubagentInspector(activation.Session.Id, activation.Subagent.Id);
    }

    /// <summary>Opens the right-panel subagent inspector for either a hook-tracked terminal subagent or a GUI ACP subagent.</summary>
    public bool OpenSubagentInspector(string parentItemId, string subagentId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!SyncSubagentInspector(parentItemId, subagentId))
        {
            return false;
        }

        if (!LayoutState.ShowSecondarySidebar)
        {
            LayoutState.ToggleSecondarySidebar();
        }

        ExplorerState.SelectBuiltInTab(AwExplorerTabKind.Subagent);
        NotifyStateChanged();
        return true;
    }

    private bool SyncSubagentInspector(string parentItemId, string subagentId)
    {
        // A GUI session knows the whole subagent (prompt, steps, answer); the hooks of a terminal agent only its outline.
        var guiState = FindAgentSession(parentItemId)?.State;
        var gui = guiState?.ActivityTray.Subagents.FirstOrDefault(s => string.Equals(s.Id, subagentId, StringComparison.Ordinal));
        var runs = guiState is { ActivityTray.Subagents.Count: > 0 }
            ? guiState.ActivityTray.Subagents.Select(static s => s.ToSubagentRun()).ToList()
            : _subagents?.Of(parentItemId) ?? [];
        var run = runs.FirstOrDefault(r => string.Equals(r.Id, subagentId, StringComparison.Ordinal));
        if (run is null)
        {
            return false;
        }

        var item = _projects.FindItem(parentItemId);
        var now = DateTimeOffset.Now;
        ExplorerState.Subagent.Show(new AwSubagentPanelTarget(parentItemId, subagentId)
        {
            AgentId = guiState?.AgentId ?? item?.AgentId ?? string.Empty,
            AgentType = run.Type,
            Title = TitleOf(run),
            WorkingDirectory = guiState?.WorkingDirectory ?? item?.WorkingDirectory ?? _projects.Current?.Path ?? string.Empty,
            State = run.State,
            StartedAt = run.StartedAt,
            ElapsedText = ElapsedOf(run),
            ToolsText = AwSubagentActivityItem.FormatToolCount(run.ToolCount),
            Model = gui?.Model,
            WorktreeIsolation = gui?.WorktreeIsolation,
            Prompt = gui?.Prompt,
            Steps = gui?.Steps ?? [],
            Summary = gui is null ? run.LastAction : gui.Summary,
            TranscriptPath = gui is null ? run.TranscriptPath : gui.TranscriptPath,
            CanStop = gui is not null,
            CanQuote = gui is not null,
            Siblings =
            [
                .. runs.Select(r => new AwSubagentSiblingRow(
                    Id: r.Id,
                    AgentType: r.Type,
                    Title: TitleOf(r),
                    State: r.State,
                    MetaText: r.ToolCount > 0 ? $"{AwSubagentActivityItem.FormatToolCount(r.ToolCount)} · {ElapsedOf(r)}" : ElapsedOf(r),
                    IsSelected: string.Equals(r.Id, subagentId, StringComparison.Ordinal))),
            ],
        });
        return true;

        static string TitleOf(SubagentRun run) => string.IsNullOrWhiteSpace(run.Description) ? run.Type : run.Description;

        string ElapsedOf(SubagentRun run) => FormatSubagentElapsed((run.EndedAt ?? now) - run.StartedAt);
    }

    private void OnSubagentSiblingSelected(string parentItemId, string subagentId)
    {
        if (_disposed)
        {
            return;
        }

        if (FindAgentSession(parentItemId)?.State is { } state
            && state.ActivityTray.Subagents.Any(s => string.Equals(s.Id, subagentId, StringComparison.Ordinal)))
        {
            state.SelectedSubagentId = subagentId;
        }

        SyncSubagentInspector(parentItemId, subagentId);
        NotifyStateChanged();
    }

    private void OnSubagentPanelClosed()
    {
        if (_disposed)
        {
            return;
        }

        ExplorerState.RestoreTabAfterSubagentClose();
        SidebarState.CollapseOpenedSubagents();
        NotifyStateChanged();
    }
}
