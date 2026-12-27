# Race rehearsal

A rehearsal runs whole races through the application and compares the outcome with a reference. It protects the timing, the draw and the results while the application is being changed.

## Recorded races

`tests/OpenSkiTime.Tests/Fixtures/race-baseline/` holds races that were run with OpenSkiTime 0.7.2, before the work described in [ai-control-plan.md](ai-control-plan.md) began. That application chose its own draw seeds, clock times and identities, so the races cannot be run again exactly the same. The recordings keep what it chose. The code they were recorded with has the Git tag `baseline/ai-control-0a`.

Each race has three files:

| File | Contents |
|---|---|
| `<race>.ost.gz` | The event file as the application saved it, compressed |
| `<race>.steps.json` | Every step of the operator and every line of the timing devices, with the time on the clock of the application and what the operator was told after it |
| `<race>.outcome.txt` | The outcome as text: start lists with their seeds, a checksum of the original device input, impulses, assignments, corrections, results, penalty and results XML |

Every racer, club and official is invented.

| Race | What happens in it |
|---|---|
| `fis-slalom` | Two-run FIS slalom with DNS, DNF, DSQ, a hand-timed finish, a false finish impulse, an undone mistake, equal times and results XML |
| `hundred-racers` | Two-run FIS slalom with one hundred racers |
| `speed-race` | One-run downhill with three intermediates and several racers on the course |
| `club-blocks` | Club race with class blocks, a block drawn again and a different second-run order in every block |
| `redraw-and-moves` | A list drawn again, Jury moves, skipped bibs and a start order changed during timing |
| `late-entry` | A racer added to the start list after the first starts |
| `raw-input` | Split, malformed, repeated, corrected and unknown device input |
| `wrong-assignment` | A racer who overtakes another, a false start, impulses on HOLD and undone corrections |
| `missing-finish-eet` | A lost finish impulse replaced by an Equivalent Electronic Time from the B Clock |
| `run-change-clocks` | B Clock and hand clocks in both runs, and changing between runs while timing is received |
| `printed-memory` | A Timy prints its memory during the race, and a lost impulse is found in it |
| `interrupted-capture` | The computer stops while racers are on the course, and the race goes on from the saved file |
| `training` | Training with the simulator |

## What the tests check

`RaceBaselineTests` runs with the core tests and takes a few seconds. For a copy of each recorded event file it:

- calculates the race again and compares it with `outcome.txt`, line by line;
- draws every list again from its saved seed, and makes the second-run order again from the results of the first run;
- works out net times and ranks from the impulses with a calculation of its own, and compares them with the application;
- creates the results XML again and compares it with the saved one, apart from the software version;
- checks that the application still reads the saved results XML byte for byte as it is in the file.

`RaceRecalculation` does the second, third and fourth for any event file. Its messages name no racer, so it can also be used on copies of real events.

A recording also contains what the application did in situations where another behaviour would be better. It is a record of version 0.7.2, not a requirement. In `interrupted-capture`, for example, the results XML is refused at the end of the race, because a capture that was cut off by a power failure never gets an end time.

## Running the recorded races again

`RaceReplayTests` runs with the desktop tests. It does every recorded step again in the present application, through the same view models. It fails when

- the operator is told something else after a step than in the recording: another message, next racer, racers on the course, input on HOLD or impulses to review;
- the outcome of the race differs from `outcome.txt`.

The application takes the present time, new identities, draw seeds and the name of the Windows account from `RaceEnvironment`. The test supplies the clock, the seeds and the racer identities of the recording. The draw sorts racers without a FIS code by their identity, so a Club race needs those too. Every other identity is a rising number, and the clock stands still during a step, so a race runs the same way every time.

The timing devices are scripted, but the capture, the event file and the calculations are the real ones.

## What the recordings do not cover

- **Event files of older versions.** Their upgrade is tested by the tests of `SeriesMigrations`.
- **Everything outside the event file:** sending results to FIS, live timing, Race Radio, PDFs, printed receipts and backups. They have tests of their own.
- **The timing report.** The reference and hand clock input that it needs is in the recordings, but no report is made.
- **Other devices than a Timy on USB:** serial ports, MT1, ALGE Results and replay files. The recordings contain the packets that the USB source gives to the application, not the USB connection.
- **Several things at the same time.** Each step ends before the next one begins.
- **The mouse and the keyboard.** The steps use the commands and fields that the views are bound to, without the views.

## Recording

A changed recording is a decision, not a part of a test run. The recorder does nothing until a folder is given to it:

```powershell
$env:OPENSKITIME_RECORD_BASELINE = 'C:\temp\race-baseline'
dotnet test --project tests/OpenSkiTime.Desktop.Tests -c Release --filter-class "*RaceBaselineRecorder"
```

It runs every race of `ReferenceRaces` through the view models of the desktop application, with scripted devices in the place of real ones, and compares each result with the one worked out from what happened on the course. A race that fails leaves its steps in `<race>.failed.txt`.

The recorder makes one change to the event files: the application uses the Windows account as the operator of a draw, and the recorder replaces it with the operator of the other steps.

The recordings of version 0.7.2 are not replaced. The recorder shows how they were made.

## Speed of the capture

`CaptureSpeedMeasurement` times a run of one hundred racers with the Timing view open. It also does nothing unless it is told where to write:

```powershell
$env:OPENSKITIME_MEASURE_CAPTURE = 'C:\temp\capture-speed.md'
dotnet test --project tests/OpenSkiTime.Desktop.Tests -c Release --filter-class "*CaptureSpeedMeasurement"
```

Version 0.7.2 on the maintainer's laptop (Windows 11, 16 logical processors):

| Milliseconds from the device | Median | 95 % | Longest |
|---|---|---|---|
| Saved, first 100 impulses | 11.1 | 18.6 | 97.0 |
| Saved, last 100 impulses | 12.5 | 15.8 | 22.6 |
| Shown with the racer, first 100 impulses | 136.5 | 231.8 | 395.4 |
| Shown with the racer, last 100 impulses | 127.4 | 210.1 | 219.9 |

Shown means drawn in the list of timestamps, in the row of the racer. The Timing view is refreshed ten times a second, which explains most of that time. The number of racers makes no difference to either.

| Input | Packets | Longest queue | Seconds until saved |
|---|---|---|---|
| The memory of the run, printed at 30 records a second | 301 | 1 | 9.9 |
| Impulses that arrive at once | 500 | 500 | 5.0 |

A later version must stay within these limits on the same computer:

| | Limit |
|---|---|
| Impulse saved | 95 % within 30 ms |
| Impulse shown with its racer | 95 % within 300 ms |
| Queue while a memory is printed | At most 10 packets |
| 500 impulses that arrive at once | Saved within 10 seconds |
