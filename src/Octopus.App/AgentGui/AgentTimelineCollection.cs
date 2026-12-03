using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Octopus.App.AgentGui;

/// <summary>
/// A conversation's timeline: an observable list that can also take many items as one change, so what watches it
/// (the timeline view, devices mirroring it) catches up once instead of once per item.
/// </summary>
public sealed class AgentTimelineCollection : ObservableCollection<AgentTimelineItem>
{
    private static readonly PropertyChangedEventArgs CountChanged = new(nameof(Count));
    private static readonly PropertyChangedEventArgs IndexerChanged = new("Item[]");

    /// <summary>Appends <paramref name="items"/> in order, announced as a single <see cref="NotifyCollectionChangedAction.Add"/>.</summary>
    public void AddRange(IReadOnlyList<AgentTimelineItem> items)
    {
        if (items.Count == 0) return;
        if (items.Count == 1)
        {
            Add(items[0]);
            return;
        }
        CheckReentrancy();
        var start = Count;
        var added = new List<AgentTimelineItem>(items);
        foreach (var item in added) Items.Add(item);
        OnPropertyChanged(CountChanged);
        OnPropertyChanged(IndexerChanged);
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, added, start));
    }
}
