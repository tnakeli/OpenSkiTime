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

public sealed partial class ClientControl(DesktopViewModels views, SeriesWorkspace workspace,
    TimingPreferencesStore? timingPreferencesStore)
    : WorkspaceViewModel(views), IDisposable
{
    private ControlHost? _control;
    private volatile ChangeRequests? _requests;
    internal ChangeRequests? Requests => _requests;
    private volatile bool _allowWithoutAsking;
    private bool _refreshingControl;
    private bool _savingAccess;
    private DispatcherTimer? _controlTimer;
    internal sealed record PanelStatus(long Generation, DesktopStatus State);
    private volatile PanelStatus? _controlPanelStatus;
    internal PanelStatus? LivePanelStatus { get => _controlPanelStatus; set => _controlPanelStatus = value; }
    private bool _controlDisposed;
    private bool _retryDisable;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(AiControlAction), nameof(AiControlInstance))]
    private bool _aiControlEnabled;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PseudonymsAction), nameof(AccessLabel))]
    private bool _aiPseudonyms;
    public string PseudonymsAction => AiPseudonyms ? "Use real names" : "Use pseudonyms";
    [ObservableProperty] private string _aiControlStatus = "Read access is off.";
    public string AiControlAction => _retryDisable ? "Save off setting again" : AiControlEnabled ? "Turn off access" : "Allow read access";
    public string AiControlInstance => _control is { } host ? $"Instance {host.Record.Instance}" : "";

    partial void OnAiControlEnabledChanged(bool value) => Views.Competitors.RefreshAliases();

    internal void StartAiControl(bool changes = false, bool skipApprovals = false)
    {
        if (_control is not null || _controlDisposed) { return; }
        try
        {
            var reads = new ReadDispatcher(workspace, new AlgeDecoderFactory(), new SqliteAuditTrailReader(),
                ReadControlStatus, ReportStatusService.GetStatus, () => Requests,
                new ControlFiles(Views.AuditTrail.UiPreferences.LocalDirectory, () => workspace.FilePath, SavedBackupDirectory),
                new ControlPreferences(Views.Window.BackupPreferences.Load, SetBackupsFromClientAsync, Views.Competitors.CategoryRulePresetStore.ReadAsync,
                    StoreCategoriesFromClientAsync),
                new SkiAlpProControl(() => Views.AuditTrail.UiPreferences.Load().AdvancedMode, new AlgeDecoderFactory(),
                    SkiAlpProFileReader.ReadCheckedAsync, Views.Series.ReadStoredPointsLists, Views.Series.ImportTestRaceFromClientAsync),
                new ControlPoints(Views.Competitors.FisStore.LoadList, (date, token) => new FisPointsDownloader(Views.Competitors.PointsHttp)
                    .DownloadAsync(date, Views.Competitors.FisStore.ReadApiKey() ?? "", token), StorePointsFromClientAsync),
                new ControlDevices(() => timingPreferencesStore?.Load(), Views.Timing.SetDevicesFromClientAsync, Views.Timing.FetchDevicesFromClientAsync),
                new ControlReports(TimingReportViewModel.ReportSoftwareVersion, Views.Settings.ReportDefaultsStore.Load, SetReportDefaultsFromClientAsync, RefreshReportCatalogueAsync,
                    Views.TimingReport.ReportRecognizer.RecognizeAsync, ReadReportEvidenceFromClientAsync), new QuestPdfRenderer(), pseudonymise: AiPseudonyms);
            var dispatcher = new ControlDispatcher(workspace, reads, () => Requests, ChangeEventFromClientAsync, NavigateFromClientAsync,
                new WeatherBrowseClient(Views.RaceSetup.InformationHttp), new FisEventService(Views.RaceSetup.InformationHttp, Views.Competitors.FisStore.ReadApiKey),
                new RegistrationLookup(Views.Competitors.FissiApiHttp, Views.Competitors.ReadFissiApiKey), () => Views.Competitors.FisList, Views.Timing.Capture, Views.Timing.TimingFromClientAsync,
                new(UploadFromClientAsync, CheckSubmissionFromClientAsync), new(Views.Live.LiveFromClientAsync));
            _control = new ControlHost(Views.AuditTrail.UiPreferences.LocalDirectory, dispatcher);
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
            var response = await Views.Results.SharedFisRequestAsync((client, key) => dispatch.SendAsync(client, key, ct));
            Views.Results.ConfirmedModes[response.Submission.Uuid] = response.Submission.IsTest;
            return response;
        });

    private async Task<FisSubmissionResponse> CheckSubmissionFromClientAsync(Guid id, CancellationToken ct)
        => await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var response = await Views.Results.SharedFisRequestAsync((client, key) => client.PollAsync(id, key, ct));
            if (Views.Results.ConfirmedModes.TryGetValue(id, out var mode) && response.Submission.IsTest != mode)
            { throw new DomainValidationException("FIS changed the mode of this submission."); }
            Views.Results.ConfirmedModes[id] = response.Submission.IsTest;
            return response;
        });

    private async Task StorePointsFromClientAsync(byte[] bytes, FisPointsList parsed, string? expected, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (Views.Edits.IsDisposed || Requests is null || Views.Window.ChangingSeriesFile || _savingAccess ||
                Views.Competitors.IsFisBusy || Views.Competitors.IsFissiBusy || Views.Edits.OpenEditors().Any())
            { throw new ControlException(ControlErrors.Blocked, "Finish the open editor or operation first."); }
            Views.Competitors.IsFisBusy = true;
            try
            {
                await Views.Competitors.FisStore.SaveCheckedListAsync(bytes, expected);
                Views.Competitors.UseCachedList(parsed);
                Views.Competitors.ShowFisListInfo();
                Views.Competitors.RefreshFisSearch();
            }
            finally { Views.Competitors.IsFisBusy = false; }
        });
    }

    internal string SavedBackupDirectory()
    {
        try { return Views.Window.BackupPreferences.Load().Directory; }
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
            if (Views.Edits.IsDisposed || Requests is null || Views.Window.ChangingSeriesFile || _savingAccess ||
                Views.Window.SaveAutomaticBackupSettingsCommand.IsRunning || Views.Edits.OpenEditors().Any())
            { throw new ControlException(ControlErrors.Blocked, "Finish the open editor or operation first."); }
            if (Views.Window.GetAutomaticBackupSettings() != before || Views.Window.BackupPreferences.Load() != before)
            { throw new SeriesConflictException(); }
            await Views.Window.StoreBackupSettingsAsync(after);
        });
    }

    private async Task StoreCategoriesFromClientAsync(IReadOnlyList<CategoryRuleValues> before,
        IReadOnlyList<CategoryRuleValues> after, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            if (Views.Edits.IsDisposed || Requests is null || Views.Window.ChangingSeriesFile || _savingAccess ||
                Views.Competitors.SaveCategoryRulesPresetCommand.IsRunning || Views.Edits.OpenEditors().Any())
            { throw new ControlException(ControlErrors.Blocked, "Finish the open editor or operation first."); }
            await Views.Competitors.CategoryRulePresetStore.SaveAsync(after, before);
        });
    }

    internal void CheckWindowForClient(CommandTarget target, bool leaving, bool coordinated = false)
    {
        if (Views.Edits.IsDisposed || Views.Window.ChangingSeriesFile || _savingAccess || Requests is null || Views.Edits.ActiveOperations != 0 ||
            Views.Competitors.IsCommitting || Views.RaceSetup.IsSavingInformation ||
            Views.Draw.IsDrawBusy || Views.PdfFactory.IsPdfBusy || Views.Edits.OpenEditors().Any() || Views.Series.PendingCalendarCompetitions is not null ||
            // A card click deliberately leaves keyboard focus alone. It never excuses an actual unsaved edit.
            leaving && (target.ApprovedAt is null && IsEditingText?.Invoke() == true || !Views.Timing.TimingListeningTask.IsCompleted))
        { throw new ControlException(ControlErrors.Blocked, "Finish the open editor or operation in OpenSkiTime first."); }
        if (target.Generation != workspace.Session.Generation) { throw new SeriesConflictException(); }
        if (leaving && !coordinated && !workspace.CanSwitchFileFromClient)
        { throw new ControlException(ControlErrors.Blocked, "Only the operator can leave Timing or end capture."); }
    }

    private async Task LeaveTimingFromClientAsync(CommandTarget target, CancellationToken ct)
    {
        CheckWindowForClient(target, leaving: true, coordinated: true);
        if (workspace.CanSwitchFileFromClient) { return; }
        if (!Views.Navigation.IsTimingSection || Views.Timing.IsTimingBusy || Views.Timing.OpeningTimingRun)
        { throw new TimingBlockedException("Timing is busy. Wait for the current operation to finish."); }
        // Keep the window enabled until the device barrier and drain finish. The operator can always stop or retry.
        await Views.Timing.Capture.StopFromClientAsync(ct);
        Views.Timing.CancelPendingRetry();
        Views.Timing.RefreshTiming();
        CheckWindowForClient(target, leaving: true, coordinated: true);
        if (!Views.Navigation.IsTimingSection || Views.Timing.IsTimingBusy || Views.Timing.OpeningTimingRun || workspace.Timing?.IsActive == true)
        { throw new SeriesConflictException(); }
    }

    private async Task NavigateFromClientAsync(ControlView view, CommandTarget target, CancellationToken ct)
    {
        await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            ct.ThrowIfCancellationRequested();
            var race = target.CompetitionId is { } id
                ? Views.Series.Competitions.FirstOrDefault(x => x.Id == id) ?? throw new SeriesConflictException() : null;
            if (view == ControlView.AuditTrail && !Views.AuditTrail.AdvancedMode)
            { throw new ControlException(ControlErrors.Blocked, "The audit trail requires advanced mode."); }
            if (view == ControlView.TimingDevices) { Views.Timing.CheckDeviceEditors(); }
            await LeaveTimingFromClientAsync(target, ct);
            Views.Window.ChangingSeriesFile = ChangingEventFromClient = true;
            try
            {
                if (view == ControlView.TimingDevices)
                {
                    Views.Timing.CheckDeviceEditors();
                    if (timingPreferencesStore?.Load() is not null) { Views.TimingSettings.LoadTimingPreferences(); }
                }
                if (view is ControlView.StartLists or ControlView.RunInput)
                {
                    Views.Window.SetStatus($"Opening {race!.Values.ShortLabel} · Run {target.Run}…");
                    await Views.Draw.OpenDrawRunAsync(new(race!, target.Run!.Value));
                    if (!Views.Navigation.IsDrawSection || Views.Draw.DrawCompetition?.Id != race!.Id || Views.Draw.DrawRun != target.Run || Views.Window.IsError)
                    { throw new ControlException(ControlErrors.Blocked, "Cannot open the selected start list."); }
                    Views.Draw.IsResultInputOpen = view == ControlView.RunInput;
                    Views.Window.SetStatus($"{race.Values.ShortLabel} · Run {target.Run}");
                    return;
                }
                var (section, show) = Destination(view);
                await show();
                if (Views.Navigation.ActiveSection != section)
                { throw new ControlException(ControlErrors.Blocked, "The view could not be opened. Check the current event."); }
                if (race is not null) { await Views.Results.SelectActiveCompetitionAsync(race); }
            }
            finally
            {
                Views.Window.ChangingSeriesFile = ChangingEventFromClient = false;
                Views.Edits.PublishOpenEdits();
            }
        });
    }

    private (WorkspaceSection Section, Func<Task> Show) Destination(ControlView view) => view switch
    {
        ControlView.Series => (WorkspaceSection.Series, Views.Navigation.ShowSeriesAsync),
        ControlView.Competitions => (WorkspaceSection.Competitions, Views.Navigation.ShowCompetitionsAsync),
        ControlView.Competitors => (WorkspaceSection.Competitors, Views.Navigation.ShowCompetitorsAsync),
        ControlView.RaceSetup => (WorkspaceSection.RaceSetup, Views.RaceSetup.ShowRaceSetupAsync),
        ControlView.Results => (WorkspaceSection.Results, Views.Navigation.ShowResultsAsync),
        ControlView.TimingReport => (WorkspaceSection.TimingReport, Views.TimingReport.ShowTimingReportAsync),
        ControlView.PdfFactory => (WorkspaceSection.PdfFactory, Views.PdfFactory.ShowPdfFactoryAsync),
        ControlView.AuditTrail => (WorkspaceSection.AuditTrail, Views.AuditTrail.ShowAuditTrailAsync),
        // Opening Settings must not implicitly start the last-used device monitor or update check.
        ControlView.Settings => (WorkspaceSection.Settings, () => Views.Navigation.ShowSettingsTabAsync(4)),
        ControlView.TimingDevices => (WorkspaceSection.Settings, Views.Timing.ShowTimingDevicesAsync),
        ControlView.TimingReportSettings => (WorkspaceSection.Settings, Views.Settings.ShowTimingReportSettingsAsync),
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
            Views.Window.ChangingSeriesFile = ChangingEventFromClient = true;
            try
            {
                if (!backup && workspace.IsOpen && !await Views.Window.FinishOpenSeriesAsync())
                { throw new ControlException(ControlErrors.Blocked, "Finish closing the event in OpenSkiTime."); }
                if (Views.Edits.IsDisposed || Requests is null || Views.Edits.OpenEditors().Any()) { throw new SeriesConflictException(); }
                var result = await Task.Run(() => operation.Execute(ct), ct);
                switch (operation.Action)
                {
                    case EventFileAction.Create: await Views.Series.ShowCreatedSeriesAsync(result!); break;
                    case EventFileAction.Open:
                    case EventFileAction.Upgrade: await Views.Series.ShowOpenedSeriesAsync(result!); break;
                    case EventFileAction.Close: await Views.Series.ShowClosedSeriesAsync(); break;
                    case EventFileAction.Backup: Views.Window.SetStatus("Portable backup saved."); break;
                }
            }
            finally
            {
                ChangingEventFromClient = false;
                Views.Window.ResumeChanges();
                Views.Edits.PublishOpenEdits();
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
    public string AccessLabel => (!AiChangesEnabled ? "AI read access on" : SkipApprovals ? "AI changes · approvals off" : "AI changes on")
        + (AiPseudonyms ? " · pseudonyms" : "");

    private void SetAccess(bool changes, bool skipApprovals)
    {
        SkipApprovals = _allowWithoutAsking = changes && skipApprovals;
        AiChangesEnabled = changes;
        if (changes)
        {
            workspace.Session.Edits.Replace(Views.Edits.OpenEditors());
            _requests ??= new(workspace, () => !_allowWithoutAsking, new LocalCommandHistory(Views.AuditTrail.UiPreferences.LocalDirectory));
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
        if (!AiControlEnabled || Views.Window.ChangingSeriesFile || _savingAccess) { return; }
        _savingAccess = true;
        try
        {
            if (!changes) { await EndChangesAsync(); }
            else if (!skip) { SkipApprovals = _allowWithoutAsking = false; }
            await Task.Run(() => Views.AuditTrail.UiPreferences.SaveAiControl(true, changes, skip));
            Views.Window.RecordDesktopAction(!changes ? "access.readOnly" : skip ? "access.skipApprovals" : "access.requireApprovals");
            if (AiControlEnabled && !_controlDisposed) { SetAccess(changes, skip); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { Views.Window.SetStatus("Could not save AI access. Check the settings again before restarting.", error: true); }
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
            Views.Window.SetStatus(reply.Error?.Message ?? "Approved change saved.", error: reply.Error is not null && approve);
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
    private async Task ToggleAiPseudonymsAsync()
    {
        if (_savingAccess || Views.Window.ChangingSeriesFile || _retryDisable) { return; }
        _savingAccess = true;
        try
        {
            // Retire the old listener and its pending approvals before the setting changes. An old instance ID
            // must never silently connect to a window which has just started sharing real names.
            var restart = AiControlEnabled;
            var changes = AiChangesEnabled;
            var skip = SkipApprovals;
            if (restart) { await StopAiControlAsync(); }
            var enable = !AiPseudonyms;
            await Task.Run(() => Views.AuditTrail.UiPreferences.SaveAiPseudonyms(enable));
            AiPseudonyms = enable;
            Views.Window.RecordDesktopAction(enable ? "access.pseudonyms" : "access.realNames");
            if (restart) { StartAiControl(changes, skip); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AiControlStatus = "Access is off in this window. Could not save the name setting. Check settings before restarting.";
        }
        finally { _savingAccess = false; }
    }

    [RelayCommand]
    private async Task ToggleAiControlAsync()
    {
        if (_savingAccess || Views.Window.ChangingSeriesFile) { return; }
        _savingAccess = true;
        var enable = !_retryDisable && !AiControlEnabled;
        try
        {
            if (!enable) { await StopAiControlAsync(); }
            await Task.Run(() => Views.AuditTrail.UiPreferences.SaveAiControl(enable));
            Views.Window.RecordDesktopAction(enable ? "access.readOnly" : "access.off");
            _retryDisable = false;
            OnPropertyChanged(nameof(AiControlAction));
            if (enable)
            {
                StartAiControl();
                if (_retryDisable)
                {
                    // The discovery directory can be unavailable even when preferences are writable.
                    enable = false;
                    await Task.Run(() => Views.AuditTrail.UiPreferences.SaveAiControl(false));
                    Views.Window.RecordDesktopAction("access.off");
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
        finally { _savingAccess = false; }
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

    public void Dispose()
    {
        _controlDisposed = true;
        StopAiControlAsync().AsTask().GetAwaiter().GetResult();
    }

    internal static string? PublicLink(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var url) && url.Scheme is "http" or "https" && url.UserInfo.Length == 0
            ? url.GetLeftPart(UriPartial.Path) : null;

    // Called off the UI thread. Only read saved preferences and immutable snapshots, never controls or edit buffers.
    private DesktopStatus ReadControlStatus(string command)
    {
        if (command == "timing.clocks") { return new() { Warnings = Views.Timing.ClockAlerts }; }
        if (command == "series.recent") { return new() { RecentFiles = Views.Series.RecentSeriesStore.RecordedPaths() }; }
        if (command == "live.status")
        { return _controlPanelStatus is { } panel && panel.Generation == workspace.Session.Generation ? panel.State : new(); }
        if (command == "competitions.checklist")
        {
            var saved = Views.Settings.ReportDefaultsStore.Load();
            string[] names = ["Timer A", "Timer B", "Start gate", "Start clock", "Finish cells A", "Finish cells B"];
            var devices = SettingsViewModel.ReportDevices(saved).Take(names.Length).Select((d, i) => (names[i], d.Brand, d.Model)).ToArray();
            return new() { TimingReportSetup = RaceSetupChecklist.TimingReport(saved.ChiefOfTiming.LastName, saved.Timekeeper.LastName, devices) };
        }
        var configuration = timingPreferencesStore?.Load();
        var assignments = configuration?.Assignments ?? [];
        return new()
        {
            // Enumerating serial ports does not open a device. The UI cache may never have been populated.
            DeviceVersion = ControlDevices.Version(configuration),
            UsbIds = Views.TimingSettings.DeviceCatalog.TimyUsbDevices().Select(x => x.Id).ToArray(),
            Ports = Views.TimingSettings.DeviceCatalog.SerialPorts().Select(x => x.Name).ToArray(),
            Devices = assignments.Select(DescribeDevice).ToArray(),
            Clocks = Enum.GetValues<CaptureRole>().Select(Views.Timing.Capture.RoleStatus).ToArray()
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
