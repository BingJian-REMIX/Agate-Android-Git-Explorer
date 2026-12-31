using System.Collections.ObjectModel;
using System.Collections.Specialized;

namespace Agate.Models;

/// <summary>支持一次性替换整批数据的 ObservableCollection：
/// CollectionView 只收到一次 Reset 通知，而不是 Clear + N 次 Add 造成 N 轮布局。</summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    public void ReplaceWith(IEnumerable<T> source)
    {
        var items = source as IList<T> ?? source.ToList();

        Items.Clear();
        foreach (var item in items) Items.Add(item);

        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new System.ComponentModel.PropertyChangedEventArgs("Item[]"));
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }
}
