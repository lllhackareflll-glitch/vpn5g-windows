using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace Vpn5gWpf;

/// <summary>
/// ObservableCollection with a batched AddRange: items go into the
/// underlying list silently and ONE Reset notification is raised at the
/// end, so a bound grouped/sorted/filtered CollectionView does a single
/// sort/group/filter pass for the whole batch.
///
/// 1.1.54: this replaces every previous bulk-load trick, all of which
/// failed on the real PC — per-row Add (O(n^2) re-sort/re-group freeze),
/// DeferRefresh (throws on a grouped ListCollectionView, CI
/// 48979397029), and lifting sort/group/filter for the batch (1.1.53:
/// list still empty, servers_count=1 in every CI diagnostics row, the
/// failure swallowed by a catch-all). AddRange never touches the view's
/// descriptions and cannot throw inside the view per row.
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void AddRange(IEnumerable<T> items)
    {
        var added = 0;
        foreach (var item in items)
        {
            Items.Add(item);
            added++;
        }
        if (added == 0) return;
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
