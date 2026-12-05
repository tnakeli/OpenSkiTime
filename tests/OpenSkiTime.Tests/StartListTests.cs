using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class StartListTests
{
    private static readonly CompetitionValues s_race = new("Synthetic Slalom", "SL1", new(2026, 9, 27), Discipline.Slalom, RaceType.Fis, 2, 0, "1234");
    private static readonly PointsListSource s_points = new("TEST", new(2026, 9, 1), new(2026, 10, 1));
    private static readonly DateTimeOffset s_at = new(2026, 9, 26, 18, 0, 0, TimeSpan.Zero);

    private static DrawEntrant[] Entrants(int count) => Enumerable.Range(1, count).Select(i => new DrawEntrant(
        new Guid(i, 0, 0, new byte[8]), new($"TEST{i}", "Athlete", 2000, $"{100000 + i}", "FIN", "Synthetic", Gender.Female), i)).ToArray();
    private static StartListPlan Draw(DrawEntrant[] entrants, DrawOptions? options = null)
        => FisStartOrder.FirstRun(Guid.Parse("10000000-0000-0000-0000-000000000001"), s_race, Gender.Female, entrants, s_points, options ?? new(), "fixed-test-seed");
    private static StartListRevision Stored(StartListPlan plan) => new(Guid.NewGuid(), 1, s_at, null, "Test operator", "Fixture", plan);

    [Fact]
    public void LateEntryReplaysAfterOriginalDrawWithoutReassigningBibs()
    {
        var entrants = Entrants(4);
        var plan = Draw(entrants[..3], new(FirstBib: 5, SkippedBibs: [6, 9]));
        var originalChange = new StartListChange(StartListChangeKind.Move, "Original adjustment", plan.Entries[0].Entrant.CompetitorId, 3);
        Assert.DoesNotContain("LateEntry", JsonSerializer.Serialize(originalChange), StringComparison.Ordinal);
        plan = FisStartOrder.Apply(plan, originalChange);
        Assert.Equal(11, FisStartOrder.DefaultLateBib(plan, [10]));
        var late = new LateStartEntry(entrants[3], 11, "Timer", s_at, s_points, false, "Minutes 4");
        var insertion = new StartListChange(StartListChangeKind.AddLateEntry, "Jury placement", ToPosition: 2, LateEntry: late);
        Assert.Throws<DomainValidationException>(() => FisStartOrder.Apply(plan, insertion with { LateEntry = late with { JuryReference = null } }));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.Apply(plan, insertion with { LateEntry = late with { Bib = 9 } }));
        var saved = FisStartOrder.Apply(plan, insertion);
        Assert.Equal([7, 11, 8, 5], saved.Entries.Select(x => x.Bib));
        var replayed = FisStartOrder.WithChanges(Draw(FisStartOrder.BaseEntrants(saved).ToArray(), plan.Options), saved.Changes);
        Assert.Equal(JsonSerializer.Serialize(saved), JsonSerializer.Serialize(replayed));
    }

    [Fact]
    public void DrawReplaysRegardlessOfInputOrderAndExpandsTiedFirstGroup()
    {
        var entrants = Entrants(22);
        entrants[15] = entrants[15] with { Points = 15 };
        entrants[20] = entrants[20] with { Points = null };
        entrants[21] = entrants[21] with { Points = null };
        var plan = Draw(entrants);
        Assert.Equal(plan.Entries, Draw(entrants.Reverse().ToArray()).Entries);
        Assert.Equal(16, plan.Entries.Count(x => x.Group == "First group"));
        Assert.All(plan.Entries.Take(16), x => Assert.True(x.Entrant.Points <= 15));
        Assert.Equal(new decimal?[] { 17, 18, 19, 20 }, plan.Entries.Skip(16).Take(4).Select(x => x.Entrant.Points));
        Assert.All(plan.Entries.TakeLast(2), x => Assert.Null(x.Entrant.Points));
        Assert.Equal(Enumerable.Range(1, 22), plan.Entries.Select(x => x.Bib));
        Assert.Equal(22, plan.Entries.Select(x => x.Entrant.CompetitorId).Distinct().Count());
    }

    [Fact]
    public void SecondRunIncludesBoundaryTiesAndKeepsBibsAndResultOrderAfterReversal()
    {
        var first = Stored(Draw(Entrants(36)));
        var results = first.Plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished,
            i is 30 ? 6029 : i is 33 ? 6032 : 6000 + i)).ToArray();
        results[35] = results[35] with { Status = FinishStatus.DNF, Hundredths = null };
        var second = FisStartOrder.SecondRun(first, results);
        Assert.Equal(31, second.Entries.Count(x => x.Group == "Reversed group"));
        Assert.Equal([30, 31, 29], second.Entries.Take(3).Select(x => x.Bib));
        Assert.Equal([32, 34, 33, 35], second.Entries.Skip(31).Select(x => x.Bib));
        Assert.DoesNotContain(second.Entries, x => x.Bib == 36);
        Assert.All(second.Entries, x => Assert.Equal(first.Plan.Entries.Single(y => y.Entrant.CompetitorId == x.Entrant.CompetitorId).Bib, x.Bib));
        Assert.Equal(Enumerable.Range(1, 35), second.Entries.Select(x => x.Position));
        Assert.Equal(first.Id, second.SourceListId);
    }

    [Fact]
    public void FifteenReversalAndSmallFieldsExcludeAllNonFinishers()
    {
        var first = Stored(Draw(Entrants(19), new(15, 15, 101)));
        var results = first.Plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId,
            i >= 15 ? new[] { FinishStatus.DNS, FinishStatus.DNF, FinishStatus.DSQ, FinishStatus.NPS }[i - 15] : FinishStatus.Finished,
            i >= 15 ? null : 4000 + i)).ToArray();
        var second = FisStartOrder.SecondRun(first, results);
        Assert.Equal(Enumerable.Range(101, 15).Reverse(), second.Entries.Select(x => x.Bib));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.SecondRun(first, results.Skip(1).ToArray()));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.SecondRun(first, results, 16));
        Assert.Equal(second.Entries, FisStartOrder.SecondRun(first with { ApprovedAt = s_at }, results).Entries);
    }

    [Fact]
    public void DrawRejectsUnsupportedFormatsAndIncompleteAthletes()
    {
        Assert.Throws<DomainValidationException>(() => FisStartOrder.FirstRun(Guid.NewGuid(), s_race with { RunCount = 3 }, Gender.Female, Entrants(2), s_points, new(), "seed"));
        // A points list that is not valid on the race date is allowed; the plan records exactly which list was used.
        var stale = s_points with { ValidTo = new(2026, 9, 20) };
        var drawn = FisStartOrder.FirstRun(Guid.NewGuid(), s_race, Gender.Female, Entrants(2), stale, new(), "seed");
        Assert.Equal(stale, drawn.PointsList);
        Assert.False(drawn.PointsList.IsEffectiveOn(s_race.Date));
        Assert.True(s_points.IsEffectiveOn(s_race.Date));
        var entrants = Entrants(2);
        entrants[0] = entrants[0] with { Athlete = entrants[0].Athlete with { Surname = "" } };
        Assert.Throws<DomainValidationException>(() => Draw(entrants));
    }

    [Fact]
    public void ExternalResultInputIsStrictAndExportsEscapeUserText()
    {
        var entries = Entrants(3);
        entries[0] = entries[0] with { Athlete = entries[0].Athlete with { Surname = "<script> & \"TEST\"" } };
        var first = Stored(Draw(entries));
        Assert.Throws<DomainValidationException>(() => RunResultInput.ParseTime("79228162514264337593543950335"));
        Assert.Throws<DomainValidationException>(() => Draw(entries, new(FirstBib: int.MaxValue)));
        var parsed = RunResultInput.ParseTsv("Bib\tTime\tStatus\n1\t1:02.34\tFinished\n2\t\tDNF\n3\tDNS", first);
        Assert.Equal(6234, parsed[0].Hundredths);
        Assert.Throws<DomainValidationException>(() => RunResultInput.ParseTsv("1\t62.345\n2\tDNS\n3\tDNF", first));
        Assert.Throws<DomainValidationException>(() => RunResultInput.ParseTsv("1\t62.34\n1\t63.45\n3\tDNF", first));
        Assert.Throws<DomainValidationException>(() => RunResultInput.ParseTsv("1\t62.34\n2\t63.45\tDSQ\n3\tDNF", first));
        var html = StartListExchange.ToPrintHtml(first);
        Assert.Contains("&lt;script&gt; &amp;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
        Assert.Contains("\"\"TEST\"\"", StartListExchange.ToTsv(first), StringComparison.Ordinal);
        Assert.Equal(StartListExchange.ToTsv(first), StartListExchange.ToTsv(first with { ApprovedAt = s_at }));
        Assert.DoesNotContain("Run 1 time", StartListExchange.ToTsv(first), StringComparison.Ordinal);
        var second = Stored(FisStartOrder.SecondRun(first, parsed));
        Assert.Contains("Run 1 time", StartListExchange.ToTsv(second), StringComparison.Ordinal);
        Assert.Contains("\"1:02.34\"", StartListExchange.ToTsv(second), StringComparison.Ordinal);
        Assert.Contains("<th>Run 1 time</th>", StartListExchange.ToPrintHtml(second), StringComparison.Ordinal);
        Assert.Contains("<td>1:02.34</td>", StartListExchange.ToPrintHtml(second), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACompetitionWithAnnouncementHistoryIsNotRemovedAndKeepsItsAnnouncements()
    {
        // Announcements can be posted before the draw, so a competition can hold them without any start list.
        using var folder = new TestFolder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var created = await workspace.CreateAsync(folder.PathFor("announcements.ost"),
            new("Synthetic series", "Test location", "Test club", s_race.Date, s_race.Date, "FIN", "2026/27"),
            [s_race with { Name = "Announced race", ShortLabel = "ANN" }, s_race with { Name = "Quiet race", ShortLabel = "QUIET" }]);
        var announced = created.Competitions.Single(x => x.Values.ShortLabel == "ANN").Id;
        var quiet = created.Competitions.Single(x => x.Values.ShortLabel == "QUIET").Id;
        await workspace.ChangeAnnouncementsAsync(announced, new AnnouncementChange(AnnouncementAction.Post, "Race desk", s_at, Text: "Course hold"));
        var series = await workspace.ReadAsync();

        var refused = await Assert.ThrowsAsync<DomainValidationException>(() => workspace.RemoveCompetitionAsync(announced, series.Revision));
        Assert.Equal("This competition has announcement history and cannot be removed.", refused.Message);
        Assert.Equal(series.Revision, (await workspace.ReadAsync()).Revision);
        Assert.Equal("Course hold", Assert.Single(await workspace.ReadAnnouncementsAsync(announced)).Text);

        // A cleared announcement is still history.
        await workspace.ChangeAnnouncementsAsync(announced, new AnnouncementChange(AnnouncementAction.ClearAll, "Race desk", s_at.AddMinutes(1)));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.RemoveCompetitionAsync(announced, series.Revision));

        var removed = await workspace.RemoveCompetitionAsync(quiet, series.Revision);
        Assert.Equal(announced, Assert.Single(removed.Competitions).Id);
    }

    [Fact]
    public async Task SaveAndTransferPreserveDrawInputsWithoutAnApprovalStep()
    {
        using var folder = new TestFolder();
        var path = folder.PathFor("draw.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var plan = await SeedAsync(workspace, path);
        var series = await workspace.ReadAsync();
        var desk = await workspace.SaveStartListAsync(new(plan, series.Revision, "Operator", "Initial draw", s_at));
        var first = Assert.Single(desk.Revisions);
        Assert.Null(first.ApprovedAt);
        Assert.NotEmpty(StartListExchange.ToTsv(first));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.RemoveCompetitionAsync(plan.CompetitionId, desk.SeriesRevision));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveCompetitionAsync(plan.CompetitionId,
            plan.Competition with { RunCount = 1 }, desk.SeriesRevision));
        var results = first.Plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000 + i)).ToArray();
        var secondPlan = FisStartOrder.SecondRun(first, results);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(secondPlan, desk.SeriesRevision, "Operator", "Not started", s_at)));
        var renamed = plan.Competition with { Name = "Corrected race", ShortLabel = "SL NEW", FisCode = "5678", CourseName = "Corrected slope" };
        var updated = await workspace.SaveCompetitionAsync(plan.CompetitionId, renamed, desk.SeriesRevision);
        var started = await workspace.MarkRunStartedAsync(first.Id, updated.Revision, "Starter", s_at);
        Assert.Equal(s_at, Assert.Single(started.Revisions).StartedAt);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.MarkRunStartedAsync(first.Id, started.SeriesRevision, "Starter", s_at));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(plan, started.SeriesRevision, "Operator", "Unsafe redraw", s_at)));
        var secondDesk = await workspace.SaveStartListAsync(new(secondPlan, started.SeriesRevision, "Operator", "External Run 1 results", s_at));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(plan, secondDesk.SeriesRevision, "Operator", "Redraw", s_at)));
        var backup = folder.PathFor("transfer.ost");
        await workspace.BackupAsync(backup);
        await workspace.OpenAsync(backup);
        var reopened = await workspace.ReadStartListsAsync(plan.CompetitionId);
        Assert.Equal(2, reopened.Revisions.Count);
        Assert.All(reopened.Revisions, x => Assert.Null(x.ApprovedAt));
        Assert.Equal(renamed, Assert.Single((await workspace.ReadAsync()).Competitions).Values);
        Assert.Equal(plan.Competition, reopened.Revisions.Single(x => x.Plan.RunNumber == 1).Plan.Competition);
        Assert.Equal("Starter", reopened.Revisions.Single(x => x.Plan.RunNumber == 1).StartedBy);
        Assert.Equal(secondPlan.Entries, reopened.Revisions.Single(x => x.Plan.RunNumber == 2).Plan.Entries);
        Assert.Equal(plan.Entries, FisStartOrder.FirstRun(plan.CompetitionId, plan.Competition, plan.Gender!.Value,
            plan.Entries.Select(x => x.Entrant).ToArray(), plan.PointsList, plan.Options, plan.Seed).Entries);
    }

    [Fact]
    public async Task InvalidOrStalePlansCannotWriteOrStartAndHistoryRemains()
    {
        using var folder = new TestFolder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var plan = await SeedAsync(workspace, folder.PathFor("stale.ost"));
        var series = await workspace.ReadAsync();
        var altered = plan with { Entries = plan.Entries.Select(x => x with { Bib = 1 }).ToArray() };
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(altered, series.Revision, "Operator", "Invalid", s_at)));
        Assert.Empty((await workspace.ReadStartListsAsync(plan.CompetitionId)).Revisions);
        var saved = await workspace.SaveStartListAsync(new(plan, series.Revision, "Operator", "Initial", s_at));
        await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.SaveStartListAsync(new(plan, series.Revision, "Operator", "Stale", s_at)));
        var second = await workspace.SaveStartListAsync(new(plan, saved.SeriesRevision, "Operator", "Review again", s_at));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.MarkRunStartedAsync(saved.Revisions[0].Id, second.SeriesRevision, "Starter", s_at));
        var entry = plan.Entries[0].Entrant;
        var changed = await workspace.SaveDeskRowAsync(entry.CompetitorId, entry.Athlete with { Club = "Changed" }, null, false, null, second.SeriesRevision);
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.MarkRunStartedAsync(second.Revisions[^1].Id, changed.Revision, "Starter", s_at));
        Assert.All((await workspace.ReadStartListsAsync(plan.CompetitionId)).Revisions, x => Assert.Null(x.StartedAt));
    }

    [Fact]
    public async Task ClubCanBecomeFisAfterRunStartedWithoutRewritingTheDraw()
    {
        using var folder = new TestFolder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var plan = await SeedAsync(workspace, folder.PathFor("type-change.ost"));
        var series = await workspace.ReadAsync();
        var club = plan.Competition with { RaceType = RaceType.Club, FisCode = null };
        series = await workspace.SaveCompetitionAsync(plan.CompetitionId, club, series.Revision);
        plan = plan with { Competition = club };
        var desk = await workspace.SaveStartListAsync(new(plan, series.Revision, "Operator", "Club draw", s_at));
        var first = Assert.Single(desk.Revisions);
        desk = await workspace.MarkRunStartedAsync(first.Id, desk.SeriesRevision, "Starter", s_at);
        // A FIS competition may wait for its codex; the operator enters it when FIS publishes it.
        series = await workspace.SaveCompetitionAsync(plan.CompetitionId, club with { RaceType = RaceType.Fis }, desk.SeriesRevision);
        Assert.Null(Assert.Single(series.Competitions).Values.FisCode);
        var fis = club with { RaceType = RaceType.Fis, FisCode = "5678" };
        series = await workspace.SaveCompetitionAsync(plan.CompetitionId, fis, series.Revision);
        Assert.Equal(fis, Assert.Single(series.Competitions).Values);
        var preserved = Assert.Single((await workspace.ReadStartListsAsync(plan.CompetitionId)).Revisions);
        Assert.Equal(JsonSerializer.Serialize(plan), JsonSerializer.Serialize(preserved.Plan));
        Assert.Equal(first.Id, preserved.Id); Assert.Equal(s_at, preserved.StartedAt);
        foreach (var forbidden in new[] { fis with { Date = fis.Date.AddDays(1) },
            fis with { Discipline = Discipline.GiantSlalom }, fis with { RunCount = 1 } })
        { await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveCompetitionAsync(plan.CompetitionId, forbidden, series.Revision)); }
        var results = first.Plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000 + i)).ToArray();
        var second = FisStartOrder.SecondRun(preserved, results);
        var saved = await workspace.SaveStartListAsync(new(second, series.Revision, "Operator", "Run 2", s_at));
        Assert.Equal(2, saved.Revisions.Count);
        var transfer = folder.PathFor("transferred.ost"); await workspace.BackupAsync(transfer); await workspace.OpenAsync(transfer);
        Assert.Equal(RaceType.Fis, Assert.Single((await workspace.ReadAsync()).Competitions).Values.RaceType);
        Assert.Equal(RaceType.Club, (await workspace.ReadStartListsAsync(plan.CompetitionId)).Revisions[0].Plan.Competition.RaceType);
    }

    [Fact]
    public async Task FisDrawCannotSilentlyOmitTheOtherGenderFromACompetition()
    {
        using var folder = new TestFolder();
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var women = await SeedAsync(workspace, folder.PathFor("fields.ost"));
        var series = await workspace.ReadAsync();
        var saved = await workspace.SaveStartListAsync(new(women, series.Revision, "Operator", "Women", s_at));
        var athlete = new CompetitorValues("TEST MAN", "Athlete", 2000, "200001", "FIN", "Synthetic", Gender.Male);
        var added = await workspace.SaveDeskRowAsync(null, athlete, women.CompetitionId, true, null, saved.SeriesRevision);
        var entrants = new[] { new DrawEntrant(added.Value.Id, athlete, 10) };
        var conflicting = FisStartOrder.FirstRun(women.CompetitionId, s_race, Gender.Male, entrants, s_points, new(), "men-seed");
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(conflicting, added.Revision, "Operator", "Men", s_at)));
        var separate = FisStartOrder.FirstRun(women.CompetitionId, s_race, Gender.Male, entrants, s_points, new(FirstBib: 5), "men-seed");
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(separate, added.Revision, "Operator", "Men", s_at)));
        Assert.Single((await workspace.ReadStartListsAsync(women.CompetitionId)).Revisions);
    }

    [Fact]
    public async Task ReopenPreservesApprovedListsWithoutInventingAStart()
    {
        using var folder = new TestFolder();
        var path = folder.PathFor("m4.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var plan = await SeedAsync(workspace, path);
        var series = await workspace.ReadAsync();
        var draft = await workspace.SaveStartListAsync(new(plan, series.Revision, "Operator", "Before reopen", s_at));
        var id = Assert.Single(draft.Revisions).Id;
        await workspace.CloseAsync();
        var options = new DbContextOptionsBuilder<SeriesDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options;
        await using (var db = new SeriesDbContext(options))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE StartLists SET ApprovedAt = {s_at} WHERE Id = {id}");
        }
        await workspace.OpenAsync(path);
        var reopened = Assert.Single((await workspace.ReadStartListsAsync(plan.CompetitionId)).Revisions);
        Assert.Equal(id, reopened.Id);
        Assert.Equal(s_at, reopened.ApprovedAt);
        Assert.Null(reopened.StartedAt);
        Assert.Equal(plan.Entries, reopened.Plan.Entries);
    }

    private static async Task<StartListPlan> SeedAsync(SeriesWorkspace workspace, string path)
    {
        var series = await workspace.CreateAsync(path, new("Synthetic", "Test", "Test", s_race.Date, s_race.Date, "FIN", "2026/27"));
        series = await workspace.SaveCompetitionAsync(null, s_race, series.Revision);
        var competitionId = series.Competitions[0].Id;
        var entrants = new List<DrawEntrant>();
        var revision = series.Revision;
        foreach (var entrant in Entrants(4))
        {
            var saved = await workspace.SaveDeskRowAsync(null, entrant.Athlete, competitionId, true, null, revision);
            revision = saved.Revision;
            entrants.Add(entrant with { CompetitorId = saved.Value.Id });
        }
        return FisStartOrder.FirstRun(competitionId, s_race, Gender.Female, entrants, s_points, new(), "storage-seed");
    }

    private sealed class TestFolder : IDisposable
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-m4-tests", Guid.NewGuid().ToString("N"));
        public TestFolder() => Directory.CreateDirectory(_root);
        public string PathFor(string name) => Path.Combine(_root, name);
        public void Dispose()
        {
            var full = Path.GetFullPath(_root);
            var parent = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "openskitime-m4-tests"));
            if (!full.StartsWith(parent + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            { throw new InvalidOperationException("Unexpected test folder."); }
            Directory.Delete(full, recursive: true);
        }
    }

    [Fact]
    public void BibsSkipListedNumbersAndCanBeReassignedInTheCurrentOrder()
    {
        Assert.Equal([3, 5, 6, 9], FisStartOrder.Bibs(3, [4, 7, 8], 4));
        Assert.Equal([13, 27, 40, 41, 42], FisStartOrder.ParseBibList(" 27, 13 40-42 13"));
        Assert.Empty(FisStartOrder.ParseBibList(""));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ParseBibList("12, x"));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.ParseBibList("42-40"));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.Bibs(99998, [99999], 2));

        var plan = Draw(Entrants(6), new(FirstBib: 10, SkippedBibs: [12, 13]));
        Assert.Equal([10, 11, 14, 15, 16, 17], plan.Entries.Select(x => x.Bib));
        Assert.Null(plan.Changes);

        // A penalty move keeps the competitor's bib; later competitors move up.
        var penalised = plan.Entries[1];
        var moved = FisStartOrder.Apply(plan, new(StartListChangeKind.Move, " Start penalty ", penalised.Entrant.CompetitorId, ToPosition: 6));
        Assert.Equal(penalised.Entrant.CompetitorId, moved.Entries[^1].Entrant.CompetitorId);
        Assert.Equal(11, moved.Entries[^1].Bib);
        Assert.Equal([10, 14, 15, 16, 17, 11], moved.Entries.Select(x => x.Bib));
        Assert.Equal(Enumerable.Range(1, 6), moved.Entries.Select(x => x.Position));
        Assert.Equal("Start penalty", Assert.Single(moved.Changes!).Reason);

        // Bibs can be assigned again in the current order, any number of times.
        var renumbered = FisStartOrder.Apply(moved, new(StartListChangeKind.AssignBibs, "Bib set changed", FirstBib: 1, SkippedBibs: [3]));
        Assert.Equal([1, 2, 4, 5, 6, 7], renumbered.Entries.Select(x => x.Bib));
        Assert.Equal(moved.Entries.Select(x => x.Entrant.CompetitorId), renumbered.Entries.Select(x => x.Entrant.CompetitorId));
        var again = FisStartOrder.Apply(renumbered, new(StartListChangeKind.AssignBibs, "Again", FirstBib: 21));
        Assert.Equal([21, 22, 23, 24, 25, 26], again.Entries.Select(x => x.Bib));
        Assert.Equal(3, again.Changes!.Count);
        Assert.Equal(JsonSerializer.Serialize(again), JsonSerializer.Serialize(FisStartOrder.WithChanges(plan, again.Changes)));

        // Every change needs a reason and valid values; Run 2 keeps the Run 1 bibs.
        Assert.Throws<DomainValidationException>(() => FisStartOrder.Apply(plan, new(StartListChangeKind.Move, " ", penalised.Entrant.CompetitorId, ToPosition: 2)));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.Apply(plan, new(StartListChangeKind.Move, "Penalty", penalised.Entrant.CompetitorId, ToPosition: 7)));
        Assert.Throws<DomainValidationException>(() => FisStartOrder.Apply(plan, new(StartListChangeKind.Move, "Penalty", Guid.NewGuid(), ToPosition: 1)));
        var results = again.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000 + i)).ToArray();
        var second = FisStartOrder.SecondRun(Stored(again), results);
        Assert.Null(second.Changes);
        Assert.Throws<DomainValidationException>(() => FisStartOrder.Apply(second, new(StartListChangeKind.AssignBibs, "Not here", FirstBib: 1)));
        var secondMoved = FisStartOrder.Apply(second, new(StartListChangeKind.Move, "Late at start", second.Entries[0].Entrant.CompetitorId, ToPosition: 3));
        Assert.Equal(second.Entries[0].Bib, secondMoved.Entries[2].Bib);
    }

    [Fact]
    public async Task SavedChangesAreVerifiedAgainstTheDrawAndAnUnrecordedEditIsRejected()
    {
        using var folder = new TestFolder();
        var path = folder.PathFor("changes.ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var plan = await SeedAsync(workspace, path);
        var series = await workspace.ReadAsync();
        var desk = await workspace.SaveStartListAsync(new(plan, series.Revision, "Operator", "Initial draw", s_at));
        var drawn = Assert.Single(desk.Revisions).Plan;
        var moved = FisStartOrder.Apply(drawn, new(StartListChangeKind.Move, "Start penalty", drawn.Entries[0].Entrant.CompetitorId, ToPosition: drawn.Entries.Count, Jury: new JuryDecision("Jury decision 12", "Jury secretary", s_at)));
        desk = await workspace.SaveStartListAsync(new(moved, desk.SeriesRevision, "Operator", "Penalty", s_at));
        var renumbered = FisStartOrder.Apply(desk.Revisions.OrderByDescending(x => x.Revision).First().Plan,
            new(StartListChangeKind.AssignBibs, "Bibs after penalty", FirstBib: 5, SkippedBibs: [6]));
        desk = await workspace.SaveStartListAsync(new(renumbered, desk.SeriesRevision, "Operator", "Bibs", s_at));
        var latest = desk.Revisions.OrderByDescending(x => x.Revision).First();
        Assert.Equal(3, latest.Revision);
        Assert.Equal(renumbered.Entries, latest.Plan.Entries);
        Assert.Equal(2, latest.Plan.Changes!.Count);

        // Editing the order or bibs without a recorded change does not match the draw and is refused.
        var tampered = latest.Plan with { Entries = latest.Plan.Entries.Select(x => x.Position == 1 ? x with { Bib = 999 } : x).ToArray() };
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(tampered, desk.SeriesRevision, "Operator", "Tampered", s_at)));
        var unrecorded = latest.Plan with { Changes = null };
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(unrecorded, desk.SeriesRevision, "Operator", "Unrecorded", s_at)));

        // Once the run has started, the list is locked.
        var started = await workspace.MarkRunStartedAsync(latest.Id, desk.SeriesRevision, "Starter", s_at);
        var late = FisStartOrder.Apply(latest.Plan, new(StartListChangeKind.Move, "Too late", latest.Plan.Entries[0].Entrant.CompetitorId, ToPosition: 2, Jury: new JuryDecision("Jury decision 13", "Jury secretary", s_at)));
        await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveStartListAsync(new(late, started.SeriesRevision, "Operator", "Too late", s_at)));
    }
}
