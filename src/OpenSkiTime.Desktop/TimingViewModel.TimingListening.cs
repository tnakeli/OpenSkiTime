using System.ComponentModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// There is no connect step. The open view decides what is received:
// - Timing (with a run): impulses are received, journalled and timed. Leaving the view stops it, so no impulse is ever
//   attributed without the operator seeing it.
// - Settings → Timing devices: signals are only shown. Settings can always be edited and take effect at once.
// - Any other view: nothing is received.
// Every change goes through one serialized chain, so a device is always released before it is opened again.
public sealed partial class TimingViewModel
{
    internal const int TimingDevicesTab = 1;
    private static readonly TimeSpan s_settingsDelay = TimeSpan.FromMilliseconds(700);
    private CaptureService? _capture;
    internal CaptureService Capture => _capture ??= CreateCaptureService();

    private CaptureService CreateCaptureService()
    {
        var service = new CaptureService(workspace, Views.Window.Clock, OpenCaptureSource);
        service.BackupStatusChanged += RefreshBackupClockStatus;
        service.BackupRunChanged += RefreshBackupMonitor;
        service.HandStatusChanged += RefreshHandClockStatus;
        service.HandClosed += role => _handSimulators.Remove(role);
        service.CompetitionUpdated += ShowTimingCompetition;
        service.WaitingForMemory += waiting =>
        {
            if (waiting) { Views.Window.SetStatus(DeviceMemoryWaitMessage); }
            else if (Views.Window.StatusMessage == DeviceMemoryWaitMessage) { Views.Window.SetStatus(""); }
        };
        return service;
    }

    private ITimingSource OpenCaptureSource(TimingCaptureSource device, AuxiliaryTimingRole? role)
    {
        SimulatorTimingSource Simulator() => role switch
        {
            null => _simulator = new(),
            AuxiliaryTimingRole.B => _backupSimulator = new(),
            _ => _handSimulators[role.Value] = new()
        };
        Views.Control.CheckReportEndpoint(device.Options);
        if (device.SavedCredentialsOnly) { CheckClientReplay(device.Connection); }
        // Client connections cannot consume a password being edited, change Remember or touch the operator's session cache.
        return TimingSourceFactory.Create(device.Connection, device.Options, TimingHttp,
            device.SavedCredentialsOnly ? SavedAlgePassword : Views.TimingSettings.AlgePassword,
            Views.TimingSettings.TimyName, Simulator, live: true);
    }

    private bool _clientSignalMonitor;
    internal TimingSignalMonitor? SignalMonitor { get; private set; }
    // B Clock devices are monitored and released on their own, so a slow B never delays A.
    internal TimingSignalMonitor? BackupSignalMonitor { get; private set; }
    private string _signalMonitorKey = "";
    // What the monitors read for each role, and why a role's device is not opened. Both are shown in the role's row.
    private readonly Dictionary<TimingRole, (TimingSignalMonitor Monitor, int Input)> _signalMonitorInputs = [];
    private readonly Dictionary<TimingRole, string> _signalMonitorProblems = [];
    private readonly Dictionary<TimingRole, string> _signalMonitorOpenProblems = [];
    private DispatcherTimer? _signalMonitorTimer;
    private DispatcherTimer? _timingSettingsTimer;
    internal bool TimingConfigured { get; set; }
    internal bool LoadingTimingSettings { get; set; }
    private bool _timingSettingsChanged;
    internal bool OpeningTimingRun { get; private set; }
    private bool _timingListeningEnded;
    private long _timingRetryAt = long.MaxValue;

