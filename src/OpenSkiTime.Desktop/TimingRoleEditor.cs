using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// One editable timing role row in Settings: Role -> Source -> Connection -> Channel.
// Only the connection fields of the chosen source are shown and used. Rows other than Start / B Clock Start default
// to the connection of their group's leading row, so a shared device is entered once and each row adds only its channel
// (and its ALGE Results device ID, when it is another MT1 of the same account). Hand clock rows have no leading row.
public sealed partial class TimingRoleEditor : ObservableObject
{
    private string _port = "";
    private string _usbId = "";

    public TimingRoleEditor(TimingRole role, TimingRoleEditor? leader = null)
    {
        Role = role;
        Leader = leader;
        Sources = (role.IsBackup ? TimingSourceTypes.Backup : role.IsHand ? TimingSourceTypes.Hand : TimingSourceTypes.Primary)
            .Select(TimingSourceTypes.Label).ToArray();
        _source = Sources[0];
        _usesLeaderConnection = leader is not null;
        if (leader is not null) { leader.PropertyChanged += OnLeaderChanged; leader.LeaderDeviceChanged += OnLeaderDeviceChanged; TakeLeaderDevice(""); }
    }

    /// <summary>The device channels a role can use, C0–C8.</summary>
    public static IReadOnlyList<int> Channels { get; } = [.. Enumerable.Range(0, 9)];
    public TimingRole Role { get; }
    public TimingRoleEditor? Leader { get; }
    public string Label => Role.Label;
    public IReadOnlyList<string> Sources { get; }
    public bool HasLeader => Leader is not null;
    public string SameConnectionLabel => Leader is null ? "" : "Same as " + Leader.Label;
    public string LeaderSourceLabel => Leader?.Source ?? "";

