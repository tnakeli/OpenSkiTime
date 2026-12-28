using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// The Start lists view uses the same decision as save and capture start: a changed Run 2 order is a warning without person
// names and blocks export, and recreating the list keeps manual moves, naming (by bib) any that cannot be kept.
public sealed class LaterRunSourceViewTests
{
    private static readonly DateOnly s_date = new(2026, 9, 27);

    [AvaloniaFact]
    public async Task ChangedRun2OrderWarnsByBibBlocksExportAndRecreationConfirmsDroppedMoves()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-later-run-view-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "race.ost");
            var values = new CompetitionValues("Synthetic slalom", "SL1", s_date, Discipline.Slalom, RaceType.Club, 2, 0);
            CompetitionDetails competition;
            await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory()))
            {
                var series = await setup.CreateAsync(path, new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"));
                series = await setup.SaveCompetitionAsync(null, values, series.Revision);
                competition = series.Competitions[0];
                var revision = series.Revision;
                var entrants = new List<DrawEntrant>();
                for (var i = 1; i <= 3; i++)
                {
                    var athlete = new CompetitorValues("VIEWER" + i, "Racer", 2010, (940000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "FIN", "Club", Gender.Female);
                    var saved = await setup.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                    revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, i * 10m));
                }
                var plan = FisStartOrder.FirstRun(competition.Id, values, Gender.Female, entrants, new("1327", s_date, s_date), new(), "view-seed");
                var first = (await setup.SaveStartListAsync(new(plan, revision, "Test", "Draw", DateTimeOffset.UnixEpoch))).Revisions[0];
                first = (await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Test", DateTimeOffset.UnixEpoch)).Revisions[0];
                var timing = setup.Timing!;
                await timing.SelectRunAsync(first.Id);
                await timing.StartAsync(new SimulatorTimingSource(), new("Test", "Synthetic", s_date, Simulation: true), "Test");
                await timing.StopAsync();
                foreach (var entry in first.Plan.Entries)
                { await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: 6000 + entry.Bib), "Test", "Synthetic time"); }
                var second = (await setup.SaveStartListAsync(new(FisStartOrder.SecondRun(first, timing.Snapshot!.ToRunFinishes()), (await setup.ReadAsync()).Revision,
                    "Test", "Run 2", DateTimeOffset.UnixEpoch, TimingReplay.InputVersion(await setup.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
                // The first Run 2 starter (bib 3) is moved to the end, then disqualified in Run 1: the move cannot be kept.
                var moved = FisStartOrder.Apply(second.Plan, new(StartListChangeKind.Move, "Penalty", second.Plan.Entries[0].Entrant.CompetitorId, 3, Jury: new JuryDecision("Jury decision 5", "Jury secretary", DateTimeOffset.UnixEpoch)));
                await setup.SaveStartListAsync(new(moved, (await setup.ReadAsync()).Revision, "Test", "Move", DateTimeOffset.UnixEpoch, second.SourceTimingVersion));
                await timing.CorrectStatusesAsync([second.Plan.Entries[0].Bib], TimingStatus.DSQ, "Test", "Jury decision");
            }
            await using var viewWorkspace = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(viewWorkspace, new Dialogs(path), fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(x => x.Id == competition.Id), 2));
            Assert.NotNull(vm.Draw.DrawRevision);
            Assert.False(vm.Draw.CanExportDraw);
            Assert.Contains("Run 1 results changed after the Run 2 start list was created", vm.Draw.DrawHelp, StringComparison.Ordinal);
            Assert.Contains("Bib 3 ", vm.Draw.DrawHelp, StringComparison.Ordinal);
            Assert.DoesNotContain("VIEWER", vm.Draw.DrawHelp, StringComparison.Ordinal);
            var listed = vm.Draw.DrawRevision!.Revision;
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            Assert.Contains("Bib 3 to position 3", vm.Window.StatusMessage, StringComparison.Ordinal);
            Assert.DoesNotContain("VIEWER", vm.Window.StatusMessage, StringComparison.Ordinal);
            Assert.Equal(listed, vm.Draw.DrawRevision!.Revision);
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(listed + 1, vm.Draw.DrawRevision!.Revision);
            Assert.True(vm.Draw.CanExportDraw);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A prior-run correction that keeps the Run 2 order leaves the view without a warning and export possible, and recreating
    // the list replays a manual move that still applies without asking the operator to confirm anything.
    [AvaloniaFact]
    public async Task OrderPreservingRun1CorrectionKeepsExportAndRecreationKeepsApplicableMove()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-later-run-view-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "race.ost");
            var values = new CompetitionValues("Synthetic slalom", "SL1", s_date, Discipline.Slalom, RaceType.Club, 2, 0);
            CompetitionDetails competition;
            Guid movedCompetitor;
            await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory()))
            {
                var series = await setup.CreateAsync(path, new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"));
                series = await setup.SaveCompetitionAsync(null, values, series.Revision);
                competition = series.Competitions[0];
                var revision = series.Revision;
                var entrants = new List<DrawEntrant>();
                for (var i = 1; i <= 3; i++)
                {
                    var athlete = new CompetitorValues("KEEPER" + i, "Racer", 2010, (930000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "FIN", "Club", Gender.Female);
                    var saved = await setup.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                    revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, i * 10m));
                }
                var plan = FisStartOrder.FirstRun(competition.Id, values, Gender.Female, entrants, new("1327", s_date, s_date), new(), "keep-seed");
                var first = (await setup.SaveStartListAsync(new(plan, revision, "Test", "Draw", DateTimeOffset.UnixEpoch))).Revisions[0];
                first = (await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Test", DateTimeOffset.UnixEpoch)).Revisions[0];
                var timing = setup.Timing!;
                await timing.SelectRunAsync(first.Id);
                await timing.StartAsync(new SimulatorTimingSource(), new("Test", "Synthetic", s_date, Simulation: true), "Test");
                await timing.StopAsync();
                foreach (var entry in first.Plan.Entries)
                { await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: entry.Entrant.CompetitorId, Hundredths: 6000 + entry.Bib), "Test", "Synthetic time"); }
                var second = (await setup.SaveStartListAsync(new(FisStartOrder.SecondRun(first, timing.Snapshot!.ToRunFinishes()), (await setup.ReadAsync()).Revision,
                    "Test", "Run 2", DateTimeOffset.UnixEpoch, TimingReplay.InputVersion(await setup.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
                movedCompetitor = second.Plan.Entries[0].Entrant.CompetitorId;
                var moved = FisStartOrder.Apply(second.Plan, new(StartListChangeKind.Move, "Penalty", movedCompetitor, 3, Jury: new JuryDecision("Jury decision 5", "Jury secretary", DateTimeOffset.UnixEpoch)));
                await setup.SaveStartListAsync(new(moved, (await setup.ReadAsync()).Revision, "Test", "Move", DateTimeOffset.UnixEpoch, second.SourceTimingVersion));
                // The slowest starter stays the slowest: only a time changes, never the order.
                var slowest = first.Plan.Entries.MaxBy(x => x.Bib)!;
                await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: slowest.Entrant.CompetitorId, Hundredths: 6050), "Test", "Retimed");
            }
            await using var viewWorkspace = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(viewWorkspace, new Dialogs(path), fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(x => x.Id == competition.Id), 2));
            Assert.NotNull(vm.Draw.DrawRevision);
            Assert.True(vm.Draw.CanExportDraw);
            Assert.DoesNotContain("results changed", vm.Draw.DrawHelp, StringComparison.Ordinal);
            var listed = vm.Draw.DrawRevision!.Revision;
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(listed + 1, vm.Draw.DrawRevision!.Revision);
            Assert.Equal(3, vm.Draw.DrawRevision.Plan.Entries.Single(x => x.Entrant.CompetitorId == movedCompetitor).Position);
        }
        finally { Directory.Delete(folder, true); }
    }

    // A saved Club list ordered without results does not depend on the run before: with that run only partly timed the view
    // keeps the saved-list status text and export stays possible, as save and capture start allow it.
    [AvaloniaFact]
    public async Task ResultIndependentClubListIgnoresAnIncompleteRunBefore()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-later-run-view-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "club.ost");
            var values = new CompetitionValues("Synthetic club race", "CL1", s_date, Discipline.GiantSlalom, RaceType.Club, 2, 0);
            CompetitionDetails competition;
            await using (var setup = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory()))
            {
                var series = await setup.CreateAsync(path, new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"));
                series = await setup.SaveCompetitionAsync(null, values, series.Revision);
                competition = series.Competitions[0];
                var revision = series.Revision;
                var entrants = new List<DrawEntrant>();
                for (var i = 1; i <= 3; i++)
                {
                    var athlete = new CompetitorValues("CLUBBER" + i, "Racer", 2014, (950000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "FIN", "Club", Gender.Female);
                    var saved = await setup.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision);
                    revision = saved.Revision; entrants.Add(new(saved.Value.Id, athlete, null, "N10"));
                }
                var same = new StartOrderSetup([new("N10", ["N10"], new(), new(LaterRunKind.SameOrder), "seed")]);
                var plan = FlexStartOrder.FirstRun(competition.Id, values, null, entrants, PointsListSource.None, new(), same);
                var first = (await setup.SaveStartListAsync(new(plan, revision, "Test", "Draw", DateTimeOffset.UnixEpoch))).Revisions[0];
                first = (await setup.MarkRunStartedAsync(first.Id, (await setup.ReadAsync()).Revision, "Test", DateTimeOffset.UnixEpoch)).Revisions[0];
                var timing = setup.Timing!;
                await timing.SelectRunAsync(first.Id);
                // Only the first starter has a result: Run 1 stays incomplete.
                await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: first.Plan.Entries[0].Entrant.CompetitorId, Hundredths: 6000), "Test", "Synthetic time");
                await setup.SaveStartListAsync(new(FlexStartOrder.LaterRun(first, [], same), (await setup.ReadAsync()).Revision,
                    "Test", "Run 2", DateTimeOffset.UnixEpoch, null));
            }
            await using var viewWorkspace = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(viewWorkspace, new Dialogs(path), fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(x => x.Id == competition.Id), 2));
            Assert.NotNull(vm.Draw.DrawRevision);
            Assert.True(vm.Draw.CanExportDraw);
            Assert.DoesNotContain("incomplete", vm.Draw.DrawHelp, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("loaded from Timing", vm.Draw.DrawHelp, StringComparison.Ordinal);
        }
        finally { Directory.Delete(folder, true); }
    }

    private sealed class Dialogs(string path) : IFileDialogs
    {
        public Task<string?> ChooseNewAsync(string suggestedName) => Task.FromResult<string?>(path);
        public Task<string?> ChooseOpenAsync() => Task.FromResult<string?>(path);
        public Task<string?> ChooseBackupAsync(string suggestedName) => Task.FromResult<string?>(path + ".backup");
        public Task<bool> ConfirmRemoveAsync(string competitionName) => Task.FromResult(false);
        public Task<bool> ConfirmDiscardChangesAsync(int changeCount) => Task.FromResult(false);
        public Task<string?> ChooseStartListExportAsync(string suggestedName, bool print) => Task.FromResult<string?>(null);
        public Task<string?> ChooseResultXmlExportAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChoosePdfExportAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
    }
}
