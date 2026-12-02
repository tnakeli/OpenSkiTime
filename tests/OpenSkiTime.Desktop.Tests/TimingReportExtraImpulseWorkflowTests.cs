using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Save to XML and Send to FIS when the only blockers are extra Unassigned impulses: an explicit confirmation lists every impulse,
// asks for identity and reason, and commits the ignore audit, the refreshed draft and the approval together, or nothing.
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

    private static async Task WaitForExtraImpulseDialogAsync(MainViewModel vm, Task running)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (!vm.IsReportExtraImpulseConfirmationOpen)
        {
            if (running.IsCompleted) { await running; throw new InvalidOperationException("The operation ended without asking for the confirmation: " + vm.ReportValidation + " / " + vm.StatusMessage); }
            await Task.Delay(10, timeout.Token);
        }
    }

    private static async Task<(int Audit, int Drafts, int Approvals)> ExtraImpulseStateAsync(ExtraImpulseFixture f)
        => ((await f.Workspace.ReadTimingAsync(f.List.Id)).Audit.Count, (await f.Workspace.ReadTimingReportHistoryAsync(f.CompetitionId)).Count,
            (await f.Workspace.ReadApprovedTimingReportsAsync(f.CompetitionId)).Count);

    private static MainViewModel NewExtraImpulseViewModel(ExtraImpulseFixture f, HttpClient http, bool automaticBackups = false)
    {
        var vm = new MainViewModel(f.Workspace, new FileDialogsStub { OpenPath = f.File, NewPath = f.File, BackupPath = f.File + ".backup" },
            fisStore: new FisLocalStore(f.Folder, new ReportSettingsCredential(), f.Token), recentSeriesStore: new RecentSeriesStore(f.Folder),
            reportDefaultsStore: new TimingReportDefaultsStore(f.Folder), submissionHttp: http,
            backupPreferencesStore: automaticBackups ? new AutomaticBackupPreferencesStore(f.Folder) : null);
        vm.TimingOperator = "Synthetic operator";
        return vm;
    }

    [AvaloniaFact]
    public async Task SaveToXmlAsksToConfirmExtraImpulsesCancelsWithoutChangesAndCommitsAtomicallyOnConfirmation()
    {
        var f = await BuildExtraImpulseFixtureAsync();
        try
        {
            using var handler = new FisHandler(_ => throw new InvalidOperationException("Save to XML never sends."));
            using var http = new HttpClient(handler);
            using var vm = NewExtraImpulseViewModel(f, http);
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.SelectReportCompetitionAsync((await f.Workspace.ReadAsync()).Competitions[0]);
            // The operator ticks the review and certification boxes of the report.
            vm.ReportReviewed = true; vm.ReportCertified = true; await vm.FlushTimingReportAsync();
            // The reopened series has no run loaded in Timing yet: load it, as the Timing view would.
            await f.Workspace.Timing!.SelectRunAsync(f.List.Id);
            Assert.False(vm.IsError, vm.StatusMessage);
            var window = new Window { Width = 1280, Height = 900, Content = new TimingReportView { DataContext = vm } };
            window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            try
            {
                var before = await ExtraImpulseStateAsync(f);
                Assert.Equal(0, before.Approvals);
                var panel = window.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "TimingReportExtraImpulseConfirmation");
                Assert.False(panel.IsVisible);

                // The confirmation lists every impulse (run, channel, source-precision time), nothing else.
                var running = vm.SaveTimingReportXmlCommand.ExecuteAsync(null);
                await WaitForExtraImpulseDialogAsync(vm, running);
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.True(panel.IsVisible);
                Assert.Equal(["Run 1 · Start · 12:02:00.7654321", "Run 1 · Finish · 12:03:00.1234567"], vm.ReportExtraImpulseLines);
                var items = window.GetVisualDescendants().OfType<ItemsControl>().Single(x => x.Name == "TimingReportExtraImpulseItems");
                Assert.Equal(2, items.ItemCount);
                var shown = string.Join("\n", vm.ReportExtraImpulseLines) + vm.ReportExtraImpulseHeadline;
                Assert.DoesNotContain("PRIVATE", shown, StringComparison.OrdinalIgnoreCase); Assert.DoesNotContain("Synthetic operator", shown, StringComparison.Ordinal);
                Assert.Equal("Synthetic operator", vm.ReportExtraImpulseOperator);
                // Identity and reason are required; the confirmation stays open.
                vm.ConfirmReportExtraImpulsesCommand.Execute(null);
                Assert.True(vm.IsReportExtraImpulseConfirmationOpen); Assert.NotEmpty(vm.ReportExtraImpulseError); Assert.False(running.IsCompleted);
                // Cancel: nothing is ignored, saved or approved.
                vm.CancelReportExtraImpulsesCommand.Execute(null);
                await running;
                Assert.False(vm.IsReportExtraImpulseConfirmationOpen);
                Assert.Equal(before, await ExtraImpulseStateAsync(f));
                Assert.Equal("Extra impulses were not confirmed. Nothing was changed or sent.", vm.ReportStatus); Assert.True(vm.IsError);
                Assert.Contains("Run 1 · Unassigned · Start · 12:02:00.7654321", vm.ReportValidation, StringComparison.Ordinal);
                Assert.Equal(2, f.Workspace.Timing!.Snapshot!.Unresolved);

                // Confirm: the ignore batch, the refreshed draft and the approval are committed together.
                running = vm.SaveTimingReportXmlCommand.ExecuteAsync(null);
                await WaitForExtraImpulseDialogAsync(vm, running);
                vm.ReportExtraImpulseOperator = "Synthetic chief"; vm.ReportExtraImpulseReason = "Verified false impulses after the run";
                vm.ConfirmReportExtraImpulsesCommand.Execute(null);
                await running;
                Assert.False(vm.IsReportExtraImpulseConfirmationOpen);
                var after = await ExtraImpulseStateAsync(f);
                Assert.Equal((before.Audit + 2, before.Drafts + 1, 1), after);
                var audits = (await f.Workspace.ReadTimingAsync(f.List.Id)).Audit.Skip(before.Audit).ToArray();
                Assert.All(audits, x => { Assert.True(x.After.Ignored); Assert.Equal("Synthetic chief", x.Operator); Assert.Equal("Verified false impulses after the run", x.Reason); });
                Assert.Single(audits.Select(x => x.BatchId).Distinct()); Assert.NotNull(audits[0].BatchId);
                Assert.Contains("revision 1", vm.ReportStatus, StringComparison.Ordinal);
                Assert.Equal(0, f.Workspace.Timing.Snapshot.Unresolved);
                // The refreshed draft is the one the view model continues with: saving again reuses the revision.
                var approved = Assert.Single(await f.Workspace.ReadApprovedTimingReportsAsync(f.CompetitionId));
                await vm.SaveTimingReportXmlCommand.ExecuteAsync(null);
                Assert.Equal(approved.Id, Assert.Single(await f.Workspace.ReadApprovedTimingReportsAsync(f.CompetitionId)).Id);
                Assert.Equal(after.Audit, (await ExtraImpulseStateAsync(f)).Audit);
            }
            finally { window.Close(); }
        }
        finally { await f.Workspace.DisposeAsync(); Directory.Delete(f.Folder, true); }
    }

    [AvaloniaFact]
    public async Task SendToFisNeverSendsWhenTheConfirmationIsCancelledOrStaleAndSendsOnceAfterConfirmation()
    {
        var f = await BuildExtraImpulseFixtureAsync();
        try
        {
            using var handler = new FisHandler(call => FisJson(FisAnswer(call.FileName!, "processed", "File successfully saved!", test: true, codex: "9991")));
            using var http = new HttpClient(handler);
            using var vm = NewExtraImpulseViewModel(f, http);
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.SelectReportCompetitionAsync((await f.Workspace.ReadAsync()).Competitions[0]);
            // The operator ticks the review and certification boxes of the report.
            vm.ReportReviewed = true; vm.ReportCertified = true; await vm.FlushTimingReportAsync();
            // The reopened series has no run loaded in Timing yet: load it, as the Timing view would.
            await f.Workspace.Timing!.SelectRunAsync(f.List.Id);
            vm.FisUploadTestMode = true;
            var before = await ExtraImpulseStateAsync(f);

            // Cancelled: an error outcome, nothing created, nothing sent.
            var running = vm.SendTimingReportToFisCommand.ExecuteAsync(null);
            await WaitForExtraImpulseDialogAsync(vm, running);
            vm.CancelReportExtraImpulsesCommand.Execute(null);
            await running;
            var outcome = Assert.IsType<FisUploadOutcome>(vm.ReportSubmissionOutcome);
            Assert.True(outcome.IsError); Assert.Equal("XML not created", outcome.Title); Assert.Contains("Nothing was sent", outcome.Hint, StringComparison.Ordinal);
            Assert.Empty(handler.Calls); Assert.Equal(before, await ExtraImpulseStateAsync(f));
            Assert.False(vm.IsReportBusy); Assert.False(vm.IsReportSubmitting);

            // New timing input while the confirmation is open: the confirmation is void, nothing is committed or sent.
            running = vm.SendTimingReportToFisCommand.ExecuteAsync(null);
            await WaitForExtraImpulseDialogAsync(vm, running);
            var more = new SimulatorTimingSource();
            await f.Workspace.Timing!.StartAsync(more, new("Synthetic fixture", "Test", new DateOnly(2026, 10, 3)), "op");
            await more.PulseAsync(0, TimeSpan.FromHours(12).Ticks + 5 * TimeSpan.TicksPerMinute);
            await UntilTimingAsync(() => f.Workspace.Timing.Snapshot!.Unresolved == 3);
            await f.Workspace.Timing.StopAsync();
            before = await ExtraImpulseStateAsync(f);
            vm.ReportExtraImpulseReason = "Verified false impulses after the run";
            vm.ConfirmReportExtraImpulsesCommand.Execute(null);
            await running;
            outcome = Assert.IsType<FisUploadOutcome>(vm.ReportSubmissionOutcome);
            Assert.True(outcome.IsError); Assert.Equal("XML not created", outcome.Title);
            Assert.Contains("changed after the extra impulses were listed", outcome.Detail, StringComparison.Ordinal);
            Assert.Empty(handler.Calls); Assert.Equal(before, await ExtraImpulseStateAsync(f));
            Assert.Equal(0, before.Approvals);
        }
        finally { await f.Workspace.DisposeAsync(); Directory.Delete(f.Folder, true); }
    }

    [AvaloniaFact]
    public async Task SendToFisSendsTheApprovedXmlOnceAfterTheOperatorConfirmedTheExtraImpulses()
    {
        var f = await BuildExtraImpulseFixtureAsync();
        try
        {
            using var handler = new FisHandler(call => FisJson(FisAnswer(call.FileName!, "processed", "File successfully saved!", test: true, codex: "9991")));
            using var http = new HttpClient(handler);
            using var vm = NewExtraImpulseViewModel(f, http);
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.SelectReportCompetitionAsync((await f.Workspace.ReadAsync()).Competitions[0]);
            // The operator ticks the review and certification boxes of the report.
            vm.ReportReviewed = true; vm.ReportCertified = true; await vm.FlushTimingReportAsync();
            // The reopened series has no run loaded in Timing yet: load it, as the Timing view would.
            await f.Workspace.Timing!.SelectRunAsync(f.List.Id);
            vm.FisUploadTestMode = true;
            var before = await ExtraImpulseStateAsync(f);
            var running = vm.SendTimingReportToFisCommand.ExecuteAsync(null);
            await WaitForExtraImpulseDialogAsync(vm, running);
            vm.ReportExtraImpulseReason = "Verified false impulses after the run";
            vm.ConfirmReportExtraImpulsesCommand.Execute(null);
            await running;
            var call = Assert.Single(handler.Calls);
            var approved = Assert.Single(await f.Workspace.ReadApprovedTimingReportsAsync(f.CompetitionId));
            Assert.Equal(approved.Xml, call.File!.Where(b => b != (byte)13).ToArray()); Assert.Equal((before.Audit + 2, before.Drafts + 1, 1), await ExtraImpulseStateAsync(f));
            Assert.False(vm.ReportSubmissionOutcome!.IsError, vm.ReportSubmissionOutcome.Title);
            Assert.False(vm.IsReportBusy); Assert.False(vm.IsReportSubmitting);
        }
        finally { await f.Workspace.DisposeAsync(); Directory.Delete(f.Folder, true); }
    }

    [AvaloniaFact]
    public async Task LeavingTimingReportOrFlushingWhileTheConfirmationIsOpenDeclinesItAndEndsTheBusyState()
    {
        var f = await BuildExtraImpulseFixtureAsync();
        try
        {
            using var handler = new FisHandler(_ => throw new InvalidOperationException("Save to XML never sends."));
            using var http = new HttpClient(handler);
            using var vm = NewExtraImpulseViewModel(f, http);
            await vm.OpenSeriesCommand.ExecuteAsync(null);
            await vm.SelectReportCompetitionAsync((await f.Workspace.ReadAsync()).Competitions[0]);
            vm.ReportReviewed = true; vm.ReportCertified = true; await vm.FlushTimingReportAsync();
            await f.Workspace.Timing!.SelectRunAsync(f.List.Id);
            var before = await ExtraImpulseStateAsync(f);

            // Switching to another section declines the confirmation.
            var running = vm.SaveTimingReportXmlCommand.ExecuteAsync(null);
            await WaitForExtraImpulseDialogAsync(vm, running);
            Assert.True(vm.IsReportBusy);
            vm.ShowCompetitionsCommand.Execute(null);
            await running;
            Assert.False(vm.IsReportExtraImpulseConfirmationOpen); Assert.False(vm.IsReportBusy);
            Assert.Equal(before, await ExtraImpulseStateAsync(f));

            // Flushing (closing the series or window) declines it too instead of refusing because of the busy state.
            running = vm.SaveTimingReportXmlCommand.ExecuteAsync(null);
            await WaitForExtraImpulseDialogAsync(vm, running);
            Assert.True(await vm.FlushTimingReportAsync());
            await running;
            Assert.False(vm.IsReportExtraImpulseConfirmationOpen); Assert.False(vm.IsReportBusy);
            Assert.Equal(before, await ExtraImpulseStateAsync(f));
        }
        finally { await f.Workspace.DisposeAsync(); Directory.Delete(f.Folder, true); }
    }
}
