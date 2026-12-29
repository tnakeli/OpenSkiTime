using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class SettingsViewModel
{
    internal TimingReportDefaultsStore ReportDefaultsStore { get; } = reportDefaultsStore ?? new();
    internal FisTimingDeviceCache TimingDeviceCache { get; } = timingDeviceCache ?? new();
    private TimingReportDefaults? _reportDefaults;
    private bool _reportSettingsLoaded;
    public TimingReportDefaults ReportDefaults { get { EnsureReportSettingsLoaded(); return _reportDefaults ?? new(); } }
    [ObservableProperty] private int _selectedSettingsTab;
    [RelayCommand] internal Task ShowTimingReportSettingsAsync() => Views.Navigation.ShowSettingsTabAsync(2);
    public TimingReportPersonEditor ReportDefaultChief { get; } = new();
    public TimingReportPersonEditor ReportDefaultTimekeeper { get; } = new();
    public IReadOnlyList<string> ReportConnectionModes { get; } = ["Cable", "Radio", "LAN", "WLAN", "Mobile", "USB", "Other"];
    public ObservableCollection<TimingReportDeviceEditor> ReportDefaultDevices { get; } =
        [new("Timer A", 1), new("Timer B", 1), new("Start gate", 10, 15), new("Start clock", 0), new("Finish cells A", 20), new("Finish cells B", 20),
            new("Start timer A (optional)", 1), new("Start timer B (optional)", 1)];
    public ObservableCollection<FisTimingDevice> TimingDeviceHomologations { get; } = [];
    [ObservableProperty] private TimingReportDeviceEditor? _selectedReportDefaultDevice;
    [ObservableProperty] private bool _isTimingDeviceLookupBusy;
    [ObservableProperty] private string _timingDeviceCatalogueStatus = "No catalogue downloaded. Equipment can be entered manually.";
    [ObservableProperty] private string _reportDefaultsStatus = "Timing reports use the equipment and officials saved here.";
    [ObservableProperty] private string _reportDefaultConnectionA = "Cable";
    [ObservableProperty] private string _reportDefaultConnectionB = "Cable";
    [ObservableProperty] private string _reportDefaultVoice = "Radio";

    internal void EnsureReportSettingsLoaded()
    {
        if (_reportSettingsLoaded) { return; }
        _reportSettingsLoaded = true;
        try { _reportDefaults = ReportDefaultsStore.Load(); LoadReportDefaultsEditors(_reportDefaults); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DomainValidationException or SeriesConflictException)
        { ReportDefaultsStatus = "Defaults could not be loaded: " + ex.Message; }
        try { if (TimingDeviceCache.Load() is { } catalogue) { ShowTimingDeviceCatalogue(catalogue); } }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or DomainValidationException or SeriesConflictException)
        { TimingDeviceCatalogueStatus = ex.Message; }
    }

    internal void LoadReportDefaultsEditors(TimingReportDefaults d)
    {
        ReportDefaultChief.Load(d.ChiefOfTiming); ReportDefaultTimekeeper.Load(d.Timekeeper);
        var devices = ReportDevices(d);
        for (var i = 0; i < devices.Length; i++) { ReportDefaultDevices[i].Load(devices[i]); }
        ReportDefaultConnectionA = d.ConnectionA; ReportDefaultConnectionB = d.ConnectionB; ReportDefaultVoice = d.Voice;
        SelectedReportDefaultDevice ??= ReportDefaultDevices[0];
    }

    [RelayCommand]
    private void SaveTimingReportDefaults()
    {
        try
        {
            var devices = ReportDefaultDevices.Select(x => x.Values).ToArray();
            var numbers = ReportTimyNumbers();
            for (var i = 0; i < s_reportTimerRows.Length; i++)
            {
                var row = s_reportTimerRows[i];
                if (ReportSerial(row, devices[row], numbers[i], former: numbers[i]) is { } serial) { devices[row] = devices[row] with { Serial = serial }; }
            }
            UseReportDefaults(ReportDefaultsStore.Save(WithReportDevices(new() { ChiefOfTiming = ReportDefaultChief.Values,
                Timekeeper = ReportDefaultTimekeeper.Values, ConnectionA = ReportDefaultConnectionA,
                ConnectionB = ReportDefaultConnectionB, Voice = ReportDefaultVoice }, devices), _reportDefaults));
            Views.Window.RecordDesktopAction("preferences.timingReport");
            LoadReportDefaultsEditors(ReportDefaults);
            ReportDefaultsStatus = "Saved. Timing reports use the equipment and officials from Settings.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DomainValidationException or SeriesConflictException)
        { ReportDefaultsStatus = "Not saved: " + ex.Message; }
    }

    // Report equipment rows that describe a timing device: Timer A and B, and their optional start timers.
    private static readonly int[] s_reportTimerRows = [0, 1, 6, 7];
    internal string[] ConfiguredTimyNumbers { get; set; } = ["", "", "", ""];

    internal (int Row, TimingReportDevice Value)[] TimerEquipmentDrafts()
    {
        if (_reportDefaults is not { } saved) { return []; }
        var devices = ReportDevices(saved);
        return s_reportTimerRows.Select(row => (Row: row, Value: ReportDefaultDevices[row].Values))
            .Where(item => item.Value != devices[item.Row]).ToArray();
    }

    internal bool IsReportEquipmentVisible => Views.Navigation.IsSettingsSection && SelectedSettingsTab == 2 ||
        Views.Navigation.IsRaceSetupSection && Views.RaceSetup.HasSetupCompetition && Views.RaceSetup.SelectedRaceSetupTab == 4;

    // The printed number of the Timy behind each of those rows. The timer is the finish device; a start on another Timy is
    // the start timer. Empty for another source, automatic selection and a Timy whose number is not known.
    internal string[] ReportTimyNumbers()
    {
        static string Timy(TimingRoleEditor? role)
        {
            var own = role is { UsesLeaderConnection: true, Leader: { } leader } ? leader : role;
            return own?.SourceType == TimingSourceType.TimyUsb ? own.UsbId.Trim() : "";
        }
        string Number(string id) => Views.TimingSettings.KnownTimys.GetValueOrDefault(id, TimingSettingsViewModel.s_unknownTimy).Number;
        string start = Timy(Views.TimingSettings.TimingStartRole), finish = Timy(Views.TimingSettings.TimingFinishRole);
        string backupStart = Timy(Views.TimingSettings.BackupTimingRoles.FirstOrDefault(x => x.Role == TimingRole.BackupStart)),
            backupFinish = Timy(Views.TimingSettings.BackupTimingRoles.FirstOrDefault(x => x.Role == TimingRole.BackupFinish));
        return [Number(finish), Number(backupFinish), start == finish ? "" : Number(start), backupStart == backupFinish ? "" : Number(backupStart)];
    }

    private static bool IsReportDeviceEntered(TimingReportDevice device) => device.Brand.Length + device.Model.Length + device.Homologation.Length != 0;

    // The serial number a timer row should have, or null to keep its own: a Timy newly chosen or numbered replaces it, and
    // equipment entered without a serial number gets it. An unused start timer row stays empty, so it is not reported.
    private static string? ReportSerial(int row, TimingReportDevice device, string number, string former)
        => number.Length == 0 || device.Serial == number ? null
            : (number != former && (row < 6 || IsReportDeviceEntered(device) || device.Serial.Length != 0)) || (device.Serial.Length == 0 && IsReportDeviceEntered(device)) ? number : null;

    /// <summary>Fills the printed numbers of the chosen Timys in the saved report equipment, once per change, so a number the
    /// operator enters there stays. Returns what to tell the operator.</summary>
    internal string UseTimyNumbersInReport(bool fromClient)
    {
        var numbers = ReportTimyNumbers();
        if (numbers.SequenceEqual(ConfiguredTimyNumbers)) { return ""; }
        if (numbers.All(string.IsNullOrEmpty)) { ConfiguredTimyNumbers = numbers; return ""; }
        EnsureReportSettingsLoaded();
        if (_reportDefaults is not { } saved) { return ""; } // unreadable defaults are not replaced
        var devices = ReportDevices(saved);
        var before = s_reportTimerRows.Select(x => devices[x]).ToArray();
        var filled = new List<int>();
        var skipped = new List<string>();
        for (var i = 0; i < s_reportTimerRows.Length; i++)
        {
            var row = s_reportTimerRows[i];
            if (ReportSerial(row, devices[row], numbers[i], ConfiguredTimyNumbers[i]) is not { } serial) { continue; }
            // A hidden report draft belongs to the operator. Leave that row unchanged both on disk and on screen.
            if (fromClient && ReportDefaultDevices[row].Values != devices[row])
            {
                skipped.Add(ReportDefaultDevices[row].Label);
                continue;
            }
            // A Timy that moves between A and B takes its model and homologation along.
            devices[row] = before.FirstOrDefault(x => x.Serial == serial) ?? devices[row] with { Serial = serial };
            filled.Add(row);
        }
        if (filled.Count != 0)
        {
            try
            {
                var defaults = ReportDefaultsStore.Save(WithReportDevices(saved, devices), saved);
                if (fromClient)
                {
                    // The client claim covers the local preferences. Never queue a desktop save into the event.
                    _reportDefaults = defaults;
                    Views.TimingReport.ApplyClientDefaults(defaults);
                }
                else
                {
                    UseReportDefaults(defaults);
                    Views.Window.RecordDesktopAction("preferences.reportDevices");
                }
            }
            // The timing settings themselves are saved; the next change tries this again.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DomainValidationException or SeriesConflictException)
            { return " Timing report equipment was not updated: " + ex.Message; }
            // Only these rows: other equipment and people may be half edited.
            foreach (var row in filled) { ReportDefaultDevices[row].Load(devices[row]); }
        }
        if (skipped.Count != 0)
        {
            ReportDefaultsStatus = $"Check the serial number for {string.Join(", ", skipped)}. Unsaved equipment changes were kept.";
            Views.Window.SetStatus(ReportDefaultsStatus);
        }
        ConfiguredTimyNumbers = numbers;
        return filled.Count == 0 ? "" : " Timing report equipment: " + string.Join(", ", filled.Select(x => ReportDefaultDevices[x].Label.Replace(" (optional)", "", StringComparison.Ordinal)
            + " serial " + devices[x].Serial)) + ". Check its model and homologation in the Timing report tab.";
    }

    private void UseReportDefaults(TimingReportDefaults defaults)
    {
        _reportDefaults = defaults;
        Views.TimingReport.ApplyOperatorDefaults(defaults);
    }

    // The equipment in the order of ReportDefaultDevices.
    internal static TimingReportDevice[] ReportDevices(TimingReportDefaults d)
        => [d.TimerA, d.TimerB, d.StartDevice, d.StartClock, d.FinishCellsA, d.FinishCellsB, d.TimerStartA ?? new(), d.TimerStartB ?? new()];

    internal static TimingReportDefaults WithReportDevices(TimingReportDefaults defaults, TimingReportDevice[] d) => defaults with
    {
        TimerA = d[0], TimerB = d[1], StartDevice = d[2], StartClock = d[3], FinishCellsA = d[4], FinishCellsB = d[5],
        TimerStartA = OptionalReportDevice(d[6]), TimerStartB = OptionalReportDevice(d[7])
    };

    private static TimingReportDevice? OptionalReportDevice(TimingReportDevice value)
        => value.Brand.Length + value.Model.Length + value.Serial.Length + value.Homologation.Length == 0 ? null : value;

    [RelayCommand]
    private async Task RefreshTimingDeviceHomologationsAsync()
    {
        if (IsTimingDeviceLookupBusy) { return; }
        IsTimingDeviceLookupBusy = true;
        try
        {
            var devices = await new FisTimingDeviceClient(Views.RaceSetup.InformationHttp).GetAsync(Views.Competitors.FisStore.ReadApiKey() ?? "");
            var catalogue = new FisTimingDeviceCatalogue(DateTimeOffset.UtcNow, devices.ToArray());
            TimingDeviceCache.Save(catalogue); ShowTimingDeviceCatalogue(catalogue);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DomainValidationException
            or HttpRequestException or OperationCanceledException or PlatformNotSupportedException)
        { TimingDeviceCatalogueStatus = ex is OperationCanceledException ? "Lookup timed out. Cached equipment is still available." : ex.Message; }
        finally { IsTimingDeviceLookupBusy = false; }
    }

    internal void ShowTimingDeviceCatalogue(FisTimingDeviceCatalogue catalogue)
    {
        TimingDeviceHomologations.Clear();
        foreach (var device in catalogue.Devices) { TimingDeviceHomologations.Add(device); }
        foreach (var editor in ReportDefaultDevices) { editor.SetCatalogue(catalogue.Devices, catalogue.RetrievedAt); }
        TimingDeviceCatalogueStatus = $"{catalogue.Devices.Length} homologations cached · {catalogue.RetrievedAt:yyyy-MM-dd HH:mm} UTC. Check validity for the race season.";
    }

    internal TimingReportDefaults? LoadedReportDefaults => _reportDefaults;

    internal void SaveClientReportDefaults(TimingReportDefaults defaults, TimingReportDefaults? expected)
    {
        _reportDefaults = ReportDefaultsStore.Save(defaults, expected);
        LoadReportDefaultsEditors(_reportDefaults);
        Views.TimingReport.ApplyClientDefaults(_reportDefaults);
    }
}
