# Series database and migration policy

Each event series is one portable SQLite `.ost` file. `SqliteSeriesFileStore.CreateAsync` creates the current EF model with `EnsureCreated`, installs the immutable-history triggers and the FIS points tables, records the current schema version and saves the series in a temporary file before publishing the new `.ost` file. Raw timing packets, timing audit, approved results and race-information revisions remain protected against SQL updates and deletes. The one exception is the [Ski-Alp-Pro test import](ski-alp-pro-import.md), which replaces a competition after saving a verified copy of the complete series: it drops the delete triggers and recreates them from their stored SQL inside its transaction, and commits only when the schema is unchanged. The application uses no EF migrations, migration history table or model snapshot; upgrades are explicit SQL steps described below.

## Schema versions

The schema version is stored in SQLite's `PRAGMA user_version`. The supported baseline is version 1: the schema of format marker `OpenSkiTime.Development/6`, the first schema released for real race use. Files saved before versions were recorded have `user_version` 0 and are treated as version 1; they open without being changed. The format marker `OpenSkiTime.Development/6` is now a fixed file-type marker (the `CK_Series_Format` check constraint contains it) and does not change with later versions.

`SeriesMigrations.All` lists the upgrades in order; entry *i* upgrades version `Baseline + i` to the next version, and `SeriesMigrations.Current` is the newest version.

**Adding a schema change.** In one commit:

1. Change the EF model, triggers or FIS points schema, so that new files get the new schema.
2. Append a `SeriesMigration` whose SQL turns a file of the previous version into exactly that schema. SQLite cannot alter every column in place; rebuild a table by creating the new table, copying the rows, dropping the old table and renaming, then recreate its indexes and triggers. The SQL runs with foreign key enforcement off.
3. Preserve raw timing input, audit history, approvals and timing-report revisions byte for byte. Never rewrite or drop history rows; history triggers are recreated, not removed.
4. Add a test that builds a file of the previous version, upgrades it and checks the data and the schema, and update this document and the changelog.

A change of the EF Core version that changes the generated table or index SQL also changes the schema and needs a migration (often only re-creating the affected objects).

## Opening and upgrading

Opening a file first checks it read-only: one `Series` row with the format marker, the version, and `PRAGMA integrity_check`. Then:

- **Current version.** The complete schema (every table, index and trigger with its SQL text, whitespace normalized) must equal the schema the current code creates, optionally with the `PdfFactory` extension table. A transferred file whose history triggers were removed, or that carries its own triggers, views, tables or indexes, is rejected unchanged.
- **Older supported version.** The file is upgraded before use. A complete copy is saved next to it as `<name>.v<version>-backup-<yyyyMMdd-HHmmss>.ost` through SQLite's backup API. All upgrade steps then run in one transaction that commits only if `PRAGMA foreign_key_check` finds no violation and the resulting schema equals the current schema exactly. If any step fails, nothing in the file changes and the backup copy is removed. The upgraded file is checked again before it is opened.
- **Newer version.** A file saved by a newer OpenSkiTime is rejected unchanged with a request to update the application.
- **Earlier development formats.** `OpenSkiTime.New/1` and `OpenSkiTime.Development/1` through `/5` files are rejected unchanged; they cannot be upgraded.

Opening never calls `EnsureCreated` or adds missing tables outside an upgrade. Connections use `PRAGMA trusted_schema=OFF`. Malformed JSON stored in a file is reported as a recoverable file error. No operator database is reset as an error-recovery action.

Tests cover creation with the current version, baseline files opening unchanged, rejection of newer, incompatible and tampered files without modification, a successful upgrade with backup and preserved data, a failed upgrade leaving the file unchanged without a backup, a missing upgrade step, backup/reopen, immutable history and interrupted-capture replay.

## JSON values and optional extensions

Capture session options are stored as JSON. Multi-device capture adds two optional fields, `Routes` (physical channel and ALGE Results device ID to timing position) and `ClockGroup` (sessions started together for one capture). Sessions without them keep their original channel mapping and clock context, so files without them open and replay unchanged; this needs no schema change. ALGE Results observations decode to the device clock time of day (`timestamp + timeOffset`) on the session device date instead of UTC. Elapsed times are unchanged, but displayed times of day in earlier files change accordingly; an unapproved timing report draft that recorded the former UTC A stamps must be reviewed again before approval. Approved XML revisions are immutable and unaffected. Adding an optional JSON field that older values may lack needs no migration; changing the meaning of stored JSON does.

Run 1 late entry adds the `AddLateEntry` change kind and an optional payload to the existing start plan JSON. Existing change values keep their numeric identifiers and omit the payload, preserving unchanged plans and their approved-result fingerprints. The competitor, participation, points provenance and plan update commit in one transaction using existing tables. Replay excludes late additions from the seeded draw, applies the saved changes in order and uses their entries to extend earlier queue decisions. No SQLite migration is required.

PDF Factory uses an optional extension table for embedded branding and generation receipts. Supported files without it open with defaults and are not modified by reading PDF settings. Only an explicit profile save or successful generation creates that extension transactionally; it does not change the schema version. See [PDF Factory storage](pdf-factory.md).

## Format history before versioning

Development formats before the baseline were not upgraded. Version 2 added competition course length. Version 3 removed local race codes and limited race types to FIS and Club. Version 4 added independently journalled B/hand capture and timing-report evidence, drafts and revisions. Version 5 added saved FIS points: `CompetitorFisPoints` (one JSON row per competitor, foreign key to `Competitors` with cascade delete) and `FisPointsLists` (identity, validity and penalty rules of each list the points came from). Version 6, the baseline, raised the limit of runs per competition from 9 to 99 and lets a start list cover all genders: the `Runs.Gender` column stores `Other` for the list of a Club race that holds every class.
