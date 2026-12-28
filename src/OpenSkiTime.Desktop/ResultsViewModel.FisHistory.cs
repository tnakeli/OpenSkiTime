using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

public sealed class FisRecovery(ResultsViewModel owner, long generation, FisSendRecord send)
{
    public ResultsViewModel Owner => owner;
    public long Generation => generation;
    public FisSendRecord Send => send;
    public string Label => $"{(send.Delivery.Test ? "TEST" : "LIVE")} · {send.Delivery.FileName} · revision {send.Delivery.Revision} · {send.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
    public string Reason { get; set; } = "";
}

public sealed partial class ResultsViewModel
{
    [ObservableProperty] private FisRecovery[]? _resultRecovery;
    [ObservableProperty] private FisRecovery[]? _reportRecovery;

    internal Task RefreshFisHistoryAsync(Guid competition, bool report) => Views.Window.GuardAsync(async () =>
    {
        if (!workspace.IsOpen || _submissionDisposed) { return; }
        var generation = workspace.Session.Generation;
        var history = await workspace.ReadFisSendsAsync(competition);
        if (generation != workspace.Session.Generation || (report ? Views.TimingReport.ReportCompetition : ResultsCompetition)?.Id != competition) { return; }
        var pending = history.Where(x => (x.Delivery.DraftRevision is not null) == report &&
                x.Last is RequestEvent.SendStarted or RequestEvent.OutcomeUnknown)
            .Select(x => new FisRecovery(this, generation, x)).ToArray();
        if (report) { ReportRecovery = pending.Length == 0 ? null : pending; }
        else { ResultRecovery = pending.Length == 0 ? null : pending; }

        // A crash after the POST response but before the first status poll must not lose the ID or mode.
        var approval = report ? Views.TimingReport.SelectedReportApproval?.Id : SelectedResultApproval?.Id;
        if (history.FirstOrDefault(x => x.Delivery.ApprovalId == approval)?.Result is not { SubmissionId: { } id } reply) { return; }
        if (reply.Failure is null) { _confirmedModes[id] = reply.Test; }
        if (report && Views.TimingReport.ReportSubmissionId.Length == 0 && Views.TimingReport.ReportSubmissionOutcome is null) { Views.TimingReport.ReportSubmissionId = id.ToString("D"); }
        if (!report && ResultSubmissionId.Length == 0 && ResultSubmissionOutcome is null) { ResultSubmissionId = id.ToString("D"); }
    });

    [RelayCommand]
    private Task ResolveFisSendAsync(FisRecovery item) => Views.Window.GuardAsync(async () =>
    {
        var report = item.Send.Delivery.DraftRevision is not null;
        if ((report ? ReportRecovery : ResultRecovery)?.Contains(item) != true ||
            (report ? Views.TimingReport.ReportCompetition : ResultsCompetition)?.Id != item.Send.CompetitionId)
        { throw new SeriesConflictException(); }
        await workspace.ResolveFisSendAsync(item.Generation, item.Send, item.Reason);
        Views.Window._automaticBackup?.RequestBoundary();
        await RefreshFisHistoryAsync(item.Send.CompetitionId, report);
        Views.Window.SetStatus("FIS outcome recorded. No file was sent.");
    });
}
