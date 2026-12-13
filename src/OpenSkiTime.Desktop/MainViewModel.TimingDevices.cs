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
        UpdateTimingDeviceChoices();
    }

    private void UpdateTimingDeviceChoices()
    {
        var roles = PrimaryTimingRoles.Concat(BackupTimingRoles).Where(x => x.ShowOwnConnection).ToArray();
        var timys = new List<(string, string)> { ("", AutomaticTimyLabel) };
        timys.AddRange(_connectedTimys.Select(x => (x.InstanceId, x.Label)));
        foreach (var id in roles.Select(x => x.UsbId).Append(ReportDeviceUsbId))
        {
            if (id.Trim().Length != 0 && !timys.Any(x => TimingDeviceChoice.Same(x.Item1, id)))
            { timys.Add((id.Trim(), TimyUsbIds.FallbackLabel(id) + " · not connected")); }
        }
        TimingDeviceChoice.Sync(TimyUsbChoices, timys);

        var ports = _connectedPorts.Select(x => (x.Name, x.Label)).ToList();
        foreach (var port in roles.Select(x => x.Port).Append(ReportDevicePort))
        {
            if (port.Trim().Length != 0 && !ports.Any(x => TimingDeviceChoice.Same(x.Item1, port)))
            { ports.Add((port.Trim(), port.Trim() + " · not present")); }
        }
        TimingDeviceChoice.Sync(TimingPortChoices, ports);
    }

    private sealed class EmptyTimingDeviceCatalog : ITimingDeviceCatalog
    {
        public IReadOnlyList<SerialPortInfo> SerialPorts() => [];
        public IReadOnlyList<TimyUsbDeviceInfo> TimyUsbDevices() => [];
    }
}
