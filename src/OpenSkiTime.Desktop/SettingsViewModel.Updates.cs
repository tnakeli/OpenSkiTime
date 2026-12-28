using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Application.Updates;

namespace OpenSkiTime.Desktop;

public enum UpdateCheckState { NotChecked, Checking, UpToDate, Available, Failed }

// Update checking (docs/updates.md): about 30 seconds after the main window opens, whenever Settings > About opens and
// on Check now. The request runs off the UI thread; a failed check shows only in About, never as a chip, dialog or
// status-line error. Without an UpdateClient (OPENSKITIME_UPDATE_MANIFEST=off, tests) nothing is ever requested.
public sealed partial class SettingsViewModel(DesktopViewModels views, SeriesWorkspace workspace,
    TimingReportDefaultsStore? reportDefaultsStore, FisTimingDeviceCache? timingDeviceCache,
    UpdateClient? updateClient, bool installedCopy)
    : WorkspaceViewModel(views), IDisposable
{
    public static readonly TimeSpan UpdateStartupDelay = TimeSpan.FromSeconds(30);
    // About is always the last settings tab (MainWindow.SettingsTabs).
    public const int AboutSettingsTab = 6;

    private readonly CancellationTokenSource _updateLifetime = new();
    private CancellationTokenSource? _updateCheck;
    private CancellationTokenSource? _updateDownload;
    private bool _updateDownloadFailed;
    private UpdateManifest? _offeredUpdate;
    private DateTimeOffset? _lastSuccessfulUpdateCheck;
    private bool _updateStartupScheduled;
    private bool _updatesDisposed;
    private bool _installerReady;
    private bool _restartRequested;
    internal UpdateRestart? UpdateRestartHandler { get; set; }
    internal Action<UpdateManifest>? RequestUpdateClose { get; set; }
    internal UpdateManifest? CurrentUpdateOffer => _offeredUpdate;
    internal string? CurrentSeriesPath => workspace.FilePath;
    internal bool IsUpdateRehearsal => updateClient?.Endpoint.Rehearsal == true;
    public string? UpdatedFrom { get; private set; }
    public Uri UpdatedReleaseNotesUri { get; } = new($"{ProductInfo.RepositoryUrl}/releases/tag/v{ProductInfo.Version}");

    public UpdateCheckState UpdateState { get; private set; }
    /// <summary>The running or last finished update check, for tests and orderly shutdown.</summary>
    public Task UpdateCheckTask { get; private set; } = Task.CompletedTask;
    public bool IsUpdateCheckingEnabled => updateClient is not null;
    public bool CanCheckForUpdates => updateClient is not null && !_updatesDisposed && UpdateState != UpdateCheckState.Checking && !IsDownloadingUpdate && !_restartRequested;
    public bool IsUpdateChipVisible => UpdateState == UpdateCheckState.Available;
    public string UpdateChipText { get; } = "Update available";
    public bool IsUpdateAvailable => _offeredUpdate is not null;
    private bool SupportsInstallerDownload => UpdateRestart.IsSupported(installedCopy);
    public bool ShowUpdateDownloadPageLink => IsUpdateAvailable && (!SupportsInstallerDownload || _updateDownloadFailed);
    public bool ShowDownloadUpdate => IsUpdateAvailable && SupportsInstallerDownload && !IsDownloadingUpdate && !_installerReady;
    public bool ShowRestartToUpdate => IsUpdateAvailable && SupportsInstallerDownload && _installerReady;
    public bool CanRestartToUpdate => ShowRestartToUpdate && CanCheckForUpdates && UpdateRestartHandler is not null && RequestUpdateClose is not null;
    public bool CanDownloadUpdate => ShowDownloadUpdate && CanCheckForUpdates;
    public bool IsDownloadingUpdate => _updateDownload is not null;
    public string? UpdateDownloadStatus { get; private set; }
    public Uri? UpdateReleaseNotesUri => _offeredUpdate is null ? null : new Uri(_offeredUpdate.ReleaseNotesUrl);
    public Uri UpdateDownloadPageUri { get; } = new(UpdateManifest.DownloadPageUrl);
    public string UpdateStatusText => UpdateState switch
    {
        UpdateCheckState.Checking => "Checking for updates…",
        UpdateCheckState.UpToDate => "Up to date" + CheckedAt(" · checked "),
        UpdateCheckState.Available => $"{ProductInfo.Name} {_offeredUpdate?.Version.Text} is available",
        UpdateCheckState.Failed => "Could not check for updates" + CheckedAt(" · last checked "),
        _ => "Not checked yet",
    };

    private string CheckedAt(string prefix)
        => _lastSuccessfulUpdateCheck is { } at ? prefix + at.ToString("HH:mm", CultureInfo.InvariantCulture) : "";

    public bool IsAboutOpen => Views.Navigation.IsSettingsSection && SelectedSettingsTab == AboutSettingsTab;

    /// <summary>Schedules the first check about 30 seconds after the main window opened; later calls do nothing.</summary>
    public Task ScheduleStartupUpdateCheck(TimeSpan? delay = null)
    {
        if (updateClient is null || _updatesDisposed || _updateStartupScheduled) { return Task.CompletedTask; }
        _updateStartupScheduled = true;
        return UpdateCheckTask = StartupUpdateCheckAsync(delay ?? UpdateStartupDelay, _updateLifetime.Token);
    }

    private async Task StartupUpdateCheckAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try { await Task.Delay(delay, Views.Window.Clock, cancellationToken); }
        catch (OperationCanceledException) { return; }
        await CheckForUpdatesAsync();
    }

    internal void CheckForUpdatesOnAboutOpened()
    {
        if (IsAboutOpen && CanCheckForUpdates) { UpdateCheckTask = CheckForUpdatesAsync(); }
    }

    [RelayCommand]
    private Task ShowAboutAsync() => Views.Navigation.ShowSettingsTabAsync(AboutSettingsTab);

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    public async Task CheckForUpdatesAsync()
    {
        if (updateClient is null || _updatesDisposed || !CanCheckForUpdates) { return; }
        var previous = UpdateState;
        using var check = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        _updateCheck = check;
        SetUpdateState(UpdateCheckState.Checking);
        try
        {
            var manifest = await Task.Run(() => updateClient.CheckAsync(check.Token), check.Token);
            var offered = UpdateOffer.IsOffered(ProductInfo.Version, manifest, updateClient.Endpoint.Rehearsal);
            var cached = offered && _installerReady && UpdateDownloader.SameInstaller(_offeredUpdate, manifest);
            if (offered && !cached && SupportsInstallerDownload && UpdateRestartHandler is { } restart)
            {
                try
                {
                    await Task.Run(() => restart.VerifyCachedInstaller(manifest), check.Token);
                    cached = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UpdateDownloadException)
                {
                    // A missing or invalid cached installer can be downloaded again.
                }
            }
            check.Token.ThrowIfCancellationRequested();
            _lastSuccessfulUpdateCheck = Views.Window.Clock.GetLocalNow();
            SetUpdateOffer(offered ? manifest : null);
            if (cached && !_installerReady)
            {
                _installerReady = true;
                _updateDownloadFailed = false;
                SetDownloadStatus("Installer verified. Ready to restart.");
            }
            SetUpdateState(offered ? UpdateCheckState.Available : UpdateCheckState.UpToDate);
        }
        catch (OperationCanceledException)
        {
            // Closed or disposed: leave the earlier result as it was.
            SetUpdateState(previous == UpdateCheckState.Checking ? UpdateCheckState.NotChecked : previous);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            SetUpdateOffer(null);
            SetUpdateState(UpdateCheckState.Failed);
        }
        finally { if (ReferenceEquals(_updateCheck, check)) { _updateCheck = null; } }
    }

    private void SetUpdateOffer(UpdateManifest? offer)
    {
        if (!UpdateDownloader.SameInstaller(_offeredUpdate, offer))
        {
            _installerReady = false;
            _updateDownloadFailed = false;
            SetDownloadStatus(null);
        }

        _offeredUpdate = offer;
    }

    private void SetUpdateState(UpdateCheckState state)
    {
        UpdateState = state;
        OnPropertyChanged(nameof(UpdateState));
        OnPropertyChanged(nameof(UpdateStatusText));
        OnPropertyChanged(nameof(IsUpdateChipVisible));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(UpdateReleaseNotesUri));
        NotifyDownloadState();
    }

    [RelayCommand(CanExecute = nameof(CanDownloadUpdate))]
    public async Task DownloadUpdateAsync()
    {
        if (!CanDownloadUpdate || updateClient is null || _offeredUpdate is not { } offer) { return; }

        using var download = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        _updateDownload = download;
        _updateDownloadFailed = false;
        SetDownloadStatus("Connecting to the installer server…");
        NotifyDownloadState();
        var progress = new Progress<int>(percent =>
        {
            if (ReferenceEquals(_updateDownload, download) && !download.IsCancellationRequested)
            {
                SetDownloadStatus(percent == 100 ? "Verifying installer…" : $"Downloading installer… {percent}%");
            }
        });

        try
        {
            var path = await Task.Run(() => updateClient.DownloadInstallerAsync(offer, progress, download.Token), download.Token);
            download.Token.ThrowIfCancellationRequested();
            _installerReady = true;
            SetDownloadStatus($"Verified installer saved to {path}");
        }
        catch (OperationCanceledException) when (download.IsCancellationRequested)
        {
            SetDownloadStatus("Download cancelled. Choose Download update to retry.");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _updateDownloadFailed = true;
            var reason = ex is UpdateDownloadException ? ex.Message : "Could not download or save the installer.";
            SetDownloadStatus($"{reason} Retry or open the download page.");
        }
        finally
        {
            _updateDownload = null;
            NotifyDownloadState();
        }
    }

    [RelayCommand]
    private void CancelUpdateDownload()
    {
        if (_updateDownload is not { IsCancellationRequested: false } download) { return; }
        download.Cancel();
        SetDownloadStatus("Cancelling download…");
    }

    [RelayCommand(CanExecute = nameof(CanRestartToUpdate))]
    private async Task RestartToUpdateAsync()
    {
        if (!CanRestartToUpdate || _offeredUpdate is not { } offer || UpdateRestartHandler is not { } restart) { return; }
        _restartRequested = true;
        NotifyDownloadState();
        try
        {
            await Task.Run(() => restart.VerifyCachedInstaller(offer));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UpdateDownloadException)
        {
            _installerReady = false;
            FinishUpdateClose($"Could not verify the saved installer. {ex.Message} Choose Download update to retry.");
            return;
        }

        if (!_updatesDisposed) { RequestUpdateClose?.Invoke(offer); }
    }

    internal void FinishUpdateClose(string? error = null)
    {
        _restartRequested = false;
        if (error is not null) { SetDownloadStatus(error); }
        NotifyDownloadState();
    }

    internal async Task RestoreAfterUpdateAsync(UpdateRestart restart, PendingUpdate pending)
    {
        if (!restart.IsSuccessful(pending))
        {
            Views.Window.SetStatus($"The update to {pending.TargetVersion} did not finish. Check the installer log at {pending.LogPath} and retry from Settings > About.", error: true);
            return;
        }

        UpdatedFrom = $"Updated from {pending.OldVersion}";
        OnPropertyChanged(nameof(UpdatedFrom));
        restart.CleanInstalledFile(pending);
        var message = $"Updated to {pending.TargetVersion}.";
        if (pending.SeriesPath is { } path)
        {
            await Views.Series.OpenRecentSeriesAsync(path);
            if (Views.Window.IsError || !Views.Series.IsOpen)
            {
                Views.Window.SetStatus($"{message} Could not reopen the previous series. {Views.Window.StatusMessage} Use File > Open to try again.", error: true);
                return;
            }
        }
        Views.Window.SetStatus(message);
    }

    internal void ReportInvalidUpdateState()
        => Views.Window.SetStatus("Could not read the previous update result. Check the installer log in the local Updates folder.", error: true);

    private void SetDownloadStatus(string? status)
    {
        UpdateDownloadStatus = status;
        OnPropertyChanged(nameof(UpdateDownloadStatus));
    }

    private void NotifyDownloadState()
    {
        OnPropertyChanged(nameof(ShowUpdateDownloadPageLink));
        OnPropertyChanged(nameof(ShowDownloadUpdate));
        OnPropertyChanged(nameof(IsDownloadingUpdate));
        OnPropertyChanged(nameof(CanCheckForUpdates));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
        DownloadUpdateCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(ShowRestartToUpdate));
        RestartToUpdateCommand.NotifyCanExecuteChanged();
    }

    public void Dispose()
    {
        _updatesDisposed = true;
        try { _updateLifetime.Cancel(); _updateLifetime.Dispose(); }
        catch (ObjectDisposedException) { }
    }

    partial void OnSelectedSettingsTabChanged(int value) { Views.Timing.UpdateTimingListening(); CheckForUpdatesOnAboutOpened(); }
}
