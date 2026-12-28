using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : IRaceSnapshotStore
{
    public async Task<RaceSnapshot> ReadRaceAsync(Guid competitionId, RaceParts parts, CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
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
                race = race with { Timing = timing, SupportingClocks = supporting };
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
            return race;
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        { throw new SeriesFileException("The race could not be read. Preserve this file and check storage.", ex); }
    }
}
