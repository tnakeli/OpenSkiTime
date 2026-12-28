using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Persistence;

internal sealed class RaceInformationRow
{
    public Guid CompetitionId { get; set; }
    public int Revision { get; set; }
    public string ValuesJson { get; set; } = "";
    public DateTimeOffset SavedAt { get; set; }
}

internal sealed partial class SqliteSeriesFileSession : IRaceInformationStore
{
    public async Task<SavedRaceInformation?> ReadRaceInformationAsync(Guid competitionId, CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            return await ReadRaceInformationAsync(db, competitionId, ct);
        }
        catch (SqliteException ex) { throw SqliteSeriesFileStore.FileError(ex); }
    }

    private static async Task<SavedRaceInformation?> ReadRaceInformationAsync(SeriesDbContext db, Guid competitionId, CancellationToken ct)
    {
        var row = await db.Set<RaceInformationRow>().AsNoTracking().Where(x => x.CompetitionId == competitionId)
            .OrderByDescending(x => x.Revision).FirstOrDefaultAsync(ct);
        try
        {
            return row is null ? null : new(row.CompetitionId, row.Revision,
                JsonSerializer.Deserialize<RaceInformation>(row.ValuesJson) ?? throw new SeriesFileException("Race information is unreadable."), row.SavedAt);
        }
        catch (JsonException ex) { throw new SeriesFileException("Race information is unreadable. Restore a backup or contact support.", ex); }
    }

    public Task<long> SaveRaceInformationAsync(Guid competitionId, RaceInformation values, long expectedSeriesRevision,
        CommandContext context, CancellationToken ct = default)
        => SaveRaceInformationAsync(competitionId, values, expectedSeriesRevision, shareJuryToAllRaces: false, context, ct);

    public async Task<long> SaveRaceInformationAsync(Guid competitionId, RaceInformation values, long expectedSeriesRevision,
        bool shareJuryToAllRaces, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(context);
        var result = await WriteDeskAsync(RaceChange.RaceInformation, context, async (db, series) =>
        {
            db.About(competitionId);
            var competition = await db.Competitions.SingleOrDefaultAsync(x => x.Id == competitionId, ct)
                ?? throw new DomainValidationException("The competition no longer exists.");
            values.Validate(competition.RunCount);
            foreach (var run in values.Runs)
            {
                TimingForerunner.Validate((run.Forerunners ?? []).Where(x => x.Letter.Length > 0)
                    .Select(x => new TimingForerunner(x.Letter, x.Person.FirstName, x.Person.LastName, x.Person.Nation)).ToArray());
            }
            await EnsureTimedForerunnersKeptAsync(db, competitionId, competition.RunCount, values, ct);
            if (shareJuryToAllRaces)
            {
                // The jury (all functions but the technical delegate, which each race takes from its own competition
                // details) goes to every other race of the series in the same transaction. Their other information is
                // kept, and a race whose jury is already the same gets no new revision.
                foreach (var other in await db.Competitions.Where(x => x.SeriesId == series.Id && x.Id != competitionId).ToListAsync(ct))
                {
                    var saved = await LatestRaceInformationAsync(db, other.Id, ct);
                    var current = (saved ?? RaceInformation.Empty(Values(other))).WithRunsFor(Values(other));
                    var shared = current.WithJuryOf(values);
                    if (shared.Jury.SequenceEqual(current.Jury)) { continue; }
                    try { shared.Validate(other.RunCount); }
                    catch (DomainValidationException ex)
                    { throw new DomainValidationException($"The jury cannot be saved to {other.Name}: {ex.Message}"); }
                    await AddRaceInformationAsync(db, other.Id, shared, context.At, ct);
                }
            }
            return await AddRaceInformationAsync(db, competitionId, values, context.At, ct);
        }, expectedSeriesRevision, ct);
        return result.Revision;
    }

    private static async Task<RaceInformation?> LatestRaceInformationAsync(SeriesDbContext db, Guid competitionId, CancellationToken ct)
    {
        var json = await db.Set<RaceInformationRow>().AsNoTracking().Where(x => x.CompetitionId == competitionId)
            .OrderByDescending(x => x.Revision).Select(x => x.ValuesJson).FirstOrDefaultAsync(ct);
        try { return json is null ? null : JsonSerializer.Deserialize<RaceInformation>(json) ?? throw new SeriesFileException("Race information is unreadable."); }
        catch (JsonException ex) { throw new SeriesFileException("Race information is unreadable. Restore a backup or contact support.", ex); }
    }

    private static async Task<int> AddRaceInformationAsync(SeriesDbContext db, Guid competitionId, RaceInformation values, DateTimeOffset at, CancellationToken ct)
    {
        var revision = (await db.Set<RaceInformationRow>().Where(x => x.CompetitionId == competitionId)
            .MaxAsync(x => (int?)x.Revision, ct) ?? 0) + 1;
        db.Add(new RaceInformationRow { CompetitionId = competitionId, Revision = revision,
            ValuesJson = JsonSerializer.Serialize(values), SavedAt = at });
        return revision;
    }
}
