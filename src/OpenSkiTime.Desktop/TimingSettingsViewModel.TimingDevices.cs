using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;

namespace OpenSkiTime.Desktop;

// Device lists of Settings → Timing and the timing report device read: the Timys and COM ports this computer has now,
// plus any configured value that is not connected, so a saved choice stays visible and is never cleared by the list.
public sealed partial class TimingSettingsViewModel
{
    internal const string AutomaticTimyLabel = "Automatic · first connected Timy";
    internal ITimingDeviceCatalog DeviceCatalog { get; } = deviceCatalog ?? new EmptyTimingDeviceCatalog();
    private IReadOnlyList<TimyUsbDeviceInfo> _connectedTimys = [];
    internal IReadOnlyList<SerialPortInfo> ConnectedPorts { get; private set; } = [];
    // Whether the listed Timys have been asked for their serial numbers since they were listed, and the latest request.
    private bool _timysIdentified;
    private int _timyIdentification;
    internal Task TimyIdentificationTask { get; private set; } = Task.CompletedTask;
    // The Timys used on this computer, by reported serial number (TimyUsbIdentity). A Timy that does not report the number
    // printed under it gets it from the operator, once. Replaced, never changed: receiving threads read it for names.
    private volatile IReadOnlyDictionary<string, KnownTimy> _knownTimys = new Dictionary<string, KnownTimy>(StringComparer.OrdinalIgnoreCase);
    internal IReadOnlyDictionary<string, KnownTimy> KnownTimys => _knownTimys;
    internal static readonly KnownTimy s_unknownTimy = new();
    private bool _knownTimysChanged;

    /// <summary>The operator's name of a chosen Timy, by its printed number when that is known. Two Timys of one model with the
    /// same printed number keep the number they report beside it.</summary>
    internal string TimyName(string id)
    {
        var timys = _knownTimys;
        if (timys.GetValueOrDefault(id.Trim(), s_unknownTimy).Number is not { Length: > 0 } number) { return TimyUsbIdentity.Name(id); }
        var shared = timys.Count(x => x.Value.Number == number && TimyUsbIdentity.Model(x.Key) == TimyUsbIdentity.Model(id)) > 1;
        return TimyUsbIdentity.Name(id, number) + (shared ? " (HW_SN " + id.Trim().Split('\\')[2] + ")" : "");
    }

    private void SetTimyNumber(string id, string text)
    {
        var number = TimyUsbIdentity.PrintedNumber(text);
        var timy = _knownTimys.GetValueOrDefault(id.Trim(), s_unknownTimy);
        if (!TimyUsbIdentity.IsSerial(id) || timy.IsNumberRead || timy.Number == number) { return; }
        KnowTimys([new(id.Trim(), timy with { Number = number })]);
        Views.Timing.OnTimingSettingChanged();
    }

