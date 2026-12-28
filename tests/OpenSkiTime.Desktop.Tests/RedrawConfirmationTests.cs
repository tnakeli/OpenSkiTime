using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

// Draw again and Draw block again replace a saved Run 1 list, so they ask first; the first draw never asks.
public sealed class RedrawConfirmationTests
{
    private static readonly DateOnly s_date = new(2026, 11, 7);

    [AvaloniaFact]
    public async Task FullRedrawAsksOnlyForAnExistingListAndCancelChangesNothing()
    {
        var (folder, path) = NewFolder("full");
        try
        {
            await CreateClubRaceAsync(path);
            var dialogs = new Dialogs(path);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, dialogs, fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(), 1));

            Assert.Equal("Draw", vm.Draw.DrawActionLabel);
            vm.Timing.TimingOperator = "Race desk";
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(0, dialogs.RedrawAsked + dialogs.BlockAsked);
            Assert.Equal("Draw again", vm.Draw.DrawActionLabel);
            await RecordMoveAndBibChangeAsync(vm);
            var before = Snapshot(vm);
            Assert.Equal(2, before.Changes);

            // Cancel: same revision, same entries, same seeds.
            dialogs.Answer = false;
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.Equal(1, dialogs.RedrawAsked);
            Assert.Equal(before, Snapshot(vm));

            // Confirm: one more revision with new seeds.
            dialogs.Answer = true;
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(2, dialogs.RedrawAsked);
            var after = Snapshot(vm);
            Assert.Equal(before.Revision + 1, after.Revision);
            Assert.NotEqual(before.Seeds, after.Seeds);
            Assert.Equal(0, after.Changes); // recorded moves and bib changes are gone
            // The operator of the timing settings made every one of them: two draws, a move and a bib change.
            Assert.Equal(["Race desk", "Race desk", "Race desk", "Race desk"],
                (await workspace.ReadStartListsAsync(vm.Series.Competitions.Single().Id)).Revisions.Select(x => x.Operator));
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task BlockRedrawAsksOnceCancelKeepsAllSeedsAndConfirmRedrawsOnlyTheBlock()
    {
        var (folder, path) = NewFolder("block");
        try
        {
            await CreateClubRaceAsync(path);
            var dialogs = new Dialogs(path);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, dialogs, fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(), 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.Draw.DrawBlocks.Count);
            await RecordMoveAndBibChangeAsync(vm);
            var before = Snapshot(vm);

            vm.Draw.SelectedDrawBlock = vm.Draw.DrawBlocks[0];
            dialogs.Answer = false;
            await vm.Draw.DrawSelectedBlockAgainCommand.ExecuteAsync(null);
            Assert.Equal(1, dialogs.BlockAsked);
            Assert.Equal(0, dialogs.RedrawAsked);
            Assert.Equal(before, Snapshot(vm));

            dialogs.Answer = true;
            await vm.Draw.DrawSelectedBlockAgainCommand.ExecuteAsync(null);
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            Assert.Equal(2, dialogs.BlockAsked);
            Assert.Equal(0, dialogs.RedrawAsked); // no second prompt from the full draw path
            var after = Snapshot(vm);
            Assert.Equal(before.Revision + 1, after.Revision);
            Assert.NotEqual(before.Seeds[0], after.Seeds[0]);
            Assert.Equal(before.Seeds[1], after.Seeds[1]);
            Assert.Equal(before.Block1Order, after.Block1Order); // the other block keeps its order
            Assert.Equal(0, after.Changes);
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task LockedRunsAreRefusedWithoutAskingOrChangingAnything()
    {
        var (folder, path) = NewFolder("locked");
        try
        {
            await CreateClubRaceAsync(path);
            var dialogs = new Dialogs(path);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, dialogs, fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(), 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            await workspace.MarkRunStartedAsync(vm.Draw.DrawRevision!.Id, (await workspace.ReadAsync()).Revision, "Starter", DateTimeOffset.UtcNow);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(), 1));
            Assert.True(vm.Draw.DrawRunStarted);
            var before = Snapshot(vm);

            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            vm.Draw.SelectedDrawBlock = vm.Draw.DrawBlocks[0];
            await vm.Draw.DrawSelectedBlockAgainCommand.ExecuteAsync(null);

            Assert.True(vm.Window.IsError);
            Assert.Equal(0, dialogs.RedrawAsked + dialogs.BlockAsked);
            Assert.Equal(before, Snapshot(vm));
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task CapturedTimingInputRefusesRedrawWithoutAskingOrChangingAnything()
    {
        var (folder, path) = NewFolder("captured");
        try
        {
            await CreateClubRaceAsync(path);
            var dialogs = new Dialogs(path);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            using var vm = new DesktopViewModels(workspace, dialogs, fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(), 1));
            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            var listId = vm.Draw.DrawRevision!.Id;
            await workspace.Timing!.SelectRunAsync(listId);
            await workspace.Timing.AddManualTimestampAsync(listId, 0, "12:00:00.00", "Operator", "Start impulse missing");
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(vm.Series.Competitions.Single(), 1));
            Assert.True(vm.Draw.DrawRevision!.HasCapture);
            var before = Snapshot(vm);

            await vm.Draw.PrepareDrawCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError);
            vm.Draw.SelectedDrawBlock = vm.Draw.DrawBlocks[0];
            await vm.Draw.DrawSelectedBlockAgainCommand.ExecuteAsync(null);

