# Series database and migration policy

Only redundant, positively identified Timy USB running-time displays are diagnostics. The journal preserves every timing input, including duplicate or malformed records and the clock evidence needed to reproduce decisions. Older display rows remain protected and replay normally.

Removing two 8 MiB synthetic custom PDFs left 5,468 reusable 4 KiB pages (about 21.4 MiB) in a test file. Releasing a document does not shrink the SQLite file by itself. On Windows, a background worker takes the exclusive capture lease on close, verifies the original file instance, current format and series identity, and runs an in-place SQLite `VACUUM` if at least 1 MiB is free and either more than 10% of pages or at least 4 MiB are free. It skips busy files, files with multiple hard links and files without a verifiable filesystem identity and never converts a file or removes journal rows. If maintenance fails, SQLite can reuse the free pages normally.

Each event series is one portable SQLite `.ost` file. `SqliteSeriesFileStore.CreateAsync` creates the current EF model with `EnsureCreated`, installs the immutable-history triggers, the FIS points tables and the change log, records the current schema version and saves the series, its first competitions and its categories in a temporary file before publishing the new `.ost` file. A new series therefore exists whole or not at all. Raw timing packets, timing audit, approved results and race-information revisions remain protected against SQL updates and deletes. The one exception is the [Ski-Alp-Pro test import](ski-alp-pro-import.md), which replaces a competition after saving a verified copy of the complete series: it drops the delete triggers and recreates them from their stored SQL inside its transaction, and commits only when the schema is unchanged. It never touches the change log, which only gets the record of the import. The application uses no EF migrations, migration history table or model snapshot; upgrades are explicit SQL steps described below.

## Schema versions

The schema version is stored in SQLite's `PRAGMA user_version`. The supported baseline is version 1: the schema of format marker `OpenSkiTime.Development/6`, the first schema released for real race use. Files saved before versions were recorded have `user_version` 0 and are treated as version 1; they upgrade from version 1. The format marker `OpenSkiTime.Development/6` is now a fixed file-type marker (the `CK_Series_Format` check constraint contains it) and does not change with later versions.

`SeriesMigrations.All` lists the upgrades in order; entry *i* upgrades version `Baseline + i` to the next version, and `SeriesMigrations.Current` is the newest version.

**Adding a schema change.** In one commit:

1. Change the EF model, triggers or FIS points schema, so that new files get the new schema.
2. Append a `SeriesMigration` whose SQL turns a file of the previous version into exactly that schema. SQLite cannot alter every column in place; rebuild a table by creating the new table, copying the rows, dropping the old table and renaming, then recreate its indexes and triggers. The SQL runs with foreign key enforcement off.
3. Preserve raw timing input, audit history, approvals and timing-report revisions byte for byte. Never rewrite or drop history rows; history triggers are recreated, not removed.
4. Add a test that builds a file of the previous version, upgrades it and checks the data and the schema, and update this document and the changelog.

A change of the EF Core version that changes the generated table or index SQL also changes the schema and needs a migration (often only re-creating the affected objects).

Version 2 adds the competition announcement and clearing tables and their indexes and triggers. Posts store the competition, plain text, operator and UTC ticks. Clears reference their posts and record the operator, UTC ticks and whether the action cleared all active posts. The rows are append-only and trigger-protected. Posting and clearing use a writer transaction so the active limit and audit history are enforced together. Announcement writes share the timing writer lock. When capture is active, only the session that owns the capture lease can write announcements. The v1 upgrade only adds schema objects and preserves existing race and timing data.

Version 3 adds the live publication ledger. Each row binds a publisher session to a competition and records the last reserved pre-draw sequence, the first-run-published marker and any retained transition snapshot. Desktop commits the ledger through a private current-user pipe before the worker uploads. Cloud session credentials remain in Windows Credential Manager. A resumed credential without a ledger row is classified as published on its first ledger transaction, including credentials from version 2 files. An unused session created after the upgrade can publish pre-draw after reserving a sequence.

