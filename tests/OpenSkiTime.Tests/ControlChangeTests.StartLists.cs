using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests
{
    private async Task<(CompetitionDetails Race, CompetitorDeskDetails Desk)> CreateDrawAsync(RaceType type)
    {
        var date = new DateOnly(2026, 12, 1);
        var series = await _workspace.CreateAsync(Path.Combine(_root.FullName, "draw-" + type + ".ost"),
            new("Draw", "Test", "Club", date, date, "FIN", "2026/27"));
        series = await _workspace.SaveCompetitionAsync(null, new("Race", "Race1", date, Discipline.Slalom, type, 2, 0, "0034"), series.Revision);
        var race = Assert.Single(series.Competitions);
        var revision = series.Revision;
        if (type == RaceType.Club)
        {
            await _workspace.ReplaceCategoryRulesAsync([new("A", 2000, 2004, null, 0), new("B", 2005, 2009, null, 1)], revision);
            revision++;
        }
        var rows = Enumerable.Range(1, 8).Select(i => new DeskBatchRow(null,
            new($"SAMPLE{i}", "Test", 2000 + i, $"99000{i}", "FIN", null, Gender.Female), [new(race.Id, true, false, null)],
            new("1327", null, null, 10 + i, null, null), true)).ToArray();
        await _workspace.ApplyDeskBatchAsync(new(series.Id, revision, rows, [], [new("1327", "Test list", date, date)]));
        await _workspace.ReloadAsync();
        return (race, await _workspace.ReadCompetitorDeskAsync());
    }

    [Fact]
    public async Task ClubPreviewChecksBothFieldsBeforeConsumingSeedsOrRequestingApproval()
    {
        _allow = true;
        var (race, desk) = await CreateDrawAsync(RaceType.Club);
        await _workspace.SaveDeskRowAsync(null, new("OTHER", "Test", 2005, "990010", "FIN", null, Gender.Male),
            race.Id, true, null, desk.Revision);
        var men = new { competition = race.Id, run = 1, field = "Male" };
        await Change("startlists.prepare", new { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", men),
            men.competition, men.run, men.field });
        var women = men with { field = "Female" };
        var before = _drawSeeds;
        Assert.Equal(ControlErrors.Blocked, (await Send("startlists.preview", new { men.competition, men.run })).Error?.Code);
        Assert.Equal(ControlErrors.Blocked, (await Send("startlists.preview", women)).Error?.Code);
        Assert.Equal(before, _drawSeeds);
        var correct = new { women.competition, women.run, women.field, first_bib = 10 };
        await Change("startlists.prepare", new { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", correct),
            correct.competition, correct.run, correct.field, correct.first_bib });
        before = _drawSeeds;
        var collide = correct with { first_bib = 1 };
        Assert.Equal(ControlErrors.Blocked, (await Send("startlists.preview", collide)).Error?.Code);
        var redraw = new { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", correct),
            collide.competition, collide.run, collide.field, collide.first_bib };
        Assert.NotNull((await Send("startlists.redraw", redraw, redraw.request_id)).Error);
        Assert.Null(_requests.First);
        Assert.Equal(before, _drawSeeds);
    }

    private async Task CheckStartListsAsync()
    {
        var (race, desk) = await CreateDrawAsync(RaceType.Fis);
        var first = new { competition = race.Id, run = 1 };
        var original = await Send("startlists.preview", first);
        Assert.Null(original.Error);
        var text = original.Result!.Value.GetRawText();
        Assert.DoesNotContain("seed", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("position", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, _drawSeeds);
        await Change("startlists.prepare", new { request_id = Guid.NewGuid(), basis = original.Basis, first.competition, first.run });
        async Task<StartListRevision> Current(int run) => (await _workspace.ReadStartListsAsync(race.Id))
            .Revisions.Where(x => x.Plan.RunNumber == run).MaxBy(x => x.Revision)!;
        var drawn = await Current(1);
        var expected = FisStartOrder.FirstRun(race.Id, race.Values, Gender.Female, desk.Competitors.Select(x =>
            new DrawEntrant(x.Id, x.Values, desk.FisPointsOf(x.Id)!.Sl)).ToArray(), desk.PointsLists!.Single().ToSource(), new(), "synthetic-1");
        Assert.Equal(expected.Entries, drawn.Plan.Entries);
        Assert.Equal(1, _drawSeeds);
        var again = new { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", first), first.competition, first.run };
        Assert.Equal(ControlErrors.Blocked, (await Send("startlists.prepare", again, again.request_id)).Error?.Code);
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("startlists.redraw", again, again.request_id)).Error?.Code);
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("startlists.redraw", again, again.request_id)).Error?.Code);
        Assert.Equal(1, _drawSeeds);
        Assert.Equal(drawn.Id, (await Current(1)).Id);
        await _requests.DecideAsync(_requests.First!.Key, false);
        Assert.Equal(1, _drawSeeds);
        await Change("startlists.redraw", again with { request_id = Guid.NewGuid() });
        Assert.Equal(2, _drawSeeds);
        var redrawn = await Current(1);
        Assert.Equal(2, redrawn.Revision);
        await Change("startlists.bibs", new { request_id = Guid.NewGuid(), basis = await Basis("startlists.show", first),
            first.competition, first.run, list = redrawn.Id, first_bib = 11, skip = "12,14-15" });
        var assigned = await Current(1);
        Assert.Equal([11, 13, 16, 17, 18, 19, 20, 21], assigned.Plan.Entries.Select(x => x.Bib));
        var move = new { request_id = Guid.NewGuid(), basis = await Basis("startlists.show", first), first.competition,
            first.run, list = assigned.Id, bib = 11, position = 3, reason = "Test decision", jury = "J-2" };
        await Change("startlists.move", move);
        var moved = await Current(1);
        Assert.Equal(11, moved.Plan.Entries[2].Bib);
        var jury = moved.Plan.Changes![^1].Jury!;
        Assert.Equal(_workspace.Session.Operator, jury.Operator);
        Assert.Equal("J-2", jury.Reference);
        var stale = move with { request_id = Guid.NewGuid() };
        Assert.Equal(ControlErrors.Conflict, (await Send("startlists.move", stale, stale.request_id)).Error?.Code);
        await _workspace.MarkRunStartedAsync(moved.Id, (await _workspace.ReadAsync()).Revision, "Test", DateTimeOffset.UtcNow);
        Assert.Equal(ControlErrors.Blocked, (await Send("startlists.preview", first)).Error?.Code);
        var path = Path.Combine(_root.FullName, "times.tsv");
        var second = new { first.competition, run = 2, results_path = path };
        var times = string.Join("\n", moved.Plan.Entries.Select(x => $"{x.Bib}\t50.{x.Bib}"));
        await File.WriteAllTextAsync(path, times);
        var later = new { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", second),
            first.competition, second.run, second.results_path };
        await File.AppendAllTextAsync(path, "\n");
        Assert.Equal(ControlErrors.Conflict, (await Send("startlists.prepare", later, later.request_id)).Error?.Code);
        await Change("startlists.prepare", later with { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", second) });
        var next = await Current(2);
        Assert.Equal(moved.Id, next.Plan.SourceListId);
        var beforeLoss = move with { request_id = Guid.NewGuid(), basis = await Basis("startlists.show", new { first.competition, run = 2 }),
            list = next.Id, run = 2, position = 1 };
        await Change("startlists.move", beforeLoss);
        await File.WriteAllTextAsync(path, times.Replace("11\t50.11", "11\tDNF", StringComparison.Ordinal));
        var lose = await Send("startlists.preview", second);
        Assert.Contains("Bib 11", lose.Result!.Value.GetProperty("context").GetProperty("lostMoves")[0].GetString());
        var confirm = later with { request_id = Guid.NewGuid(), basis = lose.Basis! };
        Assert.Equal(ControlErrors.Blocked, (await Send("startlists.prepare", confirm, confirm.request_id)).Error?.Code);
        await Change("startlists.redraw", confirm);
        Assert.DoesNotContain((await Current(2)).Plan.Entries, x => x.Bib == 11);

        var (club, _) = await CreateDrawAsync(RaceType.Club);
        const string blocks = """[{"classes":["B"],"first":"ByPoints","group":3},{"classes":["A"],"firstBib":21}]""";
        var options = new { competition = club.Id, run = 1, blocks };
        await Change("startlists.prepare", new { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", options),
            options.competition, options.run, options.blocks });
        var clubDraw = Assert.Single((await _workspace.ReadStartListsAsync(club.Id)).Revisions);
        Assert.Equal(21, clubDraw.Plan.Entries[4].Bib);
        Assert.Equal("B", clubDraw.Plan.Entries[0].Entrant.Class);
        var select = new { options.competition, options.run, block = 1 };
        await Change("startlists.block", new { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", select),
            select.competition, select.run, select.block });
        var another = (await _workspace.ReadStartListsAsync(club.Id)).Revisions[^1];
        Assert.NotEqual(clubDraw.Plan.Setup!.Blocks[0].Seed, another.Plan.Setup!.Blocks[0].Seed);
        Assert.Equal(clubDraw.Plan.Setup.Blocks[1].Seed, another.Plan.Setup.Blocks[1].Seed);
        Assert.Equal(clubDraw.Plan.Entries.Skip(4), another.Plan.Entries.Skip(4));
        Assert.Equal(5, _drawSeeds);
    }

    [Fact]
    public async Task ClubDrawRefusesInjectedSeedsAndDoesNotSaveOverTheOperatorsDraft()
    {
        _allow = true;
        var (club, _) = await CreateDrawAsync(RaceType.Club);
        var first = new { competition = club.Id, run = 1 };
        var invalid = await Send("startlists.preview", new { first.competition, first.run,
            blocks = """[{"classes":["A","B"],"seed":"picked"}]""" });
        Assert.Equal(ControlErrors.Invalid, invalid.Error?.Code);
        var draw = new { request_id = Guid.NewGuid(), basis = await Basis("startlists.preview", first), first.competition, first.run };
        _workspace.Session.Edits.Replace([new(EditorKind.StartList, Competition: club.Id)]);
        Assert.Equal(ControlErrors.Blocked, (await Send("startlists.prepare", draw, draw.request_id)).Error?.Code);
        Assert.Empty((await _workspace.ReadStartListsAsync(club.Id)).Revisions);
        Assert.Equal(0, _drawSeeds);
    }
}
