using System.Collections;
using System.Collections.Specialized;
using WinPic.Core.Models;

namespace WinPic.App.Collections;

/// <summary>
/// Contiguous array-backed list implementing IList and INotifyCollectionChanged for ItemsRepeater.
/// Zero per-item ViewModel allocation: 100,000 MediaIndexSlot structs consume only ~3.2 MB RAM.
/// </summary>
public sealed class VirtualMediaSlotCollection : IList<MediaIndexSlot>, IList, INotifyCollectionChanged
{
    private MediaIndexSlot[] _items = [];

    public event NotifyCollectionChangedEventHandler? CollectionChanged;

    public int Count => _items.Length;
    public bool IsReadOnly => true;
    public bool IsFixedSize => true;
    public bool IsSynchronized => false;
    public object SyncRoot => this;

    public MediaIndexSlot this[int index]
    {
        get => _items[index];
        set => throw new NotSupportedException();
    }

    object? IList.this[int index]
    {
        get => _items[index];
        set => throw new NotSupportedException();
    }

    public void ReplaceAll(MediaIndexSlot[] newItems)
    {
        _items = newItems;
        CollectionChanged?.Invoke(this, new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    public int IndexOfMediaId(int mediaId)
    {
        var span = _items.AsSpan();
        for (var i = 0; i < span.Length; i++)
        {
            if (span[i].MediaId == mediaId) return i;
        }
        return -1;
    }

    public ReadOnlySpan<MediaIndexSlot> AsSpan() => _items.AsSpan();

    public IEnumerator<MediaIndexSlot> GetEnumerator() => ((IEnumerable<MediaIndexSlot>)_items).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => _items.GetEnumerator();

    public int IndexOf(MediaIndexSlot item) => Array.IndexOf(_items, item);
    public bool Contains(MediaIndexSlot item) => IndexOf(item) >= 0;
    public void CopyTo(MediaIndexSlot[] array, int arrayIndex) => _items.CopyTo(array, arrayIndex);

    int IList.Add(object? value) => throw new NotSupportedException();
    void IList.Clear() => throw new NotSupportedException();
    bool IList.Contains(object? value) => value is MediaIndexSlot slot && Contains(slot);
    int IList.IndexOf(object? value) => value is MediaIndexSlot slot ? IndexOf(slot) : -1;
    void IList.Insert(int index, object? value) => throw new NotSupportedException();
    void IList.Remove(object? value) => throw new NotSupportedException();
    void IList.RemoveAt(int index) => throw new NotSupportedException();
    void ICollection.CopyTo(Array array, int index) => _items.CopyTo(array, index);
    public void Add(MediaIndexSlot item) => throw new NotSupportedException();
    public void Clear() => throw new NotSupportedException();
    public void Insert(int index, MediaIndexSlot item) => throw new NotSupportedException();
    public bool Remove(MediaIndexSlot item) => throw new NotSupportedException();
    public void RemoveAt(int index) => throw new NotSupportedException();
}
