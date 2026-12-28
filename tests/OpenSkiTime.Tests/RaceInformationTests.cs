using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Integrations;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class RaceInformationTests
{
    private static readonly DateOnly s_date = new(2026, 10, 2);
    private static readonly CompetitionValues s_competition = new("Synthetic slalom", "SL", s_date,
        Discipline.Slalom, RaceType.Fis, 2, 0, "0034", CourseName: "Test slope", StartAltitudeMeters: 500,
        FinishAltitudeMeters: 300, VerticalDropMeters: 200, HomologationNumber: "123/10/26");

    [Fact]
    public async Task JurySharedToAllRacesKeepsEachRaceTdAndOtherInformationInOneTransaction()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-information-share-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(Path.Combine(folder, "test.ost"), new("Test", "Test", "Test", s_date, s_date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, s_competition, series.Revision);
            series = await workspace.SaveCompetitionAsync(null, s_competition with { ShortLabel = "SL2", Calendar = new(2027, "Test", "FIN", "FIS", "W",
                new CompetitionTechnicalDelegateInfo("OTHERTD", "Tiina", "FIN", "77")) }, series.Revision);
            series = await workspace.SaveCompetitionAsync(null, s_competition with { ShortLabel = "SL3", RunCount = 1 }, series.Revision);
            var (first, second, third) = (series.Competitions.Single(x => x.Values.ShortLabel == "SL").Id,
                series.Competitions.Single(x => x.Values.ShortLabel == "SL2").Id, series.Competitions.Single(x => x.Values.ShortLabel == "SL3").Id);
            var at = new DateTimeOffset(2026, 10, 2, 8, 0, 0, TimeSpan.Zero);
            // The second race already has information of its own; the third has the jury that will be shared.
            var secondInformation = RaceInformation.Empty(series.Competitions.Single(x => x.Id == second).Values);
            secondInformation = secondInformation with { Runs = [secondInformation.Runs[0] with { Gates = 55 }, secondInformation.Runs[1]] };
            var revision = await workspace.SaveRaceInformationAsync(second, secondInformation, series.Revision, at);
            var jury = RaceInformation.Empty(s_competition).Jury.Select(x => x.Function == "Referee" ? x with { Person = new("Rea", "REFEREE", "FIN") } : x).ToArray();
            var thirdInformation = RaceInformation.Empty(s_competition with { RunCount = 1 }) with { Jury = jury };
            revision = await workspace.SaveRaceInformationAsync(third, thirdInformation, revision, at);

            var shared = RaceInformation.Empty(s_competition) with { Jury = jury };
            await workspace.SaveRaceInformationAsync(first, shared, revision, at.AddMinutes(1), shareJuryToAllRaces: true);
            var other = (await workspace.ReadRaceInformationAsync(second))!;
            Assert.Equal(2, other.Revision);
            Assert.Equal("REFEREE", other.Values.Jury.Single(x => x.Function == "Referee").Person.LastName);
            Assert.Equal("OTHERTD", other.Values.Jury.Single(x => x.Function == "TechnicalDelegate").Person.LastName);
            Assert.Equal(55, other.Values.Runs[0].Gates);
            // A race whose jury is already the same gets no new revision.
            Assert.Equal(1, (await workspace.ReadRaceInformationAsync(third))!.Revision);

            // An invalid jury is rejected before anything is written.
            var invalid = shared with { Jury = jury.Select(x => x.Function == "ChiefRace" ? x with { Person = new("", "BAD", "FINLAND") } : x).ToArray() };
            var current = (await workspace.ReadAsync()).Revision;
            await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveRaceInformationAsync(first, invalid, current, at, shareJuryToAllRaces: true));
            Assert.Equal(current, (await workspace.ReadAsync()).Revision);
            Assert.Equal(2, (await workspace.ReadRaceInformationAsync(second))!.Revision);

            // The third race gets a second run after its information was saved: sharing fills in the missing run.
            series = await workspace.SaveCompetitionAsync(third, s_competition with { ShortLabel = "SL3", RunCount = 2 }, current);
            var changed = shared with { Jury = jury.Select(x => x.Function == "StartReferee" ? x with { Person = new("Sami", "STARTER", "FIN") } : x).ToArray() };
            await workspace.SaveRaceInformationAsync(first, changed, series.Revision, at.AddMinutes(2), shareJuryToAllRaces: true);
            var widened = (await workspace.ReadRaceInformationAsync(third))!.Values;
            Assert.Equal([1, 2], widened.Runs.Select(x => x.Number));
            Assert.Equal("STARTER", widened.Jury.Single(x => x.Function == "StartReferee").Person.LastName);
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void RunsFitTheRunCountAndKeepEnteredRunsBeyondIt()
    {
        var two = RaceInformation.Empty(s_competition with { RunCount = 2 });
        Assert.Equal([1, 2, 3], two.WithRunsFor(s_competition with { RunCount = 3 }).Runs.Select(x => x.Number));
        Assert.Equal([1], two.WithRunsFor(s_competition with { RunCount = 1 }).Runs.Select(x => x.Number));
        var entered = two with { Runs = [two.Runs[0], two.Runs[1] with { Gates = 40 }] };
        Assert.Equal([1, 2], entered.WithRunsFor(s_competition with { RunCount = 1 }).Runs.Select(x => x.Number));
    }

    [Fact]
    public async Task InformationTransfersAndInvalidOrConflictingWritesLeaveHistoryIntact()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-information-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(Path.Combine(folder, "test.ost"), new("Test", "Test", "Test", s_date, s_date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, s_competition, series.Revision);
            var id = series.Competitions[0].Id;
            var empty = RaceInformation.Empty(s_competition);
            var values = empty with { Runs = [empty.Runs[0] with { Length = 640,
                Forerunners = [new("A", new("Test", "RACER", "FIN")), new("B", new("Other", "RACER", "SWE"))],
                Weather = new("Clear", "Hard", 0.0m, -1.2m, "Synthetic forecast source") }, empty.Runs[1]] };
            var at = new DateTimeOffset(2026, 10, 2, 8, 0, 0, TimeSpan.Zero);
            var revision = await workspace.SaveRaceInformationAsync(id, values, series.Revision, at);
            await Assert.ThrowsAsync<SeriesConflictException>(() => workspace.SaveRaceInformationAsync(id, values, series.Revision, at));
            await Assert.ThrowsAsync<DomainValidationException>(() => workspace.SaveRaceInformationAsync(id,
                values with { Runs = [values.Runs[0] with { Gates = 40, TurningGates = 50 }, values.Runs[1]] }, revision, at));
            Assert.Equal(revision, (await workspace.ReadAsync()).Revision);
            await workspace.SaveRaceInformationAsync(id, values with { Category = "FIS" }, revision, at.AddMinutes(1));
            var transfer = Path.Combine(folder, "transfer.ost");
            await workspace.BackupAsync(transfer);
            await workspace.CloseAsync(); await workspace.OpenAsync(transfer);
            var saved = (await workspace.ReadRaceInformationAsync(id))!;
            Assert.Equal(2, saved.Revision); Assert.Equal("FIS", saved.Values.Category);
            Assert.Equal(-1.2m, saved.Values.Runs[0].Weather!.FinishTemperature);
            Assert.Equal(2, saved.Values.Runs[0].Forerunners!.Count);
            Assert.Equal("Synthetic forecast source", saved.Values.Runs[0].Weather!.Source);
            await using var connection = new SqliteConnection($"Data Source={transfer};Pooling=False");
            await connection.OpenAsync();
            await using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM RaceInformation";
            Assert.Equal(2L, await command.ExecuteScalarAsync());
            command.CommandText = "UPDATE RaceInformation SET ValuesJson='{}'";
            await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
            command.CommandText = "DELETE FROM RaceInformation";
            await Assert.ThrowsAsync<SqliteException>(() => command.ExecuteNonQueryAsync());
        }
        finally { Directory.Delete(folder, true); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FisPublicLookupUsesExplicitSeasonAndOnlyApiKey(bool cancelled)
    {
        var requests = new List<string>();
        var detail = new FisCompetitionInformation(123, 34, 2027, s_date, "SL", "NC", "FIN", cancelled);
        using var handler = new ResponseHandler(request =>
        {
            requests.Add(request.RequestUri!.ToString());
            Assert.Equal("synthetic-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
            Assert.Null(request.Headers.Authorization);
            return JsonSerializer.Serialize(detail);
        });
        using var http = new HttpClient(handler);
        var preview = await new FisRaceInformationClient(http).BrowseAsync(s_competition, "FIN", "synthetic-key");
        Assert.EndsWith("/AL/34?season=2027", Assert.Single(requests));
        Assert.Equal("NC", Assert.Single(preview.Suggestions).Value);
        Assert.DoesNotContain("OAuth", preview.Note);
        Assert.Equal(cancelled, preview.Note.Contains("cancelled", StringComparison.Ordinal));
    }
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task FisHttpFailuresRemainRecoverable(HttpStatusCode status)
    {
        using var handler = new ResponseHandler(_ => "{}", status); using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<DomainValidationException>(() => new FisRaceInformationClient(http).BrowseAsync(s_competition, "FIN", "synthetic"));
    }

    [Fact]
    public async Task FisMismatchStopsPublicImportAndLookupNeedsOnlyOneRequest()
    {
        var count = 0;
        var summary = new FisCompetitionInformation(123, 34, 2027, s_date, "SL", "FIS", "FIN", false);
        using var handler = new ResponseHandler(_ => { count++; return JsonSerializer.Serialize(summary); }); using var http = new HttpClient(handler);
        var client = new FisRaceInformationClient(http);
        Assert.Single((await client.BrowseAsync(s_competition, "FIN", "synthetic")).Suggestions); Assert.Equal(1, count);
        summary = summary with { SeasonCode = 2026 };
        await Assert.ThrowsAsync<DomainValidationException>(() => client.BrowseAsync(s_competition, "FIN", "synthetic"));
        Assert.Equal(2, count);
    }

    [Fact]
    public async Task WeatherKeepsLocalRaceDayNullValuesAndForecastProvenance()
    {
        using var handler = new ResponseHandler(request =>
        {
            Assert.Contains("timezone=auto", request.RequestUri!.Query, StringComparison.Ordinal);
            return """{"timezone":"Europe/Helsinki","hourly":{"time":["2026-10-01T23:00","2026-10-02T10:00","2026-10-02T13:00"],"temperature_2m":[1,0.0,null],"weather_code":[3,0,null]}}""";
        });
        using var http = new HttpClient(handler);
        var at = new DateTimeOffset(2026, 10, 2, 7, 0, 0, TimeSpan.Zero);
        var hours = await new WeatherBrowseClient(http).BrowseAsync(new("Test", 66m, 28m, "Finland", "Test", "Europe/Helsinki"), s_date, at);
        Assert.Equal(2, hours.Count); Assert.Equal("Clear", hours[0].Conditions); Assert.Null(hours[1].Temperature);
        Assert.Equal(at, hours[0].RetrievedAt); Assert.Equal("Europe/Helsinki", hours[0].Timezone);
        await Assert.ThrowsAsync<DomainValidationException>(() => new WeatherBrowseClient(http).BrowseAsync(new("Test", 66m, 28m, "Finland", "Test", "Europe/Helsinki"), s_date.AddDays(50), at));
    }

    private sealed class ResponseHandler(Func<HttpRequestMessage, string> response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(response(request), Encoding.UTF8, "application/json") });
    }
}