    private void KnowTimys(IEnumerable<KeyValuePair<string, KnownTimy>> changes)
    {
        var timys = new Dictionary<string, KnownTimy>(_knownTimys, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, timy) in changes) { timys[id] = timy; }
        _knownTimys = timys;
        _knownTimysChanged = true;
    }

    internal void SaveKnownTimys(bool fromClient = false)
    {
        if (!_knownTimysChanged) { return; }
        if (timingPreferencesStore is not null)
        {
            timingPreferencesStore.SaveKnownTimys(_knownTimys);
            if (!fromClient) { Views.Window.RecordDesktopAction("devices.knownTimys"); }
        }
        _knownTimysChanged = false;
    }

    // What the connected Timys reported replaces what was known, a typed number included; what a Timy does not report stays.
    private void LearnFromTimys(bool fromClient)
    {
        var changes = new List<KeyValuePair<string, KnownTimy>>();
        foreach (var x in _connectedTimys.Where(x => x.Serial.Length != 0))
        {
            var known = _knownTimys.GetValueOrDefault(x.Id, s_unknownTimy);
            var timy = ReportedTimy(x, known);
            if (timy != known) { changes.Add(new(x.Id, timy)); }
        }
        if (changes.Count == 0) { return; }
        KnowTimys(changes);
        if (Views.Timing.IsTimingDevicesOpen) { Views.Timing.OnTimingSettingChanged(); return; }
        try { SaveKnownTimys(fromClient); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // saved with the next settings change
    }

    // What is known about a chosen Timy: also one chosen by its USB port, or automatically while it is the only one.
    private KnownTimy KnownTimyOf(string usbId, IReadOnlyList<TimyUsbDeviceInfo> timys)
    {
        var id = usbId.Trim();
        var connected = id.Length == 0 ? (timys.Count == 1 ? timys[0] : null)
            : timys.FirstOrDefault(x => TimingDeviceChoice.Same(x.InstanceId, id) || TimingDeviceChoice.Same(x.Id, id));
        var known = _knownTimys.GetValueOrDefault(connected?.Id ?? id, s_unknownTimy);
        return connected is { Serial.Length: > 0 } ? ReportedTimy(connected, known) : known;
    }

    private static KnownTimy ReportedTimy(TimyUsbDeviceInfo device, KnownTimy known)
    {
        var number = TimyUsbIdentity.PrintedNumber(device.PrintedNumber);
        return new(number.Length == 0 ? known.Number : number, number.Length != 0 || known.IsNumberRead,
            device.Firmware.Length == 0 ? known.Firmware : device.Firmware);
    }

    /// <summary>Timy USB choices: automatic selection, the connected Timys and configured Timys that are not connected.</summary>
    public ChoiceList<TimingDeviceChoice> TimyUsbChoices { get; } = [new("", AutomaticTimyLabel)];
    /// <summary>COM port choices: the ports of this computer and configured ports that are not present.</summary>
    public ChoiceList<TimingDeviceChoice> TimingPortChoices { get; } = [];

    /// <summary>Lists the connected devices again and asks each Timy for its serial number. The question goes through the
    /// one USB helper that a running capture also uses, so it is safe while timing runs.</summary>
    [RelayCommand]
    internal void RefreshTimingDevices()
    {
        ListTimingDevices();
        TimyIdentificationTask = IdentifyTimysAsync();
    }

    // Listing never opens a device.
    internal void ListTimingDevices()
    {
        _timyIdentification++;
        _timysIdentified = false;
        _connectedTimys = DeviceCatalog.TimyUsbDevices();
        ConnectedPorts = DeviceCatalog.SerialPorts();
        UpdateTimingDeviceChoices(prune: true);
    }

    private async Task IdentifyTimysAsync()
    {
        var request = _timyIdentification;
        var timys = await DeviceCatalog.IdentifyTimysAsync(CancellationToken.None);
        if (request != _timyIdentification) { return; } // listed again meanwhile
        RememberTimys(timys);
        UpdateTimingDeviceChoices(); // the new entries first: a list control shows a choice only when it is listed
        ChooseTimysBySerial();
        UpdateTimingDeviceChoices(prune: true);
    }

    // Ask before saving, without changing the open editors. A newer device refresh supersedes this answer.
    internal (int Request, Task<IReadOnlyList<TimyUsbDeviceInfo>> Read) StartClientIdentification(CancellationToken ct)
    {
        var read = DeviceCatalog.IdentifyTimysAsync(ct);
        TimyIdentificationTask = read;
        return (++_timyIdentification, read);
    }

    private static string BySerial(IReadOnlyList<TimyUsbDeviceInfo> timys, string id)
        => timys.FirstOrDefault(x => TimingDeviceChoice.Same(x.InstanceId, id))?.Id ?? id;

    private static bool CanChooseBySerial(IReadOnlyList<TimyUsbDeviceInfo> timys, IEnumerable<string> ids)
    {
        var chosen = ids.Select(id => BySerial(timys, id)).ToArray();
        return !chosen.Any(a => chosen.Any(b => TimyUsbIdentity.IsAmbiguous(a, b)));
    }

    internal TimingRoleConfiguration ResolveClientTimys(int request, TimingRoleConfiguration settings, IReadOnlyList<TimyUsbDeviceInfo> timys)
    {
        if (request != _timyIdentification) { throw new SeriesConflictException(); }
        var useSerial = CanChooseBySerial(timys, settings.Assignments.Where(x => x.Connection.Source == TimingSourceType.TimyUsb)
            .Select(x => x.Connection.UsbId));
        TimingSourceAssignment Resolve(TimingSourceAssignment assignment)
        {
            var connection = assignment.Connection;
            if (connection.Source != TimingSourceType.TimyUsb) { return assignment; }
            var id = connection.UsbId;
            var chosen = useSerial ? BySerial(timys, id) : id;
            var firmware = KnownTimyOf(id, timys).Firmware;
            if (firmware.Length == 0)
            { firmware = TimingDeviceChoice.Same(id, chosen) ? connection.Firmware : TimingConnection.UnknownFirmware; }
            var resolved = connection with { UsbId = chosen, Firmware = firmware };
            return assignment with { Connection = resolved };
        }
        return settings with { Assignments = settings.Assignments.Select(Resolve).ToArray() };
    }

    internal void RememberTimys(IReadOnlyList<TimyUsbDeviceInfo> timys, bool fromClient = false)
    {
        _connectedTimys = timys;
        _timysIdentified = true;
        LearnFromTimys(fromClient);
    }

    // A port choice can follow the device once it reports its serial and all roles remain unambiguous.
    private void ChooseTimysBySerial()
    {
        if (Views.Timing.IsTimingDevicesOpen)
        {
            var roles = AllTimingRoles.ToArray();
            if (CanChooseBySerial(_connectedTimys, roles.Where(x => x.IsTimyUsb).Select(x => x.UsbId)))
            {
                // Rows that share a connection follow their leading row, so their own hidden choice changes with it.
                foreach (var role in roles) { role.UsbId = BySerial(_connectedTimys, role.UsbId); }
            }
        }
        if (!Views.TimingReport.IsReportDeviceReading) { Views.TimingReport.ReportDeviceUsbId = BySerial(_connectedTimys, Views.TimingReport.ReportDeviceUsbId); }
    }

    // Only an explicit refresh can prune immediately. A selection queues the cleanup.
    internal void UpdateTimingDeviceChoices(bool prune = false)
    {
        // Also rows that now share another row's connection: their own choice returns when they stop sharing.
        var roles = AllTimingRoles.ToArray();
        foreach (var role in roles)
        {
            var timy = KnownTimyOf(role.UsbId, _connectedTimys);
            // Text that only differs by spaces is being typed.
            if (role.TimyNumber.Trim() != timy.Number) { role.TimyNumber = timy.Number; }
            role.IsTimyNumberRead = timy.IsNumberRead;
            if (timy.Firmware.Length != 0) { role.Firmware = timy.Firmware; }
            role.IsFirmwareRead = timy.Firmware.Length != 0;
        }
        var timys = new List<(string, string)> { ("", AutomaticTimyLabel) };
        timys.AddRange(_connectedTimys.Select(x => (x.Id, x.Serial.Length == 0 ? x.PortLabel : TimyName(x.Id))));
        foreach (var id in roles.Select(x => x.UsbId).Append(Views.TimingReport.ReportDeviceUsbId))
        {
            if (id.Trim().Length != 0 && !timys.Any(x => TimingDeviceChoice.Same(x.Item1, id)))
            {
                // A Timy chosen by its USB port is still that one when the list names it by its serial number. A serial number
                // can be missed only after the connected Timys have been asked.
                var label = _connectedTimys.FirstOrDefault(x => TimingDeviceChoice.Same(x.InstanceId, id))?.PortLabel
                    ?? (TimyUsbIdentity.IsSerial(id) && !_timysIdentified && _connectedTimys.Count != 0 ? "" : "Not connected · ") + TimyName(id);
                timys.Add((id.Trim(), label));
            }
        }
        TimingDeviceChoice.Sync(TimyUsbChoices, timys, prune);

        var ports = ConnectedPorts.Select(x => (SerialPortNames.Normalize(x.Name), x.Label)).ToList();
        foreach (var port in roles.Select(x => x.Port).Append(Views.TimingReport.ReportDevicePort))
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
