using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace OpenSkiTime.Persistence;

/// <summary>
/// What one change wrote, for the change log: rows with their old and new values. A row of a table that keeps its own
/// history is only named, because the row itself stays in the file.
/// </summary>
internal sealed class ChangeRows
{
    private readonly JsonArray _rows = [];

    /// <summary>Something was saved, also when it is nothing the history names, such as the series revision alone.</summary>
    public bool HasWritten { get; set; }

    /// <summary>The competition and run the change is about, when it is about one.</summary>
    public (Guid CompetitionId, int? Run)? Target { get; set; }

    public JsonNode Json => _rows;

    public void Add(string table, string key, string action, JsonNode? old = null, JsonNode? next = null)
    {
        HasWritten = true;
        var row = new JsonObject { ["table"] = table, ["key"] = key, ["action"] = action };
        if (old is not null) { row["old"] = old; }
        if (next is not null) { row["new"] = next; }
        _rows.Add(row);
    }

    /// <summary>One row whose value is JSON: added, changed or removed. Nothing is written when the value stays the same.</summary>
    public void AddJson(string table, string key, string? old, string? next)
    {
        if (old == next) { return; }
        Add(table, key, old is null ? Added : next is null ? Removed : Changed, Node(old), Node(next));
        // A stored value that cannot be read must not keep it from being replaced; the history then tells its text.
        static JsonNode? Node(string? json)
        {
            try { return json is null ? null : JsonNode.Parse(json); }
            catch (JsonException) { return JsonValue.Create(json); }
        }
    }

    public const string Added = "added", Changed = "changed", Removed = "removed";
}

public sealed partial class SeriesDbContext
{
    private ChangeRows? _log;

    /// <summary>The record of the change this context saves; null for a write that is not logged.</summary>
    internal ChangeRows? Log => _log;

    /// <summary>Notes the competition and run that the change is about.</summary>
    internal void About(Guid competitionId, int? run = null) { if (_log is not null) { _log.Target = (competitionId, run); } }

    /// <summary>Every row that this context saves from now on is added to the record.</summary>
    internal ChangeRows StartLog() => _log = new();

    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        if (_log is not { } log) { return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken); }
        // The old values are gone after the save, and the identifiers that the database gives exist only after it.
        var rows = ChangeTracker.Entries().Where(x => x.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .Select(x => (Entry: x, x.State, Old: OldValues(x), New: NewValues(x))).ToArray();
        var saved = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        foreach (var (entry, state, old, next) in rows)
        {
            log.HasWritten = true;
            if (entry.Entity is StartListEntryRow or RawPacketRow or AuxiliaryRawPacketRow) { continue; } // They belong to a row that is named.
            if (HasOwnHistory(entry)) { log.Add(entry.Metadata.GetTableName()!, KeyOf(entry), ActionOf(state)); }
            else if (old is not null || next is not null) { log.Add(entry.Metadata.GetTableName()!, KeyOf(entry), ActionOf(state), old, next); }
        }
        return saved;
    }

    /// <summary>Records a row that is deleted past the change tracker, by a cascade or a bulk statement.</summary>
    internal void LogRemoved(object row)
    {
        var entry = Entry(row);
        _log?.Add(entry.Metadata.GetTableName()!, KeyOf(entry), ChangeRows.Removed, Values(entry, x => x.CurrentValue, _ => true));
    }

    private static string ActionOf(EntityState state) => state switch
    { EntityState.Added => ChangeRows.Added, EntityState.Deleted => ChangeRows.Removed, _ => ChangeRows.Changed };

    // These tables hold only the present state. All others keep their rows: a revision, a decision or a receipt.
    private static bool HasOwnHistory(EntityEntry entry)
        => entry.Entity is not (SeriesRow or CompetitionRow or CompetitorRow or ParticipationRow or CategoryRuleRow);

    // The same text as the audit trail reader uses for the row (SqliteAuditTrailReader.IdentitySql).
    private static string KeyOf(EntityEntry entry) => entry.Entity is SeriesRow series ? SqliteSeriesFileSession.Key(series.Id)!
        : string.Join('/', entry.Metadata.FindPrimaryKey()!.Properties.Select(x => entry.Property(x.Name).CurrentValue switch
        {
            Guid id => SqliteSeriesFileSession.Key(id),
            var value => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)
        }));

    private static JsonObject? OldValues(EntityEntry entry) => HasOwnHistory(entry) || entry.State == EntityState.Added ? null
        : Values(entry, x => x.OriginalValue, x => entry.State == EntityState.Deleted || x.IsModified);

    private static JsonObject? NewValues(EntityEntry entry) => HasOwnHistory(entry) || entry.State == EntityState.Deleted ? null
        : Values(entry, x => x.CurrentValue, x => entry.State == EntityState.Added || x.IsModified);

    // Null when nothing is left to tell: the revision of the series rises with every change and is saved with the event.
    private static JsonObject? Values(EntityEntry entry, Func<PropertyEntry, object?> value, Func<PropertyEntry, bool> include)
    {
        var result = new JsonObject();
        foreach (var property in entry.Properties.Where(include))
        {
            var name = property.Metadata.Name;
            // Identifiers are the key of the record, and the *Key columns repeat another column in upper case.
            if (property.Metadata.IsKey() || name.EndsWith("Key", StringComparison.Ordinal)
                || name is nameof(SeriesRow.SingleRow) or nameof(SeriesRow.FormatId) or nameof(SeriesRow.Revision) or nameof(CompetitorRow.SeriesId))
            { continue; }
            result[name] = value(property) switch { null => null, Enum choice => choice.ToString(), var other => JsonSerializer.SerializeToNode(other) };
        }
        return result.Count == 0 ? null : result;
    }
}
