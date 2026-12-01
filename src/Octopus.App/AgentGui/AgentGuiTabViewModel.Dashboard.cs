using System.Text.Json.Nodes;
using Octopus.Acp.Protocol;

namespace Octopus.App.AgentGui;

public sealed partial class AgentGuiTabViewModel
{
    private DateTimeOffset? _dashboardTurnStartedAt;
    private string? _dashboardActiveToolCallId;
    private string? _dashboardActiveTool;

    internal string DashboardProjectId => _project.Id;
    internal string DashboardProjectName => _project.Name;

    internal string? DashboardBranch
    {
        get
        {
            if (string.IsNullOrWhiteSpace(_item.WorkspaceId)) return null;
            return _project.Workspaces.FirstOrDefault(w => string.Equals(w.Id, _item.WorkspaceId, StringComparison.Ordinal))?.Branch;
        }
    }

    internal string? DashboardModelId => Composer.SelectedModelId ?? _confirmedModelId ?? _desiredModelId ?? _statsModel;
    internal DateTimeOffset? DashboardTurnStartedAt => _dashboardTurnStartedAt;
    internal string? DashboardActiveTool => _dashboardActiveTool;
    internal string? DashboardCollabTaskId => (_activeCollabTurn ?? _draftCollabTurn)?.TaskId;
    internal string? DashboardCollabThreadId => (_activeCollabTurn ?? _draftCollabTurn)?.ThreadId;

    internal JsonObject? DashboardPendingApprovalJson()
    {
        var pending = PendingApprovals.FirstOrDefault();
        if (pending is not null)
        {
            return new JsonObject
            {
                ["title"] = pending.Title,
                ["detail"] = pending.Detail,
                ["warning"] = pending.WarningMessage,
            };
        }
        if (State == AgentGuiState.Waiting)
        {
            return new JsonObject
            {
                ["title"] = CurrentPhase == WorkflowPhase.PlanGate ? "Plan approval" : "Waiting for response",
                ["detail"] = StatusDetail,
                ["warning"] = null,
            };
        }
        return null;
    }

    private void OnDashboardTurnStarted()
    {
        _dashboardTurnStartedAt = DateTimeOffset.UtcNow;
        _dashboardActiveToolCallId = null;
        _dashboardActiveTool = null;
        NotifyPluginSessionStateChanged();
    }

    private void OnDashboardTurnStopped()
    {
        _dashboardTurnStartedAt = null;
        _dashboardActiveToolCallId = null;
        _dashboardActiveTool = null;
        NotifyPluginSessionStateChanged();
    }

    private void OnDashboardToolCallUpdate(AcpToolCallUpdate update)
    {
        if (update.WorkflowAction is "background_output" or "background_stop") return;
        var label = !string.IsNullOrWhiteSpace(update.Title)
            ? update.Title
            : !string.IsNullOrWhiteSpace(update.Name)
                ? update.Name
                : update.Kind;
        var status = update.Status?.Trim();
        var isRunning = string.Equals(status, "in_progress", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "running", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "pending", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(status);
        var isDone = string.Equals(status, "completed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(status, "cancelled", StringComparison.OrdinalIgnoreCase);

        if (isRunning && !string.IsNullOrWhiteSpace(label))
        {
            _dashboardActiveToolCallId = update.ToolCallId;
            _dashboardActiveTool = label;
        }
        else if (isDone && (string.IsNullOrEmpty(_dashboardActiveToolCallId)
            || string.Equals(_dashboardActiveToolCallId, update.ToolCallId, StringComparison.Ordinal)))
        {
            _dashboardActiveToolCallId = null;
            _dashboardActiveTool = null;
        }
    }

    private void NotifyPluginSessionStateChanged()
    {
        _pluginAgents?.NotifySessionStateChanged(
            _item.Id,
            AgentId,
            State.ToString().ToLowerInvariant(),
            CurrentPhase.ToString().ToLowerInvariant(),
            StatusDetail,
            _dashboardActiveTool,
            PendingApprovals.Count > 0 || State == AgentGuiState.Waiting);
    }
}
