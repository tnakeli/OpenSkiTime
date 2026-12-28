using System.ComponentModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

// There is no connect step. The open view decides what is received:
// - Timing (with a run): impulses are received, journalled and timed. Leaving the view stops it, so no impulse is ever
//   attributed without the operator seeing it.
// - Settings → Timing devices: signals are only shown. Settings can always be edited and take effect at once.
// - Any other view: nothing is received.
// Every change goes through one serialized chain, so a device is always released before it is opened again.
public sealed partial class MainViewModel
{
    internal const int TimingDevicesTab = 1;
    private static readonly TimeSpan s_settingsDelay = TimeSpan.FromMilliseconds(700);
    private static readonly TimeSpan s_retryDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_releaseDelay = TimeSpan.FromMilliseconds(500);
    private TimingSignalMonitor? _signalMonitor;
    // B Clock devices are monitored and released on their own, so a slow B never delays A.
    private TimingSignalMonitor? _backupSignalMonitor;
    // The devices that the running chain of B work (_backupClockTask) may still hold. A waits only for its own device.
    private readonly List<CaptureOptions> _backupDevices = [];
    private string _signalMonitorKey = "";
    // What the monitors read for each role, and why a role's device is not opened. Both are shown in the role's row.
    private readonly Dictionary<TimingRole, (TimingSignalMonitor Monitor, int Input)> _signalMonitorInputs = [];
    private readonly Dictionary<TimingRole, string> _signalMonitorProblems = [];
    private readonly Dictionary<TimingRole, string> _signalMonitorOpenProblems = [];
    private DispatcherTimer? _signalMonitorTimer;
    private DispatcherTimer? _timingSettingsTimer;
    private bool _timingConfigured;
    private bool _loadingTimingSettings;
    private bool _timingSettingsChanged;
    private bool _openingTimingRun;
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
    private bool IsTimingDevicesOpen => IsSettingsSection && SelectedSettingsTab == TimingDevicesTab;

    partial void OnActiveSectionChanged(WorkspaceSection value)
    {
        workspace.Session.TimingVisible = value == WorkspaceSection.Timing;
        UpdateTimingListening();
        CheckForUpdatesOnAboutOpened();
    }

    partial void OnSelectedSettingsTabChanged(int value) { UpdateTimingListening(); CheckForUpdatesOnAboutOpened(); }