Version 4 changes no schema. The raw timing journal may hold framing marks on a packet's protocol: `+joined` (a Timy USB connection that joined the shared helper inside a device line; the start of the packet completes a line begun before the capture) and `+prior` (input received while the previous run was still active, journalled in the next run because the run change was waiting for storage). The bytes stay unchanged; the marks tell how they are replayed. A version that does not know the marks would replay such packets differently, so the version number keeps earlier releases (0.6.5 and before) from opening the file. The v3 upgrade only records the new version, after the usual backup copy.

Version 5 changes no schema either. The options of a capture session may hold `RecognizesDeviceMemory`: a printout of the device memory in the raw timing journal is then recognized in replay, and its stored records are not new impulses. An earlier version (0.7.2 and before) ignores the option and would time every printed record, so the version number keeps it from opening the file. Sessions without the option replay as they were recorded. The v4 upgrade only records the new version, after the usual backup copy.

Version 6 adds the change log: `CommandReceipts` (one row for each request to change the race) and `ChangeLog` (its events), with their indexes and triggers. Both are append-only. A request has at most one `Committed` event, and the database accepts only one open send of the same content. The tables hold the identifiers of race data as values without foreign keys, because the history outlives what it tells about. The v5 upgrade only adds these objects: earlier changes have no record. [Audit trail](audit-trail.md) describes the contents.

## Opening and upgrading

Opening a file first checks it read-only: one `Series` row with the format marker, the version, and `PRAGMA integrity_check`. Then:

- **Current version.** The complete schema (every table, index and trigger with its SQL text, whitespace normalized) must equal the schema the current code creates, optionally with the `PdfFactory` extension table. A transferred file whose history triggers were removed, or that carries its own triggers, views, tables or indexes, is rejected unchanged.
- **Older supported version.** `OpenAsync` refuses the file with `SeriesUpgradeRequiredException`, and the application asks the operator before it calls `UpgradeAsync`. The upgrade takes the capture lock of the file for its whole duration, from before the backup copy to the end of the transaction, and stops without changes when another window receives times for the file. A complete copy is saved next to it as `<name>.v<version>-backup-<yyyyMMdd-HHmmss>.ost` through SQLite's backup API. All upgrade steps then run in one transaction that commits only if `PRAGMA foreign_key_check` finds no violation and the resulting schema equals the current schema exactly. If any step fails, nothing in the file changes and the backup copy is removed. The upgraded file is checked again before it is opened. Another window that already had the file open cannot save to it any more: every write checks the version in its own transaction. A version older than that check cannot be made to do so, which is why the question asks the operator to close other windows first.
- **Newer version.** A file saved by a newer OpenSkiTime is rejected unchanged with a request to update the application.
- **Earlier development formats.** `OpenSkiTime.New/1` and `OpenSkiTime.Development/1` through `/5` files are rejected unchanged; they cannot be upgraded.

Opening never calls `EnsureCreated` or adds missing tables outside an upgrade. Connections use `PRAGMA trusted_schema=OFF`. Malformed JSON stored in a file is reported as a recoverable file error. No operator database is reset as an error-recovery action.

Tests cover creation with the current version, baseline files upgrading with a backup, rejection of newer, incompatible and tampered files without modification, a successful upgrade with backup and preserved data, a failed upgrade leaving the file unchanged without a backup, a missing upgrade step, an upgrade that is interrupted at each write, a file that another window is using, backup/reopen, immutable history and interrupted-capture replay. The files in `tests/OpenSkiTime.Tests/Fixtures/older-versions/` were made with the real earlier versions (0.7.2 and the last commit before version 6), with and without the PDF table.

## Writes

Every write of the open file goes through `WriteAsync` in `ChangeLogStore.cs`: one transaction that takes the writer lock before its first read, checks the version of the file, and reports a conflict or a storage error in one way. A change of the race goes through `ChangeAsync`, which also

- needs a `CommandContext`: who asked for the change, where and when;
- asks `CapturePermissions` whether the change is allowed while times are received;
- saves the receipt and the `Committed` event in the transaction of the change.

