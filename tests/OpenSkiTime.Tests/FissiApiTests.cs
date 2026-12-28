using System.Net;
using System.Text;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Domain;
using Xunit;
using static OpenSkiTime.Tests.FissiTestApi;

namespace OpenSkiTime.Tests;

public sealed class FissiApiTests
{
    private const string Key = "fissi_synthetic";
    private static readonly DateOnly s_date = new(2026, 11, 28);
    private static readonly IReadOnlySet<Guid> s_none = new HashSet<Guid>();

    private static CompetitionDetails Competition(string label, string? codex, string gender = "M",
        Discipline discipline = Discipline.Slalom, DateOnly? date = null, RaceType raceType = RaceType.Fis)
        => new(Guid.NewGuid(), new CompetitionValues("Synthetic " + label, label, date ?? s_date, discipline, raceType, 2, 0, codex,
            Calendar: new(2027, "Test place", "FIN", "FIS", gender)));

    private static FissiRegistrations Read(string json) => FissiApiJson.ReadRace(Encoding.UTF8.GetBytes(json));

    // ---- Responses

    [Fact]
    public void ResponseGivesTheRaceAndItsAthletes()
    {
        var result = Read(Race("0507", "2026-11-28", "SL", "Men", new Athlete("Testi ESIMERKKI", "100001"), new Athlete("Åke O'SYNTHETIC", "6530001", 2010, "SWE")));
        Assert.Equal(new FissiRace("0507", s_date, "SL", "M", "Test place"), result.Race);
        Assert.Equal([new("100001", "Testi ESIMERKKI", 2008, "FIN", null), new("6530001", "Åke O'SYNTHETIC", 2010, "SWE", null)], result.Athletes);
    }

    [Theory]
    [InlineData("M", "M")]
    [InlineData("women", "W")]
    [InlineData("L", "W")]
    [InlineData("Mixed", "A")]
    [InlineData("", "")]
    public void GenderIsReadInItsCommonForms(string value, string expected)
        => Assert.Equal(expected, Read(Race("0507", "2026-11-28", "Slalom", value)).Race.Gender);

    [Fact]
    public void NumbersAndMissingValuesAreAccepted()
    {
        var result = Read("""
            {"race":{"codex":507,"name":"Synthetic","date":"2026-11-28","location":"Test","discipline":"GS","category":"FIS","gender":null},"points_list":null,"count":2,
             "athletes":[{"fis_code":100001,"name":"Testi  ESIMERKKI","birth_year":2008,"nation":"fin","points":12.34},
                         {"fis_code":null,"name":"Nobody NOCODE","birth_year":null,"nation":"","points":null}]}
            """);
        Assert.Equal(new FissiRace("0507", s_date, "GS", "", "Test"), result.Race);
        Assert.Equal([new("100001", "Testi ESIMERKKI", 2008, "FIN", null), new(null, "Nobody NOCODE", null, null, null)], result.Athletes);
    }

    // A response that is not completely understood must never look like a shorter registration list.
    [Fact]
    public void IncompleteResponsesAreRefused()
    {
        var valid = Race("0507", "2026-11-28", "SL", "Men", new Athlete("Testi ESIMERKKI", "100001"), new Athlete("Toinen ESIMERKKI", "100002"));
        Assert.Equal(2, Read(valid).Athletes.Count);
        var broken = new Dictionary<string, string>
        {
            ["no json"] = "<html>Maintenance</html>",
            ["truncated"] = valid[..^3],
            ["array"] = "[]",
            ["no race"] = valid.Replace("\"race\"", "\"event\"", StringComparison.Ordinal),
            ["no count"] = valid.Replace("\"count\"", "\"total\"", StringComparison.Ordinal),
            ["count differs"] = valid.Replace("\"count\":2", "\"count\":3", StringComparison.Ordinal),
            ["no athletes"] = valid.Replace("\"athletes\"", "\"starters\"", StringComparison.Ordinal),
            ["renamed code"] = valid.Replace("\"fis_code\"", "\"fiscode\"", StringComparison.Ordinal),
            ["renamed name"] = valid.Replace("\"name\"", "\"full_name\"", StringComparison.Ordinal),
            ["renamed year"] = valid.Replace("\"birth_year\"", "\"year\"", StringComparison.Ordinal),
            ["renamed nation"] = valid.Replace("\"nation\"", "\"nat\"", StringComparison.Ordinal),
            ["no name"] = valid.Replace("Toinen ESIMERKKI", "", StringComparison.Ordinal),
            ["bad code"] = valid.Replace("100002", "1000 02!", StringComparison.Ordinal),
            ["bad nation"] = valid.Replace("FIN", "Finland", StringComparison.Ordinal),
            ["bad year"] = valid.Replace("2008", "08", StringComparison.Ordinal),
            ["bad date"] = valid.Replace("2026-11-28", "28.11.2026", StringComparison.Ordinal),
            ["bad codex"] = valid.Replace("0507", "SL-1", StringComparison.Ordinal),
            ["error"] = """{"error":{"code":"x","message":"y"}}""",
        };
        foreach (var (name, json) in broken)
        {
            Assert.NotEqual(valid, json);
            Assert.True(Record.Exception(() => Read(json)) is DomainValidationException, name);
        }
    }

