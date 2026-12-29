using CommunityToolkit.Mvvm.ComponentModel;

namespace OpenSkiTime.Desktop;

/// <summary>One entry of a device list in Settings: the stored value (Timy USB ID or COM port) and its operator label.</summary>
public sealed partial class TimingDeviceChoice(string value, string label) : ObservableObject
{
    public string Value { get; } = value;
    [ObservableProperty] private string _label = label;
    public override string ToString() => Label;

    // Keep references for matching devices even when a refresh changes their labels.
    internal static void Sync(ChoiceList<TimingDeviceChoice> list, IReadOnlyList<(string Value, string Label)> wanted, bool prune)
    {
        list.Sync(wanted.Select(item =>
        {
            var choice = list.FirstOrDefault(x => Same(x.Value, item.Value)) ?? new(item.Value, item.Label);
            choice.Label = item.Label;
            return choice;
        }), immediate: prune);
    }

    internal static bool Same(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
}
