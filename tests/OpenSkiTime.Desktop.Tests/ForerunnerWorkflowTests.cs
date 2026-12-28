using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Forerunners entered in Timing are the run's forerunners in Results; they wait before the competitors and are
// published live with their progress only.
public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task ForerunnersEnteredInTimingAppearInResultsQueueFirstAndCopyToRunTwo()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-forerunner-ui", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var file = Path.Combine(root, "Synthetic.ost");
            var cache = new FisLocalStore(root);
            await cache.SaveListAsync(SyntheticFisArchive());
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var date = new DateOnly(2026, 9, 27);
            var series = await workspace.CreateAsync(file, new("Synthetic race", "Test slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Slalom", "SL", date, Discipline.Slalom, RaceType.Fis, 2, 0, "1234"), series.Revision);
            var competition = series.Competitions[0];
            var revision = series.Revision;
            for (var i = 0; i < 3; i++)
            {
                revision = (await workspace.SaveDeskRowAsync(null, new($"TEST{i:00}", "Athlete", 2000, $"{123456 + i}", "FIN", "Test club", Gender.Female),
                    competition.Id, true, null, revision)).Revision;
            }
            await SaveCachedFisPointsAsync(workspace, cache);
            var opener = new RecordingPdfOpener();
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = file, NewPath = file, BackupPath = file + ".backup" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(root), pdfOpener: opener);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal("No forerunners", vm.Timing.ForerunnerSummary);

            // The quick entry opens with forerunner A ready to fill in.
            vm.Timing.ShowForerunnerEditor = true;
            var a = Assert.Single(vm.Timing.TimingForerunners);
            Assert.Equal("A", a.Letter);
            a.FirstName = "Ada"; a.LastName = "Synthrunner"; a.Nation = "fin";
            vm.Timing.AddTimingForerunnerCommand.Execute(null); // new forerunners default to the series nation
            vm.Timing.TimingForerunners[1].FirstName = "Bo"; vm.Timing.TimingForerunners[1].LastName = "Synthsecond";
            Assert.Equal("B", vm.Timing.TimingForerunners[1].Letter);
            await vm.Timing.SaveTimingForerunnersCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.False(vm.Timing.ShowForerunnerEditor);
            Assert.Equal("Forerunners: A, B", vm.Timing.ForerunnerSummary);

            // They start first (before the competitors), marked as forerunners, and are never ranked.
            // AT START lists the next starter at the bottom.
            Assert.Equal([false, false, false, true, true], vm.Timing.AtStartRows.Select(x => x.IsForerunner));
            Assert.Equal("F · A", vm.Timing.AtStartRows[^1].BibText);
            Assert.DoesNotContain(vm.Timing.RankingRows, x => x.IsForerunner);
            Assert.Equal(3, workspace.Timing!.Snapshot!.Results.Count);

            // Forerunners reorder among themselves in At start (dragging A above B starts A after B); the order is saved
            // with the run's forerunners. They never mix with the competitors.
            var keyA = vm.Timing.AtStartRows.Single(x => x.BibText == "F · A").Bib;
            var keyB = vm.Timing.AtStartRows.Single(x => x.BibText == "F · B").Bib;
            var firstCompetitor = vm.Timing.AtStartRows.First(x => !x.IsForerunner).Bib;
            Assert.NotNull(vm.Timing.StartQueueDropProblem(vm.Timing.CreateTimingDrag(keyA)!, firstCompetitor));
            Assert.NotNull(vm.Timing.StartQueueDropProblem(vm.Timing.CreateTimingDrag(firstCompetitor)!, keyA));
            Assert.Null(vm.Timing.StartQueueDropProblem(vm.Timing.CreateTimingDrag(keyA)!, keyB));
            await vm.Timing.DropStartQueueAsync(vm.Timing.CreateTimingDrag(keyA)!, keyB, visuallyAbove: true);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(["F · A", "F · B"], vm.Timing.AtStartRows.Where(x => x.IsForerunner).Select(x => x.BibText)); // next starter at the bottom
            Assert.Equal(["B", "A"], (await workspace.ReadRaceInformationAsync(competition.Id))!.Values.Runs.Single(x => x.Number == 1).Forerunners!.Select(x => x.Letter));
            Assert.Equal(["B", "A"], workspace.Timing.Snapshot!.Forerunners.Select(x => x.ForerunnerLetter));
            // Ctrl+Down on A (an earlier start) moves it back before B.
            vm.Timing.SelectTimingBibs([keyA], keyA);
            await vm.Timing.MoveStartRowCommand.ExecuteAsync("down");
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(["A", "B"], workspace.Timing.Snapshot!.Forerunners.Select(x => x.ForerunnerLetter));
            Assert.Equal(["A", "B"], vm.Timing.TimingForerunners.Select(x => x.Letter));
            // In the dialog the draft order changes; Cancel keeps the saved order.
            vm.Timing.ShowForerunnerEditor = true;
            vm.Timing.MoveTimingForerunner(vm.Timing.TimingForerunners[1], 0);
            Assert.Equal(["B", "A"], vm.Timing.TimingForerunners.Select(x => x.Letter));
            await vm.Timing.CancelTimingForerunnersCommand.ExecuteAsync(null);
            Assert.Equal(["A", "B"], vm.Timing.TimingForerunners.Select(x => x.Letter));

            // The same forerunners are the run's forerunners in Results.
            var saved = (await workspace.ReadRaceInformationAsync(competition.Id))!.Values;
            Assert.Equal([("A", "SYNTHRUNNER", "FIN"), ("B", "SYNTHSECOND", "FIN")],
                saved.Runs.Single(x => x.Number == 1).Forerunners!.Select(x => (x.Letter, x.Person.LastName, x.Person.Nation)));
            await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
            await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            Assert.Equal(["A", "B"], vm.RaceSetup.ResultsRuns.Single(x => x.Number == 1).Forerunners.Select(x => x.Letter));

            // A wrong identifier is refused without changing the saved forerunners.
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            vm.Timing.ShowForerunnerEditor = true;
            vm.Timing.TimingForerunners[1].Letter = "a";
            await vm.Timing.SaveTimingForerunnersCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            await vm.Timing.CancelTimingForerunnersCommand.ExecuteAsync(null);
            Assert.Equal(["A", "B"], vm.Timing.TimingForerunners.Select(x => x.Letter));

            // Run 1: both forerunners and one competitor run, the rest do not start; then Run 2 reuses Run 1's forerunners.
            UseSimulatorTiming(vm, 2);
            await vm.Timing.StartTimingAsync();
            Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
            foreach (var channel in new[] { "start", "finish" }) { await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync(channel); }
            // The first start impulse goes to forerunner A, who runs without a time or a rank.
            vm.Timing.SimulationTime = "12:00:00.0000"; await vm.Timing.SimulatePulseCommand.ExecuteAsync("start");
            await WaitTimingAsync(vm, () => vm.Timing.OnCourseRows.Any(x => x.IsForerunner));
            Assert.Matches(@"^\d+:\d{2}\.\d{2}", vm.Timing.OnCourseRows.Single().Clock.Time); // the running time, as for a competitor
            // Nothing to print before the first forerunner has a time: the status says so instead of opening an empty sheet.
            await vm.Timing.PrintForerunnerTimesCommand.ExecuteAsync(null);
            Assert.Empty(opener.Paths);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Contains("no forerunner has a recorded time", vm.Window.StatusMessage, StringComparison.Ordinal);
            vm.Timing.SimulationTime = "12:00:45.0000"; await vm.Timing.SimulatePulseCommand.ExecuteAsync("finish");
            await WaitTimingAsync(vm, () => vm.Timing.RankingRows.Any(x => x.IsForerunner));
            // The Timing view shows the forerunner's time below the competitors, never with a rank.
            Assert.Equal(4500, workspace.Timing!.Snapshot!.Forerunners[0].Hundredths);
            var timedA = Assert.Single(vm.Timing.RankingRows, x => x.IsForerunner);
            Assert.Equal(("F · A", (int?)null, "0:45.00"), (timedA.BibText, timedA.DisplayRank, timedA.DisplayTime));
            // Forerunner B, then the first competitor, who gets a time and the rank.
            async Task Pulse(string time, string channel, Func<bool> done)
            { vm.Timing.SimulationTime = time; await vm.Timing.SimulatePulseCommand.ExecuteAsync(channel); await WaitTimingAsync(vm, done); }
            var forerunners = () => workspace.Timing!.Snapshot!.Forerunners;
            await Pulse("12:01:00.0000", "start", () => forerunners()[1].Status == TimingStatus.OnCourse);
            await Pulse("12:01:45.0000", "finish", () => forerunners()[1].Status == TimingStatus.Finished);
            await Pulse("12:02:00.0000", "start", () => vm.Timing.OnCourseRows.Count == 1);
            await Pulse("12:02:50.0000", "finish", () => vm.Timing.RankingRows.Count(x => !x.IsForerunner) == 1);
            Assert.Equal((1, "0:50.00"), (vm.Timing.RankingRows[0].DisplayRank, vm.Timing.RankingRows[0].DisplayTime));
            Assert.Equal([false, true, true], vm.Timing.RankingRows.Select(x => x.IsForerunner));
            Assert.All(workspace.Timing!.Snapshot!.Forerunners, x => Assert.Equal(TimingStatus.Finished, x.Status));
            // A forerunner can be selected and dragged like a competitor to correct its impulses.
            var aKey = workspace.Timing.Snapshot.Forerunners[0].Bib;
            vm.Timing.SelectTimingBibs([aKey], aKey);
            Assert.True(vm.Timing.SelectedTimingRow?.IsForerunner);
            Assert.NotNull(vm.Timing.CreateTimingDrag(aKey));
            // Results cannot remove a forerunner that has impulses: the change is not saved and stays visible.
            await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
            await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            var resultsRun = vm.RaceSetup.ResultsRuns.Single(x => x.Number == 1);
            var removed = resultsRun.Forerunners.Single(x => x.Letter == "A");
            resultsRun.Forerunners.Remove(removed);
            Assert.False(await vm.RaceSetup.FlushRaceInformationAsync());
            Assert.Contains("Not saved", vm.RaceSetup.RaceInformationStatus, StringComparison.Ordinal);
            Assert.Equal(["A", "B"], (await workspace.ReadRaceInformationAsync(competition.Id))!.Values.Runs[0].Forerunners!.Select(x => x.Letter));
            resultsRun.Forerunners.Insert(0, removed);
            Assert.True(await vm.RaceSetup.FlushRaceInformationAsync());
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.Equal(TimingStatus.Finished, workspace.Timing.Snapshot!.Forerunners[0].Status);
            // A forerunner added in Results while the Timing editor is open reaches timing at once; the editor keeps its draft.
            vm.Timing.ShowForerunnerEditor = true;
            vm.Timing.TimingForerunners[1].FirstName = "Draft";
            await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
            await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            vm.RaceSetup.ResultsRuns.Single(x => x.Number == 1).Forerunners.Add(new ForerunnerEditor { Letter = "C", FirstName = "Cy", LastName = "Synththird", Nation = "FIN" });
            Assert.True(await vm.RaceSetup.FlushRaceInformationAsync());
            Assert.Contains(workspace.Timing.Snapshot!.Forerunners, x => x.ForerunnerLetter == "C");
            Assert.Equal("Draft", vm.Timing.TimingForerunners[1].FirstName);
            await vm.Timing.SaveTimingForerunnersCommand.ExecuteAsync(null);
            Assert.True(vm.Edits.HasEditConflict);
            Assert.Contains("Draft", vm.Edits.EditConflict, StringComparison.Ordinal);
            Assert.Contains("Cy", vm.Edits.EditConflict, StringComparison.Ordinal);
            Assert.Equal(3, (await workspace.ReadRaceInformationAsync(competition.Id))!.Values.Runs[0].Forerunners!.Count);
            vm.Edits.ResolveEditCommand.Execute("saved");
            Assert.Equal("Cy", vm.Timing.TimingForerunners[2].FirstName);
            await vm.Timing.CancelTimingForerunnersCommand.ExecuteAsync(null);
            Assert.Equal(["A", "B", "C"], vm.Timing.TimingForerunners.Select(x => x.Letter));
            // An invalid unsaved Results edit stops a forerunner save; the Results edit stays and can be corrected.
            var resultsRunOne = vm.RaceSetup.ResultsRuns.Single(x => x.Number == 1);
            resultsRunOne.Gates = "not a number";
            vm.Timing.ShowForerunnerEditor = true;
            vm.Timing.TimingForerunners[2].FirstName = "Unsaved";
            // Reopening the same run (the Timing navigation button) keeps the open draft.
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
            Assert.True(vm.Timing.ShowForerunnerEditor);
            Assert.Equal("Unsaved", vm.Timing.TimingForerunners[2].FirstName);
            await vm.Timing.SaveTimingForerunnersCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            Assert.True(vm.Timing.ShowForerunnerEditor);
            Assert.Equal("Cy", (await workspace.ReadRaceInformationAsync(competition.Id))!.Values.Runs[0].Forerunners!.Single(x => x.Letter == "C").Person.FirstName);
            resultsRunOne.Gates = "";
            Assert.True(await vm.RaceSetup.FlushRaceInformationAsync());
            await vm.Timing.CancelTimingForerunnersCommand.ExecuteAsync(null);
            foreach (var row in vm.Timing.TimingRows.Where(x => x.Result.Status == TimingStatus.Ready && !x.IsForerunner).ToArray())
            {
                vm.Timing.SelectedTimingRow = row; vm.Timing.TimingReason = "Synthetic no start";
                await vm.Timing.ClassifyTimingCommand.ExecuteAsync("DNS");
            }
            Assert.True(vm.Timing.CanPrepareNextTimedRun, vm.Window.StatusMessage);
            await vm.Timing.PrepareNextTimedRunCommand.ExecuteAsync(null);
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.True(vm.Timing.CanCopyForerunnersFromRunOne);
            Assert.Empty(vm.Timing.TimingForerunners);
            await vm.Timing.CopyForerunnersFromRunOneCommand.ExecuteAsync(null);
            vm.Timing.TimingForerunners.Single(x => x.Letter == "B").FirstName = "Changed";
            await vm.Timing.SaveTimingForerunnersCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            // Printing from Run 2 covers Run 1 too, and leaves the open run and its connection alone.
            var connected = vm.Timing.IsTimingConnected;
            await vm.Timing.PrintForerunnerTimesCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            using (var printed = UglyToad.PdfPig.PdfDocument.Open(Assert.Single(opener.Paths)))
            {
                var words = string.Join(" ", printed.GetPages().SelectMany(x => x.GetWords()).Select(x => x.Text));
                Assert.Contains("0:45.00", words, StringComparison.Ordinal);
                Assert.Contains("Run 2", words, StringComparison.Ordinal);
                Assert.DoesNotContain("TEST0", words, StringComparison.Ordinal);
            }
            Assert.Equal((2, connected), (vm.Timing.TimingRun, vm.Timing.IsTimingConnected));
            opener.Fail = true;
            await vm.Timing.PrintForerunnerTimesCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            opener.Fail = false;
            saved = (await workspace.ReadRaceInformationAsync(competition.Id))!.Values;
            Assert.Equal("Bo", saved.Runs.Single(x => x.Number == 1).Forerunners!.Single(x => x.Letter == "B").Person.FirstName);
            Assert.Equal("Changed", saved.Runs.Single(x => x.Number == 2).Forerunners!.Single(x => x.Letter == "B").Person.FirstName);
            if (workspace.Timing?.IsActive == true) { await vm.Timing.StopTimingAsync(); }
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void GenderLabelFiltersMatchOnlyThemselves()
    {
        Assert.False(ColumnGridController<object>.Matches("Women", "Men"));
        Assert.True(ColumnGridController<object>.Matches("Men", "men"));
        Assert.True(ColumnGridController<object>.Matches("Women", "wom"));
        Assert.True(ColumnGridController<object>.Matches("Synthetic Women's Slalom", "Men"));
    }

    [Fact]
    public void LiveTimingPublishesForerunnerProgressWithoutATime()
    {
        var date = new DateOnly(2026, 9, 27);
        var race = new CompetitionValues("Synthetic slalom", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 0, "9993");
        var entrants = Enumerable.Range(1, 2).Select(i => new DrawEntrant(new Guid(i, 0, 0, new byte[8]),
            new("LIVE" + i, "Athlete", 2000, (960000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "FIN", "Club", Gender.Female), i)).ToArray();
        var plan = FisStartOrder.FirstRun(Guid.NewGuid(), race, Gender.Female, entrants, new("1327", date, date), new(), "live-seed");
        var list = new StartListRevision(Guid.NewGuid(), 1, DateTimeOffset.UnixEpoch, null, "op", "draw", plan);
        var forerunner = new TimingForerunner("A", "Ada", "SYNTHRUNNER", "FIN");
        var session = Guid.NewGuid();
        var observation = new TimingObservation($"{session:N}:1:0", session, 1, "Timy", "fingerprint:1", ObservationKind.Impulse, 0,
            date.ToDateTime(TimeOnly.MinValue).Ticks + TimeSpan.FromHours(10).Ticks, 4, null, false, "clock", "Synthetic impulse");
        TimingAudit[] audit = [new(1, list.Id, DateTimeOffset.UnixEpoch, "op", "assign", new(DecisionKind.Assignment, observation.Key),
            new(DecisionKind.Assignment, observation.Key, Bib: forerunner.Key))];
        var snapshot = TimingEngine.Replay(list, [observation], audit, 0, 1, forerunners: [forerunner]);
        var live = LiveSnapshotMapper.MapRun(list, snapshot, TimeZoneInfo.Utc, DateTimeOffset.UnixEpoch);
        var published = Assert.Single(live.Forerunners!);
        Assert.Equal(new LiveForerunner("A", "SYNTHRUNNER", "Ada", "FIN", LiveStatus.OnCourse), published);
        Assert.Equal(2, live.Results.Length);
        Assert.DoesNotContain(live.Results, x => x.Bib == forerunner.Key);
        Assert.DoesNotContain(forerunner.Key, live.StartOrder);
    }

    [Fact]
    public void AForerunnerClassifiedBeforeAnyImpulseStaysSelectableInTimestamps()
    {
        var date = new DateOnly(2026, 9, 27);
        var race = new CompetitionValues("Synthetic slalom", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 0, "9993");
        var entrants = Enumerable.Range(1, 2).Select(i => new DrawEntrant(new Guid(i, 0, 0, new byte[8]),
            new("LIVE" + i, "Athlete", 2000, (960000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "FIN", "Club", Gender.Female), i)).ToArray();
        var plan = FisStartOrder.FirstRun(Guid.NewGuid(), race, Gender.Female, entrants, new("1327", date, date), new(), "live-seed");
        var list = new StartListRevision(Guid.NewGuid(), 1, DateTimeOffset.UnixEpoch, null, "op", "draw", plan);
        var forerunner = new TimingForerunner("A", "Ada", "SYNTHRUNNER", "FIN");
        var status = new TimingDecision(DecisionKind.Status, CompetitorId: TimingForerunner.IdOf(forerunner.Key));
        TimingAudit[] audit = [new(1, list.Id, DateTimeOffset.UnixEpoch, "op", "Forerunner did not run", status, status with { Status = TimingStatus.DNS })];
        var snapshot = TimingEngine.Replay(list, [], audit, 0, 1, forerunners: [forerunner]);
        Assert.Equal(TimingStatus.DNS, Assert.Single(snapshot.Forerunners).Status);
        var row = Assert.Single(TimingTimestampRow.Create(snapshot, 0));
        Assert.Equal((forerunner.Key, "F · A"), (row.Bib, row.BibText));
        Assert.Contains("DNS", row.Name, StringComparison.Ordinal);
    }
}
