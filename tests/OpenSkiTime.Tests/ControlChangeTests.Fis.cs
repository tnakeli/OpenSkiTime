using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed partial class ControlChangeTests
{
    private readonly TestFis _fis = new();
    private readonly TestRegistrations _registrations = new();

    private sealed class TestRegistrations : IRegistrationLookup
    {
        public int Reads;

        public Task<IReadOnlyList<FissiCompetition>> ReadAsync(IReadOnlyList<CompetitionDetails> competitions,
            IReadOnlySet<Guid> locked, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Reads);
            var race = Assert.Single(competitions);
            Assert.Empty(locked);
            return Task.FromResult<IReadOnlyList<FissiCompetition>>([new(race.Id, race.Values.FisCode, FissiRaceStatus.Ready,
                new(new("0034", race.Values.Date, "SL", "M"), [new("990101", "Test SAMPLE", 2005, "FIN", "Club", "M")]))]);
        }
    }

    private async Task CheckFissiRegistrationAsync()
    {
        await Change("competitors.save", new { request_id = Guid.NewGuid(), basis = await Basis("series.show"),
            surname = "Earlier", first_name = "Synthetic", code = "990102", competition = "SL", entered = true });
        var lookup = await Lookup("fissi.preview", new { request_id = Guid.NewGuid(), basis = await Basis("series.show") });
        var race = lookup.Page.Result!.Value.GetProperty("context").GetProperty("races")[0];
        Assert.Equal(1, race.GetProperty("added").GetInt32());
        Assert.Equal(1, race.GetProperty("removed").GetInt32());
        var request = new { request_id = Guid.NewGuid(), basis = lookup.Page.Basis, operation = lookup.Operation, reviewed = false };
        Assert.Equal(ControlErrors.Blocked, (await Send("fissi.apply", request, request.request_id)).Error?.Code);
        Assert.Null(_requests.First);
        Assert.Single((await _workspace.ReadCompetitorDeskAsync()).Competitors);
        await Change("fissi.apply", request with { request_id = Guid.NewGuid(), reviewed = true });
        var desk = await _workspace.ReadCompetitorDeskAsync();
        Assert.Equal(2, desk.Competitors.Count);
        var added = desk.Competitors.Single(x => x.Values.FederationCode == "990101");
        Assert.Equal(added.Id, Assert.Single(desk.Participations, x => x.Participates).CompetitorId);
        Assert.Equal(1, _registrations.Reads);
        var stale = request with { request_id = Guid.NewGuid(), reviewed = true };
        Assert.Equal(ControlErrors.Conflict, (await Send("fissi.apply", stale, stale.request_id)).Error?.Code);
        Assert.Null(_requests.First);
    }

    private sealed class TestFis : IFisEventService
    {
        private static readonly DateOnly s_date = new(2026, 12, 1);
        public int Validations;
        public bool Reject;

        public Task<FisCalendar> CalendarAsync(int season, CancellationToken ct)
        {
            CompetitionValues race = new("North", "SL", s_date, Discipline.Slalom, RaceType.Fis, 2, 0,
                "0034", Calendar: new(season, "Slope", "FIN", "FIS", "W", new("SAMPLE", "Test", "FIN", "123"), RaceId: 7));
            return Task.FromResult(new FisCalendar([new(5, season, "North", "Slope", "FIN", "", s_date, s_date, [race])], 2));
        }

        public Task ValidateAsync(FisCalendarEvent selected, CancellationToken ct)
        {
            Interlocked.Increment(ref Validations);
            if (Reject) { throw new HttpRequestException("private credential"); }
            return Task.CompletedTask;
        }

        public Task<FisCompetitionData> RaceAsync(int season, string codex, DateOnly today, CancellationToken ct) =>
            Task.FromResult(new FisCompetitionData(new(7, 34, season, s_date, "SL", "FIS", "FIN", false, "Slope", "W"),
                "North race", new("SAMPLE", "Test", "FIN", ""), "Synthetic", "Updated"));

        public Task<IReadOnlyList<FisCourseHomologation>> CoursesAsync(FisCourseFilter filter, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FisCourseHomologation>>([new(5, "S-123", "Slope 2", "Slope", "FIN",
                "AL", "SL", "W", 500, 300, 200, 900, null, null)]);
    }

    private async Task CheckFisEventPreparationAsync()
    {
        await Change("series.close", new { request_id = Guid.NewGuid(), series = _workspace.Session.Series!.Id, basis = await Basis("app.status") });
        var calendar = await Lookup("fis.calendar", new { request_id = Guid.NewGuid(), basis = await Basis("app.status"),
            season = 2027, search = "0034" });
        Assert.Equal(2, calendar.Page.Result!.Value.GetProperty("context").GetProperty("skippedRaces").GetInt32());
        var path = Path.Combine(_root.FullName, "fis.ost");
        var uncheckedEvent = new { request_id = Guid.NewGuid(), basis = calendar.Page.Basis, operation = calendar.Operation, path };
        Assert.Equal(ControlErrors.Invalid, (await Send("fis.create", uncheckedEvent, uncheckedEvent.request_id)).Error?.Code);
        Assert.False(File.Exists(path));
        var preview = await Lookup("fis.check", new { request_id = Guid.NewGuid(), basis = calendar.Page.Basis,
            operation = calendar.Operation, item = 1, mode = "Create", organizer = "Club" });
        await Change("fis.create", new { request_id = Guid.NewGuid(), basis = preview.Page.Basis, operation = preview.Operation, path });
        Assert.Equal("Club", _workspace.Session.Series!.Values.Organizer);
        var race = new { competition = "SL" };
        var basis = await Basis("competitions.show", race);
        var data = await Lookup("fis.race", new { request_id = Guid.NewGuid(), basis, race.competition, codex = "0034", season = 2027 });
        await Change("fis.save", new { request_id = Guid.NewGuid(), basis, race.competition, operation = data.Operation, item = 1 });
        var saved = Assert.Single((await _workspace.ReadRaceIndexAsync()).Competitions);
        Assert.Equal("North race", saved.Values.Name);
        Assert.Equal("123", saved.Values.Calendar!.TechnicalDelegate!.Number);
        basis = await Basis("competitions.show", race);
        var courses = await Lookup("fis.courses", new { request_id = Guid.NewGuid(), basis, race.competition });
        await Change("fis.course", new { request_id = Guid.NewGuid(), basis, race.competition, operation = courses.Operation, item = 1 });
        Assert.NotEqual(_workspace.Session.Series!.Revision, (await _workspace.ReadRaceIndexAsync()).Revision);
        calendar = await Lookup("fis.calendar", new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), season = 2027 });
        preview = await Lookup("fis.check", new { request_id = Guid.NewGuid(), basis = calendar.Page.Basis,
            operation = calendar.Operation, item = 1, mode = "Merge" });
        await Change("fis.apply", new { request_id = Guid.NewGuid(), basis = preview.Page.Basis, operation = preview.Operation });
        Assert.Equal(2, _fis.Validations);
        var merged = Assert.Single((await _workspace.ReadRaceIndexAsync()).Competitions);
        Assert.Equal(saved.Id, merged.Id);
        Assert.Equal("North", merged.Values.Name);
        Assert.Equal("S-123", merged.Values.HomologationNumber);
        Assert.Equal(900, merged.Values.CourseLengthMeters);

        await Change("competitions.save", new { request_id = Guid.NewGuid(), basis = await Basis("competitions.show", race),
            race.competition, field = "M" });
        var stale = new { request_id = Guid.NewGuid(), basis = await Basis("competitions.show", race), race.competition,
            operation = courses.Operation, item = 1 };
        Assert.Equal(ControlErrors.Conflict, (await Send("fis.course", stale, stale.request_id)).Error?.Code);
        var staleMerge = new { request_id = Guid.NewGuid(), basis = await Basis("lookups.show", new { operation = preview.Operation }),
            operation = preview.Operation };
        Assert.Equal(ControlErrors.Conflict, (await Send("fis.apply", staleMerge, staleMerge.request_id)).Error?.Code);
        Assert.Null(_requests.First);
    }

    [Fact]
    public async Task PublishingProtectsTheSameRaceAcrossWindowsAndWhileACalendarApprovalIsPending()
    {
        _allow = true;
        var series = _workspace.Session.Series!;
        var values = new CompetitionValues("North", "SL", series.Values.StartDate, Discipline.Slalom, RaceType.Fis, 2, 0,
            "0034", Calendar: new(2027, "Slope", "FIN", "FIS", "M", RaceId: 7));
        var race = Assert.Single((await _workspace.SaveCompetitionAsync(null, values, series.Revision)).Competitions);
        var selector = new { competition = race.Id };
        var basis = await Basis("competitions.show", selector);
        var edit = new { request_id = Guid.NewGuid(), basis, selector.competition, codex = "0099" };
        _workspace.Session.Published = race.Id;
        Assert.Equal(ControlErrors.Blocked, (await Send("competitions.save", edit, edit.request_id)).Error?.Code);
        _workspace.Session.Published = null;
        var calendar = await Lookup("fis.calendar", new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), season = 2027 });
        var preview = await Lookup("fis.check", new { request_id = Guid.NewGuid(), basis = calendar.Page.Basis,
            operation = calendar.Operation, item = 1, mode = "Merge" });
        var merge = new { request_id = Guid.NewGuid(), basis = preview.Page.Basis, operation = preview.Operation };
        Assert.Equal(ControlErrors.ApprovalRequired, (await Send("fis.apply", merge, merge.request_id)).Error?.Code);
        await using var other = new SeriesWorkspace(new SqliteSeriesFileStore());
        await other.OpenAsync(FileName);
        using (LiveDestinationGuard.Publish(other, race.Id))
        {
            var decision = await _requests.DecideAsync(_requests.First!.Key, true);
            Assert.Equal(ControlErrors.Conflict, decision!.Error?.Code);
            Assert.Equal(ControlErrors.Blocked, (await Send("competitions.save", edit, edit.request_id)).Error?.Code);
            var check = await Lookup("fis.race", new { request_id = Guid.NewGuid(), basis, selector.competition, codex = "0034", season = 2027 });
            var save = new { request_id = Guid.NewGuid(), basis, selector.competition, operation = check.Operation, item = 1 };
            Assert.Equal(ControlErrors.Blocked, (await Send("fis.save", save, save.request_id)).Error?.Code);
            Assert.Null(_requests.First);
            Assert.Equal(race.Values, Assert.Single((await other.ReadRaceIndexAsync()).Competitions).Values);
            await Change("competitions.save", new { request_id = Guid.NewGuid(), basis, selector.competition, name = "Renamed" });
        }
        await Change("competitions.save", edit with { basis = await Basis("competitions.show", selector) });
        Assert.Equal("0099", Assert.Single((await other.ReadRaceIndexAsync()).Competitions).Values.FisCode);
    }

    [Fact]
    public async Task FailedCalendarValidationCannotBeAppliedOrDiscloseTheServiceResponse()
    {
        _allow = true;
        var before = _workspace.Session.Series!;
        var calendar = await Lookup("fis.calendar", new { request_id = Guid.NewGuid(), basis = await Basis("app.status"), season = 2027 });
        _fis.Reject = true;
        var check = new { request_id = Guid.NewGuid(), basis = calendar.Page.Basis, operation = calendar.Operation, item = 1, mode = "Merge" };
        Assert.Null((await Send("fis.check", check, check.request_id)).Error);
        var failed = await Send("requests.wait", new { check.request_id, seconds = 5 }, check.request_id);
        Assert.Equal(ControlErrors.Failed, failed.Error?.Code);
        Assert.DoesNotContain("private credential", failed.Error!.Message);
        Assert.Equal(before.Revision, (await _workspace.ReadRaceIndexAsync()).Revision);
        Assert.Null(_requests.First);
    }
}