    private void UpdateTimingListening()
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
                CommitTimingSettings();
                await StopSignalMonitorAsync();
            }
            if (!IsTimingSection && workspace.Timing?.IsActive == true) { await StopTimingAsync(leaving: true); }
            if (IsTimingSection && !_openingTimingRun) { await StartTimingAsync(); }
            if (IsTimingDevicesOpen)
            {
                _timingConfigured = true; // the shown devices are the ones in use
                RefreshAlgeDriver();
                RefreshTimingDevices();
                _timingSettingsChanged |= HasTimingMigrationNotes; // reviewed here, stored on leaving the tab
                await RefreshSignalMonitorAsync();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // The chain must survive any failure (for example of the password store): the next view change tries again.
            SetTimingProblem("Timing could not start. Check the device settings.");
            SetStatus("The timing devices could not be opened or released: " + ex.Message, error: true);
        }
    }

    // Receives timing for the open run. Never throws: whatever prevents it is shown in the view and can be corrected there
    // or in Settings.
    internal async Task StartTimingAsync()
    {
        if (_timingList is null || IsTimingBusy || workspace.Timing is not { } timing) { return; }
        _timingRetryAt = long.MaxValue;
        // A previous stop that could not finish (for example storage trouble) completes first.
        if (timing.IsStopping) { await StopTimingAsync(); }
        if (timing.IsStopping)
        {
            SetTimingProblem("Earlier times are still being saved. Timing starts again when they are.");
            RetryTimingLater();
            return;
        }
        if (timing.IsActive) { SetTimingProblem(""); return; }
        if (!_timingConfigured) { SetTimingProblem("No timing devices are chosen yet. Choose them in Timing devices."); return; }
        IsTimingBusy = true;
        try
        {
            EnsureDeskClean();
            if (!DateOnly.TryParseExact(TimingDeviceDate, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            { throw new DomainValidationException("Device date must use YYYY-MM-DD."); }
            // Primary timing is validated on its own: an incomplete or invalid B Clock never prevents A from starting.
            var primary = new TimingRoleConfiguration(PrimaryTimingRoles.Select(x => x.ToAssignment()).ToArray());
            primary.Validate();
            await ApplyRaceIntermediatesAsync(timing, primary.Intermediates.Count);
            var since = AlgeReceiveFrom(timing);
            var capture = primary.PrimaryCapture(date, since, workspace.Environment.NewId().ToString("N"));
            if (timing.HasTrainingInput && !capture.Any(x => x.Options.Simulation))
            {
                SetTimingProblem("This run has training times. Real timing is not received until they are set aside.", canSetAside: true);
                return;
            }
            if (!_backupClockTask.IsCompleted && capture.Any(a => _backupDevices.Any(b => SameLocalTimingEndpoint(a.Options, b))))
            {
                SetTimingProblem("The device was used by the B Clock and is being released. Timing starts in a moment.");
                RetryTimingLater(s_releaseDelay);
                return;
            }
            if (!_handClockTask.IsCompleted && capture.Any(a => _handDevices.Any(h => SameLocalTimingEndpoint(a.Options, h))))
            {
                SetTimingProblem("The device was used by a hand clock and is being released. Timing starts in a moment.");
                RetryTimingLater(s_releaseDelay);
                return;
            }
            try { foreach (var device in capture) { ValidateAuthoritativeTimingEndpoint(device.Options); } }
            catch (DomainValidationException ex)
            {
                SetTimingProblem(ex.Message);
                RetryTimingLater(); // another capture may release the device
                return;
            }
            var inputs = new List<TimingSourceInput>();
            try
            {
                foreach (var device in capture)
                {
                    inputs.Add(new(TimingSourceFactory.Create(device.Connection, device.Options, _timingHttp, AlgePassword, TimyName, () => _simulator = new(), live: true),
                        device.Options with { ContinuesClock = true, LateReadingsWait = true, RecognizesDeviceMemory = device.Connection.SendsMemoryWhenPrinting }));
                }
                await timing.FollowStartOrderAsync(FollowTimingOrder);
                await HoldTimingChannelsAsync(timing);
                await timing.StartAsync(inputs, Operator);
            }
            catch
            {
                // Sources created before a failure are not owned by capture; close them so no device stays open.
                if (!timing.IsActive) { foreach (var input in inputs) { await input.Source.DisposeAsync(); } }
                throw;
            }
            ConfigureTimingCheckpoints();
            SetTimingProblem("");
            RefreshTiming();
            SetStatus("Timing is on HOLD. Check the race, then resume each timing position before assigning impulses." + _timingIntermediatesNote);
            // B Clock follows only after A is capturing. It runs detached and reports through B Clock status only.
            StartBackupClock(date, since);
            // Hand clocks follow the same way: detached, reported through hand clock status only.
            StartHandClocks(date, since);
            // B Clock and hand clocks may use a Timy over USB even when primary timing does not.
            HintAlgeDriverWhenMissing(capture.Select(x => x.Connection.Source)
                .Concat(BackupTimingRoles.Concat(HandTimingRoles).Select(x => x.EffectiveSourceType).OfType<TimingSourceType>()));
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
        if (workspace.Timing is not { IsActive: true } timing) { return; }
        _timingRetryAt = long.MaxValue;
        var onCourse = timing.Snapshot is { } snapshot ? RaceFlow.OnCourse(snapshot).Count : 0;
        IsTimingBusy = true;
        // The supporting clocks stop receiving as the view is left, before A drains.
        RequestAuxiliaryStops();
        await GuardAsync(async () =>
        {
            await timing.StopAsync();
            if (leaving && onCourse > 0)
            { SetStatus($"Timing is off: {onCourse} competitor(s) on course. Impulses are not received until Timing is open again.", error: true); }
        });
        RefreshTiming();
        // The supporting clocks stop with the view also when A still has to drain: none of them keeps recording against
        // the run that was left. Their own unsaved input stays queued for recovery.
        RequestAuxiliaryStops(); StopBackupClock(); StopHandClocks();
        if (timing.IsActive) { RetryTimingLater(); } // the stop waits for storage; an open Timing view starts again afterwards
        IsTimingBusy = false;
    }

    // Called before B work is added to the chain. Devices of finished work are forgotten.
    private void AddBackupDevices(IEnumerable<CaptureOptions> devices)
    {
        if (_backupClockTask.IsCompleted) { _backupDevices.Clear(); }
        _backupDevices.AddRange(devices);
    }

    private void RetryTimingLater(TimeSpan? delay = null) => _timingRetryAt = Environment.TickCount64 + (long)(delay ?? s_retryDelay).TotalMilliseconds;

    internal void RetryTimingStart()
    {
        if (!IsTimingSection || Environment.TickCount64 < _timingRetryAt) { return; }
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
        if (!CanSetTrainingAside || _timingList is not { } list || TimingCompetition is not { } competition) { return; }
        var run = TimingRun;
        var saved = false;
        await GuardAsync(async () =>
        {
            EnsureDeskClean();
            await TimingListeningTask;
            if (CurrentSeries is not { } current) { return; }
            await workspace.SetTrainingAsideAsync(list.Id, current.Revision, Command());
            saved = true;
        });
        if (saved) { await OpenTimingRunAsync(new(competition, run)); }
    }

    [RelayCommand]
    private Task ShowTimingDevicesAsync() => ShowSettingsTabAsync(TimingDevicesTab);

    // Edited device settings are used at once. Typing is collected for a moment, so a half-typed port is not opened.
    private void OnTimingSettingChanged()
    {
        if (_loadingTimingSettings) { return; }
        _timingConfigured = true;
        _timingSettingsChanged = true;
        StartTimingSettingsTimer();
    }

    // A corrected password opens the account again. Passwords are never part of the monitor key.
    private void OnAlgePasswordChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(AlgeAccountEditor.Password) || sender is not AlgeAccountEditor { Password.Length: > 0 }) { return; }
        _signalMonitorKey = "";
        StartTimingSettingsTimer();
    }

    private void StartTimingSettingsTimer()
    {
        _timingSettingsTimer ??= new DispatcherTimer(s_settingsDelay, DispatcherPriority.Background, (_, _) =>
        {
            CommitTimingSettings();
            if (IsTimingDevicesOpen) { UpdateTimingListening(); }
        });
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
            SaveKnownTimys();
            var configuration = CurrentTimingConfiguration();
            configuration.Validate();
            if (timingPreferencesStore is not null)
            {
                timingPreferencesStore.Save(configuration);
                RecordDesktopAction("devices.configuration");
            }
            TimingMigrationNotes = "";
            TimingSettingsStatus = "Timing settings saved on this computer." + UseTimyNumbersInReport();
            RefreshBackupClockStatus(); RefreshHandClockStatus();
            return true;
        }
        catch (Exception ex) when (ex is DomainValidationException or IOException or UnauthorizedAccessException)
        {
            TimingSettingsStatus = "Not saved · " + ex.Message;
            return false;
        }
    }

    private static bool IsTimingSetting(string? property) => property is nameof(TimingRoleEditor.Source) or nameof(TimingRoleEditor.UsesLeaderConnection)
        or nameof(TimingRoleEditor.Channel) or nameof(TimingRoleEditor.UsbId) or nameof(TimingRoleEditor.Firmware) or nameof(TimingRoleEditor.Port)
        or nameof(TimingRoleEditor.BaudRate) or nameof(TimingRoleEditor.AlgeDeviceId) or nameof(TimingRoleEditor.AlgeUsername) or nameof(TimingRoleEditor.ReplayPath);

    private async Task RefreshSignalMonitorAsync()
    {
        // The B Clock releases its devices on its own, and a capture that is still saving its last input keeps them. Waiting
        // here would also hold up the return to Timing, so look again shortly.
        if (!_backupClockTask.IsCompleted || !_handClockTask.IsCompleted || workspace.Timing?.IsActive == true || workspace.Auxiliary?.IsActive == true) { await StopSignalMonitorAsync(); StartTimingSettingsTimer(); return; }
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
            try { devices.AddRange(capture(CurrentTimingConfiguration())); }
            catch (DomainValidationException ex) { foreach (var role in rows) { problems[role] = ex.Message; } }
        }
        Add(PrimaryTimingRoles, sources, configuration =>
        {
            new TimingRoleConfiguration(configuration.Assignments.Where(x => x.Role.IsPrimary).ToArray()).Validate();
            return configuration.PrimaryCapture(date, DateTimeOffset.UtcNow, "monitor");
        });
        // A B Clock that is not independent of primary timing is not opened. Hand clock settings never keep it from being shown.
        Add(BackupTimingRoles, backup, configuration =>
        {
            configuration.WithoutHandClocks().Validate();
            return configuration.BackupCapture(date, DateTimeOffset.UtcNow, "monitor");
        });
        // The monitor opens every device at once: a hand clock that shares a device with another role is not opened. As in
        // Timing, each hand clock is checked on its own, so a wrong setting of one never hides the other.
        foreach (var role in HandTimingRoles.ToArray())
        { Add([role], hand, configuration => [HandCapture(configuration, HandRole(role.Role), date, DateTimeOffset.UtcNow)]); }
        // Simulator and replay sources have no device to check.
        sources.RemoveAll(x => x.Options.Simulation);
        backup.RemoveAll(x => x.Options.Simulation);
        hand.RemoveAll(x => x.Options.Simulation);
        // The name is part of the key: a Timy whose printed number was entered is opened again and named by it. So are the
        // roles, whose rows show the status of the monitor that reads their device.
        var key = string.Join("\n", sources.Concat(backup).Concat(hand).Select(x => $"{x.Connection.ConnectionKey}|{x.Options.Endpoint}|{TimyName(x.Connection.UsbId)}|{string.Join(",", x.Roles.Select(r => r.Label))}"));
        if ((_signalMonitor is null && _backupSignalMonitor is null && _handSignalMonitor is null) || key != _signalMonitorKey)
        {
            await StopSignalMonitorAsync();
            if (!_backupClockTask.IsCompleted || !_handClockTask.IsCompleted) { StartTimingSettingsTimer(); return; }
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
                        inputs.Add(new(TimingSourceFactory.Create(device.Connection, device.Options, _timingHttp, AlgePassword, TimyName, live: true),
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
            _signalMonitor = Monitor(sources);
            _backupSignalMonitor = Monitor(backup);
            _handSignalMonitor = Monitor(hand);
            // A device that could not be opened (a missing password or file) is tried again at the next look. Settings that
            // cannot be used change the key once they are corrected, so meanwhile the other devices stay open.
            _signalMonitorKey = unopened ? "" : key;
        }
        _signalMonitorProblems.Clear();
        foreach (var (role, text) in _signalMonitorOpenProblems.Concat(problems)) { _signalMonitorProblems[role] = text; }
        _signalMonitorTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, (_, _) => ShowSignalMonitor());
        _signalMonitorTimer.Start();
        ShowSignalMonitor();
    }

    private void ShowSignalMonitor()
    {
        if (!IsTimingDevicesOpen || workspace.Timing?.IsActive == true) { return; }
        var parts = new[] { Describe("", PrimaryTimingRoles, _signalMonitor), Describe("B: ", BackupTimingRoles, _backupSignalMonitor),
            Describe("Hand: ", HandTimingRoles, _handSignalMonitor) }.Where(x => x.Length != 0).ToArray();
        TimingConnection = parts.Length == 0 ? "No device to check. Simulator and replay input is received in Timing."
            : string.Join(" · ", parts) + (_signalMonitor is null && _backupSignalMonitor is null && _handSignalMonitor is null ? "" : " · signals are shown here, not recorded");
        RefreshTimingRoleSignals();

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
    private string SignalProblem(TimingRoleEditor editor)
    {
        if (_signalMonitorProblems.TryGetValue(editor.Role, out var problem)) { return "Not receiving · " + problem; }
        var status = SignalStatus(editor);
        if (!IsTransportOutage(status)) { return ""; }
        // One ALGE Results connection reads several devices: a refused one concerns only its own row.
        return status.StartsWith("Connected", StringComparison.Ordinal)
            && !status.Contains($"{editor.AlgeDeviceId.Trim()} C{editor.Channel.ToString(CultureInfo.InvariantCulture)} refused", StringComparison.Ordinal) ? "" : status;
    }

    private string SignalStatus(TimingRoleEditor editor)
        => _signalMonitorInputs.TryGetValue(editor.Role, out var input) ? input.Monitor.Statuses[input.Input] : "";

    private async Task StopSignalMonitorAsync()
    {
        _signalMonitorTimer?.Stop();
        _signalMonitorKey = "";
        _signalMonitorInputs.Clear(); _signalMonitorProblems.Clear(); _signalMonitorOpenProblems.Clear();
        if (_backupSignalMonitor is { } backup)
        {
            _backupSignalMonitor = null;
            AddBackupDevices(backup.Options);
            // The B Clock opens its devices only after this task.
            _backupClockTask = ReleaseAsync(_backupClockTask, backup);
        }
        if (_handSignalMonitor is { } handMonitor)
        {
            _handSignalMonitor = null;
            AddHandDevices(handMonitor.Options);
            // The hand clocks open their devices only after this task.
            _handClockTask = ReleaseAsync(_handClockTask, handMonitor);
        }
        if (_signalMonitor is { } monitor)
        {
            _signalMonitor = null;
            await monitor.DisposeAsync();
        }
        RefreshTimingRoleSignals();

        static async Task ReleaseAsync(Task previous, TimingSignalMonitor monitor)
        {
            try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* already reported */ }
            await monitor.DisposeAsync();
        }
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
        foreach (var monitor in new[] { _signalMonitor, _backupSignalMonitor, _handSignalMonitor }) { _ = monitor?.DisposeAsync().AsTask(); }
        _signalMonitor = _backupSignalMonitor = _handSignalMonitor = null;
    }
}
