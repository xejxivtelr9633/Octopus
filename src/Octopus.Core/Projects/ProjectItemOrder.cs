namespace Octopus.Core.Projects;

/// <summary>
/// Pure ordering and grouping rules for top-level sidebar sessions (terminals and agents) within a <see cref="Project"/>.
/// Top-level sessions always move together with their nested spawned child agents, pinned sessions stay at the top,
/// and projects default to <see cref="ProjectItemSortMode.Auto"/> until manually reordered.
/// </summary>
public static class ProjectItemOrder
{
    public static bool IsSession(ProjectItem item) =>
        item.Kind is ProjectItemKind.Agent or ProjectItemKind.Terminal;

    /// <summary>
    /// Returns true when <paramref name="item"/> is a top-level sidebar session in <paramref name="project"/>
    /// (i.e. a terminal or agent that is not nested under another session item in the same project).
    /// </summary>
    public static bool IsTopLevelSession(Project project, ProjectItem item)
    {
        if (!IsSession(item)) return false;
        if (string.IsNullOrEmpty(item.ParentItemId) || string.Equals(item.ParentItemId, item.Id, StringComparison.Ordinal))
        {
            return true;
        }
        return !project.Items.Any(p => IsSession(p) && string.Equals(p.Id, item.ParentItemId, StringComparison.Ordinal));
    }

    public static bool IsPinned(Project project, string itemId) =>
        project.PinnedItemIds.Contains(itemId, StringComparer.Ordinal);

    /// <summary>
    /// Resolves the top-level ancestor session of <paramref name="itemId"/> within <paramref name="project"/>,
    /// or null if <paramref name="itemId"/> is not a session in <paramref name="project"/>.
    /// </summary>
    public static ProjectItem? ResolveTopLevelSession(Project project, string itemId)
    {
        var sessionsById = BuildSessionMap(project);
        if (!sessionsById.TryGetValue(itemId, out var current)) return null;

        HashSet<string> visited = [with(StringComparer.Ordinal), current.Id];
        while (!string.IsNullOrEmpty(current.ParentItemId)
            && sessionsById.TryGetValue(current.ParentItemId, out var parent)
            && visited.Add(parent.Id))
        {
            current = parent;
        }
        return current;
    }

    /// <summary>
    /// Returns the ordered list of top-level session items in <paramref name="project"/> according to
    /// <see cref="Project.PinnedItemIds"/>, <see cref="Project.ItemSortMode"/>, <see cref="Project.ManualItemOrder"/>,
    /// and each group's latest activity timestamp.
    /// </summary>
    public static List<ProjectItem> OrderTopLevelSessions(Project project)
    {
        var (topLevel, descendantsByRoot, indexById) = BuildTopLevelGroups(project);
        if (topLevel.Count <= 1) return topLevel;

        Dictionary<string, int> pinnedIndex = [with(StringComparer.Ordinal)];
        for (var i = 0; i < project.PinnedItemIds.Count; i++)
        {
            pinnedIndex.TryAdd(project.PinnedItemIds[i], i);
        }

        var pinned = new List<ProjectItem>();
        var unpinned = new List<ProjectItem>();
        foreach (var item in topLevel)
        {
            if (pinnedIndex.ContainsKey(item.Id)) pinned.Add(item);
            else unpinned.Add(item);
        }

        pinned.Sort((a, b) => pinnedIndex[a.Id].CompareTo(pinnedIndex[b.Id]));

        if (project.ItemSortMode == ProjectItemSortMode.Manual)
        {
            Dictionary<string, int> manualIndex = [with(StringComparer.Ordinal)];
            for (var i = 0; i < project.ManualItemOrder.Count; i++)
            {
                manualIndex.TryAdd(project.ManualItemOrder[i], i);
            }

            unpinned.Sort((a, b) =>
            {
                var hasA = manualIndex.TryGetValue(a.Id, out var idxA);
                var hasB = manualIndex.TryGetValue(b.Id, out var idxB);
                if (hasA && hasB) return idxA.CompareTo(idxB);
                // Newly added / untracked unpinned items appear above older manual entries so they are easy to spot.
                if (hasA != hasB) return hasA ? 1 : -1;
                return indexById[a.Id].CompareTo(indexById[b.Id]);
            });
        }
        else
        {
            Dictionary<string, DateTimeOffset?> activityByRoot = [with(StringComparer.Ordinal)];
            foreach (var root in unpinned)
            {
                var latest = root.LastActivityAt;
                if (descendantsByRoot.TryGetValue(root.Id, out var children))
                {
                    foreach (var child in children)
                    {
                        if (child.LastActivityAt is { } childTs && (latest is null || childTs > latest.Value))
                        {
                            latest = childTs;
                        }
                    }
                }
                activityByRoot[root.Id] = latest;
            }

            unpinned.Sort((a, b) =>
            {
                var actA = activityByRoot[a.Id];
                var actB = activityByRoot[b.Id];
                if (actA.HasValue != actB.HasValue)
                {
                    return actA.HasValue ? -1 : 1;
                }
                if (actA.HasValue && actB.HasValue)
                {
                    var cmpAct = actB.Value.CompareTo(actA.Value);
                    if (cmpAct != 0) return cmpAct;
                }
                var cmpCreated = a.CreatedAt.CompareTo(b.CreatedAt);
                if (cmpCreated != 0) return cmpCreated;
                return indexById[a.Id].CompareTo(indexById[b.Id]);
            });
        }

        List<ProjectItem> result = [with(capacity: topLevel.Count)];
        result.AddRange(pinned);
        result.AddRange(unpinned);
        return result;
    }

