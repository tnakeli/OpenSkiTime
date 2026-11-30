# Backups of event series files

An event series is one SQLite `.ost` file that holds the competitors, start lists, raw timing input, timing audit and results. This page describes the online backup service (`SeriesBackupService` in `OpenSkiTime.Persistence`), how backup files are named and rotated, and why a live `.ost` file must never be copied by hand. Scheduling and screens that start a backup are separate work; the service exposes one call, `RequestAsync`.

## What a backup is

- A backup is a **standalone `.ost` file**: one consistent snapshot of the committed data, raw timing packets and timing audit, with no `-wal` or `-shm` sidecar. It opens like any series file (`SqliteSeriesFileStore.OpenAsync`).
- It is written with SQLite's backup API (the same `CopyDatabaseAsync` that serves **Backup / transfer** and the pre-upgrade copy), into a temporary file in the destination folder. The temporary copy is switched out of WAL mode (`journal_mode=DELETE`) and must pass the same format, schema and `integrity_check` verification as opening a file. Only then is it moved into place under its final name. The move never replaces an existing file. A copy that fails any step is deleted and never reported as a backup.
- The snapshot contains what was durably committed at one instant. Input still being received and not yet committed is not part of it; capture keeps saving it to the live file as usual.

## Capture is not interrupted

The service reads the live file through its own connection. It does **not** take the capture ownership lease or the session write lock at any time, so it never makes timing capture wait for backup I/O and capture never makes a backup request wait for a lock held by capture. The backup is one reader beside the writers, as WAL mode allows. It still shares the disk, so capture acknowledgements can be slower while a copy runs; the cost is measured, not assumed to be zero (see below). Before publishing, the service checks that the copy's own Series.Id is the series it named the folder after, and it reads that identity again for every backup, so a restore that replaces the source file is never filed under the old series.

One background job serves a series. A request made while a backup is already running does not start a second copy: all requests made during a run share one follow-up backup, which starts after the running one, so every caller gets a snapshot taken at or after its request. Cancelling a caller's wait does not stop the job for the others; disposing the service cancels the job and publishes nothing.

SQLite can refuse a copy as busy or locked, and storage can fail transiently. These failures are retried a bounded number of times (default 5 attempts, 250 ms apart) without affecting capture. Other failures, such as a missing destination, a denied permission or a failed verification, are reported immediately. A failed request leaves all earlier backups untouched and reports the error to the caller; it is never acknowledged as saved.

## Where backups go and how they are named

- Default destination: the local application data folder, `%LOCALAPPDATA%\OpenSkiTime\Backups` on Windows. The caller can supply another folder (`SeriesBackupOptions.DestinationRoot`); a supplied folder must already exist, the default is created on first use.
- Each series has its own subfolder named by the unique series identity (`Series.Id`, 32 hexadecimal digits), so backups of different series, or of a renamed or moved file, never mix.
- File name: `<series id>_<UTC yyyyMMddTHHmmssfff>Z.ost`. If that name is already taken, `-2`, `-3`, … is appended. An existing file is never overwritten.
- Windows limits full paths to 260 characters. A backup path is about 100 characters longer than its destination folder; choose a short custom folder.

## Retention

After a new backup is verified and published, the service prunes that series' folder, deterministically from the times in the file names (not file dates):

- keep the **12 newest** backups, and
- keep the **newest backup of each UTC hour** within the last 24 hours,
- delete the rest of the series' own backups.

The union is kept, so the newest backup is never deleted. Pruning never runs after a failed copy, so earlier valid backups survive any failure. **Only files that the service itself published are ever deleted:** a file must match the name pattern above for this series and carry the ownership marker `<backup name>.ost.owner`, which the service writes next to each verified backup and which records that exact file's size and file times, so a marker left behind by a deleted backup never makes a manual file restored under the same name deletable (a crash before the marker is written leaves a backup that is never pruned). A manual copy, even one named like a backup, other files, temporary files and other series' folders are never touched, and neither is the live series file. The backup just published is never pruned, even after the clock moved backwards. If retention or the marker fails after publication, the backup is still reported as successful (without pruned files) and is not retried. Do not delete a `.owner` file unless you want that backup kept for good.

## Manual copy safety

Never copy a live `.ost` file with Explorer, a script or file synchronisation software. While OpenSkiTime has a series open, recent changes can still be in the `-wal` file next to it, and a file copied without them silently lacks committed timing input. Copying the `.ost` and its `-wal` at different moments can produce a damaged or inconsistent file, and a synchronisation tool may copy half of a write. The `.ost.capture.lock` file is a lock, not data.

To copy a series by hand, close it in OpenSkiTime first (leave Timing, then close the series) so the files are complete, or use **Backup / transfer**. Prefer a service backup for anything taken while the series is open.

Restore by copying a backup file out of the Backups folder to a new name and opening it; never overwrite the live file while it is open.

## Privacy

A backup holds the complete personal race data of a series: competitor names, birth years, nations, FIS codes, start lists, results, raw timing input and audit history. Backups remain on this computer, in the local application data folder or the folder the operator chose; OpenSkiTime never uploads or sends them. Keep backup folders on trusted storage, delete them when the data is no longer needed, and treat them like the `.ost` file itself when sharing a computer or handing over a drive. Backups are not encrypted. Tests and documentation use synthetic data only.

## Measured capture latency

`SeriesBackupServiceTests.MeasuresCaptureAcknowledgementLatencyWithAndWithoutConcurrentBackups` appends 2 KB raw packets, each acknowledged only after its durable commit, first alone and then while backups run back to back. It prints the median, 95th and 99th percentile and maximum of both runs and their differences, and asserts only that every packet is durable and backups completed. Run it with `--output detailed` to see the figures. On the development machine the median was unchanged (about 9 ms with and without backups) while the slowest acknowledgements in the backup run were roughly 160 ms slower (maximum about 175 ms against 14 ms). Backups do add occasional acknowledgement delay. The test run back to back is a worst case: real backups are periodic. Review the figures on race-day hardware before choosing a schedule.
