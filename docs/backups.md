# Online backups

OpenSkiTime writes verified, standalone backups of an open series while timing capture continues.

## Automatic backups

Automatic backups are enabled by default. Change the destination or turn them off under **Settings → Backups**, then select **Save backup settings**. The settings stay on this computer when you transfer a series. If the file was opened with backups off, enabling them requests a backup to cover any changes made while they were off.

OpenSkiTime checks for committed changes every five minutes and skips the scheduled copy if the open series is unchanged. Creating a series counts as a change. Moving to another run, approving results or the timing report, and closing or switching away from a series also request a backup. Overlapping requests share one follow-up to the copy in progress.

The status bar shows the last successful automatic backup for the open series during this session. A failure appears in the status bar and timing capture continues. **Backup overdue** appears ten minutes after changes are detected if a backup has yet to succeed. When you enable backups on an open series, the backup requested to cover possible changes while backups were off has the same ten-minute deadline. A successful retry clears the failure and overdue warning. If the destination is unavailable, check the folder, permissions and free space. You can save a corrected destination in **Settings → Backups**.

Closing drains timing writes, then gives the automatic backup and its SQLite cleanup up to three seconds to finish. If the deadline expires, the committed changes remain in the original database, possibly in its WAL. If you see sidecar files after closing, reopen the original in OpenSkiTime and use **File → Backup / transfer** to make a portable copy.

## Restore a backup

1. Close the affected series and keep its original files available for recovery.
2. In your backup folder, find the series subfolder and select a dated `.ost` file. Copy it to a new working location and give the copy a descriptive name. Keep the dated backup in place.
3. Open the working copy with **File → Open file**. Check the competitors, timing, audit history and any approvals before resuming the race. Changes committed after that backup stay in the original series.

Use **File → Backup / transfer** whenever you need a verified portable copy at a destination of your choice.

## Do not copy a live file by hand

