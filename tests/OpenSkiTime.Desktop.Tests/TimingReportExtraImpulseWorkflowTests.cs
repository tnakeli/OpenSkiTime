using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Extra Unassigned impulses (test pulses, course-crew passages) are information only: Save to XML and Send to FIS approve the
// report without asking, and the impulses stay unassigned with no audit row written for them.
public partial class DesktopWorkflowTests
{
    private sealed record ExtraImpulseFixture(SeriesWorkspace Workspace, string Folder, string File, Guid CompetitionId, StartListRevision List,
        ReportSettingsCredential Token);

    private static async Task<ExtraImpulseFixture> BuildExtraImpulseFixtureAsync()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-report-extra", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "report.ost"); var date = new DateOnly(2026, 10, 3); var noon = TimeSpan.FromHours(12).Ticks;
        var token = new ReportSettingsCredential(); token.Save(FisMemberToken);
        var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var calendar = new CompetitionCalendarData(2027, "Synthetic Fell", "FIN", "NJR", "M", new("Delegate", "Test", "FIN", "123"));
        var values = new CompetitionValues("Synthetic downhill", "DH", date, Discipline.Downhill, RaceType.Fis, 1, 0, "9991", Calendar: calendar);
        var series = await workspace.CreateAsync(file, new("Synthetic report", "Test slope", "Test club", date, date, "FIN", "2026/27"), [values]);
        var competition = series.Competitions[0];
        var athlete = new CompetitorValues("PRIVATESURNAME", "Privatefirst", 2000, "900000", "FIN", "Club", Gender.Male);
        var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, series.Revision);
        var plan = FisStartOrder.FirstRun(competition.Id, competition.Values, Gender.Male, [new(saved.Value.Id, athlete, 10)], new("1327", date, date), new(), "test");
        var list = Assert.Single((await workspace.SaveStartListAsync(new(plan, saved.Revision, "op", "test", DateTimeOffset.UtcNow))).Revisions);
        await workspace.Timing!.SelectRunAsync(list.Id);
        var simulator = new SimulatorTimingSource();
        await workspace.Timing.StartAsync(simulator, new("Synthetic fixture", "Test", date), "op");
        var bib = list.Plan.Entries[0].Bib;
        await workspace.Timing.ArmAsync(bib, null);
        await simulator.PulseAsync(0, noon);
        await UntilTimingAsync(() => workspace.Timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.OnCourse);
        await workspace.Timing.ArmAsync(null, bib);
        await simulator.PulseAsync(1, noon + TimeSpan.TicksPerMinute);
        await UntilTimingAsync(() => workspace.Timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.Finished);
        // Two extra impulses nobody claimed: a start and a finish.
        await simulator.PulseAsync(0, noon + 2 * TimeSpan.TicksPerMinute + 7_654_321);
        await simulator.PulseAsync(1, noon + 3 * TimeSpan.TicksPerMinute + 1_234_567);
        await UntilTimingAsync(() => workspace.Timing.Snapshot!.Unresolved == 2);
        await workspace.Timing.StopAsync();

        // A complete saved report of this timing: the operator only has to confirm the impulses.
        var device = new TimingReportDevice("Synthetic", "Test", "SYNTH-1", "TEST.001");
        var defaults = new TimingReportDefaults { TimerA = device, TimerB = device, StartDevice = device, FinishCellsA = device, FinishCellsB = device,
            Timekeeper = new("Test", "Keeper", "FIN", "keeper@example.com", "000") };
        new TimingReportDefaultsStore(folder).Save(defaults);
        var data = await workspace.ReadTimingAsync(list.Id);
        var projected = TimingReportProjection.FromTiming(data, TimingReplay.Restore(data, new AlgeDecoderFactory()));
        TimingReportStamp Manual(long ticks, int precision) => new(noon + ticks, precision, "manual");
        TimingReportBib Sample(TimingReportBib value) => value with
        {
            BStart = Manual(1_234_567, 7), BFinish = Manual(TimeSpan.TicksPerMinute + 1_234_567, 7),
            HandStart = Manual(1_200_000, 2), HandFinish = Manual(TimeSpan.TicksPerMinute + 1_200_000, 2)
        };
        projected = projected with { First = Sample(projected.First), Last = Sample(projected.Last) };
        var draft = new TimingReportDraft
        {
            CompetitionId = competition.Id, SourceFingerprint = TimingReportProjection.Fingerprint([data]),
            Header = new(2027, "9991", "FIN", "DH", "NJR", "M", "Synthetic downhill", "Synthetic Fell", date) { TimingLevel = 3 },
            TechnicalDelegate = new("Test", "Delegate", "FIN", Number: "123"), Defaults = defaults,
            Sync = new(TimeSpan.FromHours(11).Ticks, 4), HandSync = new(TimeSpan.FromHours(11).Ticks, 2),
            SyncCheckA = new(TimeSpan.FromHours(11).Ticks + TimeSpan.TicksPerMinute, 4), SyncCheckB = new(TimeSpan.FromHours(11).Ticks + TimeSpan.TicksPerMinute, 4),
            Runs = [projected], Reviewed = true, CertifyFis = true,
            Associations = [new(1, bib, 0, TimingReportImageRole.B, projected.First.BStart!), new(1, bib, 1, TimingReportImageRole.B, projected.First.BFinish!),
                new(1, bib, 0, TimingReportImageRole.HandStart, projected.First.HandStart!), new(1, bib, 1, TimingReportImageRole.HandFinish, projected.First.HandFinish!)]
        };
        await workspace.SaveTimingReportAsync(draft, (await workspace.ReadAsync()).Revision, "op", "Reviewed source", DateTimeOffset.UtcNow);
        return new(workspace, folder, file, competition.Id, list, token);
    }

    private static async Task<(int Audit, int Drafts, int Approvals)> ExtraImpulseStateAsync(ExtraImpulseFixture f)
        => ((await f.Workspace.ReadTimingAsync(f.List.Id)).Audit.Count, (await f.Workspace.ReadTimingReportHistoryAsync(f.CompetitionId)).Count,
            (await f.Workspace.ReadApprovedTimingReportsAsync(f.CompetitionId)).Count);

    private static DesktopViewModels NewExtraImpulseViewModel(ExtraImpulseFixture f, HttpClient http, bool automaticBackups = false,
        UiPreferencesStore? preferences = null)
    {
        var vm = new DesktopViewModels(f.Workspace, new FileDialogsStub { OpenPath = f.File, NewPath = f.File, BackupPath = f.File + ".backup" },
            fisStore: new FisLocalStore(f.Folder, new ReportSettingsCredential(), f.Token), recentSeriesStore: new RecentSeriesStore(f.Folder),
            reportDefaultsStore: new TimingReportDefaultsStore(f.Folder), submissionHttp: http, uiPreferencesStore: preferences,
            backupPreferencesStore: automaticBackups ? new AutomaticBackupPreferencesStore(f.Folder) : null);
        vm.Timing.TimingOperator = "Synthetic operator";
        return vm;
    }

    [AvaloniaFact]
    public async Task SaveToXmlApprovesWithExtraUnassignedImpulsesAndLeavesThemUnassigned()
    {
        var f = await BuildExtraImpulseFixtureAsync();
        try
        {
            using var handler = new FisHandler(_ => throw new InvalidOperationException("Save to XML never sends."));
            using var http = new HttpClient(handler);
            using var vm = NewExtraImpulseViewModel(f, http);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.TimingReport.SelectReportCompetitionAsync((await f.Workspace.ReadAsync()).Competitions[0]);
            vm.TimingReport.ReportReviewed = true; vm.TimingReport.ReportCertified = true; await vm.TimingReport.FlushTimingReportAsync();
            await f.Workspace.Timing!.SelectRunAsync(f.List.Id);
            var before = await ExtraImpulseStateAsync(f);
            Assert.Equal(0, before.Approvals);

            await vm.TimingReport.SaveTimingReportXmlCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage + " / " + vm.TimingReport.ReportValidation);
            Assert.Contains("revision 1", vm.TimingReport.ReportStatus, StringComparison.Ordinal);
            Assert.DoesNotContain("Unassigned", vm.TimingReport.ReportValidation, StringComparison.Ordinal);
            // Nothing was ignored: no audit row, no new draft revision; the impulses stay in Timestamps as they were.
            Assert.Equal((before.Audit, before.Drafts, 1), await ExtraImpulseStateAsync(f));
            Assert.Equal(2, f.Workspace.Timing.Snapshot!.Observations.Count(x => x.State == "Unassigned"));
        }
        finally { await f.Workspace.DisposeAsync(); Directory.Delete(f.Folder, true); }
    }

    [AvaloniaFact]
    public async Task SendToFisSendsTheApprovedXmlWithExtraUnassignedImpulses()
    {
        var f = await BuildExtraImpulseFixtureAsync();
        try
        {
            using var handler = new FisHandler(call => FisJson(FisAnswer(call.FileName!, "processed", "File successfully saved!", test: true, codex: "9991")));
            using var http = new HttpClient(handler);
            using var vm = NewExtraImpulseViewModel(f, http);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.TimingReport.SelectReportCompetitionAsync((await f.Workspace.ReadAsync()).Competitions[0]);
            vm.TimingReport.ReportReviewed = true; vm.TimingReport.ReportCertified = true; await vm.TimingReport.FlushTimingReportAsync();
            await f.Workspace.Timing!.SelectRunAsync(f.List.Id);
            vm.Results.FisUploadTestMode = true;
            var before = await ExtraImpulseStateAsync(f);
            await vm.TimingReport.SendTimingReportToFisCommand.ExecuteAsync(null);
            var call = Assert.Single(handler.Calls);
            var approved = Assert.Single(await f.Workspace.ReadApprovedTimingReportsAsync(f.CompetitionId));
            Assert.Equal(approved.Xml, call.File!.Where(b => b != (byte)13).ToArray());
            var send = Assert.Single(await f.Workspace.ReadFisSendsAsync(f.CompetitionId));
            Assert.Equal(approved.Id, send.Delivery.ApprovalId);
            Assert.Equal(approved.DraftRevision, send.Delivery.DraftRevision);
            Assert.Equal(RequestEvent.ResponseReceived, send.Last);
            Assert.True(send.Result!.Test);
            Assert.Equal((before.Audit, before.Drafts, 1), await ExtraImpulseStateAsync(f));
            Assert.False(vm.TimingReport.ReportSubmissionOutcome!.IsError, vm.TimingReport.ReportSubmissionOutcome.Title);
            Assert.False(vm.TimingReport.IsReportBusy); Assert.False(vm.TimingReport.IsReportSubmitting);
        }
        finally { await f.Workspace.DisposeAsync(); Directory.Delete(f.Folder, true); }
    }
}