    /// <summary>
    /// Returns all session items in <paramref name="project"/> ordered with each top-level session immediately followed
    /// by its transitive spawned child agents.
    /// </summary>
    public static List<ProjectItem> OrderSessionItems(Project project)
    {
        var (_, descendantsByRoot, _) = BuildTopLevelGroups(project);
        var orderedRoots = OrderTopLevelSessions(project);
        List<ProjectItem> ordered = [with(capacity: project.Items.Count)];
        foreach (var root in orderedRoots)
        {
            ordered.Add(root);
            if (descendantsByRoot.TryGetValue(root.Id, out var descendants))
            {
                ordered.AddRange(descendants);
            }
        }
        return ordered;
    }

    /// <summary>
    /// Removes stale, duplicate, or non-top-level ids from <see cref="Project.PinnedItemIds"/> and
    /// <see cref="Project.ManualItemOrder"/>. Returns true when either list was modified.
    /// </summary>
    public static bool NormalizeMetadata(Project project)
    {
        var changed = false;
        if (project.PinnedItemIds is null)
        {
            project.PinnedItemIds = [];
            changed = true;
        }
        if (project.ManualItemOrder is null)
        {
            project.ManualItemOrder = [];
            changed = true;
        }

        var topLevelIds = BuildTopLevelGroups(project).TopLevel.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
        changed |= SanitizeIdList(project.PinnedItemIds, topLevelIds);
        changed |= SanitizeIdList(project.ManualItemOrder, topLevelIds);
        return changed;
    }

    /// <summary>
    /// Records a newly added item in <see cref="Project.ManualItemOrder"/> when the project is in manual sort mode,
    /// placing new top-level sessions at the top of the unpinned section so they remain immediately visible.
    /// </summary>
    public static void TrackAddedItem(Project project, ProjectItem item)
    {
        if (project.ItemSortMode != ProjectItemSortMode.Manual) return;
        if (!IsTopLevelSession(project, item)) return;

        NormalizeMetadata(project);
        project.ManualItemOrder.RemoveAll(id => string.Equals(id, item.Id, StringComparison.Ordinal));
        var pinnedSet = project.PinnedItemIds.ToHashSet(StringComparer.Ordinal);
        var insertAt = 0;
        while (insertAt < project.ManualItemOrder.Count && pinnedSet.Contains(project.ManualItemOrder[insertAt]))
        {
            insertAt++;
        }
        project.ManualItemOrder.Insert(insertAt, item.Id);
    }