    // Why nothing is received in the open Timing view; empty while timing works.
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTimingProblem))]
    private string _timingProblem = "";
    [ObservableProperty] private bool _canSetTrainingAside;
    // Whether the shown device settings are in use, or what is wrong with them.
    [ObservableProperty] private string _timingSettingsStatus = "";
    public bool HasTimingProblem => TimingProblem.Length > 0;
    internal Task TimingListeningTask { get; private set; } = Task.CompletedTask;
    internal bool IsTimingDevicesOpen => Views.Navigation.IsSettingsSection && Views.Settings.SelectedSettingsTab == TimingDevicesTab;

    internal void UpdateTimingListening()
    {
        if (!_timingListeningEnded) { TimingListeningTask = UpdateTimingListeningAsync(TimingListeningTask); }
    }

    private async Task UpdateTimingListeningAsync(Task previous)
    {
        await previous;
        if (_timingListeningEnded) { return; }
        try
        {
            if (!IsTimingDevicesOpen)
            {
                _clientSignalMonitor = false;
                CommitTimingSettings();
                await StopSignalMonitorAsync();
            }
            if (!Views.Navigation.IsTimingSection && Capture.HasLiveClocks) { await StopTimingAsync(leaving: true); }
            if (Views.Navigation.IsTimingSection && !OpeningTimingRun && !Views.Control.ChangingEventFromClient) { await StartTimingAsync(); }
            if (IsTimingDevicesOpen)
            {
                if (Views.Control.ChangingEventFromClient) { _clientSignalMonitor = true; }
                TimingConfigured = true; // the shown devices are the ones in use
                Views.TimingSettings.RefreshAlgeDriver();
                Views.TimingSettings.RefreshTimingDevices();
                _timingSettingsChanged |= Views.TimingSettings.HasTimingMigrationNotes; // reviewed here, stored on leaving the tab
                await RefreshSignalMonitorAsync();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The chain must survive any failure (for example of the password store): the next view change tries again.
            SetTimingProblem("Timing could not start. Check the device settings.");
            Views.Window.SetStatus("The timing devices could not be opened or released: " + ex.Message, error: true);
        }
    }

    // Receives timing for the open run. Never throws: whatever prevents it is shown in the view and can be corrected there
    // or in Settings.
    internal async Task StartTimingAsync()
    {
        if (TimingList is null || IsTimingBusy || workspace.Timing is not { } timing) { return; }
        _timingRetryAt = long.MaxValue;
        if (timing.IsActive && !timing.IsStopping) { SetTimingProblem(""); return; }
        if (!TimingConfigured) { SetTimingProblem("No timing devices are chosen yet. Choose them in Timing devices."); return; }
        IsTimingBusy = true;
        try
        {
            Views.Competitors.EnsureDeskClean();
            if (!DateOnly.TryParseExact(TimingDeviceDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            { throw new DomainValidationException("Device date must use YYYY-MM-DD."); }
            var settings = Views.TimingSettings.CaptureConfiguration();
            var result = await Capture.StartAsync(TimingList.Id, date, settings, FollowTimingOrder);
            SetTimingProblem(result.Problem, result.CanSetAside);
            if (result.RetryAfter is { } delay) { RetryTimingLater(delay); }
            if (!result.Started) { return; }
            ConfigureTimingCheckpoints();
            RefreshTiming();
            Views.Window.SetStatus("Timing is on HOLD. Check the race, then resume each timing position before assigning impulses." + result.IntermediateNote);
            Views.TimingSettings.HintAlgeDriverWhenMissing(settings.Configuration.Assignments.Select(x => x.Connection.Source));
        }
        catch (DomainValidationException ex) { SetTimingProblem(ex.Message); }
        catch (Exception ex) when (ex is SeriesFileException or SeriesConflictException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetTimingProblem(ex is SeriesFileException or SeriesConflictException ? ex.Message : "Timing could not start. Check the device settings.");
            RetryTimingLater();
        }
        finally { IsTimingBusy = false; }
    }

    internal async Task StopTimingAsync(bool leaving = false)
    {
        if (!Capture.HasLiveClocks) { return; }
        _timingRetryAt = long.MaxValue;
        IsTimingBusy = true;
        try
        {
            await Views.Window.GuardAsync(async () =>
            {
                var onCourse = await Capture.StopAsync();
                if (leaving && onCourse > 0)
                { Views.Window.SetStatus($"Timing is off: {onCourse} competitor(s) on course. Impulses are not received until Timing is open again.", error: true); }
            });
            RefreshTiming();
            if (workspace.Timing?.IsActive == true) { RetryTimingLater(); }
        }
        finally { IsTimingBusy = false; }
    }

    private void RetryTimingLater(TimeSpan? delay = null) => _timingRetryAt = Environment.TickCount64 + (long)(delay ?? CaptureService.RetryDelay).TotalMilliseconds;

    internal void RetryTimingStart()
    {
        if (!Views.Navigation.IsTimingSection || Environment.TickCount64 < _timingRetryAt) { return; }
        _timingRetryAt = long.MaxValue;
        UpdateTimingListening();
    }

    private void SetTimingProblem(string text, bool canSetAside = false)
    {
        TimingProblem = text;
        CanSetTrainingAside = canSetAside;
    }

    // Training times stay unchanged with the earlier start list revision; real timing continues on a new one.
    [RelayCommand]
    private async Task SetTrainingAsideAsync()
    {
        if (!CanSetTrainingAside || TimingList is not { } list || TimingCompetition is not { } competition) { return; }
        var run = TimingRun;
        var saved = false;
        await Views.Window.GuardAsync(async () =>
        {
            Views.Competitors.EnsureDeskClean();
            await TimingListeningTask;
            if (Views.Series.CurrentSeries is not { } current) { return; }
            await workspace.SetTrainingAsideAsync(list.Id, current.Revision, Command());
            saved = true;
        });
        if (saved) { await OpenTimingRunAsync(new(competition, run)); }
    }

    [RelayCommand]
    internal Task ShowTimingDevicesAsync() => Views.Navigation.ShowSettingsTabAsync(TimingDevicesTab);

    // Edited device settings are used at once. Typing is collected for a moment, so a half-typed port is not opened.
    internal void OnTimingSettingChanged()
    {
        if (LoadingTimingSettings) { return; }
        TimingConfigured = true;
        _timingSettingsChanged = true;
        StartTimingSettingsTimer();
    }

    // A corrected password opens the account again. Passwords are never part of the monitor key.
    internal void OnAlgePasswordChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AlgeAccountEditor.Password) || sender is not AlgeAccountEditor { Password.Length: > 0 }) { return; }
        _clientSignalMonitor = false;
        _signalMonitorKey = "";
        StartTimingSettingsTimer();
    }

    private void StartTimingSettingsTimer()
    {
        _timingSettingsTimer ??= new DispatcherTimer(s_settingsDelay, DispatcherPriority.Background, DesktopFailures.TimerTick(() =>
        {
            CommitTimingSettings();
            if (IsTimingDevicesOpen) { UpdateTimingListening(); }
        }));
        _timingSettingsTimer.Stop();
        _timingSettingsTimer.Start();
    }

    private void CommitTimingSettings()
    {
        _timingSettingsTimer?.Stop();
        if (_timingSettingsChanged) { SaveTimingSettings(); }
    }

    // Saves valid settings on this computer. Invalid ones stay on screen with the reason and keep the last saved file.
    internal bool SaveTimingSettings()
    {
        _timingSettingsChanged = false;
        try
        {
            // What is known about a Timy belongs to the Timy, not to a role: it is saved also while the roles are incomplete.
            Views.TimingSettings.SaveKnownTimys();
            var configuration = Views.TimingSettings.CurrentTimingConfiguration();
            configuration.Validate();
            if (timingPreferencesStore is not null)
            {
                timingPreferencesStore.Save(configuration, Views.TimingSettings.SavedTimingPreferences);
                Views.TimingSettings.SavedTimingPreferences = configuration;
                Views.Window.RecordDesktopAction("devices.configuration");
            }
            Views.TimingSettings.TimingSettingsNotSaved = false;
            Views.TimingSettings.TimingMigrationNotes = "";
            TimingSettingsSaved();
            return true;
        }
        catch (SeriesConflictException)
        {
            Views.TimingSettings.TimingSettingsNotSaved = true;
            TimingSettingsStatus = "Not saved · Device settings changed in another window. Reopen OpenSkiTime to load them.";
            return false;
        }
        catch (Exception ex) when (ex is DomainValidationException or IOException or UnauthorizedAccessException)
        {
            Views.TimingSettings.TimingSettingsNotSaved = true;
            TimingSettingsStatus = "Not saved · " + ex.Message;
            return false;
        }
    }

    private void TimingSettingsSaved(bool fromClient = false)
    {
        TimingSettingsStatus = "Timing settings saved on this computer." + Views.Settings.UseTimyNumbersInReport(fromClient);
        RefreshBackupClockStatus();
        RefreshHandClockStatus();
    }

    internal static bool IsTimingSetting(string? property) => property is nameof(TimingRoleEditor.Source) or nameof(TimingRoleEditor.UsesLeaderConnection)
        or nameof(TimingRoleEditor.Channel) or nameof(TimingRoleEditor.UsbId) or nameof(TimingRoleEditor.Firmware) or nameof(TimingRoleEditor.Port)
        or nameof(TimingRoleEditor.BaudRate) or nameof(TimingRoleEditor.AlgeDeviceId) or nameof(TimingRoleEditor.AlgeUsername) or nameof(TimingRoleEditor.ReplayPath);

    private async Task RefreshSignalMonitorAsync()
    {
        // The B Clock releases its devices on its own, and a capture that is still saving its last input keeps them. Waiting
        // here would also hold up the return to Timing, so look again shortly.
        if (!BackupClockTask.IsCompleted || !HandClockTask.IsCompleted || workspace.Timing?.IsActive == true || workspace.Auxiliary?.IsActive == true) { await StopSignalMonitorAsync(); StartTimingSettingsTimer(); return; }
        var problems = new Dictionary<TimingRole, string>();
        var sources = new List<TimingCaptureSource>();
        var backup = new List<TimingCaptureSource>();
        var hand = new List<TimingCaptureSource>();
        var date = DateOnly.FromDateTime(DateTime.Today);
        // Settings that cannot be used are reported in the rows they concern, and only those devices are not opened.
        void Add(IEnumerable<TimingRoleEditor> roles, List<TimingCaptureSource> devices, Func<TimingRoleConfiguration, IEnumerable<TimingCaptureSource>> capture)
        {
            var rows = roles.Select(x => x.Role).ToArray();
            if (rows.Length == 0) { return; }
            try { devices.AddRange(capture(Views.TimingSettings.CurrentTimingConfiguration())); }
            catch (DomainValidationException ex) { foreach (var role in rows) { problems[role] = ex.Message; } }
        }
        Add(Views.TimingSettings.PrimaryTimingRoles, sources, configuration =>
        {
            new TimingRoleConfiguration(configuration.Assignments.Where(x => x.Role.IsPrimary).ToArray()).Validate();
            return configuration.PrimaryCapture(date, DateTimeOffset.UtcNow, "monitor");
        });
        // A B Clock that is not independent of primary timing is not opened. Hand clock settings never keep it from being shown.
        Add(Views.TimingSettings.BackupTimingRoles, backup, configuration =>
        {
            configuration.WithoutHandClocks().Validate();
            return configuration.BackupCapture(date, DateTimeOffset.UtcNow, "monitor");
        });
        // The monitor opens every device at once: a hand clock that shares a device with another role is not opened. As in
        // Timing, each hand clock is checked on its own, so a wrong setting of one never hides the other.
        foreach (var role in Views.TimingSettings.HandTimingRoles.ToArray())
        { Add([role], hand, configuration => [CaptureService.HandCapture(configuration, HandRole(role.Role), date, DateTimeOffset.UtcNow)]); }
        // Simulator and replay sources have no device to check.
        sources.RemoveAll(x => x.Options.Simulation);
        backup.RemoveAll(x => x.Options.Simulation);
        hand.RemoveAll(x => x.Options.Simulation);
        // The name is part of the key: a Timy whose printed number was entered is opened again and named by it. So are the
        // roles, whose rows show the status of the monitor that reads their device.
        var key = string.Join("\n", sources.Concat(backup).Concat(hand).Select(x => $"{x.Connection.ConnectionKey}|{x.Options.Endpoint}|{Views.TimingSettings.TimyName(x.Connection.UsbId)}|{string.Join(",", x.Roles.Select(r => r.Label))}"));
        if ((SignalMonitor is null && BackupSignalMonitor is null && HandSignalMonitor is null) || key != _signalMonitorKey)
        {
            await StopSignalMonitorAsync();
            if (!BackupClockTask.IsCompleted || !HandClockTask.IsCompleted) { StartTimingSettingsTimer(); return; }
            var unopened = false;
            TimingSignalMonitor? Monitor(List<TimingCaptureSource> devices)
            {
                var inputs = new List<TimingSourceInput>();
                var opened = new List<TimingCaptureSource>();
                foreach (var device in devices)
                {
                    try
                    {
                        // A printed device memory must not show old times as the latest signal.
                        Views.Control.CheckReportEndpoint(device.Options);
                        if (_clientSignalMonitor) { CheckClientReplay(device.Connection); }
                        inputs.Add(new(TimingSourceFactory.Create(device.Connection, device.Options, TimingHttp,
                            _clientSignalMonitor ? SavedAlgePassword : Views.TimingSettings.AlgePassword, Views.TimingSettings.TimyName, live: true),
                            device.Options with { RecognizesDeviceMemory = device.Connection.SendsMemoryWhenPrinting }));
                        opened.Add(device);
                    }
                    catch (DomainValidationException ex)
                    {
                        unopened = true;
                        foreach (var role in device.Roles) { _signalMonitorOpenProblems[role] = ex.Message; }
                    }
                }
                if (inputs.Count == 0) { return null; }
                var monitor = new TimingSignalMonitor(inputs, new AlgeDecoderFactory());
                for (var i = 0; i < opened.Count; i++) { foreach (var role in opened[i].Roles) { _signalMonitorInputs[role] = (monitor, i); } }
                return monitor;
            }
            SignalMonitor = Monitor(sources);
            BackupSignalMonitor = Monitor(backup);
            HandSignalMonitor = Monitor(hand);
            // A device that could not be opened (a missing password or file) is tried again at the next look. Settings that
            // cannot be used change the key once they are corrected, so meanwhile the other devices stay open.
            _signalMonitorKey = unopened ? "" : key;
        }
        _signalMonitorProblems.Clear();
        foreach (var (role, text) in _signalMonitorOpenProblems.Concat(problems)) { _signalMonitorProblems[role] = text; }
        _signalMonitorTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, DesktopFailures.TimerTick(ShowSignalMonitor));
        _signalMonitorTimer.Start();
        ShowSignalMonitor();
    }

    private void ShowSignalMonitor()
    {
        if (!IsTimingDevicesOpen || workspace.Timing?.IsActive == true) { return; }
        var parts = new[] { Describe("", Views.TimingSettings.PrimaryTimingRoles, SignalMonitor), Describe("B: ", Views.TimingSettings.BackupTimingRoles, BackupSignalMonitor),
            Describe("Hand: ", Views.TimingSettings.HandTimingRoles, HandSignalMonitor) }.Where(x => x.Length != 0).ToArray();
        TimingConnection = parts.Length == 0 ? "No device to check. Simulator and replay input is received in Timing."
            : string.Join(" · ", parts) + (SignalMonitor is null && BackupSignalMonitor is null && HandSignalMonitor is null ? "" : " · signals are shown here, not recorded");
        Views.TimingSettings.RefreshTimingRoleSignals();

        // What one group of roles receives, and what keeps some of its devices from being opened.
        string Describe(string label, IEnumerable<TimingRoleEditor> roles, TimingSignalMonitor? monitor)
        {
            var problems = roles.Select(x => _signalMonitorProblems.GetValueOrDefault(x.Role, "")).Where(x => x.Length != 0).Distinct()
                .Select(x => "Not receiving · " + x);
            var text = string.Join(" · ", (monitor is null ? [] : new[] { monitor.Status }).Concat(problems));
            return text.Length == 0 ? "" : label + text;
        }
    }

    // Why the device of a role is not received: its settings, or the connection of the monitor that reads it.
    internal string SignalProblem(TimingRoleEditor editor)
    {
        if (_signalMonitorProblems.TryGetValue(editor.Role, out var problem)) { return "Not receiving · " + problem; }
        var status = SignalStatus(editor);
        if (!IsTransportOutage(status)) { return ""; }
        // One ALGE Results connection reads several devices: a refused one concerns only its own row.
        return status.StartsWith("Connected", StringComparison.Ordinal)
            && !status.Contains($"{editor.AlgeDeviceId.Trim()} C{editor.Channel.ToString(CultureInfo.InvariantCulture)} refused", StringComparison.Ordinal) ? "" : status;
    }

    internal string SignalStatus(TimingRoleEditor editor)
        => _signalMonitorInputs.TryGetValue(editor.Role, out var input) ? input.Monitor.Statuses[input.Input] : "";

    private async Task StopSignalMonitorAsync()
    {
        _signalMonitorTimer?.Stop();
        _signalMonitorKey = "";
        _signalMonitorInputs.Clear(); _signalMonitorProblems.Clear(); _signalMonitorOpenProblems.Clear();
        if (BackupSignalMonitor is { } backup)
        {
            BackupSignalMonitor = null;
            Capture.ReleaseBackupMonitor(backup);
        }
        if (HandSignalMonitor is { } handMonitor)
        {
            HandSignalMonitor = null;
            Capture.ReleaseHandMonitor(handMonitor);
        }
        if (SignalMonitor is { } monitor)
        {
            SignalMonitor = null;
            await monitor.DisposeAsync();
        }
        Views.TimingSettings.RefreshTimingRoleSignals();
    }

    // Closing the window releases every device.
    private async Task EndTimingListeningAsync()
    {
        await TimingListeningTask;
        CommitTimingSettings();
        await StopSignalMonitorAsync();
    }

    private void DisposeTimingListening()
    {
        _timingListeningEnded = true;
        CommitTimingSettings();
        _signalMonitorTimer?.Stop();
        foreach (var monitor in new[] { SignalMonitor, BackupSignalMonitor, HandSignalMonitor }) { if (monitor is not null) { _ = DesktopFailures.ObserveAsync(monitor.DisposeAsync().AsTask()); } }
        SignalMonitor = BackupSignalMonitor = HandSignalMonitor = null;
    }

    internal void CancelPendingRetry() => _timingRetryAt = long.MaxValue;
}
