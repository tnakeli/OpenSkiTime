using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : IRaceSnapshotStore
{
    public async Task<SeriesOverview> ReadOverviewAsync(Guid? competitorId, bool includePdfSettings, CancellationToken ct)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadOnly, ct);
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(transaction, ct);
            var series = await ReadSeriesAsync(db, ct);
            var desk = await ReadCompetitorDeskAsync(db, ct);
            // Read only the index, not the saved draw and timing input of every run in the event.
            var runs = await (from run in db.Runs
                              join list in db.StartLists on run.Id equals list.RunId
                              where !db.StartLists.Any(other => other.RunId == run.Id && other.Revision > list.Revision)
                              orderby run.CompetitionId, run.Number, run.Gender
                              select new ListedRun(run.CompetitionId, run.Number, list.Id, list.Revision)).ToArrayAsync(ct);
            var ids = runs.Select(x => x.ListId).ToArray();
            var places = competitorId is null ? [] : await db.StartListEntries
                .Where(x => x.CompetitorId == competitorId && ids.Contains(x.ListId))
                .Select(x => new StartPlace(x.ListId, x.Position, x.Bib)).ToArrayAsync(ct);
            return new(series, desk, runs, places, includePdfSettings ? await ReadPdfSettingsAsync(connection, transaction, ct) : null);
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        { throw new SeriesFileException("The event overview could not be read. Check storage.", ex); }
    }

    public async Task<RaceSnapshot> ReadRaceAsync(Guid competitionId, RaceParts parts, CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadOnly, ct);
            // Every query below sees the file as it was at the first one, whatever is saved meanwhile.
            var connection = (SqliteConnection)db.Database.GetDbConnection();
            await using var transaction = connection.BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(transaction, ct);
            var series = await ReadSeriesAsync(db, ct);
            var race = new RaceSnapshot(FilePath, series,
                series.Competitions.FirstOrDefault(x => x.Id == competitionId) ?? throw new DomainValidationException("This race is no longer in the event series."),
                await ReadCompetitorDeskAsync(db, ct), await ReadStartListsAsync(db, competitionId, ct),
                await ReadRaceInformationAsync(db, competitionId, ct));
            if (parts.HasFlag(RaceParts.Timing))
            {
                var timing = new List<TimingReplayData>();
                var supporting = new List<AuxiliaryTimingData>();
                foreach (var list in race.CurrentLists)
                {
                    timing.Add(await ReadTimingAsync(db, list.Id, ct));
                    if (parts.HasFlag(RaceParts.SupportingClocks)) { supporting.Add(await ReadAuxiliaryTimingAsync(db, list.Id, ct)); }
                }
                race = race with { Timing = timing, SupportingClocks = supporting, ActiveCaptureIds = _activeCaptureIds };
            }
            if (parts.HasFlag(RaceParts.Reports))
            {
                var files = new List<TimingReportFile>();
                foreach (var file in await ReadApprovedTimingReportsAsync(db, competitionId, ct))
                { files.Add(new(file, await ReadTimingReportSubmissionAsync(db, file.Id, ct))); }
                race = race with
                {
                    ResultFiles = await ReadApprovedResultsAsync(db, competitionId, ct),
                    TimingReport = await ReadTimingReportAsync(db, competitionId, ct),
                    TimingReportFiles = files,
                    PdfSettings = await ReadPdfSettingsAsync(connection, transaction, ct)
                };
            }
            if (parts.HasFlag(RaceParts.Announcements))
            {
                race = race with { Announcements = await ReadAnnouncementsAsync(db, competitionId, ct) };
            }
            return race;
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        { throw new SeriesFileException("The race could not be read. Preserve this file and check storage.", ex); }
    }
}