    /// <summary>Removes <paramref name="itemId"/> from saved pin and manual order lists.</summary>
    public static void TrackRemovedItem(Project project, string itemId)
    {
        project.PinnedItemIds.RemoveAll(id => string.Equals(id, itemId, StringComparison.Ordinal));
        project.ManualItemOrder.RemoveAll(id => string.Equals(id, itemId, StringComparison.Ordinal));
    }

    /// <summary>
    /// Moves top-level session <paramref name="itemId"/> (together with all its nested child agents) before or after
    /// <paramref name="anchorItemId"/>, switching the project to <see cref="ProjectItemSortMode.Manual"/>.
    /// Returns true if the order or sort mode changed.
    /// </summary>
    public static bool MoveTopLevelItem(Project project, string itemId, string anchorItemId, bool after)
    {
        if (string.Equals(itemId, anchorItemId, StringComparison.Ordinal)) return false;
        NormalizeMetadata(project);

        var orderedRoots = OrderTopLevelSessions(project);
        var moving = orderedRoots.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        var anchor = orderedRoots.FirstOrDefault(i => string.Equals(i.Id, anchorItemId, StringComparison.Ordinal));
        if (moving is null || anchor is null) return false;
        if (!string.Equals(moving.WorkspaceId ?? string.Empty, anchor.WorkspaceId ?? string.Empty, StringComparison.Ordinal)) return false;

        var movingPinned = IsPinned(project, moving.Id);
        var anchorPinned = IsPinned(project, anchor.Id);
        if (movingPinned != anchorPinned) return false;

        var previousMode = project.ItemSortMode;
        var previousOrderIds = orderedRoots.Select(i => i.Id).ToList();

        orderedRoots.Remove(moving);
        var anchorIndex = orderedRoots.FindIndex(i => string.Equals(i.Id, anchor.Id, StringComparison.Ordinal));
        var insertIndex = anchorIndex + (after ? 1 : 0);
        orderedRoots.Insert(insertIndex, moving);

        var newOrderIds = orderedRoots.Select(i => i.Id).ToList();
        var orderChanged = !previousOrderIds.SequenceEqual(newOrderIds, StringComparer.Ordinal);
        if (!orderChanged)
        {
            return false;
        }

        if (movingPinned)
        {
            var pinnedSet = project.PinnedItemIds.ToHashSet(StringComparer.Ordinal);
            project.PinnedItemIds = newOrderIds.Where(pinnedSet.Contains).ToList();
        }

        project.ItemSortMode = ProjectItemSortMode.Manual;
        project.ManualItemOrder = newOrderIds;
        var itemsChanged = ApplyTopLevelOrderToProjectItems(project, orderedRoots);
        return orderChanged || itemsChanged || previousMode != ProjectItemSortMode.Manual;
    }

    /// <summary>
    /// Moves top-level session <paramref name="itemId"/> (with its children) to the top or bottom of its workspace
    /// and pin tier, switching the project to <see cref="ProjectItemSortMode.Manual"/>.
    /// </summary>
    public static bool MoveTopLevelItemToEdge(Project project, string itemId, bool toTop)
    {
        NormalizeMetadata(project);
        var siblings = GetTierSiblings(project, itemId);
        if (siblings.Count < 2) return false;

        var target = toTop ? siblings[0] : siblings[^1];
        if (string.Equals(target.Id, itemId, StringComparison.Ordinal)) return false;
        return MoveTopLevelItem(project, itemId, target.Id, after: !toTop);
    }

