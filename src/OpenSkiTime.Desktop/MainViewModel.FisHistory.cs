using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

public sealed class FisRecovery(MainViewModel owner, long generation, FisSendRecord send)
{
    public MainViewModel Owner => owner;
    public long Generation => generation;
    public FisSendRecord Send => send;
    public string Label => $"{(send.Delivery.Test ? "TEST" : "LIVE")} · {send.Delivery.FileName} · revision {send.Delivery.Revision} · {send.Started.ToLocalTime():yyyy-MM-dd HH:mm:ss}";
    public string Reason { get; set; } = "";
}

public sealed partial class MainViewModel
{
    [ObservableProperty] private FisRecovery[]? _resultRecovery;
    [ObservableProperty] private FisRecovery[]? _reportRecovery;

    private Task RefreshFisHistoryAsync(Guid competition, bool report) => GuardAsync(async () =>
    {
        if (!workspace.IsOpen || _submissionDisposed) { return; }
        var generation = workspace.Session.Generation;
        var history = await workspace.ReadFisSendsAsync(competition);
        if (generation != workspace.Session.Generation || (report ? ReportCompetition : ResultsCompetition)?.Id != competition) { return; }
        var pending = history.Where(x => (x.Delivery.DraftRevision is not null) == report &&
                x.Last is RequestEvent.SendStarted or RequestEvent.OutcomeUnknown)
            .Select(x => new FisRecovery(this, generation, x)).ToArray();
        if (report) { ReportRecovery = pending.Length == 0 ? null : pending; }
        else { ResultRecovery = pending.Length == 0 ? null : pending; }

        // A crash after the POST response but before the first status poll must not lose the ID or mode.
        var approval = report ? SelectedReportApproval?.Id : SelectedResultApproval?.Id;
        if (history.FirstOrDefault(x => x.Delivery.ApprovalId == approval)?.Result is not { SubmissionId: { } id } reply) { return; }
        if (reply.Failure is null) { _confirmedModes[id] = reply.Test; }
        if (report && ReportSubmissionId.Length == 0 && ReportSubmissionOutcome is null) { ReportSubmissionId = id.ToString("D"); }
        if (!report && ResultSubmissionId.Length == 0 && ResultSubmissionOutcome is null) { ResultSubmissionId = id.ToString("D"); }
    });

    [RelayCommand]
    private Task ResolveFisSendAsync(FisRecovery item) => GuardAsync(async () =>
    {
        var report = item.Send.Delivery.DraftRevision is not null;
        if ((report ? ReportRecovery : ResultRecovery)?.Contains(item) != true ||
            (report ? ReportCompetition : ResultsCompetition)?.Id != item.Send.CompetitionId)
        { throw new SeriesConflictException(); }
        await workspace.ResolveFisSendAsync(item.Generation, item.Send, item.Reason);
        _automaticBackup?.RequestBoundary();
        await RefreshFisHistoryAsync(item.Send.CompetitionId, report);
        SetStatus("FIS outcome recorded. No file was sent.");
    });
}
