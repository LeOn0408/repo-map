using System.ComponentModel;

namespace RepoMap;

/// <summary>BindingList с поддержкой сортировки по клику на заголовок.</summary>
internal sealed class SortableBindingList<T> : BindingList<T>
{
    private bool _sorted;
    private ListSortDirection _dir = ListSortDirection.Ascending;
    private PropertyDescriptor? _prop;

    protected override bool SupportsSortingCore => true;
    protected override bool IsSortedCore => _sorted;
    protected override ListSortDirection SortDirectionCore => _dir;
    protected override PropertyDescriptor? SortPropertyCore => _prop;

    protected override void ApplySortCore(PropertyDescriptor prop, ListSortDirection dir)
    {
        if (Items is not List<T> items) return;

        var cmp = Comparer<T>.Create((a, b) =>
        {
            var va = prop.GetValue(a);
            var vb = prop.GetValue(b);
            if (va is null && vb is null) return 0;
            if (va is null) return -1;
            if (vb is null) return 1;
            return va is IComparable ca
                ? ca.CompareTo(vb)
                : string.Compare(va.ToString(), vb.ToString(), StringComparison.CurrentCultureIgnoreCase);
        });

        if (dir == ListSortDirection.Ascending)
            items.Sort(cmp);
        else
            items.Sort(Comparer<T>.Create((x, y) => cmp.Compare(y, x)));
        _prop = prop;
        _dir = dir;
        _sorted = true;
        OnListChanged(new ListChangedEventArgs(ListChangedType.Reset, -1));
    }

    protected override void RemoveSortCore()
    {
        _sorted = false;
        _prop = null;
    }
}
