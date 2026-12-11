using System.Collections;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;

namespace FileBrowser.Presentation;

/// <summary>
/// ObservableCollection com inserção e remoção em lote (um único evento por operação).
/// O DataGrid do Avalonia processa remoções item a item com IndexOf (custo quadrático), por isso remoções
/// grandes viram Reset, que reconstrói a visão em O(n).
/// </summary>
public sealed class RangeObservableCollection<T> : ObservableCollection<T>
{
    /// <summary>Acima deste número de itens removidos a coleção emite Reset.</summary>
    public int RemoveResetThreshold { get; set; } = 500;

    public void InsertRange(int index, IReadOnlyList<T> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return;
        }

        CheckReentrancy();
        ((List<T>)Items).InsertRange(index, items);
        RaiseCountChanged();
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, (IList)items.ToList(), index));
    }

    public void RemoveRange(int index, int count)
    {
        if (count <= 0)
        {
            return;
        }

        CheckReentrancy();
        var list = (List<T>)Items;
        var removed = count > RemoveResetThreshold ? null : list.GetRange(index, count);
        list.RemoveRange(index, count);
        RaiseCountChanged();
        OnCollectionChanged(removed is null
            ? new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset)
            : new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, index));
    }

    public void ReplaceAll(IEnumerable<T> items)
    {
        CheckReentrancy();
        Items.Clear();
        ((List<T>)Items).AddRange(items);
        RaiseCountChanged();
        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    private void RaiseCountChanged()
    {
        OnPropertyChanged(new PropertyChangedEventArgs(nameof(Count)));
        OnPropertyChanged(new PropertyChangedEventArgs("Item[]"));
    }
}