OpenSkiTime keeps each `.ost` file in SQLite WAL mode. While a series is open, committed rows, including raw timing input and audit history, can exist only in the side file `<name>.ost-wal`. Copying the `.ost` file with Explorer, `copy`, a sync client or a backup tool therefore gives a copy that can lack committed data, or a copy that does not match its `-wal` file and is damaged. Never copy, move or delete the `-wal` and `-shm` files of an open series. Use a backup made by the service (or **Backup / transfer**), or copy the file only when it is closed and no `-wal` or `-shm` file remains. See [Copying a series file](development-database-policy.md#copying-a-series-file).

## Privacy

A backup is a complete copy of the series: all competitors with their personal data, results, raw timing input, audit history and operator names. It is personal race data. OpenSkiTime writes backups to the configured folder and does not upload them. Treat a backup, and the backup folder, like the series file itself when you hand it to someone, store it elsewhere or delete it. Backups are not encrypted.

## What a backup is

1. The backup worker opens a deferred read snapshot using the normal SQLite command timeout to tolerate short recovery locks. It copies the series through SQLite's backup API (`SqliteSeriesFileStore.CopyDatabaseAsync`). The copy is a consistent snapshot of the committed data at one moment: all of a transaction or none of it. Capture goes on while the copy is made; packets acknowledged after the snapshot are in the next backup.
2. The copy is written to a temporary file in the destination folder and compacted with `PRAGMA journal_mode=DELETE`. The result of the pragma is checked: the backup fails unless it is `delete`, so the published file never needs a `-wal` or `-shm` file.
3. Before publication the temporary file must pass `VerifyFormatAsync` (format marker, exact schema, integrity check), must have the current schema version (`user_version`; a negative, older or newer version is refused), must open with `SqliteSeriesFileStore.OpenAsync` and must carry the same series identity as the source.
4. Only then is it moved to its final name. The move never replaces an existing file. A failed copy is never reported as a backup: the request fails, the temporary file is removed and earlier backups stay untouched.

## Where backups go, and how they are named

- The default is the `Backups` folder in the user's local application data (`%LOCALAPPDATA%\OpenSkiTime\Backups`). Choose another folder in **Settings → Backups**.
- Every series has its own sub-folder named by its identity (`Series.Id`, 32 hexadecimal digits). Backups of different series never mix.
- File name: `<series id>-<yyyyMMdd>-<HHmmssfff>.ost`, with the time in UTC. A name that is already taken moves to the next free millisecond; nothing is overwritten, including a manual backup that happens to use such a name.
- After a backup is published, the service writes `<name>.ost.owner`, a small text record (series id, length, SHA-256 and the file identity on its volume: volume serial number and file index of the published file). It is the proof that the service created that exact file instance. Do not edit or delete it by hand. A backup without a record, or whose record does not match the file, is never removed by retention. A crash between publication and the record leaves an extra backup, never a deleted one.

## Retention

After a backup was verified and published, the service prunes that series' folder. It keeps the union of:

- the 12 newest backups, and
- the newest backup of every UTC hour that lies within the last 24 hours (the window opens strictly after "now minus 24 hours").

The newest backup is always kept. Pruning never runs after a failed backup. Keeping an extra backup is acceptable; deleting the wrong file is not, so retention is conservative:

- Only files with exactly this name format (ASCII digits only; other names are ignored, not errors), that belong to the same series and that have a matching `.owner` record are candidates. Manual backups, other series' files and everything else are never touched. Only files that still match their record (same file identity and length) take part in the ranking; a stale record takes no retention slot.
- A candidate is deleted only after the service proved ownership on one open file instance: it opens the file with delete sharing, checks file identity, length and SHA-256 against the record, confirms that the path still leads to that same file and requests the deletion through that open handle. A file that was replaced or changed in the meantime, even a byte-identical copy with identical size and timestamps, is a different file instance (another file identity) and is kept. If the proof cannot be completed (the file is in use, access is denied, anything unexpected), the file is kept. Deleting through a handle exists on Windows only; on other platforms nothing is deleted.
- The result of a backup reports how many files were pruned and how many candidates were kept because ownership could not be proven. The backup published by the current request is never pruned, even when the system clock moved backwards.

Leftover `.tmp` files of an interrupted copy are not cleaned up automatically.

## Requests, retries and capture

- One service instance serves one open series. Create it for a series file and dispose it when the series closes. There is no coordination between several instances for the same series; the proof of ownership still protects every deletion.
- All requests go to one background job. Requests that arrive while a backup runs share one follow-up backup, which starts after the running one finished and therefore includes everything acknowledged before the request. A caller that cancels stops waiting; the job is cancelled only when nobody waits for it any more. A request with an already cancelled token starts nothing.
- The service works on the file path with its own read-only connections, each with `PRAGMA trusted_schema=OFF`. It never takes the capture ownership lease or the session's write lock, so a backup cannot block capture. Reading shares the disk with capture, so acknowledgements can be slower while a copy runs; see the measurement below.
- A busy or locked database (including extended result codes), a full disk or a transient file error is retried up to `MaxAttempts` times (default 4) with a delay that starts at `RetryDelay` (default 250 ms) and doubles. After the last attempt the request fails with an actionable error. Errors that retrying cannot fix, such as an unsupported schema, fail at once.
- All times come from an injected `TimeProvider`.

## Capture latency measurement

`SeriesBackupLatencyTests` writes raw packets durably, once without a backup and once while backups run back to back, and prints the median, mean, 95th percentile and maximum acknowledgement time of both runs. The test asserts only facts (every acknowledged packet is in the file, backups ran during the measurement), not a latency limit: an online backup reads the same disk and costs some I/O. One run on a development machine with a small series showed a median of about 9 ms without and about 10 ms with backups, a 95th percentile of about 12 ms against about 20 ms, and single acknowledgements of up to about 0.2 s with backups. Check the figures on the machine used on race day.