`SeriesDbContext` collects the changed rows itself. SQL that passes the change tracker must name its rows with `Log?.Add`. `ChangeLogTests` calls every method that takes a `CommandContext`, makes the record fail and checks that nothing was saved. A new method that is missing from the test fails it.

Input received from timing devices, automatic assignments and the bookkeeping of a capture are not requests and use `WriteAsync` alone.

## JSON values and optional extensions

Capture session options are stored as JSON. Multi-device capture adds two optional fields, `Routes` (physical channel and ALGE Results device ID to timing position) and `ClockGroup` (sessions started together for one capture). Sessions without them keep their original channel mapping and clock context, so files without them open and replay unchanged; this needs no schema change. ALGE Results observations decode to the device clock time of day (`timestamp + timeOffset`) on the session device date instead of UTC. Elapsed times are unchanged, but displayed times of day in earlier files change accordingly; an unapproved timing report draft that recorded the former UTC A stamps must be reviewed again before approval. Approved XML revisions are immutable and unaffected. Adding an optional JSON field that older values may lack needs no migration; changing the meaning of stored JSON does.

Run 1 late entry adds the `AddLateEntry` change kind and an optional payload to the existing start plan JSON. Existing change values keep their numeric identifiers and omit the payload, preserving unchanged plans and their approved-result fingerprints. The competitor, participation, points provenance and plan update commit in one transaction using existing tables. Replay excludes late additions from the seeded draw, applies the saved changes in order and uses their entries to extend earlier queue decisions. No SQLite migration is required.

Custom PDFs in PDF Factory use the optional `PdfFactory` extension, not a schema version: `custom/{id}` (metadata), `customdata/{id}` (the exact bytes as base64 JSON with the hash in the metadata) and `live/custom/{id}` (the Live selection) rows of that table, always written or deleted in one transaction. Files without the table, or without custom rows, open unchanged and are never written by opening or reading; the first custom PDF, profile or Live save creates the table transactionally. The stored SHA-256 and length are verified on every read, so a damaged or hand-edited PDF row is refused (the schema check still compares the table definition only). Removing a competition deletes the custom PDFs scoped to it in the same transaction. A series holds at most 40 custom PDFs of at most 10 MiB each. Backup / transfer copies the whole file, so the bytes and metadata travel unchanged. Because no schema changes, there is no `SeriesMigrations` step; `CustomPdfTests` cover files with and without the table, reopen and backup after the source file is deleted, tampering and rollback of rejected input.

PDF Factory uses an optional extension table for embedded branding and generation receipts. Supported files without it open with defaults and are not modified by reading PDF settings. Only an explicit profile save or successful generation creates that extension transactionally; it does not change the schema version. See [PDF Factory storage](pdf-factory.md).

## Format history before versioning

Development formats before the baseline were not upgraded. Version 2 added competition course length. Version 3 removed local race codes and limited race types to FIS and Club. Version 4 added independently journalled B/hand capture and timing-report evidence, drafts and revisions. Version 5 added saved FIS points: `CompetitorFisPoints` (one JSON row per competitor, foreign key to `Competitors` with cascade delete) and `FisPointsLists` (identity, validity and penalty rules of each list the points came from). Version 6, the baseline, raised the limit of runs per competition from 9 to 99 and lets a start list cover all genders: the `Runs.Gender` column stores `Other` for the list of a Club race that holds every class.

## Copying a series file

The application opens each `.ost` file in SQLite WAL mode. While a series is open, or while the application has just stopped abnormally, committed rows can exist only in the side file `<name>.ost-wal`, and the main `.ost` file is not a complete database on its own. Manually copying an open `.ost` file (with Explorer, `copy`, a sync client or a backup tool) is therefore neither consistent nor bounded in staleness: the copy can lack committed rows, including raw timing input, for an unpredictable length of time, and a copy of the `.ost` without its `-wal` file can miss data that the original contains. Do not use such a copy as a transfer or backup.

