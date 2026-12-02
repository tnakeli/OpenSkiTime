using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

// Timing report approval blocked only by extra Unassigned impulses: the operator reviews exactly those impulses, names the
// identity and the reason and confirms. Nothing is written until the confirmation reaches the event file, which commits the ignore
// audit, the refreshed draft revision and the approval in one transaction (or nothing).
public sealed partial class MainViewModel
{
    [ObservableProperty] private bool _isReportExtraImpulseConfirmationOpen;
    [ObservableProperty] private string _reportExtraImpulseOperator = "";
    [ObservableProperty] private string _reportExtraImpulseReason = "";
    [ObservableProperty] private string _reportExtraImpulseError = "";
    private TaskCompletionSource<bool>? _extraImpulseDecision;

    // One line per impulse: run, channel, time of day at source precision. Never a name, operator or device message.
    public ObservableCollection<string> ReportExtraImpulseLines { get; } = [];
    public string ReportExtraImpulseHeadline => ReportExtraImpulseLines.Count == 1
        ? "Ignore this extra impulse and approve the report?"
        : $"Ignore these {ReportExtraImpulseLines.Count} extra impulses and approve the report?";

    private const string ExtraImpulseNotConfirmed = "Extra impulses were not confirmed. Nothing was changed or sent.";
    private const string ExtraImpulseStale = "The timing changed after the extra impulses were listed. Nothing was ignored or sent. Reload the report, review the updated impulses and confirm again.";

    // Asks for the confirmation and, when given, approves with it. Returns null when the operator cancelled or the confirmation
    // was refused (the reason is in _reportBlockedHeadline); nothing is committed in that case.
    private async Task<ApprovedTimingReport?> ConfirmExtraImpulsesAndApproveAsync(ApproveTimingReportRequest request, DomainValidationException blockers, string fieldErrors)
    {
        // Missing report fields come first: the approval would refuse them after the confirmation anyway.
        if (fieldErrors.Length > 0) { ShowApprovalBlockers(blockers.Message, fieldErrors); return null; }
        var preparation = await workspace.PrepareTimingReportExtraImpulsesAsync(request.CompetitionId, request.DraftRevision);
        if (preparation is null || preparation.Targets.Count == 0) { ShowApprovalBlockers(blockers.Message, fieldErrors); return null; }
        var file = workspace.FilePath;
        var generation = _reportEditGeneration;
        ReportExtraImpulseLines.Clear();
        foreach (var target in preparation.Targets) { ReportExtraImpulseLines.Add(target.Describe()); }
        OnPropertyChanged(nameof(ReportExtraImpulseHeadline));
        ReportExtraImpulseOperator = TimingOperator; ReportExtraImpulseReason = ""; ReportExtraImpulseError = "";
        var decision = _extraImpulseDecision = new(TaskCreationOptions.RunContinuationsAsynchronously);
        IsReportExtraImpulseConfirmationOpen = true;
        bool confirmed;
        try { confirmed = await decision.Task; }
        finally { IsReportExtraImpulseConfirmationOpen = false; _extraImpulseDecision = null; }
        if (!confirmed || workspace.FilePath != file || generation != _reportEditGeneration)
        {
            ShowApprovalBlockers(blockers.Message, fieldErrors);
            _reportBlockedHeadline = ExtraImpulseNotConfirmed;
            return null;
        }
        var confirmation = new TimingReportExtraImpulseConfirmation(ReportExtraImpulseOperator.Trim(), ReportExtraImpulseReason.Trim(),
            preparation.SourceFingerprint, preparation.Targets);
        try
        {
            var approved = await workspace.ApproveTimingReportAsync(request with { At = DateTimeOffset.UtcNow, ExtraImpulses = confirmation });
            await RefreshReportAfterExtraImpulsesAsync(approved, generation);
            return approved;
        }
        catch (Exception ex) when (ex is SeriesConflictException
            || ex is DomainValidationException && TimingReportApprovalFailure.KindOf(ex) == TimingReportApprovalFailureKind.StaleConfirmation)
        {
            // Concurrent timing input or state changed: the confirmation is void, nothing was committed.
            ReportValidation = ""; _reportBlockedHeadline = ExtraImpulseStale;
            return null;
        }
        catch (DomainValidationException ex) when (TimingReportApprovalFailure.KindOf(ex) == TimingReportApprovalFailureKind.Fields)
        { ReportValidation = ex.Message; return null; }
        catch (DomainValidationException ex) when (TimingReportApprovalFailure.KindOf(ex) == TimingReportApprovalFailureKind.Blockers)
        { ShowApprovalBlockers(ex.Message, ""); return null; }
    }

    // The approval committed a new draft revision with the refreshed source fingerprint and audit rows for the runs: show them.
    private async Task RefreshReportAfterExtraImpulsesAsync(ApprovedTimingReport approved, long generation)
    {
        var saved = await workspace.ReadTimingReportAsync(approved.CompetitionId);
        if (saved is null || _reportDraft is null) { return; }
        _reportSaved = saved;
        _reportDraft = _reportDraft with { SourceFingerprint = saved.Values.SourceFingerprint };
        for (var i = 0; i < _reportSources.Count; i++) { _reportSources[i] = await workspace.ReadTimingAsync(_reportSources[i].List.Id); }
        if (generation == _reportEditGeneration) { HasTimingReportEdits = false; }
    }

    [RelayCommand]
    private void ConfirmReportExtraImpulses()
    {
        if (_extraImpulseDecision is null) { return; }
        if (string.IsNullOrWhiteSpace(ReportExtraImpulseOperator) || string.IsNullOrWhiteSpace(ReportExtraImpulseReason))
        { ReportExtraImpulseError = "Enter an operator and a reason before confirming."; return; }
        ReportExtraImpulseError = "";
        _extraImpulseDecision.TrySetResult(true);
    }

    [RelayCommand]
    private void CancelReportExtraImpulses() => _extraImpulseDecision?.TrySetResult(false);
}
