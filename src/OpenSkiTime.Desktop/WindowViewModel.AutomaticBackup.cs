using System.Globalization;
using System.Text.Json;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Persistence;

namespace OpenSkiTime.Desktop;

public sealed partial class WindowViewModel
{
    internal AutomaticBackupPreferencesStore BackupPreferences { get; } = backupPreferencesStore ?? new();
    internal AutomaticBackupSettings? AutomaticBackupSettings { get; private set; }
    internal AutomaticSeriesBackup? AutomaticBackup { get; private set; }
    private string? _automaticBackupPath;
    internal bool ChangingSeriesFile { get; set; }
    private long? _finishedGeneration;
    private bool _restartBackup;

    [ObservableProperty] private bool _automaticBackupsEnabled;
    [ObservableProperty] private string _automaticBackupFolder = "";
    [ObservableProperty] private string _backupPreferencesStatus = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HasAutomaticBackupStatus))]
    private string _automaticBackupStatusText = "";
    [ObservableProperty] private bool _automaticBackupWarning;
    public bool HasAutomaticBackupStatus => AutomaticBackupStatusText.Length > 0;

    internal AutomaticBackupSettings GetAutomaticBackupSettings()
    {
        if (AutomaticBackupSettings is not null) { return AutomaticBackupSettings; }
        try { AutomaticBackupSettings = BackupPreferences.Load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AutomaticBackupSettings = BackupPreferences.Defaults;
            BackupPreferencesStatus = "Could not read backup preferences. Using defaults.";
        }
        AutomaticBackupsEnabled = AutomaticBackupSettings.Enabled;
        AutomaticBackupFolder = AutomaticBackupSettings.Directory;
        return AutomaticBackupSettings;
    }

    [RelayCommand]
    private async Task ChooseAutomaticBackupFolderAsync()
    {
        try
        {
            if (await dialogs.ChooseBackupFolderAsync() is { } folder) { AutomaticBackupFolder = folder; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { BackupPreferencesStatus = "Choose a local folder that OpenSkiTime can access."; }
    }

    [RelayCommand]
    private async Task SaveAutomaticBackupSettingsAsync()
    {
        _ = GetAutomaticBackupSettings();
        try
        {
            var folder = AutomaticBackupFolder?.Trim() ?? "";
            if (folder.Length > 0 && !Path.IsPathFullyQualified(folder))
            {
                BackupPreferencesStatus = "Enter an absolute backup folder path or choose a folder.";
                return;
            }
            var settings = new AutomaticBackupSettings(AutomaticBackupsEnabled,
                folder.Length == 0 ? BackupPreferences.Defaults.Directory : Path.GetFullPath(folder));
            await StoreBackupSettingsAsync(settings);
            RecordDesktopAction("preferences.backup");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { BackupPreferencesStatus = "Could not save backup settings. Check the folder path and local data permissions."; }
    }

    internal async Task StoreBackupSettingsAsync(AutomaticBackupSettings settings)
    {
        await Task.Run(() => BackupPreferences.Save(settings));
        AutomaticBackupSettings = settings;
        AutomaticBackupsEnabled = settings.Enabled;
        AutomaticBackupFolder = settings.Directory;
        if (AutomaticBackup is { } backup)
        {
            backup.UpdateSettings(settings);
            ShowSeriesBackupStatus(backup.Status);
        }
        BackupPreferencesStatus = "Backup settings saved.";
        Views.Edits.PublishOpenEdits();
    }

    internal (Task Ready, Task PreviousFinished) ChangeSeriesBackup(bool newlyCreated = false)
    {
        var path = workspace.FilePath;
        if (string.Equals(path, _automaticBackupPath, OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) { return (Task.CompletedTask, Task.CompletedTask); }
        var previous = DetachSeriesBackup();
        var finish = FinishSeriesBackupAsync(previous);
        if (path is not null)
        {
            var settings = GetAutomaticBackupSettings();
            var clock = Clock;
            AutomaticSeriesBackup? backup = null;
            backup = new AutomaticSeriesBackup(path, settings, newlyCreated, clock, status =>
                Dispatcher.UIThread.Post(() =>
                {
                    if (ReferenceEquals(AutomaticBackup, backup)) { ShowSeriesBackupStatus(status); }
                }));
            AutomaticBackup = backup;
            _automaticBackupPath = path;
            ShowSeriesBackupStatus(backup.Status);
            return (backup.Ready, finish);
        }
        return (Task.CompletedTask, finish);
    }

    private void ShowSeriesBackupStatus(AutomaticBackupStatus status)
    {
        var settings = GetAutomaticBackupSettings();
        AutomaticBackupWarning = settings.Enabled && (status.IsStale || status.Error is not null);
        var last = status.LastSuccess is { } at
            ? "Last backup " + at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            : settings.Enabled ? "No automatic backup this session" : "Automatic backups off";
        if (!settings.Enabled && status.LastSuccess is not null) { last += " · Automatic backups off"; }
        if (settings.Enabled && status.IsStale) { last += " · Backup overdue"; }
        if (settings.Enabled && status.Error is { } error) { last += " · " + error; }
        AutomaticBackupStatusText = last;
    }

    internal AutomaticSeriesBackup? DetachSeriesBackup()
    {
        var previous = AutomaticBackup;
        AutomaticBackup = null;
        _automaticBackupPath = null;
        AutomaticBackupStatusText = "";
        AutomaticBackupWarning = false;
        return previous;
    }

    private static async Task FinishSeriesBackupAsync(AutomaticSeriesBackup? backup)
    {
        using (backup)
        {
            if (backup is not null) { await backup.FinishAsync(); }
        }
    }

    internal async Task ChangeSeriesFileAsync(Func<Task> action)
    {
        if (ChangingSeriesFile || Views.Series.IsSavingCompetition) { return; }
        ChangingSeriesFile = true;
        try
        {
            await PauseChangesAsync();
            if (await Views.Navigation.ConfirmLeavingTimingAsync()) { await GuardAsync(action); }
        }
        finally { ResumeChanges(); }
    }

    private async Task PauseChangesAsync()
    {
        if (Views.Control.Requests is not { } requests) { return; }
        requests.StopAccepting();
        await Task.Run(requests.PauseAsync);
        Views.Control.RefreshApproval();
    }

    internal void ResumeChanges()
    {
        ChangingSeriesFile = false;
        // An open or upgrade may have been refused after the previous backup finished.
        // Restore the old file's observer and the devices of the view that remains open.
        if (_finishedGeneration == workspace.Session.Generation && workspace.IsOpen)
        {
            if (_restartBackup) { ChangeSeriesBackup(); }
            Views.Timing.UpdateTimingListening();
        }
        _finishedGeneration = null;
        Views.Control.Requests?.Resume();
    }

    internal async Task<bool> FinishOpenSeriesAsync()
    {
        if (!await Views.RaceSetup.FlushRaceInformationAsync() || !await Views.Timing.StopTimingForCloseAsync()) { return false; }
        _finishedGeneration = workspace.Session.Generation;
        _restartBackup = AutomaticBackup is not null;
        await FinishSeriesBackupAsync(DetachSeriesBackup());
        return true;
    }

    internal async Task<bool> PrepareWindowCloseAsync()
    {
        if (ChangingSeriesFile || Views.Series.IsSavingCompetition) { return false; }
        ChangingSeriesFile = true;
        var ready = false;
        try
        {
            await PauseChangesAsync();
            if (!Views.Draw.CanLeaveDrawInput() || Views.Competitors.HasDeskDrafts && !await dialogs.ConfirmDiscardChangesAsync(Views.Competitors.DeskChangeLog.Count)
                || !await Views.Navigation.ConfirmLeavingTimingAsync() || !await FinishOpenSeriesAsync()) { return false; }
            // The last Details choice is written before the window goes; its own failure was already reported.
            await Views.Timing.TimingDetailsSaving;
            await GuardAsync(async () =>
            {
                var previous = Views.Series.CurrentSeries;
                await workspace.CloseAsync();
                RecordFileChange(previous, null);
                await LocalHistorySaved;
                await ChangeSeriesBackup().PreviousFinished;
                ready = true;
            });
            return ready;
        }
        finally { if (!ready) { ResumeChanges(); } }
    }
}
