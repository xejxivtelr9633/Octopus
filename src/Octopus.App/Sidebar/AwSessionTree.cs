namespace Octopus.App.Sidebar;

/// <summary>Session totals behind the sidebar's All / Working / Completed filter, one per top-level session tree.</summary>
public readonly record struct AwSessionCounts(int All, int Working, int Completed, bool HasWaiting);

/// <summary>
/// Nests delegated sessions under the session that started them. Rows are stored flat so that activity, title and
/// subagent updates stay in-place; the tree is derived from <see cref="AwSessionRowItem.ParentId"/> when it is read.
/// </summary>
internal static class AwSessionTree
{
    /// <summary>
    /// Returns the top-level rows of <paramref name="sessions"/>, in order, with their descendants attached.
    /// <paramref name="otherProjectSessions"/> are sessions of other projects that may have been started from this one.
    /// </summary>
    public static IReadOnlyList<AwSessionRowItem> Build(
        IReadOnlyList<AwSessionRowItem> sessions,
        IReadOnlyList<AwSessionRowItem> otherProjectSessions)
    {
        if (otherProjectSessions.Count == 0 && sessions.All(static s => string.IsNullOrEmpty(s.ParentId)))
        {
            return sessions;
        }

        var ids = sessions.Select(static s => s.Id).ToHashSet(StringComparer.Ordinal);
        var childrenByParent = new Dictionary<string, List<AwSessionRowItem>>(StringComparer.Ordinal);
        foreach (var session in sessions.Concat(otherProjectSessions))
        {
            if (!IsNested(session, ids))
            {
                continue;
            }

            if (!childrenByParent.TryGetValue(session.ParentId!, out var siblings))
            {
                siblings = [];
                childrenByParent[session.ParentId!] = siblings;
            }

            siblings.Add(session);
        }

        if (childrenByParent.Count == 0)
        {
            return sessions;
        }

        var visited = new HashSet<string>(StringComparer.Ordinal);
        var roots = new List<AwSessionRowItem>(sessions.Count);
        foreach (var session in sessions)
        {
            if (!IsNested(session, ids) && visited.Add(session.Id))
            {
                roots.Add(Attach(session));
            }
        }

        // Parent links that form a loop have no root of their own: the first of them becomes one, so no session is lost.
        foreach (var session in sessions)
        {
            if (visited.Add(session.Id))
            {
                roots.Add(Attach(session));
            }
        }

        return roots;

        AwSessionRowItem Attach(AwSessionRowItem item)
        {
            if (!childrenByParent.TryGetValue(item.Id, out var children))
            {
                return item;
            }

            var nested = new List<AwSessionRowItem>(children.Count);
            foreach (var child in children)
            {
                if (visited.Add(child.Id))
                {
                    nested.Add(Attach(child));
                }
            }

            // Running delegates first; the sort is stable, so the rest keep the order they were started in.
            return nested.Count == 0 ? item : item with { SpawnedChildren = nested.OrderByDescending(IsWorking).ToList() };
        }
    }

    /// <summary>The session, or one nested under it at any depth, is working or waiting for the user.</summary>
    public static bool IsWorking(AwSessionRowItem item) =>
        item.Activity is AwSessionActivity.Working or AwSessionActivity.Waiting
        || item.SpawnedChildren?.Any(IsWorking) == true;

    public static bool IsWaiting(AwSessionRowItem item) =>
        item.Activity == AwSessionActivity.Waiting || item.SpawnedChildren?.Any(IsWaiting) == true;

    /// <summary>Something in the tree has finished and nothing in it is still working.</summary>
    public static bool IsCompleted(AwSessionRowItem item) => HasFinished(item) && !IsWorking(item);

    public static AwSessionCounts Count(IReadOnlyList<AwSessionRowItem> roots) => new(
        roots.Count,
        roots.Count(IsWorking),
        roots.Count(IsCompleted),
        roots.Any(IsWaiting));

    /// <summary>Adds the tree when its root matches, and otherwise the matching sessions inside it as rows of their own.</summary>
    public static void AddMatches(AwSessionRowItem item, Func<AwSessionRowItem, bool> matches, List<AwSessionRowItem> target)
    {
        if (matches(item))
        {
            target.Add(item);
            return;
        }

        foreach (var child in item.SpawnedChildren ?? [])
        {
            AddMatches(child, matches, target);
        }
    }

    /// <summary>When a turn last finished anywhere in the tree; null when none has.</summary>
    public static DateTimeOffset? LastCompletedAt(AwSessionRowItem item) =>
        (item.SpawnedChildren ?? []).Select(LastCompletedAt).Append(item.CompletedAt).Max();

    /// <summary>Ids of the worktrees whose sessions are listed under a session of another worktree.</summary>
    public static HashSet<string> CollectNestedWorkspaceIds(IEnumerable<AwSessionRowItem> roots)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<AwSessionRowItem>(roots.SelectMany(static r => r.SpawnedChildren ?? []));
        while (pending.TryPop(out var item))
        {
            if (!string.IsNullOrEmpty(item.WorkspaceId))
            {
                result.Add(item.WorkspaceId);
            }

            foreach (var child in item.SpawnedChildren ?? [])
            {
                pending.Push(child);
            }
        }

        return result;
    }

    private static bool HasFinished(AwSessionRowItem item) =>
        item.CompletedAt is not null
        || item.Activity is AwSessionActivity.Done or AwSessionActivity.Error
        || item.SpawnedChildren?.Any(HasFinished) == true;

    private static bool IsNested(AwSessionRowItem session, HashSet<string> ids) =>
        !string.IsNullOrEmpty(session.ParentId)
        && !string.Equals(session.ParentId, session.Id, StringComparison.Ordinal)
        && ids.Contains(session.ParentId);
}
