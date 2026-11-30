# SQLite WAL checkpoint investigation

Work order OST-0141 (issue #141, part 133-C). This is a research task: **no production code, SQLite setting or checkpointing behavior was changed.** `wal_autocheckpoint` keeps SQLite's default of 1000 pages, and nothing in `src/` calls `PRAGMA wal_checkpoint`. The benchmark and tests that back this document live in `tests/OpenSkiTime.Tests/` (`WalCheckpointLab.cs`, `WalCheckpointTests.cs`).

## Summary and recommendation

- Every OpenSkiTime database connection is short-lived. No connection stays open between operations, so the `-wal` file is normally removed by SQLite itself when the last read-write connection closes, and the WAL is small.
- The WAL can only grow past the automatic checkpoint threshold while a connection holds an old read snapshot. In the measured workload a read connection that overlaps most of the time raised the WAL maximum from about 0.3 MiB to about 2.5 MiB. That is small, bounded by the length of the read, and not a risk to capture.
- Background `PASSIVE` checkpoints every 30 s showed no latency effect in the paired run below (a tail difference in an earlier run is inconclusive), produced no `SQLITE_BUSY` and did not make the WAL smaller in any scenario. When a read snapshot overlapped, they were incomplete (542 frames left in the run below) and so did not help exactly when the WAL was largest.
- **Recommendation: do not add background checkpointing or lower `wal_autocheckpoint`.** The measurements show no problem for it to solve. The real exposure is not WAL size but manual copying of an open `.ost` file (see [below](#copying-an-open-ost-file)); that is a documentation and operator matter, addressed in [development-database-policy.md](development-database-policy.md#copying-a-series-file). If the maintainer later wants a smaller WAL after a race, the only option worth a follow-up work order is a `TRUNCATE` checkpoint **after safe close** (see [Safe-close TRUNCATE](#safe-close-truncate)), and even that is mostly redundant because SQLite already removes the WAL when the last read-write connection closes (not when a read-only audit reader closes last). Any follow-up needs separate maintainer approval.

## Verified connection lifetimes

All connections are created with `Pooling = false`, `DefaultTimeout = 5` (a 5 s busy timeout) and foreign keys on (`SqliteSeriesFileStore.ConnectionString`). Because pooling is off, closing a connection really closes the SQLite handle, and the last close of a WAL database by a read-write connection checkpoints it and deletes the `-wal` and `-shm` files (a read-only connection closing last cannot). Read-write contexts come from `SqliteSeriesFileStore.NewContextAsync`, which opens the connection and runs `PRAGMA journal_mode=WAL`, `synchronous=FULL`, `foreign_keys=ON` and `trusted_schema=OFF`.

| Path | Connection lifetime |
|---|---|
| `TimingStore.TimingWriteAsync` (capture append, close, decisions) | One context per write: `NewContextAsync`, explicit transaction, `SaveChanges`, commit, dispose. Writes serialize on the store's `_write` semaphore. Acknowledged only after commit with `synchronous=FULL`. |
| `TimingStore.ReadTimingAsync`, `ReadSkiAlpProReplacementAsync` | One read-write context with a **deferred transaction**: a read snapshot held for the whole read (raw packets, audit, forerunners). Not serialized on `_write`, so it overlaps capture writes. |
| Other stores (`CompetitorDeskStore`, `DeskBatchStore`, `ImportStore`, `RaceInformationStore`, `ResultStore`, `StartListStore`, `TimingReportStore`, `AuxiliaryTimingStore`) | One short-lived context per operation. |
| `SqliteSeriesFileStore.OpenAsync` | `VerifyFormatAsync` opens a read-only connection and closes it; an upgrade opens a second connection after `CopyDatabaseAsync` (backup API, two connections) has finished. The session itself holds **no** connection. |
| `SqliteSeriesFileStore.BackupFileAsync` (Backup / transfer) | A read-only source connection and a destination connection through the SQLite backup API; the copy is set to `journal_mode=DELETE` so it is one file. |
| `SqliteAuditTrailReader` | Read-only connections; `ReadSummaryAsync` holds a deferred transaction. `CreateSupportSnapshotAsync` keeps its `check` connection open while `BackupFileAsync` opens two more. |
| `PdfFactoryStore`, `SkiAlpProFileReader` | Short read-only (or other-file) connections. |

**Overlapping connections.** Several kinds exist:

1. **Independent read beside a capture write.** In one process, `ReadTimingAsync` is not serialized on `_write`, so it can run while a capture write commits. Each has its own connection; SQLite WAL lets them proceed together, and the read pins the snapshot it started with.
2. **Nested connections in one operation.** Some write contexts open a second connection while the outer write connection is still open (and its transaction possibly started), because the nested read calls `ReadTimingAsync` instead of using the outer context. Representative paths: `StartListStore.SaveStartListAsync` (derived start list, `ReadTimingAsync(timingSourceId)` inside `WriteDeskAsync`) and `ResultStore` approval (`ReadTimingAsync` for the first and second run inside `WriteDeskAsync`). The nested read holds its own deferred snapshot while the outer write connection is open. The outer operation is one of the session's serialized writes, so this overlap lasts only for that operation, but it is a real two-connection overlap and the benchmark does not drive these store paths.
3. **Independent audit reads.** `SqliteAuditTrailReader` opens its own read-only connections on a file path, so it can read while the application captures. The benchmark's overlapping reader is modeled on this: a **read-only** connection that holds a deferred snapshot. Because it is read-only it cannot checkpoint or remove the WAL when it closes (`WalSurvivesWhenAReadOnlyAuditConnectionClosesLast`).

Paths that look like overlap but differ:

- **Backup / transfer inside the application.** The ordinary desktop command calls `SeriesWorkspace.BackupAsync`, then the session's `BackupAsync`, which takes the session's `_write` semaphore around `BackupFileAsync`. That semaphore is **session-local**: it serializes the backup with capture writes of the same session and process only. It is not the cross-process capture lease and does not exclude a capture writer in another process. Capture exclusion across processes is the job of the capture lease (a separate `<name>.ost.capture.lock` file opened with `FileShare.None`, not a SQLite connection, and it does not affect the WAL). The backup reads through two SQLite connections via the backup API and is safe next to a concurrent writer, but while it runs it is an overlapping reader on the file. The benchmark did not drive the backup API or another process.
- **Support snapshot.** `CreateSupportSnapshotAsync` takes the capture lease and refuses to proceed during capture, so it does not overlap a capturing instance.

No path keeps a connection open across user operations, and the capture lease does not hold one. `DisposeAsync` of a series session only blocks when a capture lease is still active.

This audit was done by reading the persistence code; the deterministic tests below reproduce the same connection pattern on a synthetic database rather than driving every store.

## Method

`WalCheckpointLab` opens connections exactly like production (no pooling, 5 s timeout, WAL, `synchronous=FULL`, foreign keys) on a table of 1 KiB synthetic raw packets.

**Deterministic tests** (always run, a few seconds in total, no wall-clock cadence):

- `DefaultAutoCheckpointIsOneThousandPagesAndStaysUnchanged`
- `WalGrowsPastTheAutoCheckpointThresholdWhileAnOverlappingConnectionHoldsASnapshot`: the same 6,000 rows leave a WAL of about 4 MiB (the 1000-page threshold) without a reader and about 9.2 MiB, still growing, with a reader snapshot.
- `PassiveCheckpointIsIncompleteWhileAReaderSnapshotIsOpenAndWritesContinue`: with an open reader snapshot and a second connection holding an uncommitted write transaction, `PASSIVE` returns without Busy and leaves frames behind; it stays incomplete after the writer commits, does not block a further write, and completes once the reader ends.
- `PassiveCheckpointCompletesWithoutReadersAndDoesNotShrinkTheWalFile`
- `TruncateCheckpointIsBlockedByAReaderSnapshotAndEmptiesTheWalOnceNothingConflicts` and `TruncateCheckpointIsBlockedByAnOpenWriteTransaction`
- `TruncateAfterSafeCloseOfReaderAndWriterHandlesEmptiesTheWal`: the reader snapshot and writer transaction end and their handles close before TRUNCATE succeeds.
- `ClosingTheLastShortLivedConnectionCheckpointsAndRemovesTheWal`, `WalRemainsWhileAnyOtherConnectionStaysOpen`, `WalSurvivesWhenAReadOnlyAuditConnectionClosesLast` (a read-only reader that closes last leaves the `-wal` file behind)
- `CopyingTheDatabaseFileWhileOpenLosesRowsThatLiveOnlyInTheWal`

**Benchmark** (`WalCheckpointBenchmarkTests`, skipped unless opted in). Two capture channels, A and B, each append one packet roughly every 50 ms through a fresh short-lived connection, serialized on a write gate like `TimingStore._write` (about 32 acknowledged writes/s in total, well above a real race rate of a few per second). One reader at a time opens a **read-only** connection (like `SqliteAuditTrailReader`; a read-write replay connection would behave differently when it closes last) and holds a read snapshot. Scenario pairs run back to back and alternate which side goes first. An optional task opens its own connection every 30 s and runs `PRAGMA wal_checkpoint(PASSIVE)`. The WAL file size is sampled every second. Scenarios, each 90 s (the benchmark does not drive the nested store paths, the backup API or a second process):

| Scenario | Reader | Checkpoint | Commit delay |
|---|---|---|---|
| `baseline`, `passive-30s` | 2 s snapshot every 5 s | none / PASSIVE every 30 s | none |
| `baseline-slow`, `passive-30s-slow` | same | none / PASSIVE every 30 s | +40 ms before commit |
| `baseline-longread`, `passive-30s-longread` | 12 s snapshot, repeated at once (a snapshot is almost always open) | none / PASSIVE every 30 s | none |

**Slow storage is simulated, not measured.** A managed test cannot slow `fsync`, so "slow" adds 40 ms inside the write transaction before commit, which holds the write lock as a slow flush would. It does not slow the checkpoint itself. To measure real slow storage, point the benchmark at it (below).

### Reproducing

In PowerShell:

```powershell
dotnet test tests/OpenSkiTime.Tests -c Release --filter-class "*WalCheckpointTests*"
$env:OPENSKITIME_WAL_BENCHMARK = '1'
dotnet test tests/OpenSkiTime.Tests -c Release --filter-class "*WalCheckpointBenchmarkTests*"
```

The benchmark takes about 9 minutes with the defaults. Optional environment variables: `OPENSKITIME_WAL_BENCHMARK_SECONDS` (per scenario, default 90), `OPENSKITIME_WAL_BENCHMARK_INTERVAL` (PASSIVE interval in seconds, default 30), `OPENSKITIME_WAL_BENCHMARK_SLOW_MS` (default 40), `OPENSKITIME_WAL_BENCHMARK_DIR` (an existing folder on the storage to test, for example a USB stick; a temporary subfolder is created and removed) and `OPENSKITIME_WAL_BENCHMARK_REPORT` (file that receives the table). The test output also prints the table. The benchmark asserts only that every acknowledged write is in the database; the numbers are for people to read.

## Measured results

One run on the development VM (Windows 11, local virtual disk, .NET 10, SQLite as bundled with Microsoft.Data.Sqlite), 90 s per scenario, 30 s PASSIVE cadence. Single runs; the latency figures vary between runs, so differences of a few milliseconds are not significant.

| Scenario | Acked | Ack p50 ms | Ack p99 ms | Ack max ms | Acks >250 ms | BUSY errors | WAL max KiB | WAL mean KiB | PASSIVE runs | Incomplete | Frames left | PASSIVE BUSY |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| baseline | 2778 | 9.6 | 26.6 | 166.4 | 0 | 0 | 305 | 41 | 0 | 0 | 0 | 0 |
| passive-30s | 2838 | 10.0 | 25.4 | 165.5 | 0 | 0 | 317 | 43 | 2 | 0 | 0 | 0 |
| passive-30s-slow | 1429 | 74.3 | 102.5 | 238.9 | 0 | 0 | 152 | 21 | 2 | 0 | 0 | 0 |
| baseline-slow | 1431 | 73.7 | 102.0 | 108.7 | 0 | 0 | 156 | 20 | 0 | 0 | 0 | 0 |
| baseline-longread | 2955 | 5.3 | 19.2 | 29.6 | 0 | 0 | 2518 | 1151 | 0 | 0 | 0 | 0 |
| passive-30s-longread | 2934 | 5.4 | 18.6 | 26.4 | 0 | 0 | 2518 | 1152 | 2 | 2 | 542 | 0 |

(Acknowledgement latency is the time from the start of the write, including opening the connection and running the pragmas, to the end of the commit and the disposal of the connection. "Frames left" is the sum over the PASSIVE runs of log frames minus checkpointed frames. Rows are in execution order: each baseline/PASSIVE pair ran back to back and the order alternated between pairs. The overlapping reader is a read-only connection, like the audit reader.)

## Findings

**WAL size.** With the default automatic checkpoint (1000 pages, about 4 MiB), the WAL stays far below the threshold at race-like write rates: 0.15–0.3 MiB while only short reads overlap. It grew to about 2.5 MiB in the long-read scenario, where a read snapshot is almost always open and the WAL cannot restart. It never reached the threshold within 90 s. When the last read-write connection closes it is removed; when a read-only reader closes last it is left behind (see Safe-close TRUNCATE). The deterministic test shows that with a pinned snapshot the WAL does pass the threshold (about 9.2 MiB against about 4 MiB after 6,000 rows) and keeps growing until the snapshot ends.

**Capture acknowledgement latency.** In this run, with the scenario pairs alternating order, periodic PASSIVE checkpoints made no measurable difference to p50 or p99 latency in any scenario (for example baseline 9.6/26.6 ms against passive-30s 10.0/25.4 ms, and baseline-longread 5.3/19.2 ms against passive-30s-longread 5.4/18.6 ms). The measured interval covers the whole write, including opening the connection, the pragmas, the commit **and the disposal of the connection**; a checkpoint effect on later writes or on connection disposal would be inside it. An earlier run, before the reader was changed to a read-only audit connection and the pair order alternated, showed p99 324 ms with 63 acknowledgements above 250 ms in `baseline-longread` against 19.9 ms and none in `passive-30s-longread`. That tail did not reproduce in this run, and the baseline has no checkpoint task, but one unexplained tail difference cannot prove that PASSIVE has no effect: treat the longread tail comparison as **inconclusive** rather than as a result. A conclusive answer needs repeated paired runs, ideally with checkpoint timestamps logged next to slow acknowledgements, and real slow storage. PASSIVE runs were never reported Busy and no BUSY/LOCKED error occurred (the benchmark counts a returned Busy flag and thrown BUSY/LOCKED errors, including during checkpoint connection setup, separately from incomplete checkpoints with known frame counts). Simulated slow commits dominate latency (p50 about 74 ms for a 40 ms delay), halve the write count, and behave the same with and without PASSIVE.

**Busy and lock behavior.** No write or PASSIVE checkpoint hit `SQLITE_BUSY`. PASSIVE does not take the write lock, so it never makes a writer wait, and a PASSIVE checkpoint never waits on a reader or writer: it checkpoints as far as it can and reports the rest. With the 5 s busy timeout, writers would wait up to 5 s before an error. That limit was not approached; simulated slow commits did not cause busy errors because writers on the application side serialize on `_write`. Cross-process contention (two instances writing) is prevented by the capture lease and was not benchmarked.

**Incomplete PASSIVE checkpoints.** A checkpoint cannot move frames beyond the oldest reader snapshot. In `passive-30s-longread` both PASSIVE runs were incomplete (542 frames left in total) and the WAL maximum was unchanged from the baseline. In the other scenarios the 2 s snapshots did not coincide with a checkpoint, so all PASSIVE runs completed. The deterministic test reproduces the incomplete case reliably: with a reader snapshot open and writes from A and B continuing, `PASSIVE` leaves frames in the WAL and does not block the next write; once the reader ends, the next `PASSIVE` completes. A completed PASSIVE checkpoint also does not shrink the `-wal` file; it only allows reuse.

**What PASSIVE would buy.** Frames are moved into the main `.ost` file sooner, so the main file alone holds more of the data. This does not make copying an open file safe (below), and the WAL is already small.

## Safe-close TRUNCATE

`PRAGMA wal_checkpoint(TRUNCATE)` waits for readers and writers, then empties the WAL file. The tests show it is reported busy while a reader snapshot or an uncommitted write transaction is open (`TruncateCheckpointIsBlockedByAReaderSnapshot...`, `TruncateCheckpointIsBlockedByAnOpenWriteTransaction`), and empties the WAL to 0 bytes once the reader and writer have ended and their handles are closed (`TruncateAfterSafeCloseOfReaderAndWriterHandlesEmptiesTheWal`). Therefore it is only appropriate **after a safe close**: no capture lease held, no pending capture queue (the series close already requires capture to drain), no read snapshot, no open write transaction, and no other process (support snapshot, Backup / transfer) with a connection to the file. It must never be run during capture, and it must treat busy as "skip", never as an error that blocks closing the series.

It would add little when every connection is read-write: because of `Pooling = false`, SQLite already checkpoints and deletes the WAL when the last connection closes (`ClosingTheLastShortLivedConnectionCheckpointsAndRemovesTheWal`). That claim is qualified: if the **last** connection to close is read-only, such as an independent audit reader (`SqliteAuditTrailReader`) outliving the capture writes, SQLite cannot checkpoint or delete the WAL and the `-wal` file stays behind until a later read-write open and close (`WalSurvivesWhenAReadOnlyAuditConnectionClosesLast`; the benchmark's reader is read-only for this reason). So a leftover `-wal` after a series is closed is possible without any fault, which is one more reason the policy tells operators to look for it before copying a closed file. In that case a read-write open followed by a safe-close `TRUNCATE` (or simply the next normal close) is what cleans up; `TruncateAfterSafeCloseOfReaderAndWriterHandlesEmptiesTheWal` shows the sequence with the peer reader and writer handles actually closed first, with one connection kept open so that the WAL is still non-empty before the TRUNCATE. When that connection is the only one left, the final close would also remove the WAL; the test reports the WAL size before and after separately. This is analysis; nothing was added to production.

## Copying an open .ost file

While a series is open, committed rows can live only in the `-wal` file; a test copies just the `.ost` of a database with an open connection and finds the copy missing the committed rows. A manual copy of an open `.ost` file is therefore **neither consistent nor bounded in staleness**. Background PASSIVE checkpoints would not change that: a PASSIVE run may be incomplete, and the copy can happen at any moment between runs or during a write. Use **Backup / transfer** (SQLite backup API, consistent single-file copy), or copy the file only when it is closed and no `-wal` file remains. See [development-database-policy.md](development-database-policy.md#copying-a-series-file) and [timing.md](timing.md).

## Limits of this investigation

- The VM disk is not slow storage. Run the benchmark with `OPENSKITIME_WAL_BENCHMARK_DIR` on a USB stick or constrained disk before drawing conclusions about slow media; the simulated delay does not slow checkpoints.
- Write rates are higher than a real race, the workload is synthetic (a single raw-packet table, not the full EF Core model), and each figure comes from one 90 s run.
- Multi-process contention and EF Core overhead were not measured.

## Decision for the maintainer

Accept the measurements and close the topic with no production change (recommended), or approve a follow-up work order for one of: a safe-close `TRUNCATE`, or a background `PASSIVE` checkpoint. The measurements here do not justify either; the second would only have value together with real slow-storage numbers.
