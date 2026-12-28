using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// Settings → Timing devices: role-based timing configuration (Start, Finish, Intermediate N, B Clock Start/Finish,
// Hand Start/Finish).
public sealed partial class TimingSettingsViewModel(DesktopViewModels views, SeriesWorkspace workspace,
    TimingPreferencesStore? timingPreferencesStore, IAlgeDriverSetup? algeDriverSetup,
    Devices.ITimingDeviceCatalog? deviceCatalog)
    : WorkspaceViewModel(views)
{
    private ObservableCollection<TimingRoleEditor>? _primaryTimingRoles;
    private ObservableCollection<TimingRoleEditor>? _backupTimingRoles;
    private ObservableCollection<TimingRoleEditor>? _handTimingRoles;
    private readonly Dictionary<string, string> _algeSessionPasswords = new(StringComparer.Ordinal);
    public ObservableCollection<AlgeAccountEditor> AlgeAccounts { get; } = [];
    [ObservableProperty] private string _timingMigrationNotes = "";

    public ObservableCollection<TimingRoleEditor> PrimaryTimingRoles => _primaryTimingRoles ??= CreateRoleCollection(DefaultPrimaryRoles());
    public ObservableCollection<TimingRoleEditor> BackupTimingRoles => _backupTimingRoles ??= CreateRoleCollection([]);
    public ObservableCollection<TimingRoleEditor> HandTimingRoles => _handTimingRoles ??= CreateRoleCollection([]);
    private IEnumerable<TimingRoleEditor> AllTimingRoles => PrimaryTimingRoles.Concat(BackupTimingRoles).Concat(HandTimingRoles);
    public TimingRoleEditor TimingStartRole => PrimaryTimingRoles[0];
    public TimingRoleEditor TimingFinishRole => PrimaryTimingRoles[1];
    public IReadOnlyList<TimingRoleEditor> TimingIntermediateRoles => PrimaryTimingRoles.Where(x => x.Role.Kind == TimingRoleKind.Intermediate).ToArray();
    public bool HasTimingIntermediateRoles => PrimaryTimingRoles.Count > 2;
    public bool HasBackupClockRoles => BackupTimingRoles.Count > 0;
    public bool HasNoBackupClockRoles => !HasBackupClockRoles;
    public bool HasHandClockRoles => HandTimingRoles.Count > 0;
    public bool CanAddHandStart => !HandTimingRoles.Any(x => x.Role == TimingRole.HandStart);
    public bool CanAddHandFinish => !HandTimingRoles.Any(x => x.Role == TimingRole.HandFinish);
    public bool HasTimingMigrationNotes => TimingMigrationNotes.Length != 0;
    public bool UsesAlgeResultsAccount => AlgeAccounts.Count != 0;
    public bool IsTimingSimulator => PrimaryTimingRoles.FirstOrDefault()?.SourceType == TimingSourceType.Simulator;
    public string TimingDeviceHelp => PrimaryTimingRoles.FirstOrDefault()?.SourceType switch
    {
        TimingSourceType.TimyUsb => "Timy PC Timer mode · ALGE's USB driver and library come with OpenSkiTime.",
        TimingSourceType.Mt1Serial => "Choose the MT1 virtual COM port. Each role uses its own channel on this device.",
        TimingSourceType.AlgeResults => "Start and Finish may be two channels of one MT1, or each role may use an MT1 and ALGE Results account of its own. Timekeeper role required.",
        TimingSourceType.ReplayFile => "Replays a raw ALGE ASCII file as training data.",
        _ => "Training data only. Use a separate test event file; it cannot be mixed with real timing in one run."
    };

    partial void OnTimingMigrationNotesChanged(string value) => OnPropertyChanged(nameof(HasTimingMigrationNotes));

    private ObservableCollection<TimingRoleEditor> CreateRoleCollection(IEnumerable<TimingRoleEditor> editors)
    {
        // Initial editors are added without change notifications: the collection is created lazily by a property getter.
        var collection = new ObservableCollection<TimingRoleEditor>(editors);
        foreach (var editor in collection) { editor.PropertyChanged += OnTimingRoleEditorChanged; }
        collection.CollectionChanged += OnTimingRolesChanged;
        return collection;
    }

    private static TimingRoleEditor[] DefaultPrimaryRoles()
    {
        var start = new TimingRoleEditor(TimingRole.Start) { Channel = 0 };
        return [start, new TimingRoleEditor(TimingRole.Finish, start) { Channel = 1 }];
    }

    private void OnTimingRolesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        foreach (var editor in e.OldItems?.OfType<TimingRoleEditor>() ?? []) { editor.PropertyChanged -= OnTimingRoleEditorChanged; editor.Detach(); }
        foreach (var editor in e.NewItems?.OfType<TimingRoleEditor>() ?? []) { editor.PropertyChanged += OnTimingRoleEditorChanged; }
        NotifyTimingRoles();
        Views.Timing.OnTimingSettingChanged();
    }

    private void OnTimingRoleEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is TimingRoleEditor role)
        {
            if (e.PropertyName == nameof(TimingRoleEditor.TimyNumber)) { SetTimyNumber(role.UsbId, role.TimyNumber); }
            // The version of the former Timy says nothing about another one; the list update below fills a known one.
            if (e.PropertyName == nameof(TimingRoleEditor.UsbId)) { role.Firmware = ""; }
        }
        NotifyTimingRoles();
        if (TimingViewModel.IsTimingSetting(e.PropertyName)) { Views.Timing.OnTimingSettingChanged(); }
    }

    private void NotifyTimingRoles()
    {
        RefreshAlgeAccounts();
        foreach (var name in new[] { nameof(TimingIntermediateRoles), nameof(HasTimingIntermediateRoles), nameof(HasBackupClockRoles),
            nameof(HasNoBackupClockRoles), nameof(HasHandClockRoles), nameof(CanAddHandStart), nameof(CanAddHandFinish),
            nameof(UsesAlgeResultsAccount), nameof(IsTimingSimulator), nameof(TimingDeviceHelp), nameof(ShowAlgeDriverInstall) }) { OnPropertyChanged(name); }
        Views.Timing.Notify(nameof(TimingViewModel.ShowHandClockStrip));
        Views.Timing.Notify(nameof(TimingViewModel.IsHandTimingSimulator));
        Views.Timing.Notify(nameof(TimingViewModel.IsBackupTimingSimulator));
        Views.Timing.Notify(nameof(TimingViewModel.ShowTimingSimulatorControls));
        Views.Timing.UpdateSimulationClockTimer();
        UpdateTimingDeviceChoices();
        Views.Timing.RefreshHandClockStatus();
    }

    // One account row per distinct ALGE Results username used by any role. Typed passwords survive role edits.
    private void RefreshAlgeAccounts()
    {
        var usernames = AllTimingRoles.Where(x => x.IsAlgeResults)
            .Select(x => x.ToConnection().AlgeUsername).Where(x => x.Length != 0).Distinct(StringComparer.Ordinal).ToArray();
        if (!AlgeAccounts.Select(x => x.Username).SequenceEqual(usernames))
        {
            var existing = AlgeAccounts.ToDictionary(x => x.Username, StringComparer.Ordinal);
            foreach (var account in AlgeAccounts) { account.PropertyChanged -= Views.Timing.OnAlgePasswordChanged; }
            AlgeAccounts.Clear();
            foreach (var username in usernames)
            {
                var account = existing.GetValueOrDefault(username) ?? new AlgeAccountEditor(username);
                account.PropertyChanged += Views.Timing.OnAlgePasswordChanged;
                AlgeAccounts.Add(account);
            }
            OnPropertyChanged(nameof(UsesAlgeResultsAccount));
        }
        ShareAlgeDevices();
    }

    // Each ALGE Results role row offers the fetched devices of its own account.
    private void ShareAlgeDevices()
    {
        foreach (var editor in AllTimingRoles)
        {
            var username = editor.IsAlgeResults ? editor.ToConnection().AlgeUsername : "";
            editor.SetAlgeDevices(AlgeAccounts.FirstOrDefault(x => x.Username == username)?.Devices.ToArray() ?? []);
        }
    }

    [RelayCommand]
    private async Task FetchAlgeDevicesAsync(AlgeAccountEditor? account)
    {
        if (account is null || account.IsFetching) { return; }
        var password = account.PeekPassword();
        if (password.Length == 0) { password = _algeSessionPasswords.GetValueOrDefault(account.Username, ""); }
        if (password.Length == 0) { account.Status = "Enter the password first."; return; }
        account.IsFetching = true; account.Status = "Fetching devices…";
        try
        {
            var devices = await AlgeResultsSource.ListDevicesAsync(Views.Timing.TimingHttp, account.Username, password);
            account.Devices.Clear(); foreach (var device in devices) { account.Devices.Add(device); }
            account.Status = devices.Count == 0 ? "No devices in this account." : devices.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) + " device(s) · choose them in the role rows";
            ShareAlgeDevices();
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or System.Text.Json.JsonException or TaskCanceledException or InvalidOperationException or KeyNotFoundException)
        { account.Status = "Devices could not be fetched: " + ex.Message; }
        finally { account.IsFetching = false; }
    }

    // Passwords are taken once and kept in memory only while the event file is open, so returning to Timing needs no retyping.
    internal string AlgePassword(string username)
    {
        var account = AlgeAccounts.FirstOrDefault(x => x.Username == username) ?? new AlgeAccountEditor(username);
        // A newly typed password replaces the one in use.
        if (account.Password.Length == 0 && _algeSessionPasswords.TryGetValue(username, out var known) && known.Length != 0)
        {
            account.Remember(known);
            return known;
        }
        var password = account.TakePassword();
        _algeSessionPasswords[username] = password;
        return password;
    }

    internal void ForgetAlgeSessionPasswords() => _algeSessionPasswords.Clear();

    private long _lastSignalRefresh;

    // Settings signal monitor: each role row shows the latest impulse per channel of its device while timing is connected,
    // with the row's own channel marked, so wiring and channel settings can be checked by pressing the device.
    internal void RefreshTimingRoleSignals()
    {
        var now = Environment.TickCount64;
        if (now - _lastSignalRefresh < 200) { return; }
        _lastSignalRefresh = now;
        var monitoring = Views.Timing.IsTimingDevicesOpen && !Views.Timing.IsTimingConnected && (Views.Timing.SignalMonitor is not null || Views.Timing.BackupSignalMonitor is not null || Views.Timing.HandSignalMonitor is not null);
        var connected = Views.Timing.IsTimingConnected || monitoring;
        var signals = monitoring ? (Views.Timing.SignalMonitor?.Signals ?? []).Concat(Views.Timing.BackupSignalMonitor?.Signals ?? []).Concat(Views.Timing.HandSignalMonitor?.Signals ?? []).ToArray()
            : connected ? (workspace.Timing?.RecentSignals ?? []).Concat(workspace.Auxiliary?.State(AuxiliaryTimingRole.B).Signals ?? [])
                .Concat(workspace.Auxiliary?.State(AuxiliaryTimingRole.HandStart).Signals ?? []).Concat(workspace.Auxiliary?.State(AuxiliaryTimingRole.HandFinish).Signals ?? []).ToArray() : [];
        foreach (var editor in AllTimingRoles)
        {
            // Also when no device at all could be opened: then the rows say why.
            editor.SignalProblem = Views.Timing.IsTimingDevicesOpen && !Views.Timing.IsTimingConnected ? Views.Timing.SignalProblem(editor) : "";
            if (!connected) { editor.SignalText = ""; continue; }
            string key;
            try { key = TimingSignals.DeviceKey(editor.ToConnection()); }
            catch (OpenSkiTime.Domain.DomainValidationException) { editor.SignalText = ""; continue; }
            var parts = signals.Where(x => x.Device == key).OrderBy(x => x.Channel).Select(x =>
                (x.Channel == editor.Channel ? "●" : "") + "C" + x.Channel.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + " " + OpenSkiTime.Timing.TimingTime.FormatTimeOfDay(x.DeviceTicks)[..11]).ToArray();
            editor.SignalText = parts.Length != 0 ? string.Join(" · ", parts) : editor.HasSignalProblem ? ""
                : monitoring && Views.Timing.SignalStatus(editor).StartsWith("Connecting", StringComparison.Ordinal) ? "Connecting…" : "No signals yet";
        }
    }

    internal TimingRoleConfiguration? SavedTimingPreferences { get; set; }
    internal bool TimingSettingsNotSaved { get; set; }

    public void LoadTimingPreferences()
    {
        _knownTimys = timingPreferencesStore?.LoadKnownTimys() ?? _knownTimys;
        if (timingPreferencesStore?.LoadWithNotes() is not { } loaded) { return; }
        SavedTimingPreferences = loaded.Configuration;
        ApplyTimingConfiguration(loaded.Configuration, primary: true, backup: true);
        Views.Settings.ConfiguredTimyNumbers = Views.Settings.ReportTimyNumbers(); // already in the report equipment, or changed there by the operator
        Views.Timing.TimingConfigured = true;
        TimingMigrationNotes = string.Join(Environment.NewLine, loaded.MigrationNotes);
    }

    // Replaces the Settings editors with a configuration. Primary and B groups can be applied independently.
    internal void ApplyTimingConfiguration(TimingRoleConfiguration configuration, bool primary, bool backup)
    {
        Views.Timing.LoadingTimingSettings = true;
        try { LoadTimingConfiguration(configuration, primary, backup); }
        finally { Views.Timing.LoadingTimingSettings = false; }
    }

    private void LoadTimingConfiguration(TimingRoleConfiguration configuration, bool primary, bool backup)
    {
        if (primary && configuration.Start is { } start)
        {
            var editors = DefaultPrimaryRoles();
            editors[0].Load(start);
            if (configuration.Finish is { } finish) { editors[1].Load(finish); }
            var all = editors.ToList();
            foreach (var intermediate in configuration.Intermediates)
            {
                var editor = new TimingRoleEditor(intermediate.Role, editors[0]);
                editor.Load(intermediate); all.Add(editor);
            }
            ReplaceRoles(PrimaryTimingRoles, all);
        }
        if (backup) { ApplyBackupConfiguration(configuration); ApplyHandConfiguration(configuration); }
    }

    private void ApplyHandConfiguration(TimingRoleConfiguration configuration)
    {
        var editors = new List<TimingRoleEditor>();
        foreach (var hand in configuration.HandClocks)
        {
            var editor = new TimingRoleEditor(hand.Role);
            editor.Load(hand); editors.Add(editor);
        }
        ReplaceRoles(HandTimingRoles, editors);
    }

    private void ApplyBackupConfiguration(TimingRoleConfiguration configuration)
    {
        if (configuration.BackupStart is { } backupStart)
        {
            var leader = new TimingRoleEditor(TimingRole.BackupStart);
            leader.Load(backupStart);
            var follower = new TimingRoleEditor(TimingRole.BackupFinish, leader) { Channel = 1 };
            if (configuration.BackupFinish is { } backupFinish) { follower.Load(backupFinish); }
            ReplaceRoles(BackupTimingRoles, [leader, follower]);
        }
        else { ReplaceRoles(BackupTimingRoles, []); }
        Views.Timing.BackupStartWarningMilliseconds = configuration.BackupWarnings.StartWarningMilliseconds;
        Views.Timing.BackupFinishWarningMilliseconds = configuration.BackupWarnings.FinishWarningMilliseconds;
        Views.Timing.BackupMissingGraceSeconds = configuration.BackupWarnings.MissingSignalWaitSeconds;
    }

    private static void ReplaceRoles(ObservableCollection<TimingRoleEditor> target, IReadOnlyList<TimingRoleEditor> editors)
    {
        // Remove one by one so replaced editors are unsubscribed (Clear raises Reset without old items).
        while (target.Count > 0) { target.RemoveAt(target.Count - 1); }
        foreach (var editor in editors) { target.Add(editor); }
    }

    internal CaptureSettings CaptureConfiguration()
    {
        var assignments = new List<TimingSourceAssignment>();
        var errors = new Dictionary<TimingRole, string>();
        foreach (var row in AllTimingRoles)
        {
            try { assignments.Add(row.ToAssignment()); }
            catch (DomainValidationException ex) when (!row.Role.IsPrimary) { errors[row.Role] = ex.Message; }
        }
        return new(new TimingRoleConfiguration(assignments)
        {
            BackupWarnings = new(Views.Timing.BackupStartWarningMilliseconds, Views.Timing.BackupFinishWarningMilliseconds, Views.Timing.BackupMissingGraceSeconds)
        }) { Errors = errors };
    }

    // The configuration currently shown in Settings. It is validated before saving and before timing starts.
    public TimingRoleConfiguration CurrentTimingConfiguration()
    {
        return new(AllTimingRoles.Select(x => x.ToAssignment()).ToArray())
        {
            BackupWarnings = new(Views.Timing.BackupStartWarningMilliseconds, Views.Timing.BackupFinishWarningMilliseconds, Views.Timing.BackupMissingGraceSeconds)
        };
    }

    [RelayCommand] private async Task AddTimingIntermediateAsync() => await Views.Window.GuardAsync(() =>
    {
        var used = PrimaryTimingRoles.Select(x => x.Channel).ToHashSet();
        var channel = Enumerable.Range(0, 9).Where(x => !used.Contains(x)).Select(x => (int?)x).FirstOrDefault()
            ?? throw new DomainValidationException("All channels C0–C8 are already assigned on this device.");
        PrimaryTimingRoles.Add(new TimingRoleEditor(TimingRole.Intermediate(PrimaryTimingRoles.Count - 1), TimingStartRole) { Channel = channel });
        return Task.CompletedTask;
    });

    [RelayCommand] private async Task RemoveTimingIntermediateAsync() => await Views.Window.GuardAsync(() =>
    {
        if (HasTimingIntermediateRoles) { PrimaryTimingRoles.RemoveAt(PrimaryTimingRoles.Count - 1); }
        return Task.CompletedTask;
    });

    [RelayCommand] private async Task AddBackupClockAsync() => await Views.Window.GuardAsync(() =>
    {
        if (HasBackupClockRoles) { return Task.CompletedTask; }
        var leader = new TimingRoleEditor(TimingRole.BackupStart) { Channel = 0 };
        ReplaceRoles(BackupTimingRoles, [leader, new TimingRoleEditor(TimingRole.BackupFinish, leader) { Channel = 1 }]);
        return Task.CompletedTask;
    });

    [RelayCommand] private async Task ClearBackupClockAsync() => await Views.Window.GuardAsync(() =>
    {
        ReplaceRoles(BackupTimingRoles, []);
        return Task.CompletedTask;
    });

    // Hand clocks: Hand Start and Hand Finish are optional and independent of each other, each with a connection of its own.
    [RelayCommand] private async Task AddHandClockAsync(string? position) => await Views.Window.GuardAsync(() =>
    {
        var role = position == "finish" ? TimingRole.HandFinish : TimingRole.HandStart;
        if (HandTimingRoles.Any(x => x.Role == role)) { return Task.CompletedTask; }
        // Inserted in role order without removing the other hand clock, so its ALGE Results account stays as it is.
        var index = HandTimingRoles.Count(x => x.Role.Kind < role.Kind);
        HandTimingRoles.Insert(index, new TimingRoleEditor(role) { Channel = 0 });
        return Task.CompletedTask;
    });

    [RelayCommand] private async Task RemoveHandClockAsync(string? position) => await Views.Window.GuardAsync(() =>
    {
        var role = position == "finish" ? TimingRole.HandFinish : TimingRole.HandStart;
        if (HandTimingRoles.FirstOrDefault(x => x.Role == role) is { } editor) { HandTimingRoles.Remove(editor); }
        return Task.CompletedTask;
    });
}
