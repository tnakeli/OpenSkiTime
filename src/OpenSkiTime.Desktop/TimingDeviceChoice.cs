using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;

namespace OpenSkiTime.Desktop;

/// <summary>One entry of a device list in Settings: the stored value (Timy USB ID or COM port) and its operator label.</summary>
public sealed partial class TimingDeviceChoice(string value, string label) : ObservableObject
{
    public string Value { get; } = value;
    [ObservableProperty] private string _label = label;
    public override string ToString() => Label;

    // Updates the list in place. The entry of a value that stays is never replaced, so a list control that shows it keeps
    // its selection. Values nobody uses and no device offers any more are removed only with prune: never while a list
    // control is still committing a selection, which a removal under it would corrupt.
    internal static void Sync(ObservableCollection<TimingDeviceChoice> list, IReadOnlyList<(string Value, string Label)> wanted, bool prune)
    {
        for (var i = list.Count - 1; prune && i >= 0; i--)
        {
            if (!wanted.Any(x => Same(x.Value, list[i].Value))) { list.RemoveAt(i); }
        }
        for (var i = 0; i < wanted.Count; i++)
        {
            if (list.FirstOrDefault(x => Same(x.Value, wanted[i].Value)) is { } existing) { existing.Label = wanted[i].Label; }
            else { list.Insert(Math.Min(i, list.Count), new(wanted[i].Value, wanted[i].Label)); }
        }
    }

    internal static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