    // ---- Finding the races

    [Fact]
    public async Task EveryCompetitionIsReadByCodexAndDateWithTheKeyInAHeaderOnly()
    {
        using var site = new Site(Key);
        site.Races["0507", s_date] = Race("0507", "2026-11-28", "SL", "Men", new Athlete("Testi ESIMERKKI", "100001"));
        site.Races["5489", new(2026, 11, 29)] = Race("5489", "2026-11-29", "SL", "Women", new Athlete("Tiina ESIMERKKI", "100002"));
        site.Races["2075", s_date] = Race("2075", "2026-11-28", "SL", "Men");
        site.Races["0600", s_date] = Race("0600", "2026-11-28", "GS", "Men", new Athlete("Testi ESIMERKKI", "100001"));
        site.Races["0900", new(2025, 11, 28)] = Race("0900", "2025-11-28", "SL", "Men", new Athlete("Testi ESIMERKKI", "100001"));
        using var http = new HttpClient(site);
        var locked = Competition("LOCKED", "0507");
        var competitions = new[]
        {
            Competition("SL M", "507"), Competition("MOVED", "5489", "W"), Competition("EMPTY", "2075"), Competition("NO CODEX", null), Competition("UNKNOWN", "9999"),
            Competition("GENDER", "5489"), Competition("DISCIPLINE", "0600"), Competition("OTHER SEASON", "0900"), locked,
        };
        var found = await new FissiApiClient(http, Key).GetAsync(competitions, new HashSet<Guid> { locked.Id });
        Assert.Equal([FissiRaceStatus.Ready, FissiRaceStatus.DateDiffers, FissiRaceStatus.NoneRegistered, FissiRaceStatus.NoCodex, FissiRaceStatus.NotFound,
            FissiRaceStatus.RaceDiffers, FissiRaceStatus.RaceDiffers, FissiRaceStatus.NotFound, FissiRaceStatus.StartListSaved], found.Select(x => x.Status));
        Assert.Equal(competitions.Select(x => x.Id), found.Select(x => x.CompetitionId));
        Assert.Equal("/public/api/race_athletes.php?codex=0507&date=2026-11-28", site.Requests[0]);
        Assert.Contains("/public/api/race_athletes.php?codex=5489", site.Requests);
        Assert.DoesNotContain(site.Requests, x => x.Contains(Key, StringComparison.Ordinal));
    }

    [Fact]
    public async Task OneRaceIsNotUsedForTwoCompetitions()
    {
        using var site = new Site(Key);
        site.Races["0507", s_date] = Race("0507", "2026-11-28", "SL", "Men", new Athlete("Testi ESIMERKKI", "100001"));
        using var http = new HttpClient(site);
        var found = await new FissiApiClient(http, Key).GetAsync([Competition("SL1", "0507"), Competition("SL2", "0507")], s_none);
        Assert.All(found, x => { Assert.Equal(FissiRaceStatus.SeveralMatches, x.Status); Assert.Null(x.Registrations); });
    }

