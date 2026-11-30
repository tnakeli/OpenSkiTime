using System.Globalization;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Application.Updates;

namespace OpenSkiTime.Desktop;

public enum UpdateCheckState { NotChecked, Checking, UpToDate, Available, Failed }

// Update checking (docs/updates.md): about 30 seconds after the main window opens, whenever Settings > About opens and
// on Check now. The request runs off the UI thread; a failed check shows only in About, never as a chip, dialog or
// status-line error. Without an UpdateClient (OPENSKITIME_UPDATE_MANIFEST=off, tests) nothing is ever requested.
public sealed partial class MainViewModel
{
    public static readonly TimeSpan UpdateStartupDelay = TimeSpan.FromSeconds(30);
    public const int AboutSettingsTab = 4;

    private readonly CancellationTokenSource _updateLifetime = new();
    private CancellationTokenSource? _updateCheck;
    private UpdateManifest? _offeredUpdate;
    private DateTimeOffset? _lastSuccessfulUpdateCheck;
    private bool _updateStartupScheduled;
    private bool _updatesDisposed;

    public UpdateCheckState UpdateState { get; private set; }
    /// <summary>The running or last finished update check, for tests and orderly shutdown.</summary>
    public Task UpdateCheckTask { get; private set; } = Task.CompletedTask;
    public bool IsUpdateCheckingEnabled => updateClient is not null;
    public bool CanCheckForUpdates => updateClient is not null && UpdateState != UpdateCheckState.Checking;
    public bool IsUpdateChipVisible => UpdateState == UpdateCheckState.Available;
    public string UpdateChipText { get; } = "Update available";
    public bool IsUpdateAvailable => _offeredUpdate is not null;
    /// <summary>Installed copies will install the update in a later release; copies without unins000.exe only link to the download page.</summary>
    public bool ShowUpdateDownloadPageLink => IsUpdateAvailable && !installedCopy;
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

    public bool IsAboutOpen => IsSettingsSection && SelectedSettingsTab == AboutSettingsTab;

    /// <summary>Schedules the first check about 30 seconds after the main window opened; later calls do nothing.</summary>
    public Task ScheduleStartupUpdateCheck(TimeSpan? delay = null)
    {
        if (updateClient is null || _updatesDisposed || _updateStartupScheduled) { return Task.CompletedTask; }
        _updateStartupScheduled = true;
        return UpdateCheckTask = StartupUpdateCheckAsync(delay ?? UpdateStartupDelay, _updateLifetime.Token);
    }

    private async Task StartupUpdateCheckAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        try { await Task.Delay(delay, timeProvider ?? TimeProvider.System, cancellationToken); }
        catch (OperationCanceledException) { return; }
        await CheckForUpdatesAsync();
    }

    private void CheckForUpdatesOnAboutOpened()
    {
        if (IsAboutOpen && CanCheckForUpdates) { UpdateCheckTask = CheckForUpdatesAsync(); }
    }

    [RelayCommand]
    private void ShowAbout() { SelectedSettingsTab = AboutSettingsTab; ShowSettings(); }

    [RelayCommand(CanExecute = nameof(CanCheckForUpdates))]
    public async Task CheckForUpdatesAsync()
    {
        if (updateClient is null || _updatesDisposed || UpdateState == UpdateCheckState.Checking) { return; }
        var previous = UpdateState;
        using var check = CancellationTokenSource.CreateLinkedTokenSource(_updateLifetime.Token);
        _updateCheck = check;
        SetUpdateState(UpdateCheckState.Checking);
        try
        {
            var manifest = await Task.Run(() => updateClient.CheckAsync(check.Token), check.Token);
            _lastSuccessfulUpdateCheck = (timeProvider ?? TimeProvider.System).GetLocalNow();
            var offered = UpdateOffer.IsOffered(ProductInfo.Version, manifest, updateClient.Endpoint.Rehearsal);
            _offeredUpdate = offered ? manifest : null;
            SetUpdateState(offered ? UpdateCheckState.Available : UpdateCheckState.UpToDate);
        }
        catch (OperationCanceledException)
        {
            // Closed or disposed: leave the earlier result as it was.
            SetUpdateState(previous == UpdateCheckState.Checking ? UpdateCheckState.NotChecked : previous);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _offeredUpdate = null;
            SetUpdateState(UpdateCheckState.Failed);
        }
        finally { if (ReferenceEquals(_updateCheck, check)) { _updateCheck = null; } }
    }

    private void SetUpdateState(UpdateCheckState state)
    {
        UpdateState = state;
        OnPropertyChanged(nameof(UpdateState));
        OnPropertyChanged(nameof(UpdateStatusText));
        OnPropertyChanged(nameof(IsUpdateChipVisible));
        OnPropertyChanged(nameof(IsUpdateAvailable));
        OnPropertyChanged(nameof(ShowUpdateDownloadPageLink));
        OnPropertyChanged(nameof(UpdateReleaseNotesUri));
        OnPropertyChanged(nameof(CanCheckForUpdates));
        CheckForUpdatesCommand.NotifyCanExecuteChanged();
    }

    private void DisposeUpdates()
    {
        _updatesDisposed = true;
        try { _updateLifetime.Cancel(); _updateLifetime.Dispose(); }
        catch (ObjectDisposedException) { }
    }
}