    [ObservableProperty] private string _source;
    [ObservableProperty] private bool _usesLeaderConnection;
    [ObservableProperty] private int _channel;
    // Empty while the version is not known.
    [ObservableProperty] private string _firmware = "";
    [ObservableProperty] private bool _isFirmwareRead; // reported by the Timy, so it is not typed
    [ObservableProperty] private int _baudRate = 38400;
    [ObservableProperty] private string _algeDeviceId = "";
    [ObservableProperty] private string _algeUsername = "";
    // Latest signals of this row's device per channel while timing is connected, e.g. "C0 20:46:44.07 · ●C1 20:47:01.33".
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowSignalText))] private string _signalText = "";
    // Why this row's device is not received in Settings; empty while it is.
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasSignalProblem), nameof(ShowSignalText))] private string _signalProblem = "";
    public bool HasSignalProblem => SignalProblem.Length != 0;
    public bool ShowSignalText => !HasSignalProblem || SignalText.Length != 0;
    [ObservableProperty] private string _replayPath = "";

    // A device list control must not clear the configured Timy. Timy IDs are case-insensitive.
    public string UsbId
    {
        get => _usbId;
        set { if (value is not null && SetProperty(ref _usbId, TimyUsbIds.Normalize(value))) { OnPropertyChanged(nameof(HasTimyNumber)); } }
    }

    // The number printed under the chosen Timy. It belongs to the Timy, so every row with that Timy shows the same one
    // (TimingSettingsViewModel.TimingDevices). It is typed only for a Timy that does not report it.
    [ObservableProperty] private string _timyNumber = "";
    [ObservableProperty] private bool _isTimyNumberRead;
    public bool HasTimyNumber => IsTimyUsb && TimyUsbIdentity.IsSerial(UsbId);

    // A port list control must not clear the configured port.
    public string Port
    {
        get => _port;
        set { if (value is not null) { SetProperty(ref _port, SerialPortNames.Normalize(value)); } }
    }
    public TimingSourceType? SourceType => TimingSourceTypes.Parse(Source);
    public TimingSourceType? EffectiveSourceType => UsesLeaderConnection && Leader is not null ? Leader.EffectiveSourceType : SourceType;
    public bool ShowOwnConnection => !UsesLeaderConnection || Leader is null;
    public bool ShowsLeaderConnection => !ShowOwnConnection;
    public bool IsTimyUsb => ShowOwnConnection && SourceType == TimingSourceType.TimyUsb;
    public bool IsSerial => ShowOwnConnection && SourceType == TimingSourceType.Mt1Serial;
    public bool IsReplay => ShowOwnConnection && SourceType == TimingSourceType.ReplayFile;
    public bool IsSimulator => ShowOwnConnection && SourceType == TimingSourceType.Simulator;
    // ALGE Results device IDs belong to each role, also when the account connection is shared.
    public bool IsAlgeResults => EffectiveSourceType == TimingSourceType.AlgeResults;
    public bool IsOwnAlgeResults => ShowOwnConnection && SourceType == TimingSourceType.AlgeResults;
    // Devices of this row's ALGE Results account, once fetched. The ID can still be typed when no list is available.
    public ObservableCollection<AlgeResultsDevice> AlgeDevices { get; } = [];
    public bool ShowAlgeDeviceList => IsAlgeResults && AlgeDevices.Count != 0;
    public bool ShowAlgeDeviceText => IsAlgeResults && AlgeDevices.Count == 0;
    public AlgeResultsDevice? SelectedAlgeDevice
    {
        get => AlgeDevices.FirstOrDefault(x => x.Id == AlgeDeviceId.Trim());
        set { if (value is not null) { AlgeDeviceId = value.Id; } }
    }

    private static AlgeResultsDevice Unlisted(string id) => new(id, "not in account list", "");

    public void SetAlgeDevices(IReadOnlyList<AlgeResultsDevice> devices)
    {
        ArgumentNullException.ThrowIfNull(devices);
        var list = devices.ToList();
        // Keep a configured ID visible even when the account no longer lists it.
        if (AlgeDeviceId.Trim().Length != 0 && list.Count != 0 && !list.Any(x => x.Id == AlgeDeviceId.Trim()))
        { list.Add(Unlisted(AlgeDeviceId.Trim())); }
        // A former unlisted ID stays in the list until its devices change. It is no longer wanted once another device is
        // chosen, but the list control is then still committing that choice, and a removal under it closes the program.
        if (AlgeDevices.Where(x => x != Unlisted(x.Id) || list.Contains(x)).SequenceEqual(list)) { return; }
        AlgeDevices.Clear(); foreach (var device in list) { AlgeDevices.Add(device); }
        OnPropertyChanged(nameof(ShowAlgeDeviceList)); OnPropertyChanged(nameof(ShowAlgeDeviceText)); OnPropertyChanged(nameof(SelectedAlgeDevice));
    }

    partial void OnAlgeDeviceIdChanged(string? oldValue, string newValue)
    {
        OnPropertyChanged(nameof(SelectedAlgeDevice));
        LeaderDeviceChanged?.Invoke(oldValue ?? "", newValue);
    }

    partial void OnSourceChanged(string value) => NotifyConnection();
    partial void OnUsesLeaderConnectionChanged(bool value) { NotifyConnection(); TakeLeaderDevice(""); }

    // Raised with the former and the new MT1 of a leading row.
    private event Action<string, string>? LeaderDeviceChanged;

    // "Same as Start" means the same MT1 too, until another MT1 of the account is chosen in this row: a row without a
    // device, or with the one its leading row had, takes the leading row's device.
    private void OnLeaderDeviceChanged(string former, string current) => TakeLeaderDevice(former);

    private void TakeLeaderDevice(string former)
    {
        if (Leader is null || !UsesLeaderConnection || !IsAlgeResults) { return; }
        if (AlgeDeviceId.Trim().Length == 0 || AlgeDeviceId.Trim() == former.Trim()) { AlgeDeviceId = Leader.AlgeDeviceId.Trim(); }
    }

    private void OnLeaderChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(EffectiveSourceType)) { TakeLeaderDevice(""); }
        if (e.PropertyName is nameof(Source) or nameof(EffectiveSourceType))
        { OnPropertyChanged(nameof(IsAlgeResults)); OnPropertyChanged(nameof(ShowAlgeDeviceList)); OnPropertyChanged(nameof(ShowAlgeDeviceText)); OnPropertyChanged(nameof(EffectiveSourceType)); OnPropertyChanged(nameof(LeaderSourceLabel)); }
    }

    private void NotifyConnection()
    {
        foreach (var name in new[] { nameof(SourceType), nameof(EffectiveSourceType), nameof(ShowOwnConnection), nameof(ShowsLeaderConnection),
            nameof(IsTimyUsb), nameof(HasTimyNumber), nameof(IsSerial), nameof(IsReplay), nameof(IsSimulator), nameof(IsAlgeResults), nameof(IsOwnAlgeResults), nameof(ShowAlgeDeviceList), nameof(ShowAlgeDeviceText) }) { OnPropertyChanged(name); }
    }

    public void Detach() { if (Leader is not null) { Leader.PropertyChanged -= OnLeaderChanged; Leader.LeaderDeviceChanged -= OnLeaderDeviceChanged; } }

    // The connection this row would use on its own. Fields that do not belong to the source are normalized.
    public TimingConnection OwnConnection()
    {
        var source = SourceType ?? throw new DomainValidationException($"{Label}: choose a timing source.");
        return new TimingConnection(source)
        {
            UsbId = source == TimingSourceType.TimyUsb ? UsbId.Trim() : "",
            Firmware = source == TimingSourceType.TimyUsb && Firmware.Trim().Length != 0 ? Firmware.Trim() : TimingConnection.UnknownFirmware,
            Port = source == TimingSourceType.Mt1Serial ? Port.Trim() : "",
            BaudRate = source == TimingSourceType.Mt1Serial ? BaudRate : 38400,
            AlgeDeviceId = source == TimingSourceType.AlgeResults ? AlgeDeviceId.Trim() : "",
            AlgeUsername = source == TimingSourceType.AlgeResults ? AlgeUsername.Trim() : "",
            ReplayPath = source == TimingSourceType.ReplayFile ? ReplayPath.Trim() : ""
        };
    }

    public TimingConnection ToConnection()
    {
        if (!UsesLeaderConnection || Leader is null) { return OwnConnection(); }
        var shared = Leader.ToConnection();
        return shared with { AlgeDeviceId = shared.Source == TimingSourceType.AlgeResults ? AlgeDeviceId.Trim() : "" };
    }

    public TimingSourceAssignment ToAssignment() => new(Role, ToConnection(), Channel);

    public void Load(TimingSourceAssignment assignment)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        var c = assignment.Connection;
        Source = Sources.Contains(c.SourceLabel) ? c.SourceLabel : Sources[0];
        UsbId = c.UsbId; Firmware = c.Firmware == TimingConnection.UnknownFirmware ? "" : c.Firmware; Port = c.Port; BaudRate = c.BaudRate;
        AlgeDeviceId = c.AlgeDeviceId; AlgeUsername = c.AlgeUsername; ReplayPath = c.ReplayPath; Channel = assignment.Channel;
        if (Leader is not null)
        {
            var leader = Leader.ToConnection() with { AlgeDeviceId = "" };
            UsesLeaderConnection = SourceType is not null && OwnConnection() with { AlgeDeviceId = "" } == leader;
            TakeLeaderDevice(""); // saved before a device was chosen for this row
        }
    }
}