            Assert.True(vm.Window.IsError);
            Assert.Equal(0, dialogs.RedrawAsked + dialogs.BlockAsked);
            Assert.Equal(before, Snapshot(vm));
        }
        finally { Directory.Delete(folder, true); }
    }

    private sealed record State(int Revision, string Bibs, string Seeds0, string Seeds1, int Changes, string Block1Order)
    {
        public string[] Seeds => [Seeds0, Seeds1];
    }

    private static State Snapshot(DesktopViewModels vm) => new(vm.Draw.DrawRevision!.Revision,
        string.Join(",", vm.Draw.DrawEntries.Select(x => x.Bib + ":" + x.Entrant.Athlete.Surname)),
        vm.Draw.DrawBlocks[0].Seed, vm.Draw.DrawBlocks[1].Seed, vm.Draw.DrawRevision.Plan.Changes?.Count ?? 0,
        string.Join(",", vm.Draw.DrawEntries.Where(OddRacer).Select(x => x.Entrant.Athlete.Surname)));

    // The second block (class M10) holds the odd-numbered synthetic racers.
    private static bool OddRacer(StartListEntry entry)
        => int.Parse(entry.Entrant.Athlete.Surname.ToUpperInvariant()["RACER".Length..], System.Globalization.CultureInfo.InvariantCulture) % 2 == 1;

    // A recorded move and a bib change, so a redraw has something to lose.
    private static async Task RecordMoveAndBibChangeAsync(DesktopViewModels vm)
    {
        vm.Draw.SelectedDrawRow = vm.Draw.DrawStartListRows[0];
        vm.Draw.DrawMoveToPosition = "3";
        vm.Draw.DrawMoveReason = "Penalty";
        vm.Draw.DrawMoveJuryReference = "Jury decision 3";
        vm.Draw.DrawMoveOperator = "Jury secretary";
        await vm.Draw.MoveDrawEntryCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        vm.Draw.DrawFirstBib = 101;
        await vm.Draw.AssignBibsCommand.ExecuteAsync(null);
        Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
        Assert.Equal(2, vm.Draw.DrawRevision!.Plan.Changes!.Count);
    }

    private static (string Folder, string Path) NewFolder(string name)
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-redraw-" + name + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        return (folder, Path.Combine(folder, name + ".ost"));
    }

    private static async Task CreateClubRaceAsync(string path)
    {
        await using var setup = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var series = await setup.CreateAsync(path, new("Synthetic", "Test", "Club", s_date, s_date, "FIN", "2026/27"));
        series = await setup.SaveCompetitionAsync(null, new("Training race", "TR", s_date, Discipline.GiantSlalom, RaceType.Club, 2, 0), series.Revision);
        var competition = series.Competitions[0];
        var revision = (await setup.SaveCategoryRuleAsync(null, new("N10", 2016, 2016, Gender.Female, 0), series.Revision)).Revision;
        revision = (await setup.SaveCategoryRuleAsync(null, new("M10", 2016, 2016, Gender.Male, 1), revision)).Revision;
        for (var i = 0; i < 12; i++)
        {
            var athlete = new CompetitorValues("RACER" + i, "Young", 2016, null, null, "Club", i % 2 == 0 ? Gender.Female : Gender.Male);
            revision = (await setup.SaveDeskRowAsync(null, athlete, competition.Id, true, null, revision)).Revision;
        }
    }

    private sealed class Dialogs(string path) : IFileDialogs
    {
        public bool Answer { get; set; } = true;
        public int RedrawAsked { get; private set; }
        public int BlockAsked { get; private set; }
        public Task<string?> ChooseNewAsync(string suggestedName) => Task.FromResult<string?>(path);
        public Task<string?> ChooseOpenAsync() => Task.FromResult<string?>(path);
        public Task<string?> ChooseBackupAsync(string suggestedName) => Task.FromResult<string?>(path + ".backup");
        public Task<bool> ConfirmRemoveAsync(string competitionName) => Task.FromResult(false);
        public Task<bool> ConfirmDiscardChangesAsync(int changeCount) => Task.FromResult(false);
        public Task<string?> ChooseStartListExportAsync(string suggestedName, bool print) => Task.FromResult<string?>(null);
        public Task<string?> ChooseResultXmlExportAsync(string suggestedName) => Task.FromResult<string?>(null);
        public Task<string?> ChoosePdfExportAsync(string title, string suggestedName) => Task.FromResult<string?>(null);
        public Task<bool> ConfirmRedrawAsync() { RedrawAsked++; return Task.FromResult(Answer); }
        public Task<bool> ConfirmRedrawBlockAsync() { BlockAsked++; return Task.FromResult(Answer); }
    }
}
