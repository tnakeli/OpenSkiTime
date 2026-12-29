using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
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

// The Timing report tab sends like Results: no separate approval, normal mode by default, a confirmed real send, test mode
// with the reserved-codex simulations, and the FIS answer as a verdict with the raw text behind a button.
public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task TimingReportNeverSendsAnIncompleteReportAndKeepsNormalModeAsTheDefault()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-report-fis", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "report.ost"); var date = new DateOnly(2026, 10, 3);
            using var handler = new FisHandler(_ => throw new InvalidOperationException("An incomplete report must never be sent."));
            using var http = new HttpClient(handler);
            var token = new ReportSettingsCredential(); token.Save(FisMemberToken);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var values = new CompetitionValues("Synthetic downhill", "DH", date, Discipline.Downhill, RaceType.Fis, 1, 0, "9991");
            var series = await workspace.CreateAsync(file, new("Synthetic report", "Test slope", "Test club", date, date, "FIN", "2026/27"), [values]);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(folder, new ReportSettingsCredential(), token), recentSeriesStore: new RecentSeriesStore(folder),
                reportDefaultsStore: new TimingReportDefaultsStore(folder), submissionHttp: http);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Timing.TimingOperator = "Synthetic operator";
            await vm.TimingReport.SelectReportCompetitionAsync(series.Competitions[0]);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);

            // Normal mode is the default and the file name is known before anything is created.
            Assert.False(vm.Results.FisUploadTestMode); Assert.Equal("Send to FIS", vm.Results.SendToFisLabel);
            Assert.Equal("FIN9991.xml", vm.TimingReport.ReportXmlFileName);
            Assert.Empty(await workspace.ReadApprovedTimingReportsAsync(series.Competitions[0].Id));

            // A real send is confirmed first; after the confirmation the missing fields are listed and nothing leaves.
            await vm.TimingReport.SendTimingReportToFisCommand.ExecuteAsync(null);
            Assert.True(vm.TimingReport.IsReportSendConfirmationOpen); Assert.Empty(handler.Calls);
            vm.TimingReport.CancelSendTimingReportCommand.Execute(null);
            Assert.False(vm.TimingReport.IsReportSendConfirmationOpen);

            // Switching test mode on cancels a pending real send; a confirmation never becomes a real send in test mode.
            await vm.TimingReport.SendTimingReportToFisCommand.ExecuteAsync(null);
            Assert.True(vm.TimingReport.IsReportSendConfirmationOpen);
            vm.Results.FisUploadTestMode = true;
            Assert.False(vm.TimingReport.IsReportSendConfirmationOpen);
            vm.TimingReport.IsReportSendConfirmationOpen = true;
            await vm.TimingReport.ConfirmSendTimingReportCommand.ExecuteAsync(null);
            Assert.False(vm.TimingReport.IsReportSendConfirmationOpen); Assert.Empty(handler.Calls); Assert.Null(vm.TimingReport.ReportSubmissionOutcome);
            vm.Results.FisUploadTestMode = false;
            await vm.TimingReport.SendTimingReportToFisCommand.ExecuteAsync(null);
            await vm.TimingReport.ConfirmSendTimingReportCommand.ExecuteAsync(null);
            var outcome = Assert.IsType<FisUploadOutcome>(vm.TimingReport.ReportSubmissionOutcome);
            Assert.True(outcome.IsError); Assert.Equal("XML not created", outcome.Title); Assert.False(outcome.IsTest); Assert.Equal("LIVE", outcome.Mode);
            Assert.NotEmpty(outcome.Problems); Assert.Equal(outcome.Problems.Count, vm.TimingReport.ReportValidation.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            Assert.Contains("Nothing was sent", outcome.Hint, StringComparison.Ordinal);
            Assert.Empty(handler.Calls); Assert.False(vm.TimingReport.IsReportBusy); Assert.False(vm.TimingReport.IsReportSubmitting);
            Assert.Empty(await workspace.ReadApprovedTimingReportsAsync(series.Competitions[0].Id));

            // Test mode needs no confirmation but an incomplete report is still never sent.
            vm.Results.FisUploadTestMode = true;
            await vm.TimingReport.SendTimingReportToFisCommand.ExecuteAsync(null);
            Assert.False(vm.TimingReport.IsReportSendConfirmationOpen);
            Assert.True(vm.TimingReport.ReportSubmissionOutcome!.IsTest); Assert.StartsWith("TEST", vm.TimingReport.ReportSubmissionOutcome.Mode);
            Assert.Empty(handler.Calls);

            // Save to XML says what is missing instead of writing a file.
            await vm.TimingReport.SaveTimingReportXmlCommand.ExecuteAsync(null);
            Assert.Contains("Complete the listed fields", vm.TimingReport.ReportStatus, StringComparison.Ordinal);
            // Another refusal of the event file joins the missing fields in the list; the headline stays one sentence and the status bar shows an error.
            Assert.Equal("Complete the listed fields before creating XML.", vm.TimingReport.ReportStatus);
            Assert.Contains("Include every competition run before approving.", vm.TimingReport.ReportValidation, StringComparison.Ordinal);
            Assert.True(vm.Window.IsError);

            // The view shows the verdict, the shared test mode card and the response button; the raw text is hidden.
            var window = new Window { Width = 1280, Height = 900, Content = new TimingReportView { DataContext = vm.TimingReport } };
            window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            try
            {
                Assert.Equal("XML not created", window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "FisOutcomeTitle").Text);
                Assert.Same(vm.TimingReport.SaveTimingReportXmlCommand, window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SaveTimingReportXmlButton").Command);
                var send = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SendTimingReportToFisButton");
                Assert.Same(vm.TimingReport.SendTimingReportToFisCommand, send.Command); Assert.Equal("Send to FIS · test", send.Content);
                Assert.True(window.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "FisTestScenarioPicker").IsEffectivelyVisible);
                Assert.False(window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "TimingReportFisResponseBox").IsEffectivelyVisible);
                Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Create approved XML") || Equals(x.Content, "Export approved XML"));
                vm.Results.FisUploadTestMode = false; window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                Assert.Equal("Send to FIS", send.Content);

                // An answer from FIS reads as a verdict; the raw text appears on request.
                vm.TimingReport.ReportSubmissionOutcome = new FisUploadOutcome(FisUploadTone.Success, "Results accepted by FIS", "FIS has stored and processed the results.", "", false, "LIVE",
                    "00000000-0000-0000-0000-0000000000c3", "FIN9991.xml", "10:00:00", "1 file · 0 queued · 1 processed · 0 rejected",
                    [new("FIN9991.xml", "Processed", FisUploadTone.Success, "File successfully saved!", "AL 2026 · codex 9991", "10:00:30")], [], "{\"uuid\":\"x\"}");
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                Assert.Contains("success", window.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "FisOutcomeBanner").Classes);
                var raw = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "TimingReportFisResponseBox");
                Assert.False(raw.IsEffectivelyVisible);
                Assert.Equal("View FIS response", vm.TimingReport.ReportFisResponseButtonLabel);
                vm.TimingReport.ToggleReportFisResponseCommand.Execute(null); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                Assert.True(raw.IsEffectivelyVisible); Assert.Equal("{\"uuid\":\"x\"}", raw.Text); Assert.Equal("Hide FIS response", vm.TimingReport.ReportFisResponseButtonLabel);
                if (Environment.GetEnvironmentVariable("OPENSKITIME_M7_VISUAL_DIR") is { Length: > 0 } output)
                {
                    Directory.CreateDirectory(output);
                    using var bitmap = new RenderTargetBitmap(new PixelSize(1280, 900), new Vector(96, 96));
                    bitmap.Render(window); bitmap.Save(Path.Combine(output, "timing-report-fis.png"), PngBitmapEncoderOptions.Default);
                }
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task SavingAndSendingABlockedReportListsEveryBlockerInABoundedPanelAndKeepsTheStatusCompact()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-report-blockers", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "report.ost"); var date = new DateOnly(2026, 10, 3);
            using var handler = new FisHandler(_ => throw new InvalidOperationException("A blocked report must never be sent."));
            using var http = new HttpClient(handler);
            var token = new ReportSettingsCredential(); token.Save(FisMemberToken);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var values = new CompetitionValues("Synthetic downhill", "DH", date, Discipline.Downhill, RaceType.Fis, 1, 0, "9991", Calendar: new CompetitionCalendarData(2027, "Synthetic Fell", "FIN", "NJR", "M"));
            var series = await workspace.CreateAsync(file, new("Synthetic report", "Test slope", "Test club", date, date, "FIN", "2026/27"), [values]);
            var competition = series.Competitions[0];

            // Synthetic timing: bib A finishes, bib B never starts (incomplete) and 120 unreadable device lines stay in Review (unassigned impulses would not block).
            var revision = series.Revision; var entrants = new List<DrawEntrant>();
            for (var i = 0; i < 2; i++)
            {
                var athlete = new CompetitorValues("PRIVATESURNAME" + i, "Privatefirst", 2000, "90000" + i, "FIN", "Club", Gender.Male);
                var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, 10 + i));
            }
            var plan = FisStartOrder.FirstRun(competition.Id, competition.Values, Gender.Male, entrants, new("1327", date, date), new(), "test");
            var list = Assert.Single((await workspace.SaveStartListAsync(new(plan, revision, "op", "test", DateTimeOffset.UtcNow))).Revisions);
            await workspace.Timing!.SelectRunAsync(list.Id);
            var simulator = new SimulatorTimingSource();
            await workspace.Timing.StartAsync(simulator, new("Synthetic fixture", "Test", date), "op");
            var finisher = list.Plan.Entries[0].Bib; var idle = list.Plan.Entries[1].Bib;
            var noon = TimeSpan.FromHours(12).Ticks;
            await workspace.Timing.ArmAsync(finisher, null);
            await simulator.PulseAsync(0, noon + TimeSpan.TicksPerSecond);
            await UntilTimingAsync(() => workspace.Timing.Snapshot!.Results.Single(x => x.Bib == finisher).Status == TimingStatus.OnCourse);
            await workspace.Timing.ArmAsync(null, finisher);
            await simulator.PulseAsync(1, noon + 61 * TimeSpan.TicksPerSecond);
            await UntilTimingAsync(() => workspace.Timing.Snapshot!.Results.Single(x => x.Bib == finisher).Status == TimingStatus.Finished);
            // Wait for each durable write. A single deadline for the whole list can leave capture
            // draining a backlog while the fixture tries to delete the series on a slow disk.
            for (var i = 0; i < 120; i++)
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await simulator.PulseAndSaveAsync(25, noon + (120 + i) * TimeSpan.TicksPerSecond, timeout.Token);
            }
            Assert.Equal(120, workspace.Timing.Snapshot!.NeedsReview);
            await workspace.Timing.StopAsync();

            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(folder, new ReportSettingsCredential(), token), recentSeriesStore: new RecentSeriesStore(folder),
                reportDefaultsStore: new TimingReportDefaultsStore(folder), submissionHttp: http);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Timing.TimingOperator = "Synthetic operator";
            await vm.TimingReport.SelectReportCompetitionAsync(competition);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);

            var window = new Window { Width = 1280, Height = 900, Content = new TimingReportView { DataContext = vm.TimingReport } };
            window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            try
            {
                static void AssertBlockersListed(IReadOnlyList<string> lines, int idle)
                {
                    // Every blocker is listed: the incomplete bib of the run and all 120 observations in time order, nothing cut off.
                    Assert.Contains($"Run 1 · Incomplete bibs (1): {idle}", lines);
                    var observations = lines.Where(x => x.Contains("· Review ·", StringComparison.Ordinal)).ToArray();
                    Assert.Equal(120, observations.Length);
                    Assert.All(observations, x => Assert.Equal("Run 1 · Review · Unmapped · no time · Invalid or unreadable device input", x));
                    Assert.DoesNotContain(lines, x => x.Contains("more.", StringComparison.Ordinal));
                    var text = string.Join("\n", lines);
                    Assert.DoesNotContain("PRIVATE", text, StringComparison.OrdinalIgnoreCase);
                    Assert.DoesNotContain("Synthetic operator", text, StringComparison.Ordinal);
                }
                string[] Validation() => vm.TimingReport.ReportValidation.Split('\n', StringSplitOptions.RemoveEmptyEntries);

                // Save to XML: the blockers are listed next to the missing fields; the status line stays one short sentence.
                await vm.TimingReport.SaveTimingReportXmlCommand.ExecuteAsync(null);
                Assert.Equal("Complete the listed fields before creating XML.", vm.TimingReport.ReportStatus);
                Assert.DoesNotContain('\n', vm.Window.StatusMessage); Assert.True(vm.Window.StatusMessage.Length < 200, vm.Window.StatusMessage);
                Assert.Contains(TimingReportReadiness.Headline, Validation());
                AssertBlockersListed(Validation(), idle);
                Assert.Empty(await workspace.ReadApprovedTimingReportsAsync(competition.Id));

                // Send to FIS: the same blockers reach the outcome card, nothing is created and nothing leaves.
                await vm.TimingReport.SendTimingReportToFisCommand.ExecuteAsync(null);
                await vm.TimingReport.ConfirmSendTimingReportCommand.ExecuteAsync(null);
                var outcome = Assert.IsType<FisUploadOutcome>(vm.TimingReport.ReportSubmissionOutcome);
                Assert.True(outcome.IsError); Assert.Equal("XML not created", outcome.Title);
                Assert.Contains("Nothing was sent", outcome.Hint, StringComparison.Ordinal);
                AssertBlockersListed(outcome.Problems, idle);
                Assert.DoesNotContain('\n', vm.Window.StatusMessage); Assert.True(vm.Window.StatusMessage.Length < 200, vm.Window.StatusMessage);
                Assert.Empty(handler.Calls); Assert.Empty(await workspace.ReadApprovedTimingReportsAsync(competition.Id));

                // Both lists stay inside bounded scroll panels; the actions stay compact and visible.
                window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                var validation = window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "TimingReportValidationText");
                var validationScroll = validation.FindAncestorOfType<ScrollViewer>()!;
                Assert.True(validationScroll.IsEffectivelyVisible); Assert.Equal(200, validationScroll.MaxHeight);
                Assert.True(validationScroll.Bounds.Height <= 200); Assert.True(validationScroll.Extent.Height > validationScroll.Viewport.Height);
                Assert.True(validation.Bounds.Width <= validationScroll.Bounds.Width);
                var problems = window.GetVisualDescendants().OfType<ScrollViewer>().Single(x => x.Name == "FisOutcomeProblems");
                Assert.True(problems.IsEffectivelyVisible); Assert.True(problems.Bounds.Height <= 200); Assert.True(problems.Extent.Height > problems.Viewport.Height);
                var save = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SaveTimingReportXmlButton");
                var send = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SendTimingReportToFisButton");
                Assert.True(save.IsEffectivelyVisible && send.IsEffectivelyVisible);
                Assert.True(save.Bounds.Height <= 40 && send.Bounds.Height <= 40);
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task SavingAndSendingAReadyReportWithMissingFieldsKeepsStatusAndOutcomeToOneSentence()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-report-fields", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var file = Path.Combine(folder, "report.ost"); var date = new DateOnly(2026, 10, 3);
            using var handler = new FisHandler(_ => throw new InvalidOperationException("An incomplete report must never be sent."));
            using var http = new HttpClient(handler);
            var token = new ReportSettingsCredential(); token.Save(FisMemberToken);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var values = new CompetitionValues("Synthetic downhill", "DH", date, Discipline.Downhill, RaceType.Fis, 1, 0, "9991", Calendar: new CompetitionCalendarData(2027, "Synthetic Fell", "FIN", "NJR", "M"));
            var series = await workspace.CreateAsync(file, new("Synthetic report", "Test slope", "Test club", date, date, "FIN", "2026/27"), [values]);
            var competition = series.Competitions[0];
            var athlete = new CompetitorValues("PRIVATESURNAME", "Privatefirst", 2000, "900000", "FIN", "Club", Gender.Male);
            var saved = await workspace.SaveDeskRowAsync(null, athlete, competition.Id, true, null, series.Revision);
            var plan = FisStartOrder.FirstRun(competition.Id, competition.Values, Gender.Male, [new(saved.Value.Id, athlete, 10)], new("1327", date, date), new(), "test");
            var list = Assert.Single((await workspace.SaveStartListAsync(new(plan, saved.Revision, "op", "test", DateTimeOffset.UtcNow))).Revisions);
            await workspace.Timing!.SelectRunAsync(list.Id);
            var simulator = new SimulatorTimingSource();
            await workspace.Timing.StartAsync(simulator, new("Synthetic fixture", "Test", date), "op");
            var bib = list.Plan.Entries[0].Bib; var noon = TimeSpan.FromHours(12).Ticks;
            await workspace.Timing.ArmAsync(bib, null);
            await simulator.PulseAsync(0, noon + TimeSpan.TicksPerSecond);
            await UntilTimingAsync(() => workspace.Timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.OnCourse);
            await workspace.Timing.ArmAsync(null, bib);
            await simulator.PulseAsync(1, noon + 61 * TimeSpan.TicksPerSecond);
            await UntilTimingAsync(() => workspace.Timing.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.Finished);
            await workspace.Timing.StopAsync();

            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: new FisLocalStore(folder, new ReportSettingsCredential(), token), recentSeriesStore: new RecentSeriesStore(folder),
                reportDefaultsStore: new TimingReportDefaultsStore(folder), submissionHttp: http);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            vm.Timing.TimingOperator = "Synthetic operator";
            await vm.TimingReport.SelectReportCompetitionAsync(competition);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);

            await vm.TimingReport.SaveTimingReportXmlCommand.ExecuteAsync(null);
            var fields = vm.TimingReport.ReportValidation.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.True(fields.Length > 3, vm.TimingReport.ReportValidation);
            Assert.Equal("Complete the listed fields before creating XML.", vm.TimingReport.ReportStatus);
            Assert.Equal(vm.TimingReport.ReportStatus, vm.Window.StatusMessage); Assert.True(vm.Window.IsError);
            Assert.DoesNotContain(TimingReportReadiness.Headline, vm.TimingReport.ReportValidation, StringComparison.Ordinal);

            await vm.TimingReport.SendTimingReportToFisCommand.ExecuteAsync(null);
            await vm.TimingReport.ConfirmSendTimingReportCommand.ExecuteAsync(null);
            var outcome = Assert.IsType<FisUploadOutcome>(vm.TimingReport.ReportSubmissionOutcome);
            Assert.Equal("XML not created", outcome.Title);
            Assert.Equal("Complete these fields first:", outcome.Detail);
            Assert.Equal(fields, outcome.Problems);
            Assert.DoesNotContain('\n', vm.Window.StatusMessage);
            Assert.Empty(handler.Calls); Assert.Empty(await workspace.ReadApprovedTimingReportsAsync(competition.Id));
        }
        finally { Directory.Delete(folder, true); }
    }

    private static async Task UntilTimingAsync(Func<bool> condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        try { while (!condition()) { await Task.Delay(10, timeout.Token); } }
        catch (TaskCanceledException) { throw new TimeoutException("Condition at line " + line + " was not met."); }
    }
}