- **Backup / transfer** is the supported way to copy an open series. It uses SQLite's backup API, produces a consistent single-file copy including the committed data, raw input and audit history, and verifies it.
- **Automatic backups** use the online backup service to make verified copies while capture continues. See [Online backups](backups.md) for scheduling, retention and restore.
- A **closed file** may be copied manually only when no OpenSkiTime process has it open and no `-wal` or `-shm` file remains next to it. A normal close usually removes them, but not always: if the last connection to close was read-only (for example an independent audit reader), SQLite leaves the `-wal` file behind until the next read-write open and close, so check for it rather than assuming.
- Do not copy, move or delete the `-wal` and `-shm` files of an open or unexpectedly stopped series; open it with OpenSkiTime again so that SQLite can recover them.

The measurements behind this guidance, and the evaluation of background checkpointing, are in [SQLite WAL checkpoint investigation](sqlite-wal-checkpoint-investigation.md).

## Timing reads inside write transactions

Every write (`WriteAsync`) opens its transaction with `BeginTransactionAsync`, which Microsoft.Data.Sqlite starts as `BEGIN IMMEDIATE`. The writer lock is therefore taken before the first read: no other connection or process can commit between the validation reads and the commit, and the transaction's reads and writes share one snapshot. (A second writer waits and then fails with a busy error; WAL readers are not blocked and see the last commit.) The public `ReadTimingAsync` and `ReadAuxiliaryTimingAsync` open their own connection with a deferred read transaction, so called from inside such a transaction they would use an independent snapshot that does not contain the outer transaction's uncommitted changes.

Every nested read now goes through the outer `SeriesDbContext` and its transaction, using the internal `ReadTimingAsync(SeriesDbContext, …)` and `ReadAuxiliaryTimingAsync(SeriesDbContext, …)`. These helpers use `AsNoTracking()` for every query, so rows the outer transaction tracks and mutates (for example `StartListRow.StartedAt`) are neither replaced nor put in conflict. The public methods wrap the same helpers, so their results are unchanged. Per call site:

| Call site | Analysis | Result |
| --- | --- | --- |
| `SaveStartListAsync` (`HasCapturedSourceAsync` and the input-version check) | Decides whether the next start list may be built from the run before. Reads precede any outer change; the writer lock excludes a concurrent Backup / transfer commit. | Read through the outer context. |
| `MarkRunStartedAsync` (`ValidateTimingSourceAsync`) | Validates the source timing version, then sets `StartedAt` on the tracked row. | Read through the outer context; the tracked row is untouched by the `AsNoTracking` read. |
| `HasCapturedSourceAsync`, `ValidateTimingSourceAsync` | Shared by the two callers above and by `BeginCaptureCoreAsync`. | Take the caller's context. |
| `ApproveResultAsync` | The source fingerprint and the stopped-capture checks must describe the same data that is approved. | Read first and second run through the outer context. |
| `ApproveTimingReportAsync` | Compares the report fingerprint with the timing of the latest start lists, which the transaction tracks. | Read through the outer context with `AsNoTracking()`. |
| `VerifyReportEvidenceAsync` | Auxiliary evidence is compared with the same transaction's report. | `ReadAuxiliaryTimingAsync` through the outer context. |
| `BeginCaptureCoreAsync` | Decides training versus real input before the new capture rows are added; the capture lease excludes another capturing process, the writer lock any other writer. | Read through the outer context, so a later reordering that adds rows first still validates against them. |
| `SetTrainingAsideAsync` | Refuses when real input exists, then adds a new start-list revision. | Read through the outer context. |
| `LateEntryStore.AddLateCompetitorAsync` | Without an in-memory snapshot, restores timing to validate the late position while the tracked `StartListRow` is open; the reads precede any flush. | Read through the outer context with `AsNoTracking()`. |

No path was found where today's order let a concurrent writer change the data between validation and commit, because of the writer lock above; the change keeps behavior identical for the current order, removes the extra connection per validation and makes the validated state exactly the committed state (including the transaction's own pending rows). Short-lived connections, `synchronous=FULL`, capture lease semantics and the `.ost` schema are unchanged. `NestedTimingReadSnapshotTests` covers the writer lock, the helper staying on its transaction snapshot while a second connection sees a later capture commit, and the helper seeing the outer transaction's uncommitted change without overwriting a tracked row.
