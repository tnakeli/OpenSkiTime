using System.Globalization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : IAnnouncementStore
{
    // Shared by new files and the v1 migration so their sqlite_schema entries match exactly.
    internal const string AnnouncementSchema = """
        CREATE TABLE CompetitionAnnouncements (
            Id INTEGER PRIMARY KEY,
            CompetitionId TEXT NOT NULL REFERENCES Competitions(Id),
            Text TEXT NOT NULL CHECK (length(Text) BETWEEN 1 AND 250),
            PostedTicks INTEGER NOT NULL CHECK (PostedTicks > 0),
            Operator TEXT NOT NULL CHECK (length(Operator) > 0)
        );
        CREATE INDEX IX_CompetitionAnnouncements_CompetitionId ON CompetitionAnnouncements(CompetitionId, PostedTicks DESC, Id DESC);
        CREATE TABLE CompetitionAnnouncementClears (
            AnnouncementId INTEGER PRIMARY KEY REFERENCES CompetitionAnnouncements(Id),
            ClearedTicks INTEGER NOT NULL CHECK (ClearedTicks > 0),
            Operator TEXT NOT NULL CHECK (length(Operator) > 0),
            ClearAll INTEGER NOT NULL CHECK (ClearAll IN (0, 1))
        );
        CREATE TRIGGER CompetitionAnnouncements_NoUpdate BEFORE UPDATE ON CompetitionAnnouncements
        BEGIN SELECT RAISE(ABORT, 'Announcement history is immutable'); END;
        CREATE TRIGGER CompetitionAnnouncements_NoDelete BEFORE DELETE ON CompetitionAnnouncements
        BEGIN SELECT RAISE(ABORT, 'Announcement history is immutable'); END;
        CREATE TRIGGER CompetitionAnnouncementClears_NoUpdate BEFORE UPDATE ON CompetitionAnnouncementClears
        BEGIN SELECT RAISE(ABORT, 'Announcement history is immutable'); END;
        CREATE TRIGGER CompetitionAnnouncementClears_NoDelete BEFORE DELETE ON CompetitionAnnouncementClears
        BEGIN SELECT RAISE(ABORT, 'Announcement history is immutable'); END;
        CREATE TRIGGER CompetitionAnnouncements_NoReplace BEFORE INSERT ON CompetitionAnnouncements
        WHEN EXISTS (SELECT 1 FROM CompetitionAnnouncements WHERE Id = NEW.Id)
        BEGIN SELECT RAISE(ABORT, 'Announcement history is immutable'); END;
        CREATE TRIGGER CompetitionAnnouncementClears_NoReplace BEFORE INSERT ON CompetitionAnnouncementClears
        WHEN EXISTS (SELECT 1 FROM CompetitionAnnouncementClears WHERE AnnouncementId = NEW.AnnouncementId)
        BEGIN SELECT RAISE(ABORT, 'Announcement history is immutable'); END;
        CREATE TRIGGER CompetitionAnnouncements_ActiveLimit BEFORE INSERT ON CompetitionAnnouncements
        WHEN (SELECT count(*) FROM CompetitionAnnouncements AS a
              WHERE a.CompetitionId = NEW.CompetitionId AND NOT EXISTS
                  (SELECT 1 FROM CompetitionAnnouncementClears AS c WHERE c.AnnouncementId = a.Id)) >= 10
        BEGIN SELECT RAISE(ABORT, 'Too many active announcements'); END;
        """;

    public async Task<CompetitionAnnouncement[]> ReadAnnouncementsAsync(Guid competitionId, CancellationToken ct)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            return await ReadAnnouncementsAsync(db, competitionId, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        { throw SqliteSeriesFileStore.FileError(ex); }
    }

    public async Task<CompetitionAnnouncement[]> ChangeAnnouncementsAsync(Guid competitionId, AnnouncementChange change, CommandContext context, CancellationToken ct)
    {
        CheckOpen();
        ArgumentNullException.ThrowIfNull(change);
        if (!AnnouncementRules.IsValidText(change.Operator) || change.At.UtcTicks == 0
            || !(change.Action switch
            {
                AnnouncementAction.Post => change.Id is null && AnnouncementRules.IsValidText(change.Text),
                AnnouncementAction.Clear => change.Text is null && change.Id > 0,
                AnnouncementAction.ClearAll => change.Text is null && change.Id is null,
                _ => false
            }))
        { throw new SeriesFileException("Enter an operator and a valid announcement of up to 250 characters without control characters."); }

        return await ChangeAsync(RaceChange.Announcement, context, async db =>
        {
            db.About(competitionId);
            if (!await db.Competitions.AnyAsync(race => race.Id == competitionId, ct))
            { throw new SeriesFileException("The selected competition is unavailable."); }

            var active = await ReadAnnouncementsAsync(db, competitionId, ct);
            if (change.ExpectedActive is { } expected && !active.Select(x => x.Id).SequenceEqual(expected))
            { throw new SeriesConflictException(); }
            if (change.Action == AnnouncementAction.Post)
            {
                if (active.Length >= AnnouncementRules.MaxActive)
                { throw new SeriesFileException("Clear an announcement before posting. The limit is 10 active announcements."); }
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO CompetitionAnnouncements (CompetitionId, Text, PostedTicks, Operator)
                    VALUES ({competitionId}, {change.Text}, {change.At.UtcTicks}, {change.Operator})
                    """, ct);
                var id = await db.Database.SqlQueryRaw<long>("SELECT last_insert_rowid() AS Value").SingleAsync(ct);
                db.Log?.Add("CompetitionAnnouncements", id.ToString(CultureInfo.InvariantCulture), ChangeRows.Added);
            }
            else
            {
                var clearAll = change.Action == AnnouncementAction.ClearAll;
                if (!clearAll && !active.Any(a => a.Id == change.Id))
                { throw new SeriesFileException("That announcement is no longer active. Reopen the dialog to refresh the list."); }
                foreach (var announcement in active.Where(a => clearAll || a.Id == change.Id))
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO CompetitionAnnouncementClears (AnnouncementId, ClearedTicks, Operator, ClearAll)
                        VALUES ({announcement.Id}, {change.At.UtcTicks}, {change.Operator}, {clearAll})
                        """, ct);
                    db.Log?.Add("CompetitionAnnouncementClears", announcement.Id.ToString(CultureInfo.InvariantCulture), ChangeRows.Added);
                }
            }

            return await ReadAnnouncementsAsync(db, competitionId, ct);
        }, ct);
    }

    private static async Task<CompetitionAnnouncement[]> ReadAnnouncementsAsync(SeriesDbContext db, Guid competitionId, CancellationToken ct)
    {
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        command.CommandText = """
            SELECT a.Id, a.Text, a.PostedTicks, a.Operator
            FROM CompetitionAnnouncements AS a
            WHERE a.CompetitionId = $competition AND NOT EXISTS
                (SELECT 1 FROM CompetitionAnnouncementClears AS c WHERE c.AnnouncementId = a.Id)
            ORDER BY a.PostedTicks DESC, a.Id DESC
            """;
        var parameter = command.CreateParameter();
        parameter.ParameterName = "$competition";
        parameter.Value = competitionId;
        command.Parameters.Add(parameter);
        var active = new List<CompetitionAnnouncement>();
        await using var reader = await command.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        { active.Add(new(reader.GetInt64(0), reader.GetString(1), new DateTimeOffset(reader.GetInt64(2), TimeSpan.Zero), reader.GetString(3))); }
        return [.. active];
    }
}
