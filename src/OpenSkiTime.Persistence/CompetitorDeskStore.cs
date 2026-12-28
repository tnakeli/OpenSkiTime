using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession
{
    public async Task<CompetitorDeskDetails> ReadCompetitorDeskAsync(CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            return await ReadCompetitorDeskAsync(db, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
        {
            throw SqliteSeriesFileStore.FileError(ex);
        }
    }

    private static async Task<CompetitorDeskDetails> ReadCompetitorDeskAsync(SeriesDbContext db, CancellationToken ct)
    {
        var series = await db.Series.AsNoTracking().SingleAsync(ct);
        var competitors = await db.Competitors.AsNoTracking()
            .OrderBy(x => x.Surname).ThenBy(x => x.FirstName).ToListAsync(ct);
        var participations = await db.Participations.AsNoTracking().ToListAsync(ct);
        var categories = await db.CategoryRules.AsNoTracking()
            .OrderBy(x => x.DisplayOrder).ThenBy(x => x.Label).ToListAsync(ct);
        var (points, lists) = await FisPointsStore.ReadAsync(db, ct);
        return new CompetitorDeskDetails(series.Id, series.Revision,
            competitors.Select(x => new CompetitorDetails(x.Id, Values(x))).ToArray(),
            participations.Select(x => new ParticipationDetails(x.CompetitorId, x.CompetitionId,
                x.Participates, x.ImportedBib, x.StartOrder)).ToArray(),
            categories.Select(x => new CategoryRuleDetails(x.Id, Values(x))).ToArray(), points, lists);
    }

    public Task<DeskMutationResult<CompetitorDetails>> SaveDeskRowAsync(Guid? id, CompetitorValues values,
        Guid? competitionId, bool participates, int? importedBib, long expectedRevision, CommandContext context, CancellationToken ct = default)
        => WriteDeskAsync(RaceChange.Competitors, context, async (db, series) =>
        {
            var validated = values.Validated(series.EndDate.Year);
            if (importedBib is <= 0 or > 99999)
            {
                throw new DomainValidationException("Imported bib must be a positive number up to 99999.");
            }
            if (competitionId is null && (participates || importedBib is not null))
            {
                throw new DomainValidationException("Select a competition before editing its entry or imported bib.");
            }

            CompetitorRow row;
            if (id is { } existingId)
            {
                row = await db.Competitors.SingleOrDefaultAsync(x => x.Id == existingId && x.SeriesId == series.Id, ct)
                    ?? throw new SeriesFileException("The competitor no longer exists in this event series.");
            }
            else
            {
                row = new CompetitorRow { Id = _environment.NewId(), SeriesId = series.Id };
                db.Competitors.Add(row);
            }

            var codeKey = validated.FederationCode?.ToUpperInvariant();
            if (codeKey is not null && await db.Competitors.AnyAsync(x => x.SeriesId == series.Id
                    && x.Id != row.Id && x.FederationCodeKey == codeKey, ct))
            {
                throw new DomainValidationException("Federation code is already assigned in this event series.");
            }
            var previousGender = row.Gender;
            var previousCode = row.FederationCodeKey;
            Assign(row, validated);
            if (id is not null && !string.Equals(previousCode, row.FederationCodeKey, StringComparison.OrdinalIgnoreCase))
            { await FisPointsStore.ClearAsync(db, [row.Id], ct); }
            if (id is null || row.Gender != previousGender || (competitionId is not null && participates))
            {
                // Same entry rule as the batch and import paths: this row's entries after the change.
                var mine = await db.Participations.Where(x => x.CompetitorId == row.Id).ToListAsync(ct);
                if (competitionId is { } target && participates && mine.All(x => x.CompetitionId != target))
                { mine.Add(new ParticipationRow { CompetitorId = row.Id, CompetitionId = target, Participates = true }); }
                foreach (var entry in mine.Where(x => x.CompetitionId == competitionId)) { entry.Participates = participates; }
                var races = await db.Competitions.Where(x => x.SeriesId == series.Id).ToDictionaryAsync(x => x.Id, ct);
                var regendered = id is null || row.Gender != previousGender ? new HashSet<Guid> { row.Id } : [];
                var entered = competitionId is { } c && participates ? new HashSet<(Guid, Guid)> { (row.Id, c) } : [];
                EntryGenderCheck.Ensure(races, new Dictionary<Guid, CompetitorRow> { [row.Id] = row }, mine, regendered, entered);
            }

            if (competitionId is { } raceId)
            {
                if (!await db.Competitions.AnyAsync(x => x.Id == raceId && x.SeriesId == series.Id, ct))
                {
                    throw new SeriesFileException("The selected competition no longer exists in this event series.");
                }
                if (importedBib is { } bib && await db.Participations.AnyAsync(x => x.SeriesId == series.Id
                        && x.CompetitionId == raceId && x.CompetitorId != row.Id && x.ImportedBib == bib, ct))
                {
                    throw new DomainValidationException("Imported bib is already used in this competition.");
                }

                var entry = await db.Participations.SingleOrDefaultAsync(x => x.CompetitorId == row.Id
                    && x.CompetitionId == raceId, ct);
                if (entry is null)
                {
                    entry = new ParticipationRow { SeriesId = series.Id, CompetitorId = row.Id, CompetitionId = raceId };
                    db.Participations.Add(entry);
                }
                entry.Participates = participates;
                entry.ImportedBib = importedBib;
            }

            return new CompetitorDetails(row.Id, validated);
        }, expectedRevision, ct);

    public async Task<long> RemoveCompetitorAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default)
    {
        var result = await WriteDeskAsync(RaceChange.Competitors, context, async (db, series) =>
        {
            var row = await db.Competitors.SingleOrDefaultAsync(x => x.Id == id && x.SeriesId == series.Id, ct)
                ?? throw new SeriesFileException("The competitor no longer exists in this event series.");
            // Removed here and not by the database, so the history names what goes with the competitor.
            await db.Participations.Where(x => x.CompetitorId == id).LoadAsync(ct);
            await FisPointsStore.ClearAsync(db, [id], ct);
            db.Competitors.Remove(row);
            return true;
        }, expectedRevision, ct);
        return result.Revision;
    }

    public Task<DeskMutationResult<CategoryRuleDetails>> SaveCategoryRuleAsync(Guid? id, CategoryRuleValues values,
        long expectedRevision, CommandContext context, CancellationToken ct = default)
        => WriteDeskAsync(RaceChange.CategoryRules, context, async (db, series) =>
        {
            var validated = values.Validated(series.EndDate.Year);
            CategoryRuleRow row;
            if (id is { } existingId)
            {
                row = await db.CategoryRules.SingleOrDefaultAsync(x => x.Id == existingId && x.SeriesId == series.Id, ct)
                    ?? throw new SeriesFileException("The category rule no longer exists in this event series.");
            }
            else
            {
                row = new CategoryRuleRow { Id = _environment.NewId(), SeriesId = series.Id };
                db.CategoryRules.Add(row);
            }
            var key = validated.Label.ToUpperInvariant();
            if (await db.CategoryRules.AnyAsync(x => x.SeriesId == series.Id && x.Id != row.Id && x.LabelKey == key, ct))
            {
                throw new DomainValidationException("A category with that label already exists in this event series.");
            }
            row.Label = validated.Label;
            row.LabelKey = key;
            row.BirthYearMin = validated.BirthYearMin;
            row.BirthYearMax = validated.BirthYearMax;
            row.Gender = validated.Gender;
            row.DisplayOrder = validated.DisplayOrder;
            return new CategoryRuleDetails(row.Id, validated);
        }, expectedRevision, ct);

    public async Task<long> RemoveCategoryRuleAsync(Guid id, long expectedRevision, CommandContext context, CancellationToken ct = default)
    {
        var result = await WriteDeskAsync(RaceChange.CategoryRules, context, async (db, series) =>
        {
            var row = await db.CategoryRules.SingleOrDefaultAsync(x => x.Id == id && x.SeriesId == series.Id, ct)
                ?? throw new SeriesFileException("The category rule no longer exists in this event series.");
            db.CategoryRules.Remove(row);
            return true;
        }, expectedRevision, ct);
        return result.Revision;
    }

    public async Task<long> ReplaceCategoryRulesAsync(IReadOnlyList<CategoryRuleValues> rules,
        long expectedRevision, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rules);
        var result = await WriteDeskAsync(RaceChange.CategoryRules, context, async (db, series) =>
        {
            var rows = CategoryRows(series, rules, _environment.NewId);
            db.CategoryRules.RemoveRange(await db.CategoryRules.Where(x => x.SeriesId == series.Id).ToArrayAsync(ct));
            db.CategoryRules.AddRange(rows);
            return true;
        }, expectedRevision, ct);
        return result.Revision;
    }

    internal static CategoryRuleRow[] CategoryRows(SeriesRow series, IReadOnlyList<CategoryRuleValues> rules, Func<Guid> newId)
    {
        var validated = rules.Select(x => x.Validated(series.EndDate.Year)).ToArray();
        if (validated.Select(x => x.Label).Distinct(StringComparer.OrdinalIgnoreCase).Count() != validated.Length)
        { throw new DomainValidationException("Category labels must be unique."); }
        return validated.Select(rule => new CategoryRuleRow
        {
            Id = newId(), SeriesId = series.Id, Label = rule.Label,
            LabelKey = rule.Label.ToUpperInvariant(), BirthYearMin = rule.BirthYearMin,
            BirthYearMax = rule.BirthYearMax, Gender = rule.Gender, DisplayOrder = rule.DisplayOrder,
        }).ToArray();
    }

    /// <summary>A change of one series revision: refused when the series is not at it any more, and raising it by one.</summary>
    private Task<DeskMutationResult<T>> WriteDeskAsync<T>(RaceChange kind, CommandContext context,
        Func<SeriesDbContext, SeriesRow, Task<T>> change, long expectedRevision, CancellationToken ct)
        => ChangeAsync(kind, context, async db =>
        {
            var series = await LoadForWriteAsync(db, expectedRevision, ct);
            var value = await change(db, series);
            series.Revision++;
            return new DeskMutationResult<T>(series.Revision, value);
        }, ct, refused: ex => new SeriesFileException("The competitor desk rejected a conflicting or invalid value.", ex));

    private static void Assign(CompetitorRow row, CompetitorValues values)
    {
        row.Surname = values.Surname;
        row.FirstName = values.FirstName;
        row.BirthYear = values.BirthYear;
        row.FederationCode = values.FederationCode;
        row.FederationCodeKey = values.FederationCode?.ToUpperInvariant();
        row.Nation = values.Nation;
        row.Club = values.Club;
        row.Gender = values.Gender;
    }

    private static CompetitorValues Values(CompetitorRow row) => new(row.Surname, row.FirstName,
        row.BirthYear, row.FederationCode, row.Nation, row.Club, row.Gender);

    private static CategoryRuleValues Values(CategoryRuleRow row) => new(row.Label, row.BirthYearMin,
        row.BirthYearMax, row.Gender, row.DisplayOrder);
}
