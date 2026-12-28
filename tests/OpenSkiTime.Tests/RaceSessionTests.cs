using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class RaceSessionTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("openskitime-session-");
    private string FileFor(string name) => Path.Combine(_folder.FullName, name);
    public void Dispose() => _folder.Delete(true);

    private static SeriesWorkspace NewWorkspace(string account = "Desk account")
        => new(new SqliteSeriesFileStore(), new AlgeDecoderFactory(), RaceEnvironment.System with { AccountName = account });

    [Fact]
    public async Task ASlowReaderKeepsAllScopesAndNeverSeesAnUncommittedSave()
    {
        await using var workspace = NewWorkspace();
        var list = await TimingStorageTests.SeedAsync(workspace, FileFor("race.ost"), 1);
        var session = workspace.Session;
        var before = session.Changes.Since(0);
        Assert.Equal(SessionScope.All, before.Scopes);
        var series = session.Series!;
        await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.ReplaceCategoryRulesAsync([], series.Revision - 1));
        Assert.Equal(SessionScope.None, session.Changes.Since(before.Sequence).Scopes);
        await workspace.ReplaceCategoryRulesAsync([], series.Revision);
        var saved = session.Changes.Since(before.Sequence);
        Assert.True(saved.Scopes.HasFlag(SessionScope.Desk | SessionScope.Audit));
        session.View(new(list.Plan.CompetitionId, 1));
        await workspace.Timing!.SelectRunAsync(list.Id);
        var selected = session.Changes.Since(saved.Sequence);
        await workspace.Timing.HoldAllAsync();
        Assert.Equal(SessionScope.Timing, session.Changes.Since(selected.Sequence).Scopes);
        var slow = session.Changes.Since(before.Sequence);
        Assert.True(slow.Sequence > selected.Sequence);
        Assert.True(slow.Scopes.HasFlag(SessionScope.Selection | SessionScope.Timing | SessionScope.Desk | SessionScope.Audit));
        Assert.Equal(SessionScope.None, session.Changes.Since(slow.Sequence).Scopes);
    }

    [Fact]
    public async Task FileObserverSeesAnotherWindowsTimingCommitWithoutAdvancingTheEditingRevision()
    {
        var path = FileFor("race.ost");
        await using var workspace = NewWorkspace();
        await using var other = NewWorkspace();
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        var seen = workspace.Session.Series!;
        await other.OpenAsync(path);
        var before = await workspace.ChangesSinceAsync(0);
        Assert.Equal(SessionScope.None, (await workspace.ChangesSinceAsync(before.Sequence)).Scopes);
        await other.Timing!.SelectRunAsync(list.Id);
        await other.Timing.CorrectAsync(new(OpenSkiTime.Timing.DecisionKind.Time,
            CompetitorId: list.Plan.Entries[0].Entrant.CompetitorId, Hundredths: 6000), "Test", "Synthetic verified time");
        Assert.Equal(seen.Revision, (await workspace.ReadAsync()).Revision);
        var after = await workspace.ChangesSinceAsync(before.Sequence);
        Assert.True(after.Scopes.HasFlag(SessionScope.Timing));
        await other.SaveSeriesAsync(seen.Values with { Location = "Other slope" }, seen.Revision);
        Assert.True((await workspace.ChangesSinceAsync(after.Sequence)).Scopes.HasFlag(SessionScope.Series));
        Assert.Same(seen, workspace.Session.Series);
        await other.CloseAsync();
        await workspace.CloseAsync();
        File.Move(path, FileFor("closed.ost"));
    }

    [Fact]
    public async Task EveryOpeningAndClosingIsANewGenerationWithNothingFromBefore()
    {
        await using var workspace = NewWorkspace();
        var session = workspace.Session;
        Assert.Equal((0L, null, null, null), (session.Generation, session.Series, session.Viewed, session.Armed));

        var list = await TimingStorageTests.SeedAsync(workspace, FileFor("race.ost"), 1);
        Assert.Equal(1, session.Generation);
        session.View(new(list.Plan.CompetitionId, 1));
        await workspace.OpenAsync(FileFor("race.ost"));
        Assert.Equal(2, session.Generation);
        Assert.Null(session.Viewed);
        Assert.Equal(list.Plan.CompetitionId, Assert.Single(session.Series!.Competitions).Id);

        // A file that cannot be opened changes nothing.
        await File.WriteAllTextAsync(FileFor("broken.ost"), "not an event file");
        await Assert.ThrowsAsync<SeriesFileException>(() => workspace.OpenAsync(FileFor("broken.ost")));
        Assert.Equal(2, session.Generation);
        Assert.NotNull(session.Series);

        await workspace.CloseAsync();
        Assert.Equal((3L, null), (session.Generation, session.Series));
        await workspace.CloseAsync();
        Assert.Equal(3, session.Generation);
    }

    [Fact]
    public async Task TheKnownRevisionFollowsOwnSavesButNotThoseOfAnotherWindow()
    {
        await using var workspace = NewWorkspace();
        await using var other = NewWorkspace();
        var list = await TimingStorageTests.SeedAsync(workspace, FileFor("race.ost"), 1);
        var session = workspace.Session;
        Assert.Equal((await workspace.ReadAsync()).Revision, session.Series!.Revision);
        await other.OpenAsync(FileFor("race.ost"));

        // Every own save moves it forward, whether the save returns the series or not.
        var seen = session.Series;
        await workspace.SaveSeriesAsync(seen.Values with { Location = "Upper slope" }, seen.Revision);
        Assert.Equal((seen.Revision + 1, "Upper slope"), (session.Series.Revision, session.Series.Values.Location));
        await workspace.ReplaceCategoryRulesAsync([], session.Series.Revision);
        Assert.Equal(seen.Revision + 2, session.Series.Revision);

        // The other window has not seen them: its save is a conflict and what it knows stays.
        await Assert.ThrowsAsync<SeriesConflictException>(() => other.ReplaceCategoryRulesAsync([], other.Session.Series!.Revision));
        Assert.Equal(seen.Revision, other.Session.Series!.Revision);
        var reloaded = await other.ReloadAsync();
        Assert.Same(reloaded, other.Session.Series);
        await other.SaveSeriesAsync(reloaded.Values with { Location = "Lower slope" }, reloaded.Revision);

        // This window saves on the revision it was told, not on the one it knows: the series it knows is then still an old one.
        var current = await workspace.ReadAsync();
        await workspace.SaveCompetitionAsync(list.Plan.CompetitionId, current.Competitions[0].Values with { Name = "New name" }, current.Revision);
        Assert.Equal((seen.Revision + 2, "Upper slope"), (session.Series.Revision, session.Series.Values.Location));
        await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.SaveSeriesAsync(session.Series.Values, session.Series.Revision));
        await workspace.ReloadAsync();
        Assert.Equal(("Lower slope", "New name"), (session.Series.Values.Location, session.Series.Competitions[0].Values.Name));
    }

    [Fact]
    public async Task OnlyNewerDataOfTheSameSeriesIsTakenOver()
    {
        await using var workspace = NewWorkspace();
        await TimingStorageTests.SeedAsync(workspace, FileFor("race.ost"), 1);
        var session = workspace.Session;
        var known = session.Series!;

        session.Adopt(known with { Revision = known.Revision - 1, Competitions = [] });
        session.Adopt(known with { Id = Guid.NewGuid(), Revision = known.Revision + 5 });
        session.AdoptRevision(known.Revision - 1);
        Assert.Same(known, session.Series);

        session.AdoptRevision(known.Revision + 2);
        Assert.Equal(known with { Revision = known.Revision + 2 }, session.Series);
        var renamed = known.Competitions[0] with { Values = known.Competitions[0].Values with { Name = "Renamed" } };
        session.AdoptCompetition(renamed);
        Assert.Equal((known.Revision + 2, renamed), (session.Series!.Revision, Assert.Single(session.Series.Competitions)));
        await workspace.CloseAsync();
        session.Adopt(known);
        session.AdoptRevision(known.Revision + 9);
        session.AdoptCompetition(renamed);
        Assert.Null(session.Series);
    }

    [Fact]
    public async Task TheRunThatReceivesTimesIsKnownWhateverTheOperatorLooksAt()
    {
        await using var workspace = NewWorkspace();
        var list = await TimingStorageTests.SeedAsync(workspace, FileFor("race.ost"), 1);
        await workspace.Timing!.SelectRunAsync(list.Id);
        Assert.Null(workspace.Session.Armed);
        await workspace.Timing.StartAsync(new SimulatorTimingSource(), new("Test", "Synthetic", TimingRulesTests.Date, Simulation: true), "Operator");
        workspace.Session.View(new(list.Plan.CompetitionId, 2));
        Assert.Equal(new RunSelection(list.Plan.CompetitionId, 1), workspace.Session.Armed);
        await workspace.Timing.StopAsync();
        Assert.Null(workspace.Session.Armed);
    }

    [Fact]
    public async Task PublicationBelongsToOneOpeningEvenWhenCompetitionIdsMatch()
    {
        await using var workspace = NewWorkspace();
        var session = workspace.Session;
        var list = await TimingStorageTests.SeedAsync(workspace, FileFor("first.ost"), 1);
        session.Published = Guid.NewGuid();
        Assert.Null(session.Published);
        session.Published = list.Plan.CompetitionId;
        Assert.Equal(list.Plan.CompetitionId, session.Published);
        await workspace.OpenAsync(FileFor("first.ost"));
        Assert.Null(session.Published);

        session.Published = list.Plan.CompetitionId;
        await TimingStorageTests.SeedAsync(workspace, FileFor("second.ost"), 1);
        Assert.Null(session.Published);
        await workspace.CloseAsync();
        Assert.Null(session.Published);
    }

    [Fact]
    public async Task TheOperatorIsTheTypedNameOrTheWindowsUser()
    {
        await using var workspace = NewWorkspace("Timing PC");
        var session = workspace.Session;
        Assert.Equal(("Timing PC", "Timing PC"), (session.OperatorText, session.Operator));
        session.OperatorText = "  Race desk ";
        Assert.Equal(("  Race desk ", "Race desk"), (session.OperatorText, session.Operator));
        session.OperatorText = " ";
        Assert.Equal((" ", "Timing PC"), (session.OperatorText, session.Operator));
        session.OperatorText = null!;
        Assert.Equal(("", "Timing PC"), (session.OperatorText, session.Operator));
    }
}
