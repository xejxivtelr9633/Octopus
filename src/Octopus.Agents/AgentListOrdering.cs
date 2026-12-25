namespace Octopus.Agents;

/// <summary>
/// The order of agents in the settings list: enabled agents first, in the order the user dragged them to; disabled agents
/// last. The saved order survives disabling, so an agent that is enabled again returns to where it was.
/// </summary>
public static class AgentListOrdering
{
    /// <summary>
    /// Sorts <paramref name="items"/> by the saved order, then by their original position, and moves disabled ones to the end.
    /// Agents that are not in <paramref name="saved"/> (new catalog entries) keep their catalog order after the ones that are.
    /// </summary>
    public static List<T> Arrange<T>(IEnumerable<T> items, Func<T, string> idOf, Func<T, bool> isEnabled, IReadOnlyList<string> saved)
    {
        var rank = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < saved.Count; i++)
        {
            rank.TryAdd(saved[i], i);
        }

        return
        [
            .. items
                .OrderBy(item => isEnabled(item) ? 0 : 1)
                .ThenBy(item => rank.TryGetValue(idOf(item), out var r) ? r : int.MaxValue),
        ];
    }

    /// <summary>
    /// Moves <paramref name="sourceId"/> next to <paramref name="targetId"/> in <paramref name="ordered"/> and returns the new
    /// order; the input is returned unchanged when either id is missing or they are the same.
    /// </summary>
    public static List<string> Move(IReadOnlyList<string> ordered, string sourceId, string targetId, bool after)
    {
        var result = new List<string>(ordered);
        if (string.Equals(sourceId, targetId, StringComparison.OrdinalIgnoreCase))
        {
            return result;
        }

        var from = result.FindIndex(id => string.Equals(id, sourceId, StringComparison.OrdinalIgnoreCase));
        if (from < 0 || result.FindIndex(id => string.Equals(id, targetId, StringComparison.OrdinalIgnoreCase)) < 0)
        {
            return result;
        }

        var moved = result[from];
        result.RemoveAt(from);
        var to = result.FindIndex(id => string.Equals(id, targetId, StringComparison.OrdinalIgnoreCase));
        result.Insert(after ? to + 1 : to, moved);
        return result;
    }
}
