using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace YMusic.Native;

// WPF does not support range Add notifications. One Reset lets the view and its
// source-rank index rebuild once instead of processing thousands of insertions.
internal class BatchRows<T> : ObservableCollection<T> where T : class
{
    internal void ReplaceAll(IReadOnlyList<T> rows)
    {
        if (Count == rows.Count && this.Zip(rows).All(pair => ReferenceEquals(pair.First, pair.Second))) return;
        CheckReentrancy();
        Items.Clear();
        AppendAndReset(rows);
    }

    internal void AppendRange(IReadOnlyList<T> rows)
    {
        if (rows.Count == 0) return;
        // A sorted, grouped ListCollectionView can only accept Reset while
        // refresh is deferred, even when the last page has a single row.
        CheckReentrancy();
        AppendAndReset(rows);
    }

    private void AppendAndReset(IReadOnlyList<T> rows)
    {
        foreach (var row in rows) Items.Add(row);
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}

internal sealed class TrackRows : BatchRows<TrackRow> { }
