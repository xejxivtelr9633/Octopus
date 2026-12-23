using Octopus.Core.Projects;

namespace Octopus.Core.Agents;

/// <summary>The visual kind of execution device (design/29 §3.2).</summary>
public enum ExecutionDeviceKind
{
    Local,
    Desktop,
    Cloud,
    Ssh,
}

/// <summary>
/// Unified cross-platform presentation result for one session row or header (design/29 §3.3).
/// Enforces the three perspective rules:
/// 1. Zero-noise local: never displays the execution device when it equals the currently viewed device.
/// 2. No self-origin: never displays "From &lt;device&gt;" when the originating device equals the currently viewed device.
/// 3. No redundant worktree chips: suppresses <c>wt</c> when the row is already inside a worktree group or shows a branch label.
/// </summary>
public readonly record struct CollabPresentation(
    bool ShowExecutionDevice,
    string? ExecutionHostId,
    string? ExecutionHostName,
    ExecutionDeviceKind ExecutionKind,
    bool ShowOrigin,
    CollabOrigin Origin,
    bool ShowIsolationBadge,
    string? IsolationBadge,
    string? ShortBranchLabel,
    bool HasMetaLine);

public static class CollabPerspective
{
    public readonly record struct Input(
        string? ViewingDeviceId,
        string? ViewingDeviceName,
        string? ExecutionHostId,
        string? ExecutionHostName,
        ExecutionDeviceKind ExecutionKind,
        (string Title, bool SameProject, string? Host)? Parent,
        string? OriginDeviceId,
        string? OriginDeviceName,
        string? OriginSession,
        string? Isolation,
        string? WorkspaceBranch,
        bool InsideWorktreeGroup,
        bool IsNestedUnderParent);

    public static CollabPresentation Resolve(in Input input)
    {
        var showExecution = input.ExecutionKind != ExecutionDeviceKind.Local
            && !string.IsNullOrWhiteSpace(input.ExecutionHostName)
            && !CollabOrigin.IsSameDevice(input.ExecutionHostId, input.ExecutionHostName, input.ViewingDeviceId, input.ViewingDeviceName);

        var origin = CollabOrigin.Describe(
            input.Parent,
            input.OriginDeviceName,
            input.OriginSession,
            input.OriginDeviceId,
            input.ViewingDeviceId,
            input.ViewingDeviceName);

        // Same-project parent is shown via tree nesting; suppress redundant text when already nested under it.
        var showOrigin = origin.Kind switch
        {
            CollabOriginKind.LocalParentElsewhere => !input.IsNestedUnderParent,
            CollabOriginKind.OtherDevice => true,
            _ => false,
        };

        var shortBranch = ProjectWorkspace.FormatShortBranchName(input.WorkspaceBranch);
        if (string.IsNullOrEmpty(shortBranch)) shortBranch = null;

        // Suppress redundant "wt" micro-badge whenever we're inside a worktree group or already display the branch name.
        var isolationBadge = input.Isolation switch
        {
            "worktree" when !input.InsideWorktreeGroup && shortBranch is null => "wt",
            "read_only" => "ro",
            _ => null,
        };

        var showBranchInRow = !input.InsideWorktreeGroup && shortBranch is not null;
        var hasMetaLine = showExecution || showOrigin || showBranchInRow;

        return new CollabPresentation(
            ShowExecutionDevice: showExecution,
            ExecutionHostId: showExecution ? input.ExecutionHostId : null,
            ExecutionHostName: showExecution ? input.ExecutionHostName?.Trim() : null,
            ExecutionKind: showExecution ? input.ExecutionKind : ExecutionDeviceKind.Local,
            ShowOrigin: showOrigin,
            Origin: showOrigin ? origin : CollabOrigin.None,
            ShowIsolationBadge: isolationBadge is not null,
            IsolationBadge: isolationBadge,
            ShortBranchLabel: showBranchInRow ? shortBranch : null,
            HasMetaLine: hasMetaLine);
    }
}
