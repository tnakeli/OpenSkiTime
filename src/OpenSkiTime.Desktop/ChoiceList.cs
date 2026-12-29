using System.Collections.ObjectModel;
using Avalonia.Threading;

namespace OpenSkiTime.Desktop;

// Avalonia still enumerates the old indices after writing SelectedItem, SelectedValue or Text.
// A programmatic choice outside the list has to exist before the binding sees the new value.
public sealed class ChoiceList<T> : ObservableCollection<T> where T : notnull
{
    private T[]? _pending;

    public ChoiceList() { }
    public ChoiceList(IEnumerable<T> items) : base(items) { }

    internal void Sync(IEnumerable<T> choices, bool immediate = false, T? newValue = default)
    {
        var wanted = choices.Distinct().ToArray();
        if (immediate || Count == 0)
        {
            _pending = null;
            Apply(wanted);
            return;
        }
        // A click can only choose a listed value. Insert a new external value before its
        // successor now, so cleanup never needs to move the selected item or clear its predecessor early.
        if (newValue is not null && !Contains(newValue) && Array.IndexOf(wanted, newValue) is var at && at >= 0)
        {
            var next = wanted.Skip(at + 1).Select(IndexOf).FirstOrDefault(index => index >= 0, Count);
            Insert(next, newValue);
        }
        foreach (var item in wanted)
        {
            if (!Contains(item)) { Add(item); }
        }
        if (_pending is null && this.SequenceEqual(wanted)) { return; }
        if (_pending is null)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (_pending is not { } latest) { return; }
                _pending = null;
                Apply(latest);
            });
        }
        _pending = wanted;
    }

    private void Apply(T[] wanted)
    {
        for (var i = Count - 1; i >= 0; i--)
        {
            if (!wanted.Contains(this[i])) { RemoveAt(i); }
        }
        for (var i = 0; i < wanted.Length; i++)
        {
            var index = IndexOf(wanted[i]);
            if (index < 0) { Insert(i, wanted[i]); }
            else if (index != i) { Move(index, i); }
        }
    }
}
