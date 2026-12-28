namespace OpenSkiTime.Persistence;

/// <summary>
/// One schema upgrade of an event series file from version <see cref="From"/> to <c>From + 1</c>. <see cref="Sql"/> runs
/// in the upgrade transaction with foreign key enforcement off, so it may rebuild tables (SQLite cannot alter every column
/// in place). It must leave the file with exactly the schema the next version creates, and it must preserve raw timing
/// input, audit history and approvals unchanged.
/// </summary>
internal sealed record SeriesMigration(int From, string Description, string Sql);

/// <summary>
/// Schema versions of event series files. The version is stored in SQLite's <c>user_version</c>; files written before
/// versioning began (user_version 0) are the release baseline. <see cref="SqliteSeriesFileStore.CreateAsync"/> always
/// creates the current schema directly; <see cref="SqliteSeriesFileStore.UpgradeAsync"/> brings older files to it with
/// <see cref="All"/>.
/// </summary>
internal static class SeriesMigrations
{
    /// <summary>The first supported release schema: format marker <c>OpenSkiTime.Development/6</c>.</summary>
    public const int Baseline = 1;

    /// <summary>
    /// Upgrades in order: entry i upgrades version Baseline + i. Append a migration whenever the EF model, the history
    /// triggers or the FIS points schema change, and change the code that creates new files in the same commit.
    /// </summary>
    public static readonly SeriesMigration[] All =
        [new(Baseline, "Competition announcements and clearing history", SqliteSeriesFileSession.AnnouncementSchema),
         new(2, "Live publication ledger", SqliteSeriesFileSession.LiveLedgerSchema),
         // No schema change: the raw timing journal may now hold framing marks (protocol suffixes +joined and +prior) that
         // an earlier version would read as unknown input and replay differently. The new version keeps those versions
         // from opening a file that may hold them; the upgrade itself changes nothing.
         new(3, "Timing journal framing marks", "SELECT 1"),
         // No schema change: a session may now be marked to recognize a printout of the device memory in the journal. An
         // earlier version ignores the mark and would time the printed records as new impulses.
         new(4, "Printed device memory in the timing journal", "SELECT 1"),
         new(5, "Command receipts and the change log", SqliteSeriesFileSession.ChangeLogSchema)];

    public static int Current => Baseline + All.Length;
}