    /// <summary>
    /// Pins or unpins top-level session <paramref name="itemId"/>. Pinned items always stay at the top of their
    /// workspace list (both in Auto and Manual modes) and move together with their nested children.
    /// </summary>
    public static bool SetItemPinned(Project project, string itemId, bool pinned)
    {
        NormalizeMetadata(project);
        var orderedRoots = OrderTopLevelSessions(project);
        var target = orderedRoots.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (target is null) return false;

        var currentlyPinned = IsPinned(project, itemId);
        if (currentlyPinned == pinned) return false;

        if (pinned)
        {
            project.PinnedItemIds.RemoveAll(id => string.Equals(id, itemId, StringComparison.Ordinal));
            project.PinnedItemIds.Insert(0, itemId);
            if (project.ItemSortMode == ProjectItemSortMode.Manual)
            {
                project.ManualItemOrder.RemoveAll(id => string.Equals(id, itemId, StringComparison.Ordinal));
                project.ManualItemOrder.Insert(0, itemId);
            }
        }
        else
        {
            project.PinnedItemIds.RemoveAll(id => string.Equals(id, itemId, StringComparison.Ordinal));
            if (project.ItemSortMode == ProjectItemSortMode.Manual)
            {
                project.ManualItemOrder.RemoveAll(id => string.Equals(id, itemId, StringComparison.Ordinal));
                var pinnedSet = project.PinnedItemIds.ToHashSet(StringComparer.Ordinal);
                var insertAt = 0;
                while (insertAt < project.ManualItemOrder.Count && pinnedSet.Contains(project.ManualItemOrder[insertAt]))
                {
                    insertAt++;
                }
                project.ManualItemOrder.Insert(insertAt, itemId);
            }
        }

        var nextRoots = OrderTopLevelSessions(project);
        if (project.ItemSortMode == ProjectItemSortMode.Manual)
        {
            project.ManualItemOrder = nextRoots.Select(i => i.Id).ToList();
        }
        ApplyTopLevelOrderToProjectItems(project, nextRoots);
        return true;
    }

    /// <summary>
    /// Switches <paramref name="project"/> back to <see cref="ProjectItemSortMode.Auto"/>, clears saved manual order,
    /// and re-sorts session items automatically while keeping pinned sessions on top and parent-child groups intact.
    /// </summary>
    public static bool ResetToAutoOrder(Project project)
    {
        NormalizeMetadata(project);
        var wasManual = project.ItemSortMode == ProjectItemSortMode.Manual || project.ManualItemOrder.Count > 0;
        project.ItemSortMode = ProjectItemSortMode.Auto;
        project.ManualItemOrder.Clear();

        var orderedRoots = OrderTopLevelSessions(project);
        var itemsChanged = ApplyTopLevelOrderToProjectItems(project, orderedRoots);
        return wasManual || itemsChanged;
    }

    /// <summary>
    /// Re-applies automatic ordering to <see cref="Project.Items"/> when <paramref name="project"/> is in
    /// <see cref="ProjectItemSortMode.Auto"/> mode. Returns true if the visible top-level order changed.
    /// </summary>
    public static bool ReapplyAutoOrder(Project project)
    {
        if (project.ItemSortMode != ProjectItemSortMode.Auto) return false;
        NormalizeMetadata(project);
        var orderedRoots = OrderTopLevelSessions(project);
        return ApplyTopLevelOrderToProjectItems(project, orderedRoots);
    }

    /// <summary>
    /// Returns the top-level siblings in the same workspace and pin tier as <paramref name="itemId"/>,
    /// in their current effective display order.
    /// </summary>
    public static List<ProjectItem> GetTierSiblings(Project project, string itemId)
    {
        var orderedRoots = OrderTopLevelSessions(project);
        var target = orderedRoots.FirstOrDefault(i => string.Equals(i.Id, itemId, StringComparison.Ordinal));
        if (target is null) return [];
        var pinned = IsPinned(project, target.Id);
        return orderedRoots
            .Where(i => string.Equals(i.WorkspaceId ?? string.Empty, target.WorkspaceId ?? string.Empty, StringComparison.Ordinal)
                && IsPinned(project, i.Id) == pinned)
            .ToList();
    }