    [Fact]
    public async Task FailuresStopTheWholeUpdateAndNeverShowTheKey()
    {
        using var site = new Site(Key);
        using var http = new HttpClient(site);
        async Task<string> FailAsync(string key, HttpResponseMessage? response = null)
        {
            site.Intercept = () => Task.FromResult(response);
            var error = await Assert.ThrowsAsync<DomainValidationException>(() => new FissiApiClient(http, key).GetAsync([Competition("SL", "0507")], s_none));
            Assert.DoesNotContain("fissi_", error.Message, StringComparison.Ordinal);
            return error.Message;
        }
        static HttpResponseMessage Error(HttpStatusCode status, string body = """{"error":{"code":"synthetic","message":"fissi_echo"}}""")
            => new(status) { Content = new StringContent(body) };
        Assert.Contains("Save the regs.fissi.fi API key", await FailAsync(""), StringComparison.Ordinal);
        Assert.Contains("cannot be sent", await FailAsync("fissi_a\r\nX-Other: 1"), StringComparison.Ordinal);
        Assert.Empty(site.Requests);
        Assert.Contains("rejected the API key", await FailAsync("fissi_wrong"), StringComparison.Ordinal);
        var limited = Error(HttpStatusCode.TooManyRequests); limited.Headers.RetryAfter = new(TimeSpan.FromSeconds(30));
        Assert.Contains("Try again in 30 s", await FailAsync(Key, limited), StringComparison.Ordinal);
        Assert.Contains("Try again later", await FailAsync(Key, Error(HttpStatusCode.TooManyRequests)), StringComparison.Ordinal);
        Assert.Contains("HTTP 400", await FailAsync(Key, Error(HttpStatusCode.BadRequest)), StringComparison.Ordinal);
        Assert.Contains("HTTP 302", await FailAsync(Key, Error(HttpStatusCode.Redirect)), StringComparison.Ordinal);
        // A missing endpoint is a failure, not an unknown race.
        Assert.Contains("HTTP 404", await FailAsync(Key, Error(HttpStatusCode.NotFound, "<html>404</html>")), StringComparison.Ordinal);
        Assert.Contains("HTTP 404", await FailAsync(Key, Error(HttpStatusCode.NotFound)), StringComparison.Ordinal);
        Assert.Contains("another codex", await FailAsync(Key, Error(HttpStatusCode.OK, Race("0508", "2026-11-28", "SL", "Men"))), StringComparison.Ordinal);
        Assert.Contains("large", await FailAsync(Key, new(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[5_000_001]) }), StringComparison.Ordinal);
        Assert.Contains("cannot be read completely", await FailAsync(Key, Error(HttpStatusCode.OK, "{}")), StringComparison.Ordinal);
    }

    // ---- Clubs and regs-youth.fissi.fi

    [Fact]
    public void TheClubIsReadWhenTheResponseHasOne()
    {
        var result = Read(Race("0507", "2026-11-28", "SL", "Men", new Athlete("Testi ESIMERKKI", "100001", Club: "  Synthetic   SK "),
            new Athlete("Toinen ESIMERKKI", "100002", Club: "")));
        Assert.Equal(["Synthetic SK", null], result.Athletes.Select(x => x.Club));
    }

    [Fact]
    public void YouthRacesHaveCodexesOfLettersAndDigits()
    {
        Assert.Equal("0507", FissiService.Fis.Codex(" 507 "));
        Assert.Null(FissiService.Fis.Codex("PS12"));
        Assert.Equal("PS12", FissiService.Youth.Codex(" PS12 "));
        Assert.Equal("507", FissiService.Youth.Codex("507"));
        Assert.Null(FissiService.Youth.Codex("PS-12"));
        Assert.Null(FissiService.Youth.Codex("ABCDEFGHIJK"));
        var youth = FissiApiJson.ReadRace(Encoding.UTF8.GetBytes(Race("PS12", "2026-11-28", "GS", "Mixed", new Athlete("Pikku ESIMERKKI", null, 2016, Club: "Synthetic SK"))), FissiService.Youth);
        Assert.Equal(new FissiRace("PS12", s_date, "GS", "A", "Test place"), youth.Race);
        Assert.Equal(new FissiAthlete(null, "Pikku ESIMERKKI", 2016, "FIN", "Synthetic SK"), Assert.Single(youth.Athletes));
        // A mixed youth race tells each athlete's gender (and series, not used).
        var genders = FissiApiJson.ReadRace(Encoding.UTF8.GetBytes(Race("PS12", "2026-11-28", "GS", "Mixed",
            new Athlete("Pikku ESIMERKKI", null, 2016, Gender: "W"), new Athlete("Pieni ESIMERKKI", null, 2016, Gender: "M"),
            new Athlete("Muu ESIMERKKI", null, 2016, Gender: "X"))), FissiService.Youth);
        Assert.Equal(["W", "M", ""], genders.Athletes.Select(x => x.Gender));
        // A FIS codex reader refuses it.
        var error = Assert.Throws<DomainValidationException>(() => Read(Race("PS12", "2026-11-28", "GS", "Mixed")));
        Assert.Contains("regs.fissi.fi", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACompetitionThatIsNotAFisRaceIsReadFromRegsYouthWithItsOwnKey()
    {
        Assert.Same(FissiService.Fis, FissiService.For(Competition("FIS", "0507").Values));
        Assert.Same(FissiService.Youth, FissiService.For(Competition("CLUB", "PS12", raceType: RaceType.Club).Values));
        using var site = new Site("fissi_youth", "regs-youth.fissi.fi");
        site.Races["PS12", s_date] = Race("PS12", "2026-11-28", "GS", "Mixed", new Athlete("Pikku ESIMERKKI", null, 2016, Club: "Synthetic SK"));
        using var http = new HttpClient(site);
        var race = Competition("CLUB", "PS12", "A", Discipline.GiantSlalom, raceType: RaceType.Club);
        var found = Assert.Single(await new FissiApiClient(http, "fissi_youth", FissiService.Youth).GetAsync([race], s_none));
        Assert.Equal(FissiRaceStatus.Ready, found.Status);
        Assert.Equal("/public/api/race_athletes.php?codex=PS12&date=2026-11-28", site.Requests[0]);
        // Without a key the message names the youth service; without any codex no key is needed.
        var error = await Assert.ThrowsAsync<DomainValidationException>(() => new FissiApiClient(http, "", FissiService.Youth).GetAsync([race], s_none));
        Assert.Contains("Save the regs-youth.fissi.fi API key", error.Message, StringComparison.Ordinal);
        // One race is not used for two competitions whose codexes differ only in case.
        site.Races["ps12", s_date] = Race("ps12", "2026-11-28", "GS", "Mixed");
        var lower = Competition("CLUB2", "ps12", "A", Discipline.GiantSlalom, raceType: RaceType.Club);
        Assert.All(await new FissiApiClient(http, "fissi_youth", FissiService.Youth).GetAsync([race, lower], s_none),
            x => Assert.Equal(FissiRaceStatus.SeveralMatches, x.Status));
        var none = Competition("NO CODEX", null, raceType: RaceType.Club);
        Assert.Equal(FissiRaceStatus.NoCodex, Assert.Single(await new FissiApiClient(http, "", FissiService.Youth).GetAsync([none], s_none)).Status);
    }

    [Fact]
    public async Task AYouthCompetitionWithoutACodexIsFoundByTheCodexesOfItsDate()
    {
        Assert.Equal(["2026112800", "2026112801", "2026112802"], FissiService.DayCodexes(s_date, 2));
        using var site = new Site("fissi_youth", "regs-youth.fissi.fi");
        // The organizer numbered the races of the day from 01.
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "SL", "Men", new Athlete("Pikku ESIMERKKI", null, 2016));
        site.Races["2026112802", s_date] = Race("2026112802", "2026-11-28", "GS", "Men");
        using var http = new HttpClient(site);
        var slalom = Competition("SL", null, raceType: RaceType.Club);
        var giant = Competition("GS", null, discipline: Discipline.GiantSlalom, raceType: RaceType.Club);
        var found = await new FissiApiClient(http, "fissi_youth", FissiService.Youth).GetAsync([slalom, giant], s_none);
        Assert.Equal(["2026112801", "2026112802"], found.Select(x => x.Codex));
        Assert.Equal([FissiRaceStatus.Ready, FissiRaceStatus.NoneRegistered], found.Select(x => x.Status));
        Assert.True(found.All(x => x.FoundByDay));
        // 00 to 02, and 03 and 04 to see that the numbering ends (one missing number does not end it).
        Assert.Equal(5, site.Requests.Count);
        // Two races that both agree with the competition are not guessed between.
        site.Races["2026112800", s_date] = Race("2026112800", "2026-11-28", "SL", "Men");
        Assert.Equal(FissiRaceStatus.SeveralMatches, (await new FissiApiClient(http, "fissi_youth", FissiService.Youth).GetAsync([slalom, giant], s_none))[0].Status);
        // Without a key nothing is looked up and nothing fails.
        Assert.Equal(FissiRaceStatus.NoCodex, Assert.Single(await new FissiApiClient(http, "", FissiService.Youth).GetAsync([slalom], s_none)).Status);
        // A key that cannot be sent is reported, also when only the date is looked up.
        await Assert.ThrowsAsync<DomainValidationException>(() => new FissiApiClient(http, "bad key", FissiService.Youth).GetAsync([slalom], s_none));
    }

    [Fact]
    public async Task ADayCodexIsUsedOnlyForAnIdentifiedRaceThatNoOtherCompetitionCouldBe()
    {
        Assert.Equal("2026112899", FissiService.DayCodexes(s_date, 500)[^1]);
        Assert.All(FissiService.DayCodexes(s_date, 500), x => Assert.Equal(10, x.Length));
        using var site = new Site("fissi_youth", "regs-youth.fissi.fi");
        using var http = new HttpClient(site);
        var client = new FissiApiClient(http, "fissi_youth", FissiService.Youth);
        var slalom = Competition("SL", null, raceType: RaceType.Club);
        // A mixed race is not the race of a men's competition; one without a discipline could be, but is not identified.
        site.Races["2026112800", s_date] = Race("2026112800", "2026-11-28", "SL", "Mixed");
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "", "Men");
        Assert.Equal(FissiRaceStatus.SeveralMatches, Assert.Single(await client.GetAsync([slalom], s_none)).Status);
        // A race of unknown gender beside an identified one makes the match ambiguous.
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "SL", "Men");
        site.Races["2026112802", s_date] = Race("2026112802", "2026-11-28", "SL", "");
        Assert.Equal(FissiRaceStatus.SeveralMatches, (await client.GetAsync([slalom, Competition("GS", null, discipline: Discipline.GiantSlalom, raceType: RaceType.Club)], s_none))[0].Status);
        site.Races.Remove("2026112802", s_date);
        // The race could also be the other slalom of the day, whose start list is saved.
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "SL", "Men");
        var drawn = Competition("SL2", null, raceType: RaceType.Club);
        var found = await client.GetAsync([slalom, drawn], new HashSet<Guid> { drawn.Id });
        Assert.Equal([FissiRaceStatus.SeveralMatches, FissiRaceStatus.StartListSaved], found.Select(x => x.Status));
        // Also when only the open competition is asked for: the series tells the other one.
        Assert.Equal(FissiRaceStatus.SeveralMatches, Assert.Single(await client.GetAsync([slalom], s_none, [slalom.Values, drawn.Values])).Status);
        // A typed codex of a mixed race is not the race of a men's competition.
        var typedMixed = Competition("SLT", "2026112800", raceType: RaceType.Club);
        Assert.Equal(FissiRaceStatus.RaceDiffers, Assert.Single(await client.GetAsync([typedMixed], s_none)).Status);
        // A mixed race is the race of a mixed competition only, and a competition of another discipline has none.
        var mixed = Competition("MIX", null, "A", raceType: RaceType.Club);
        Assert.Equal(["2026112800", null], (await client.GetAsync([mixed, Competition("OTHER", null, "M", Discipline.Other, raceType: RaceType.Club)], s_none)).Select(x => x.Codex));
        Assert.Equal(FissiRaceStatus.NoCodex, Assert.Single(await client.GetAsync([Competition("UNKNOWN", null, "", raceType: RaceType.Club)], s_none)).Status);
        // A day where a competition gives its codex is not guessed, even when that codex is for another kind of race.
        site.Races["2026112802", s_date] = Race("2026112802", "2026-11-28", "SL", "Men");
        var giant = Competition("GS", "2026112802", discipline: Discipline.GiantSlalom, raceType: RaceType.Club);
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "SL", "Men");
        Assert.Equal([FissiRaceStatus.RaceDiffers, FissiRaceStatus.NoCodex], (await client.GetAsync([giant, slalom], s_none)).Select(x => x.Status));
        // The same when the typed codex is beyond the codexes of the day.
        site.Races.Remove("2026112802", s_date);
        site.Races["2026112809", s_date] = Race("2026112809", "2026-11-28", "SL", "Men");
        giant = Competition("GS", "2026112809", discipline: Discipline.GiantSlalom, raceType: RaceType.Club);
        Assert.Equal([FissiRaceStatus.RaceDiffers, FissiRaceStatus.NoCodex], (await client.GetAsync([giant, slalom], s_none)).Select(x => x.Status));
        site.Races.Remove("2026112809", s_date);
        // The codex of a competition with a saved start list is its race: it is not given to another one.
        var drawnTyped = Competition("SL0", "2026112801", raceType: RaceType.Club);
        var owned = (await client.GetAsync([drawnTyped, slalom], new HashSet<Guid> { drawnTyped.Id }))[1];
        Assert.Equal(FissiRaceStatus.NoCodex, owned.Status);
        Assert.Null(owned.Registrations);
        // A typed codex whose race is on another day does not count for this day.
        var nextDay = s_date.AddDays(1);
        site.Races["PS12", nextDay] = Race("PS12", "2026-11-29", "GS", "Men");
        var typedElsewhere = Competition("GS29", "PS12", discipline: Discipline.Slalom, date: nextDay, raceType: RaceType.Club);
        var day28 = await client.GetAsync([typedElsewhere, slalom], s_none);
        Assert.Equal([FissiRaceStatus.RaceDiffers, FissiRaceStatus.NoneRegistered], day28.Select(x => x.Status));
        Assert.Equal("2026112801", day28[1].Codex);
        // A race at another place is not taken.
        var elsewhere = Competition("SL", null, raceType: RaceType.Club);
        elsewhere = elsewhere with { Values = elsewhere.Values with { Calendar = elsewhere.Values.Calendar! with { Location = "Elsewhere" } } };
        Assert.Equal(FissiRaceStatus.NotFound, Assert.Single(await client.GetAsync([elsewhere], s_none)).Status);
        // A place is compared whole: Lapinlahti is not Lahti.
        var lahti = Competition("SL", null, raceType: RaceType.Club);
        lahti = lahti with { Values = lahti.Values with { Calendar = lahti.Values.Calendar! with { Location = "Lahti" } } };
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "SL", "Men").Replace("Test place", "Lapinlahti", StringComparison.Ordinal);
        Assert.Equal(FissiRaceStatus.NotFound, Assert.Single(await client.GetAsync([lahti], s_none)).Status);
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "SL", "Men");
        // A slalom of the day without a gender could be the same race.
        var ungendered = Competition("SL?", null, "", raceType: RaceType.Club);
        Assert.Equal(FissiRaceStatus.SeveralMatches, (await client.GetAsync([slalom, ungendered], s_none))[0].Status);
        // An unidentifiable competition is not looked for, so no key is needed for it.
        site.Requests.Clear();
        Assert.Equal(FissiRaceStatus.NoCodex, Assert.Single(await client.GetAsync([Competition("OTHER", null, "M", Discipline.Other, raceType: RaceType.Club)], s_none)).Status);
        Assert.Empty(site.Requests);
        // A codex that is not valid is reported, not replaced by a race of the day.
        site.Requests.Clear();
        Assert.Equal(FissiRaceStatus.NoCodex, Assert.Single(await client.GetAsync([Competition("SL", "PS-12", raceType: RaceType.Club)], s_none)).Status);
        Assert.Empty(site.Requests);
        // Competitions of the other service on the same day are counted too: with a FIS race of the day, 02 is tried even
        // though 01 does not exist.
        site.Races.Remove("2026112800", s_date); site.Races.Remove("2026112801", s_date);
        site.Races["2026112802", s_date] = Race("2026112802", "2026-11-28", "SL", "Men");
        Assert.Equal(FissiRaceStatus.NotFound, Assert.Single(await client.GetAsync([slalom], s_none)).Status);
        var fisRace = Competition("GS", null, discipline: Discipline.GiantSlalom).Values;
        Assert.Equal(FissiRaceStatus.NoneRegistered, Assert.Single(await client.GetAsync([slalom], s_none, [slalom.Values, fisRace])).Status);
        // The numbering is followed beyond the series' count: a second slalom of the day makes the match uncertain.
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "SL", "Men");
        Assert.Equal(FissiRaceStatus.SeveralMatches, Assert.Single(await client.GetAsync([slalom], s_none)).Status);
        // One missing number in between does not hide a race behind it.
        site.Races.Remove("2026112801", s_date);
        site.Races["2026112800", s_date] = Race("2026112800", "2026-11-28", "SL", "Men");
        Assert.Equal(FissiRaceStatus.SeveralMatches, Assert.Single(await client.GetAsync([slalom], s_none)).Status);
        site.Races.Remove("2026112800", s_date);
        site.Races["2026112801", s_date] = Race("2026112801", "2026-11-28", "SL", "Men");
        site.Races.Remove("2026112802", s_date);
        // A day where a FIS race gives its codex is not guessed either, and nothing is asked for it.
        var fisSameDay = fisRace with { FisCode = "0507" };
        site.Requests.Clear();
        Assert.Equal(FissiRaceStatus.NoCodex, Assert.Single(await client.GetAsync([slalom], s_none, [slalom.Values, fisSameDay])).Status);
        Assert.Empty(site.Requests);
        Assert.False(FissiService.Youth.LooksUpByDay(slalom.Values, [slalom.Values, fisSameDay]));
        Assert.True(FissiService.Youth.LooksUpByDay(slalom.Values, [slalom.Values]));
        // A codex given to a competition moved to another day stays that competition's race: the day's guess does not take it.
        Assert.Equal(FissiRaceStatus.NoneRegistered, Assert.Single(await client.GetAsync([slalom], s_none)).Status);
        var moved = slalom.Values with { FisCode = "2026112801", Date = nextDay };
        Assert.Equal(FissiRaceStatus.NotFound, Assert.Single(await client.GetAsync([slalom], s_none, [slalom.Values, moved])).Status);
    }

    [Fact]
    public async Task TheClubFromTheApiReplacesTheSavedOneAndABlankClubKeepsIt()
    {
        using var site = new Site(Key);
        site.Races["0507", s_date] = Race("0507", "2026-11-28", "SL", "Men", new Athlete("Testi ESIMERKKI", "100001", Club: "New Club"),
            new Athlete("Toinen ESIMERKKI", "100002", Club: ""));
        using var http = new HttpClient(site);
        var race = Competition("SL", "0507");
        var series = new SeriesDetails(Guid.NewGuid(), new("Synthetic", "Test place", "Club", s_date, s_date, "FIN", "2026/27"), 1, [race]);
        var moved = new CompetitorDetails(Guid.NewGuid(), new("ESIMERKKI", "Testi", 2008, "100001", "FIN", "Saved Club", Gender.Male));
        var blank = new CompetitorDetails(Guid.NewGuid(), new("ESIMERKKI", "Toinen", 2008, "100002", "FIN", "Kept Club", Gender.Male));
        var desk = new CompetitorDeskDetails(series.Id, 1, [moved, blank], [new(moved.Id, race.Id, true, null, null), new(blank.Id, race.Id, true, null, null)], []);
        var plan = FissiRegistrationPlan.Build(series, desk, await new FissiApiClient(http, Key).GetAsync([race], s_none), s_none, s_none);
        var row = Assert.Single(plan.Rows);
        Assert.Equal("New Club", row.Values.Club);
        Assert.Contains("Club", row.ChangedFields);
    }

    // A response without clubs (the API before it had them): the saved club stays.
    [Fact]
    public async Task TheSavedClubStaysWhenTheAthleteComesFromTheApi()
    {
        using var site = new Site(Key);
        site.Races["0507", s_date] = Race("0507", "2026-11-28", "SL", "Men", new Athlete("Testi ESIMERKKI", "100001"), new Athlete("Uusi TULOKAS", "100002"));
        using var http = new HttpClient(site);
        var race = Competition("SL", "0507");
        var series = new SeriesDetails(Guid.NewGuid(), new("Synthetic", "Test place", "Club", s_date, s_date, "FIN", "2026/27"), 1, [race]);
        var known = new CompetitorDetails(Guid.NewGuid(), new("ESIMERKKI", "Testi", 2008, "100001", "FIN", "Saved Club", Gender.Male));
        var desk = new CompetitorDeskDetails(series.Id, 1, [known], [new(known.Id, race.Id, true, null, null)], []);
        var plan = FissiRegistrationPlan.Build(series, desk, await new FissiApiClient(http, Key).GetAsync([race], s_none), s_none, s_none);
        var row = Assert.Single(plan.Rows);
        Assert.Equal(new CompetitorValues("TULOKAS", "Uusi", 2008, "100002", "FIN", null, Gender.Male), row.Values);
        Assert.Equal((2, 1, 1, 0), (plan.Races[0].Registered, plan.Races[0].New, plan.Races[0].Added, plan.Races[0].Removed));
    }
}
