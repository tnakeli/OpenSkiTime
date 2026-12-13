using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Devices;

namespace OpenSkiTime.Desktop;

// Device lists of Settings → Timing and the timing report device read: the Timys and COM ports this computer has now,
// plus any configured value that is not connected, so a saved choice stays visible and is never cleared by the list.
public sealed partial class MainViewModel
{
    internal const string AutomaticTimyLabel = "Automatic · first connected Timy";
    private readonly ITimingDeviceCatalog _deviceCatalog = deviceCatalog ?? new EmptyTimingDeviceCatalog();
    private IReadOnlyList<TimyUsbDeviceInfo> _connectedTimys = [];
    private IReadOnlyList<SerialPortInfo> _connectedPorts = [];

    /// <summary>Timy USB choices: automatic selection, the connected Timys and configured Timys that are not connected.</summary>
    public ObservableCollection<TimingDeviceChoice> TimyUsbChoices { get; } = [new("", AutomaticTimyLabel)];
    /// <summary>COM port choices: the ports of this computer and configured ports that are not present.</summary>
    public ObservableCollection<TimingDeviceChoice> TimingPortChoices { get; } = [];

    /// <summary>Lists the connected devices again. Listing never opens a device, so it is safe while timing runs.</summary>
    [RelayCommand]
    private void RefreshTimingDevices()
    {
        _connectedTimys = _deviceCatalog.TimyUsbDevices();
        _connectedPorts = _deviceCatalog.SerialPorts();
        UpdateTimingDeviceChoices(prune: true);
    }

    // Without prune (a value changed, possibly inside a list control's selection), entries are only added or renamed.
    private void UpdateTimingDeviceChoices(bool prune = false)
    {
        // Also rows that now share another row's connection: their own choice returns when they stop sharing.
        var roles = PrimaryTimingRoles.Concat(BackupTimingRoles).ToArray();
        var timys = new List<(string, string)> { ("", AutomaticTimyLabel) };
        timys.AddRange(_connectedTimys.Select(x => (x.InstanceId, x.Label)));
        foreach (var id in roles.Select(x => x.UsbId).Append(ReportDeviceUsbId))
        {
            if (id.Trim().Length != 0 && !timys.Any(x => TimingDeviceChoice.Same(x.Item1, id)))
            { timys.Add((id.Trim(), "Not connected · " + TimyUsbIds.FallbackLabel(id))); }
        }
        TimingDeviceChoice.Sync(TimyUsbChoices, timys, prune);

        var ports = _connectedPorts.Select(x => (SerialPortNames.Normalize(x.Name), x.Label)).ToList();
        foreach (var port in roles.Select(x => x.Port).Append(ReportDevicePort))
        {
            if (port.Trim().Length != 0 && !ports.Any(x => TimingDeviceChoice.Same(x.Item1, port)))
            { ports.Add((SerialPortNames.Normalize(port), "Not present · " + SerialPortNames.Normalize(port))); }
        }
        TimingDeviceChoice.Sync(TimingPortChoices, ports, prune);
    }

    private sealed class EmptyTimingDeviceCatalog : ITimingDeviceCatalog
    {
        public IReadOnlyList<SerialPortInfo> SerialPorts() => [];
        public IReadOnlyList<TimyUsbDeviceInfo> TimyUsbDevices() => [];
    }
}