    private static bool ApplyTopLevelOrderToProjectItems(Project project, List<ProjectItem> orderedRoots)
    {
        var (_, descendantsByRoot, _) = BuildTopLevelGroups(project);
        List<ProjectItem> nextItems = [with(capacity: project.Items.Count)];
        foreach (var root in orderedRoots)
        {
            nextItems.Add(root);
            if (descendantsByRoot.TryGetValue(root.Id, out var descendants))
            {
                nextItems.AddRange(descendants);
            }
        }
        foreach (var item in project.Items)
        {
            if (!IsSession(item))
            {
                nextItems.Add(item);
            }
        }

        if (nextItems.Count == project.Items.Count)
        {
            var same = true;
            for (var i = 0; i < nextItems.Count; i++)
            {
                if (!ReferenceEquals(nextItems[i], project.Items[i]))
                {
                    same = false;
                    break;
                }
            }
            if (same) return false;
        }

        project.Items.Clear();
        project.Items.AddRange(nextItems);
        return true;
    }

    private static Dictionary<string, ProjectItem> BuildSessionMap(Project project)
    {
        Dictionary<string, ProjectItem> map = [with(StringComparer.Ordinal)];
        foreach (var item in project.Items)
        {
            if (IsSession(item))
            {
                map.TryAdd(item.Id, item);
            }
        }
        return map;
    }

    private static (
        List<ProjectItem> TopLevel,
        Dictionary<string, List<ProjectItem>> DescendantsByRoot,
        Dictionary<string, int> IndexById) BuildTopLevelGroups(Project project)
    {
        var sessionsById = BuildSessionMap(project);
        Dictionary<string, int> indexById = [with(StringComparer.Ordinal)];
        var topLevel = new List<ProjectItem>();
        var descendantsByRoot = new Dictionary<string, List<ProjectItem>>(StringComparer.Ordinal);

        for (var i = 0; i < project.Items.Count; i++)
        {
            var item = project.Items[i];
            if (!IsSession(item)) continue;
            indexById[item.Id] = i;
        }

        for (var i = 0; i < project.Items.Count; i++)
        {
            var item = project.Items[i];
            if (!IsSession(item)) continue;

            var root = ResolveRoot(item, sessionsById, indexById);
            if (ReferenceEquals(root, item))
            {
                topLevel.Add(item);
                descendantsByRoot.TryAdd(item.Id, []);
            }
            else
            {
                if (!descendantsByRoot.TryGetValue(root.Id, out var list))
                {
                    list = [];
                    descendantsByRoot[root.Id] = list;
                }
                list.Add(item);
            }
        }

        return (topLevel, descendantsByRoot, indexById);
    }

    private static ProjectItem ResolveRoot(
        ProjectItem item,
        Dictionary<string, ProjectItem> sessionsById,
        Dictionary<string, int> indexById)
    {
        var current = item;
        var path = new List<ProjectItem> { current };
        var visitedIndex = new Dictionary<string, int>(StringComparer.Ordinal) { [current.Id] = 0 };
        while (!string.IsNullOrEmpty(current.ParentItemId)
            && sessionsById.TryGetValue(current.ParentItemId, out var parent))
        {
            if (visitedIndex.TryGetValue(parent.Id, out var cycleStart))
            {
                // Break cycles deterministically by electing the earliest item in project.Items as root so no session is dropped.
                var elected = path[cycleStart];
                var bestIndex = indexById.GetValueOrDefault(elected.Id, int.MaxValue);
                for (var k = cycleStart + 1; k < path.Count; k++)
                {
                    var candidate = path[k];
                    var candidateIndex = indexById.GetValueOrDefault(candidate.Id, int.MaxValue);
                    if (candidateIndex < bestIndex)
                    {
                        bestIndex = candidateIndex;
                        elected = candidate;
                    }
                }
                return elected;
            }
            visitedIndex[parent.Id] = path.Count;
            path.Add(parent);
            current = parent;
        }
        return current;
    }

    private static bool SanitizeIdList(List<string> ids, HashSet<string> validIds)
    {
        HashSet<string> seen = [with(StringComparer.Ordinal)];
        var write = 0;
        for (var read = 0; read < ids.Count; read++)
        {
            var id = ids[read];
            if (!string.IsNullOrWhiteSpace(id) && validIds.Contains(id) && seen.Add(id))
            {
                ids[write++] = id;
            }
        }
        if (write == ids.Count) return false;
        ids.RemoveRange(write, ids.Count - write);
        return true;
    }
}
