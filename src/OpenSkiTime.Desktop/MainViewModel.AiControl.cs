using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.AiControl;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Integrations;
using OpenSkiTime.Persistence;
using OpenSkiTime.Reporting;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    private ControlHost? _control;
    private volatile ChangeRequests? _requests;
    internal ChangeRequests? Requests => _requests;
    private volatile bool _allowWithoutAsking;
    private bool _refreshingControl;
    private bool _savingAccess;
    private DispatcherTimer? _controlTimer;
    private sealed record PanelStatus(long Generation, DesktopStatus State);
    private volatile PanelStatus? _controlPanelStatus;
    private bool _controlDisposed;
    private bool _retryDisable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiControlAction), nameof(AiControlInstance))]
    private bool _aiControlEnabled;
    [ObservableProperty] private string _aiControlStatus = "Read access is off.";
    public string AiControlAction => _retryDisable ? "Save off setting again" : AiControlEnabled ? "Turn off access" : "Allow read access";
    public string AiControlInstance => _control is { } host ? $"Instance {host.Record.Instance}" : "";

    private void StartAiControl(bool changes = false, bool skipApprovals = false)
    {
        if (_control is not null || _controlDisposed) { return; }
        try
        {
            var reads = new ReadDispatcher(workspace, new AlgeDecoderFactory(), new SqliteAuditTrailReader(),
                ReadControlStatus, ReportStatusService.GetStatus, () => Requests,
                new ControlFiles(_uiPreferences.LocalDirectory, () => workspace.FilePath, SavedBackupDirectory),
                new ControlPreferences(_backupPreferences.Load, SetBackupsFromClientAsync, _categoryRulePresetStore.ReadAsync,
                    StoreCategoriesFromClientAsync),
                new SkiAlpProControl(() => _uiPreferences.Load().AdvancedMode, new AlgeDecoderFactory(),
                    SkiAlpProFileReader.ReadCheckedAsync, ReadStoredPointsLists, ImportTestRaceFromClientAsync),
                new ControlPoints(_fisStore.LoadList, (date, token) => new FisPointsDownloader(_pointsHttp)
                    .DownloadAsync(date, _fisStore.ReadApiKey() ?? "", token), StorePointsFromClientAsync),
                new ControlDevices(() => timingPreferencesStore?.Load(), SetDevicesFromClientAsync, FetchDevicesFromClientAsync),
                new ControlReports(ReportSoftwareVersion, _reportDefaultsStore.Load, SetReportDefaultsFromClientAsync, RefreshReportCatalogueAsync,
                    _reportRecognizer.RecognizeAsync, ReadReportEvidenceFromClientAsync), new QuestPdfRenderer());
            var dispatcher = new ControlDispatcher(workspace, reads, () => Requests, ChangeEventFromClientAsync, NavigateFromClientAsync,
                new WeatherBrowseClient(_informationHttp), new FisEventService(_informationHttp, _fisStore.ReadApiKey),
                new RegistrationLookup(_fissiApiHttp, ReadFissiApiKey), () => _fisList, Capture, TimingFromClientAsync,
                new(UploadFromClientAsync, CheckSubmissionFromClientAsync), new(LiveFromClientAsync));
            _control = new ControlHost(_uiPreferences.LocalDirectory, dispatcher);
            SetAccess(changes, skipApprovals);
            AiControlEnabled = true;
            UpdateControlStatus();
            _controlTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _controlTimer.Tick += ControlStatusTick;
            _controlTimer.Start();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            _retryDisable = true;
            OnPropertyChanged(nameof(AiControlAction));
            AiControlStatus = "Could not start read access. Turn off the saved setting or check local application data permissions.";
        }
    }

    private async Task<FisSubmissionResponse> UploadFromClientAsync(FisDispatch dispatch, CancellationToken ct)
        => await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var response = await SharedFisRequestAsync((client, key) => dispatch.SendAsync(client, key, ct));
            _confirmedModes[response.Submission.Uuid] = response.Submission.IsTest;
            return response;
        });

    private async Task<FisSubmissionResponse> CheckSubmissionFromClientAsync(Guid id, CancellationToken ct)
        => await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var response = await SharedFisRequestAsync((client, key) => client.PollAsync(id, key, ct));
            if (_confirmedModes.TryGetValue(id, out var mode) && response.Submission.IsTest != mode)
            { throw new DomainValidationException("FIS changed the mode of this submission."); }
            _confirmedModes[id] = response.Submission.IsTest;
            return response;
        });

    private async Task StorePointsFromClientAsync(byte[] bytes, FisPointsList parsed, string? expected, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || Requests is null || _changingSeriesFile || _savingAccess ||
                IsFisBusy || IsFissiBusy || OpenEditors().Any())
            { throw new ControlException(ControlErrors.Blocked, "Finish the open editor or operation first."); }
            IsFisBusy = true;
            try
            {
                await _fisStore.SaveCheckedListAsync(bytes, expected);
                _fisList = parsed;
                _fisCacheLoaded = true;
                ShowFisListInfo();
                RefreshFisSearch();
            }
            finally { IsFisBusy = false; }
        });
    }

    private string SavedBackupDirectory()
    {
        try { return _backupPreferences.Load().Directory; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { throw new ControlException(ControlErrors.Blocked, "Check the saved backup folder in OpenSkiTime."); }
    }

    [ObservableProperty] private bool _changingEventFromClient;
    internal Func<bool>? IsEditingText { get; set; }

    private async Task SetBackupsFromClientAsync(AutomaticBackupSettings before, AutomaticBackupSettings after, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || Requests is null || _changingSeriesFile || _savingAccess ||
                SaveAutomaticBackupSettingsCommand.IsRunning || OpenEditors().Any())
            { throw new ControlException(ControlErrors.Blocked, "Finish the open editor or operation first."); }
            if (GetAutomaticBackupSettings() != before || _backupPreferences.Load() != before)
            { throw new SeriesConflictException(); }
            await StoreBackupSettingsAsync(after);
        });
    }

    private async Task StoreCategoriesFromClientAsync(IReadOnlyList<CategoryRuleValues> before,
        IReadOnlyList<CategoryRuleValues> after, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (_disposed || Requests is null || _changingSeriesFile || _savingAccess ||
                SaveCategoryRulesPresetCommand.IsRunning || OpenEditors().Any())
            { throw new ControlException(ControlErrors.Blocked, "Finish the open editor or operation first."); }
            await _categoryRulePresetStore.SaveAsync(after, before);
        });
    }

    private void CheckWindowForClient(CommandTarget target, bool leaving, bool coordinated = false)
    {
        if (_disposed || _changingSeriesFile || _savingAccess || Requests is null || _viewOperations != 0 ||
            _deskCommitGate.CurrentCount == 0 || _informationSaveGate.CurrentCount == 0 ||
            IsDrawBusy || IsPdfBusy || OpenEditors().Any() || _pendingCalendarCompetitions is not null ||
            // A card click deliberately leaves keyboard focus alone. It never excuses an actual unsaved edit.
            leaving && (target.ApprovedAt is null && IsEditingText?.Invoke() == true || !TimingListeningTask.IsCompleted))
        { throw new ControlException(ControlErrors.Blocked, "Finish the open editor or operation in OpenSkiTime first."); }
        if (target.Generation != workspace.Session.Generation) { throw new SeriesConflictException(); }
        if (leaving && !coordinated && !workspace.CanSwitchFileFromClient)
        { throw new ControlException(ControlErrors.Blocked, "Only the operator can leave Timing or end capture."); }
    }

    private async Task LeaveTimingFromClientAsync(CommandTarget target, CancellationToken ct)
    {
        CheckWindowForClient(target, leaving: true, coordinated: true);
        if (workspace.CanSwitchFileFromClient) { return; }
        if (!IsTimingSection || IsTimingBusy || _openingTimingRun)
        { throw new TimingBlockedException("Timing is busy. Wait for the current operation to finish."); }
        // Keep the window enabled until the device barrier and drain finish. The operator can always stop or retry.
        await Capture.StopFromClientAsync(ct);
        _timingRetryAt = long.MaxValue;
        RefreshTiming();
        CheckWindowForClient(target, leaving: true, coordinated: true);
        if (!IsTimingSection || IsTimingBusy || _openingTimingRun || workspace.Timing?.IsActive == true)
        { throw new SeriesConflictException(); }
    }

    private async Task NavigateFromClientAsync(ControlView view, CommandTarget target, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var race = target.CompetitionId is { } id
                ? Competitions.FirstOrDefault(x => x.Id == id) ?? throw new SeriesConflictException() : null;
            if (view == ControlView.AuditTrail && !AdvancedMode)
            { throw new ControlException(ControlErrors.Blocked, "The audit trail requires advanced mode."); }
            if (view == ControlView.TimingDevices) { CheckDeviceEditors(); }
            await LeaveTimingFromClientAsync(target, ct);
            _changingSeriesFile = ChangingEventFromClient = true;
            try
            {
                if (view == ControlView.TimingDevices)
                {
                    CheckDeviceEditors();
                    if (timingPreferencesStore?.Load() is not null) { LoadTimingPreferences(); }
                }
                if (view is ControlView.StartLists or ControlView.RunInput)
                {
                    SetStatus($"Opening {race!.Values.ShortLabel} · Run {target.Run}…");
                    await OpenDrawRunAsync(new(race!, target.Run!.Value));
                    if (!IsDrawSection || DrawCompetition?.Id != race!.Id || DrawRun != target.Run || IsError)
                    { throw new ControlException(ControlErrors.Blocked, "Cannot open the selected start list."); }
                    IsResultInputOpen = view == ControlView.RunInput;
                    SetStatus($"{race.Values.ShortLabel} · Run {target.Run}");
                    return;
                }
                var (section, show) = Destination(view);
                await show();
                if (ActiveSection != section)
                { throw new ControlException(ControlErrors.Blocked, "The view could not be opened. Check the current event."); }
                if (race is not null) { await SelectActiveCompetitionAsync(race); }
            }
            finally
            {
                _changingSeriesFile = ChangingEventFromClient = false;
                PublishOpenEdits();
            }
        });
    }

    private (WorkspaceSection Section, Func<Task> Show) Destination(ControlView view) => view switch
    {
        ControlView.Series => (WorkspaceSection.Series, ShowSeriesAsync),
        ControlView.Competitions => (WorkspaceSection.Competitions, ShowCompetitionsAsync),
        ControlView.Competitors => (WorkspaceSection.Competitors, ShowCompetitorsAsync),
        ControlView.RaceSetup => (WorkspaceSection.RaceSetup, ShowRaceSetupAsync),
        ControlView.Results => (WorkspaceSection.Results, ShowResultsAsync),
        ControlView.TimingReport => (WorkspaceSection.TimingReport, ShowTimingReportAsync),
        ControlView.PdfFactory => (WorkspaceSection.PdfFactory, ShowPdfFactoryAsync),
        ControlView.AuditTrail => (WorkspaceSection.AuditTrail, ShowAuditTrailAsync),
        // Opening Settings must not implicitly start the last-used device monitor or update check.
        ControlView.Settings => (WorkspaceSection.Settings, () => ShowSettingsTabAsync(4)),
        ControlView.TimingDevices => (WorkspaceSection.Settings, ShowTimingDevicesAsync),
        ControlView.TimingReportSettings => (WorkspaceSection.Settings, ShowTimingReportSettingsAsync),
        _ => throw new ControlException(ControlErrors.Invalid, "Unknown view.")
    };

    private async Task ChangeEventFromClientAsync(EventFileOperation operation, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var backup = operation.Action == EventFileAction.Backup;
            if (backup) { CheckWindowForClient(operation.Target, leaving: false); }
            else { await LeaveTimingFromClientAsync(operation.Target, ct); }

            // The coordinator already owns admission and has lapsed the other previews. Do not
            // try to enter it recursively. This path cannot confirm, discard or flush an open edit.
            _changingSeriesFile = ChangingEventFromClient = true;
            try
            {
                if (!backup && workspace.IsOpen && !await FinishOpenSeriesAsync())
                { throw new ControlException(ControlErrors.Blocked, "Finish closing the event in OpenSkiTime."); }
                if (_disposed || Requests is null || OpenEditors().Any()) { throw new SeriesConflictException(); }
                var result = await Task.Run(() => operation.Execute(ct), ct);
                switch (operation.Action)
                {
                    case EventFileAction.Create: await ShowCreatedSeriesAsync(result!); break;
                    case EventFileAction.Open:
                    case EventFileAction.Upgrade: await ShowOpenedSeriesAsync(result!); break;
                    case EventFileAction.Close: await ShowClosedSeriesAsync(); break;
                    case EventFileAction.Backup: SetStatus("Portable backup saved."); break;
                }
            }
            finally
            {
                ChangingEventFromClient = false;
                ResumeChanges();
                PublishOpenEdits();
            }
        });
    }

    private async void ControlStatusTick(object? sender, EventArgs args)
    {
        UpdateControlStatus();
        if (Requests is not { } requests || _refreshingControl) { return; }
        _refreshingControl = true;
        try
        {
            await Task.Run(requests.ExpireAsync);
            RefreshApproval();
        }
        catch (ObjectDisposedException) when (Requests != requests) { /* Access was turned off. */ }
        finally { _refreshingControl = false; }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ChangesAction), nameof(AccessLabel))]
    private bool _aiChangesEnabled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ApprovalsAction), nameof(AccessLabel))]
    private bool _skipApprovals;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasApproval))]
    private ApprovalCard? _approval;
    public bool HasApproval => Approval is not null;
    public string ChangesAction => AiChangesEnabled ? "Return to read only" : "Allow changes";
    public string ApprovalsAction => SkipApprovals ? "Require approval" : "Skip optional approvals";
    public string AccessLabel => !AiChangesEnabled ? "AI read access on" : SkipApprovals ? "AI changes · approvals off" : "AI changes on";

    private void SetAccess(bool changes, bool skipApprovals)
    {
        SkipApprovals = _allowWithoutAsking = changes && skipApprovals;
        AiChangesEnabled = changes;
        if (changes)
        {
            workspace.Session.Edits.Replace(OpenEditors());
            _requests ??= new(workspace, () => !_allowWithoutAsking, new LocalCommandHistory(_uiPreferences.LocalDirectory));
        }
    }

    internal void RefreshApproval() => Approval = Requests?.First;

    private async Task EndChangesAsync()
    {
        var requests = Requests;
        requests?.StopAccepting();
        _requests = null;
        workspace.Session.Edits.Replace([]);
        SetAccess(false, false);
        RefreshApproval();
        if (requests is not null) { await Task.Run(async () => await requests.DisposeAsync()).ConfigureAwait(false); }
    }

    [RelayCommand]
    private Task ToggleAiChangesAsync() => ChangeAccessAsync(!AiChangesEnabled, false);

    [RelayCommand]
    private Task ToggleAiApprovalsAsync() => ChangeAccessAsync(AiChangesEnabled, !SkipApprovals);

    private async Task ChangeAccessAsync(bool changes, bool skip)
    {
        if (!AiControlEnabled || _changingSeriesFile || _savingAccess) { return; }
        _savingAccess = true;
        try
        {
            if (!changes) { await EndChangesAsync(); }
            else if (!skip) { SkipApprovals = _allowWithoutAsking = false; }
            await Task.Run(() => _uiPreferences.SaveAiControl(true, changes, skip));
            RecordDesktopAction(!changes ? "access.readOnly" : skip ? "access.skipApprovals" : "access.requireApprovals");
            if (AiControlEnabled && !_controlDisposed) { SetAccess(changes, skip); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { SetStatus("Could not save AI access. Check the settings again before restarting.", error: true); }
        finally { _savingAccess = false; }
    }

    [RelayCommand]
    private Task ApproveRequestAsync(ApprovalCard card) => DecideRequestAsync(card, true);

    [RelayCommand]
    private Task RejectRequestAsync(ApprovalCard card) => DecideRequestAsync(card, false);

    private async Task DecideRequestAsync(ApprovalCard card, bool approve)
    {
        if (card is null || Requests is not { } requests || Approval != card) { return; }
        try
        {
            var reply = await Task.Run(() => requests.DecideAsync(card.Key, approve));
            if (Requests != requests || reply is null) { return; }
            SetStatus(reply.Error?.Message ?? "Approved change saved.", error: reply.Error is not null && approve);
            RefreshApproval();
        }
        catch (ObjectDisposedException) when (Requests != requests) { /* Access was turned off. */ }
    }

    private void UpdateControlStatus()
    {
        if (_control is not { } host) { return; }
        AiControlStatus = host.Connections > 0 ? $"Connected clients: {host.Connections}" :
            host.LastConnection is { } at ? "Listening · Last connection " + at.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
                : "Listening for local clients.";
    }

    [RelayCommand]
    private async Task ToggleAiControlAsync()
    {
        if (_savingAccess || _changingSeriesFile) { return; }
        var enable = !_retryDisable && !AiControlEnabled;
        if (!enable) { await StopAiControlAsync(); }
        try
        {
            await Task.Run(() => _uiPreferences.SaveAiControl(enable));
            RecordDesktopAction(enable ? "access.readOnly" : "access.off");
            _retryDisable = false;
            OnPropertyChanged(nameof(AiControlAction));
            if (enable)
            {
                StartAiControl();
                if (_retryDisable)
                {
                    // The discovery directory can be unavailable even when preferences are writable.
                    enable = false;
                    await Task.Run(() => _uiPreferences.SaveAiControl(false));
                    RecordDesktopAction("access.off");
                    _retryDisable = false;
                    OnPropertyChanged(nameof(AiControlAction));
                    AiControlStatus = "Could not start read access. Access is off. Check local application data permissions.";
                }
            }
            else { AiControlStatus = "Read access is off."; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _retryDisable = !enable;
            OnPropertyChanged(nameof(AiControlAction));
            AiControlStatus = enable ? "Could not save the setting. Read access is off." :
                "Access is off in this window. Saving failed. Retry before restarting or opening another window.";
        }
    }

    private async ValueTask StopAiControlAsync()
    {
        if (_controlTimer is { } timer) { timer.Stop(); timer.Tick -= ControlStatusTick; _controlTimer = null; }
        var host = _control;
        _control = null;
        AiControlEnabled = false;
        var closing = EndChangesAsync();
        if (host is not null) { await host.DisposeAsync().ConfigureAwait(false); }
        await closing.ConfigureAwait(false);
    }

    private void DisposeAiControl()
    {
        _controlDisposed = true;
        StopAiControlAsync().AsTask().GetAwaiter().GetResult();
    }

    private static string? PublicLink(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.UserInfo.Length == 0
            ? url.GetLeftPart(UriPartial.Path) : null;

    // Called off the UI thread. Only read saved preferences and immutable snapshots, never controls or edit buffers.
    private DesktopStatus ReadControlStatus(string command)
    {
        if (command == "timing.clocks") { return new() { Warnings = _controlAlerts }; }
        if (command == "series.recent") { return new() { RecentFiles = _recentSeriesStore.RecordedPaths() }; }
        if (command == "live.status")
        { return _controlPanelStatus is { } panel && panel.Generation == workspace.Session.Generation ? panel.State : new(); }
        if (command == "competitions.checklist")
        {
            var saved = _reportDefaultsStore.Load();
            string[] names = ["Timer A", "Timer B", "Start gate", "Start clock", "Finish cells A", "Finish cells B"];
            var devices = ReportDevices(saved).Take(names.Length).Select((d, i) => (names[i], d.Brand, d.Model)).ToArray();
            return new() { TimingReportSetup = RaceSetupChecklist.TimingReport(saved.ChiefOfTiming.LastName, saved.Timekeeper.LastName, devices) };
        }
        var configuration = timingPreferencesStore?.Load();
        var assignments = configuration?.Assignments ?? [];
        return new()
        {
            // Enumerating serial ports does not open a device. The UI cache may never have been populated.
            DeviceVersion = ControlDevices.Version(configuration),
            UsbIds = _deviceCatalog.TimyUsbDevices().Select(x => x.Id).ToArray(),
            Ports = _deviceCatalog.SerialPorts().Select(x => x.Name).ToArray(),
            Devices = assignments.Select(DescribeDevice).ToArray(),
            Clocks = Enum.GetValues<CaptureRole>().Select(Capture.RoleStatus).ToArray()
        };
    }

    private DeviceStatus DescribeDevice(TimingSourceAssignment assignment)
    {
        var role = assignment.Role;
        var connection = assignment.Connection;
        var support = role.IsPrimary ? null : workspace.Auxiliary?.State(role.IsBackup ? AuxiliaryTimingRole.B :
            role.Kind == TimingRoleKind.HandStart ? AuxiliaryTimingRole.HandStart : AuxiliaryTimingRole.HandFinish);
        var options = role.IsPrimary ? workspace.Timing?.ActiveCaptureOptions : support?.AllOptions;
        var key = TimingSignals.DeviceKey(connection);
        var deviceId = connection.AlgeDeviceId.Trim();
        var mapped = options?.Any(o => TimingSignals.DeviceKey(o, deviceId) == key &&
            o.Position(assignment.Channel, deviceId) == TimingRoleConfiguration.Position(role)) == true;
        var signals = role.IsPrimary ? workspace.Timing?.RecentSignals : support?.Signals;
        var last = signals?.Where(x => mapped && x.Channel == assignment.Channel && x.Device == key)
            .Max(x => (DateTimeOffset?)x.ReceivedAt);
        var receiving = mapped && (role.IsPrimary ? workspace.Timing?.IsReceiving == true : support?.IsReceiving == true);
        var endpoint = connection.Source switch
        {
            TimingSourceType.Mt1Serial => connection.Port,
            TimingSourceType.TimyUsb => "USB",
            TimingSourceType.AlgeResults => "ALGE Results",
            _ => connection.SourceLabel
        };
        return new(role.Label, connection.SourceLabel, endpoint, assignment.Channel, receiving, last);
    }
}
