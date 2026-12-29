using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class TimingReportViewModel
{
    [ObservableProperty] private FisUploadOutcome? _reportSubmissionOutcome;
    [ObservableProperty] private bool _isReportSendConfirmationOpen;
    [ObservableProperty] private bool _isReportFisResponseVisible;
    [ObservableProperty] private bool _isReportSubmitting;
    [ObservableProperty] private string _reportSubmissionId = "";
    [ObservableProperty] private string _reportXmlFileName = "";
    [ObservableProperty] private string _reportXmlState = "";
    [ObservableProperty] private string _reportXmlSavedNote = "";
    private readonly Dictionary<Guid, (string Id, FisUploadOutcome? Outcome)> _reportSubmissionDisplays = [];

    public bool CanSendReportToFis => !IsReportBusy && _reportDraft is not null;
    public bool CanCheckReportSubmission => !IsReportBusy && Guid.TryParse(ReportSubmissionId, out var id) && id != Guid.Empty;
    public bool HasReportSubmissionOutcome => ReportSubmissionOutcome is not null;
    public bool NoReportSubmissionOutcome => ReportSubmissionOutcome is null;
    public string ReportFisResponseButtonLabel => IsReportFisResponseVisible ? "Hide FIS response" : "View FIS response";
    public string ReportSendConfirmationText => $"Send {ReportXmlFileName} to FIS as the timing report of {ReportCompetition?.Values.Name}? FIS stores and processes it.";

    partial void OnIsReportBusyChanged(bool value) { OnPropertyChanged(nameof(CanSendReportToFis)); OnPropertyChanged(nameof(CanCheckReportSubmission)); }
    partial void OnReportSubmissionIdChanged(string value) => OnPropertyChanged(nameof(CanCheckReportSubmission));
    partial void OnIsReportFisResponseVisibleChanged(bool value) => OnPropertyChanged(nameof(ReportFisResponseButtonLabel));
    partial void OnIsReportSendConfirmationOpenChanged(bool value) => OnPropertyChanged(nameof(ReportSendConfirmationText));
    partial void OnReportXmlFileNameChanged(string value) => OnPropertyChanged(nameof(ReportSendConfirmationText));
    partial void OnReportSubmissionOutcomeChanged(FisUploadOutcome? value)
    {
        OnPropertyChanged(nameof(HasReportSubmissionOutcome)); OnPropertyChanged(nameof(NoReportSubmissionOutcome));
        if (value is null) { IsReportFisResponseVisible = false; }
    }
    private CancellationTokenSource? _reportSubmissionCancellation;
    partial void OnSelectedReportApprovalChanged(ApprovedTimingReport? value)
    {
        IsReportSendConfirmationOpen = false;
        ShowReportSubmission(value);
        RefreshReportXmlInfo();
        _ = DesktopFailures.ObserveAsync(LoadReportSubmissionAsync(value));
    }

    // The answers FIS gave to this XML revision: from this session, or read back from the event file.
    // Without an XML revision the key is the competition itself, so an answer never shows on another report.
    private Guid ReportDisplayKey(ApprovedTimingReport? approval) => approval?.Id ?? ReportCompetition?.Id ?? Guid.Empty;

    private void ShowReportSubmission(ApprovedTimingReport? approval)
    {
        if (_reportSubmissionDisplays.TryGetValue(ReportDisplayKey(approval), out var shown)) { ReportSubmissionId = shown.Id; ReportSubmissionOutcome = shown.Outcome; }
        else { ReportSubmissionId = ""; ReportSubmissionOutcome = null; }
    }

    private async Task LoadReportSubmissionAsync(ApprovedTimingReport? approval)
    {
        if (approval is null || _reportFile != workspace.FilePath || _reportSubmissionDisplays.ContainsKey(approval.Id)) { return; }
        await Views.Window.GuardAsync(async () =>
        {
            var saved = await workspace.ReadTimingReportSubmissionAsync(approval.Id);
            if (saved is null || SelectedReportApproval?.Id != approval.Id) { return; }
            var response = FisResultSubmissionClient.ReadResponse(saved.Response);
            var outcome = response is null ? null
                : FisUploadOutcomes.OutcomeOf(response, response.Submission.IsTest ? "TEST" : "LIVE", approval.XmlFileName, false)
                    with { SentAt = saved.At.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) };
            _reportSubmissionDisplays[approval.Id] = (saved.Uuid.ToString("D"), outcome);
            ReportSubmissionId = saved.Uuid.ToString("D"); ReportSubmissionOutcome = outcome;
        });
    }

    // What the left card says about the XML: its file name and whether a saved revision exists.
    private void RefreshReportXmlInfo()
    {
        OnPropertyChanged(nameof(CanSendReportToFis));
        if (_reportDraft is null) { ReportXmlFileName = ""; ReportXmlState = ""; return; }
        ReportXmlFileName = TimingReportXml.FileName(_reportDraft);
        ReportXmlState = SelectedReportApproval is { } latest
            ? $"Latest saved revision {latest.Revision} · {latest.ApprovedAt.ToLocalTime():yyyy-MM-dd HH:mm}. A new revision is saved when the report or timing data change."
            : "The XML is created from the current report when you save or send it.";
    }

    private void PublishReport(Guid approvalId, FisUploadOutcome outcome)
    {
        _reportSubmissionDisplays[approvalId] = (outcome.SubmissionId, outcome);
        if (ReportDisplayKey(SelectedReportApproval) != approvalId) { return; }
        ReportSubmissionId = outcome.SubmissionId;
        ReportSubmissionOutcome = outcome;
    }

    // Creates the timing report XML of the current report and stores it as an immutable revision in the event file. When the
    // saved report and the latest XML revision are already current, they are reused, so sending twice adds nothing.
    // Returns null when required fields are missing; ReportValidation then lists them.
    private string _reportBlockedHeadline = DefaultReportBlockedHeadline;
    private const string DefaultReportBlockedHeadline = "Complete the listed fields before creating XML.";
    private async Task<ApprovedTimingReport?> EnsureReportXmlAsync(FisDispatch? send = null)
    {
        _reportBlockedHeadline = DefaultReportBlockedHeadline;
        if (_reportDraft is null || _reportFile != workspace.FilePath) { throw new DomainValidationException("Open the timing report of this series first."); }
        // Another window may have saved a newer report since this one was loaded.
        if ((await workspace.ReadTimingReportAsync(_reportDraft.CompetitionId))?.Revision != _reportSaved?.Revision)
        { throw new DomainValidationException("The saved report changed. Reopen the report before sending it."); }
        var persistedSeries = await workspace.ReadAsync();
        if (persistedSeries.Competitions.FirstOrDefault(x => x.Id == _reportDraft.CompetitionId)?.Values != ReportCompetition?.Values || persistedSeries.Values != Views.Series.CurrentSeries?.Values)
        { throw new DomainValidationException("The competition or series details changed since the report was opened. Reopen the report before sending it."); }
        var current = ReadReportDraft();
        var unchanged = _reportSaved is not null && !HasTimingReportEdits
            && System.Text.Json.JsonSerializer.Serialize(current) == System.Text.Json.JsonSerializer.Serialize(_reportSaved.Values);
        if (unchanged) { ReportValidation = string.Join("\n", TimingReportXml.Validate(current)); await workspace.ReloadAsync(); }
        else { await SaveReportCoreAsync(); }
        // Missing fields do not hide what blocks the timing: the event file reports readiness before it checks the fields.
        var fieldErrors = ReportValidation;
        // The event file decides in one transaction whether this XML is a new revision or the latest one again, after the
        // same checks of the draft, the timing and the series revision, so a reused revision is never older than the data.
        ApprovedTimingReport approved;
        var request = new ApproveTimingReportRequest(_reportDraft!.CompetitionId, _reportSaved!.Revision,
            Views.Series.CurrentSeries!.Revision, Views.Timing.Operator, Views.Window.Clock.GetUtcNow(), ReportSoftwareVersion);
        var backup = Views.Window.AutomaticBackup;
        try { approved = await workspace.ApproveTimingReportAsync(request, send?.Context ?? Views.Timing.Command()); }
        // The event file explains what blocks approval (shared readiness check): show it as the list of blockers, not as one error.
        catch (DomainValidationException ex) when (TimingReportApprovalFailure.KindOf(ex) == TimingReportApprovalFailureKind.Blockers)
        { ShowApprovalBlockers(ex.Message, fieldErrors); return null; }
        // The event file found the same missing fields that ReportValidation already lists: the headline stays one sentence.
        catch (DomainValidationException ex) when (TimingReportApprovalFailure.KindOf(ex) == TimingReportApprovalFailureKind.Fields)
        { if (fieldErrors.Length == 0) { ReportValidation = ex.Message; } return null; }
        // The missing fields are already listed; any other refusal of the event file (changed timing, simulation) joins them in the list, not the headline.
        catch (DomainValidationException ex) when (fieldErrors.Length > 0) { ReportValidation = fieldErrors + "\n" + ex.Message; return null; }
        backup?.RequestBoundary();
        if (ReportApprovals.All(x => x.Id != approved.Id)) { ReportApprovals.Insert(0, approved); }
        SelectedReportApproval = ReportApprovals.First(x => x.Id == approved.Id);
        await workspace.ReloadAsync();
        return approved;
    }

    // The event file words an approval refusal through the shared readiness check: a headline, then one line per blocker.
    // The headline goes to the status, the lines to the scrollable list, so a long list never widens the status area.
    // Missing report fields stay listed above the blockers.
    private void ShowApprovalBlockers(string message, string fieldErrors)
    {
        var lines = message.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        if (fieldErrors.Length == 0) { _reportBlockedHeadline = lines[0]; ReportValidation = string.Join("\n", lines.Skip(1)); }
        else { ReportValidation = fieldErrors + "\n" + message; }
    }

    [RelayCommand]
    private async Task SaveTimingReportXmlAsync()
    {
        if (IsReportBusy || IsReportSubmitting) { return; }
        if (!await FlushTimingReportAsync()) { return; }
        IsReportBusy = true;
        await Views.Window.GuardAsync(async () =>
        {
            var approval = await EnsureReportXmlAsync();
            if (approval is null) { ReportStatus = _reportBlockedHeadline; Views.Window.SetStatus(ReportStatus, true); return; }
            var path = await dialogs.ChooseResultXmlExportAsync(Path.GetFileNameWithoutExtension(approval.XmlFileName) + "-timing-report.xml");
            if (path is null) { ReportXmlSavedNote = ""; ReportStatus = $"Timing report XML revision {approval.Revision} is saved in the event file."; return; }
            await ExportFile.WriteAsync(path, approval.Xml);
            ReportXmlSavedNote = $"Saved {Path.GetFileName(path)} · revision {approval.Revision}";
            ReportStatus = $"Timing report XML revision {approval.Revision} saved to {path}.";
        });
        IsReportBusy = false;
    }

    [RelayCommand]
    private async Task SendTimingReportToFisAsync()
    {
        if (IsReportBusy || IsReportSubmitting || Views.Results.IsSubmissionBusy || _reportDraft is null) { return; }
        // A real upload is stored by FIS: ask once, in place. A test needs no confirmation.
        if (!Views.Results.FisUploadTestMode) { RefreshReportXmlInfo(); IsReportSendConfirmationOpen = true; return; }
        await SendReportCoreAsync(test: true);
    }

    [RelayCommand]
    private async Task ConfirmSendTimingReportAsync()
    {
        if (!IsReportSendConfirmationOpen) { return; }
        IsReportSendConfirmationOpen = false;
        // The confirmation was for a real send; it never turns into one after test mode was switched on.
        if (Views.Results.FisUploadTestMode) { return; }
        await SendReportCoreAsync(test: false);
    }

    [RelayCommand] private void CancelSendTimingReport() => IsReportSendConfirmationOpen = false;
    [RelayCommand] private void ToggleReportFisResponse() => IsReportFisResponseVisible = ReportSubmissionOutcome is { HasRawResponse: true } && !IsReportFisResponseVisible;
    [RelayCommand] private Task CheckTimingReportSubmissionAsync() => CheckReportSubmissionCoreAsync();
    [RelayCommand] private void StopTimingReportStatusCheck() => _reportSubmissionCancellation?.Cancel();

    private async Task SendReportCoreAsync(bool test)
    {
        if (IsReportBusy || Views.Results.IsSubmissionBusy) { return; }
        if (!await FlushTimingReportAsync()) { return; }
        var file = workspace.FilePath;
        IsReportBusy = true;
        using var cancellation = new CancellationTokenSource();
        var mode = test ? "TEST · " + Views.Results.SelectedFisTestScenario.Label.ToLowerInvariant() : "LIVE";
        var key = ReportDisplayKey(SelectedReportApproval);
        var competition = ReportCompetition?.Id;
        try
        {
            using var send = workspace.BeginFisSend(Views.Timing.Command(), test ? Views.Results.SelectedFisTestScenario.Scenario : null);
            ApprovedTimingReport? approval;
            try { approval = await EnsureReportXmlAsync(send); }
            catch (FisSendBlockedException ex)
            {
                PublishReport(key, FisUploadOutcomes.Blocked(ex, test, mode));
                return;
            }
            catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or SeriesConflictException or IOException)
            {
                var message = ex is IOException ? "The event file could not be written. Check the file and try again." : ex.Message;
                PublishReport(key, FisUploadOutcomes.Notice(FisUploadTone.Error, "XML not created", message, "Nothing was sent to FIS.", test, mode, "", ""));
                return;
            }
            if (approval is null)
            {
                PublishReport(key, FisUploadOutcomes.Notice(FisUploadTone.Error, "XML not created", _reportBlockedHeadline == DefaultReportBlockedHeadline ? "Complete these fields first:" : _reportBlockedHeadline, "Nothing was sent to FIS.", test, mode, "", "",
                    ReportValidation.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
                return;
            }
            key = approval.Id;
            // Only now is something sent: progress and "Stop waiting" belong to the upload, not to the approval.
            IsReportSubmitting = true; _reportSubmissionCancellation = cancellation;
            await Views.Results.SendXmlToFisAsync(send, mode, outcome => { if (workspace.FilePath == file) { PublishReport(approval.Id, outcome); } },
                response => PersistReportSubmissionAsync(approval, response, file), cancellation.Token);
        }
        catch (Exception ex) when (ex is DomainValidationException or FisSubmissionException or SeriesFileException or SeriesConflictException
            or IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or PlatformNotSupportedException or ArgumentException)
        {
            if (workspace.FilePath == file)
            { PublishReport(key, FisUploadOutcomes.FailureOutcome(ex, test, mode, _reportSubmissionDisplays.GetValueOrDefault(key).Id ?? "", ReportSubmissionOutcome?.FileName ?? "")); }
        }
        finally
        {
            _reportSubmissionCancellation = null; IsReportSubmitting = false; IsReportBusy = false;
            if (competition is { } id && workspace.FilePath == file) { await Views.Results.RefreshFisHistoryAsync(id, report: true); }
        }
    }

    // The answer stays with the XML revision in the event file, so it can be read again after a restart.
    private async Task PersistReportSubmissionAsync(ApprovedTimingReport approval, FisSubmissionResponse response, string? file)
    {
        if (workspace.FilePath != file) { return; }
        try
        {
            var series = await workspace.ReadAsync();
            await workspace.SaveTimingReportSubmissionAsync(new(approval.Id, response.Submission.Uuid,
                (response.Submission.IsTest ? "TEST" : "LIVE") + " · " + response.Submission.Outcome, response.ResponseText, Views.Window.Clock.GetUtcNow()), series.Revision, Views.Timing.Command());
        }
        catch (Exception ex) when (ex is SeriesFileException or SeriesConflictException or DomainValidationException or IOException)
        { Views.Window.SetStatus("FIS answered, but the answer could not be saved in the event file. Keep the submission ID: " + response.Submission.Uuid.ToString("D"), error: true); }
    }

    private async Task CheckReportSubmissionCoreAsync()
    {
        if (IsReportBusy || Views.Results.IsSubmissionBusy) { return; }
        var approval = SelectedReportApproval;
        var uuid = Guid.TryParse(ReportSubmissionId, out var typed) && typed != Guid.Empty ? typed : (Guid?)null;
        var file = workspace.FilePath;
        IsReportBusy = true; IsReportSubmitting = true;
        using var cancellation = new CancellationTokenSource(); _reportSubmissionCancellation = cancellation;
        var key = ReportDisplayKey(approval);
        var adHoc = true;
        void Show(FisUploadOutcome outcome)
        {
            if (workspace.FilePath != file) { return; }
            if (!adHoc) { PublishReport(key, outcome); }
            else if (ReportDisplayKey(SelectedReportApproval) == key) { ReportSubmissionOutcome = outcome; }
        }
        try
        {
            var persisted = approval is null ? null : await workspace.ReadTimingReportSubmissionAsync(approval.Id);
            var associated = persisted?.Uuid;
            if (uuid is null) { uuid = associated; }
            if (uuid is null) { throw new DomainValidationException("No submission ID is saved for this XML revision. Send it first."); }
            // Only the submission this revision sent is saved with it (also one whose answer could not be saved before);
            // any other ID is looked up and shown.
            var sentHere = approval is not null && _reportSubmissionDisplays.GetValueOrDefault(approval.Id).Id == uuid.Value.ToString("D");
            adHoc = approval is null || (associated != uuid && !sentHere);
            Views.Results.SubmissionClient ??= new(Views.Results.SubmissionHttp);
            var token = Views.Competitors.FisStore.ReadMemberToken() ?? "";
            var response = await Views.Results.SubmissionClient.PollAsync(uuid.Value, token, cancellation.Token);
            // A submission saved with this XML revision keeps its mode across restarts: its stored answer was a confirmed one.
            if (!adHoc && !Views.Results.ConfirmedModes.ContainsKey(uuid.Value) && persisted?.Uuid == uuid && ResultsViewModel.StoredMode(persisted.Response) is { } stored) { Views.Results.ConfirmedModes[uuid.Value] = stored; }
            await Views.Results.FollowFisSubmissionAsync(Views.Results.SubmissionClient, token, response, response.Submission.IsTest ? "TEST" : "LIVE", approval?.XmlFileName ?? "",
                Show, adHoc ? null : r => PersistReportSubmissionAsync(approval!, r, file), cancellation.Token);
        }
        catch (Exception ex) when (ex is DomainValidationException or FisSubmissionException or SeriesFileException or SeriesConflictException
            or IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or PlatformNotSupportedException or ArgumentException)
        {
            Show(FisUploadOutcomes.FailureOutcome(ex, ReportSubmissionOutcome?.IsTest ?? false, ReportSubmissionOutcome?.Mode ?? "", uuid?.ToString("D") ?? "", ReportSubmissionOutcome?.FileName ?? ""));
        }
        finally { _reportSubmissionCancellation = null; IsReportSubmitting = false; IsReportBusy = false; }
    }

    public async Task<bool> FlushTimingReportAsync()
    {
        if (IsReportBusy) { Views.Window.SetStatus("Wait for the timing report operation to finish, or stop image reading / FIS status checking, before closing this file.", true); return false; }
        _reportSaveDelay?.Cancel();
        await _reportSaveTask;
        return await DrainReportSavesAsync();
    }
}
