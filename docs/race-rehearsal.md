# Race rehearsal

A rehearsal runs whole races through the application and compares the outcome with a reference. It protects the timing, the draw and the results while the application is being changed.

```bash
node scripts/rehearse.mjs
```

This command builds the tests, runs the rehearsal of a pull request and prints one line for each race. `--no-build` uses the tests that are already built. In CI the same races run with the other tests, and the step `Race rehearsal` of each Windows part prints their lines.

| Part | What it does | When |
|---|---|---|
| Recorded races | Calculates 15 saved races again | Every pull request |
| The same races run again | Does every recorded step again in the present application, with exact comparison | Every pull request |
| Random races | Races made from a seed, compared with the application before the changes | Two on every pull request, hundreds every night |
| Crashes | Kills the application in the middle of a race and lets the race go on | One race on every pull request, many every night |

The rehearsal of a pull request may take two minutes. If it grows past that, races are made smaller or moved to the night; the limit is not raised.

## Recorded races

`tests/OpenSkiTime.Tests/Fixtures/race-baseline/` holds races that were run with OpenSkiTime 0.7.2, before the work described in [ai-control-plan.md](ai-control-plan.md) began. That application chose its own draw seeds, clock times and identities, so the races cannot be run again exactly the same. The recordings keep what it chose. The code they were recorded with has the Git tag `baseline/ai-control-0a`. The last two races of the table were recorded later, for faults that the others did not notice. No timing, draw or result code had changed by then; `recordedWith` in the steps names the commit.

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
| `seventeen-racers` | More racers than the first group of the draw, and two lost finish impulses replaced by an EET whose correction is rounded up |
| `input-out-of-order` | Impulses that arrive in another order than they were given, and one that arrives at the moment the capture changes to the other run |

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

**Exact references.** `tests/OpenSkiTime.Desktop.Tests/Fixtures/race-references/<race>/` holds everything the race gave when it was run again with a fixed clock, fixed seeds and fixed identities:

| File | Contents |
|---|---|
| `event-file.txt` | Every row of every table except the change log, with audit events and the capture journal |
| `changes.txt` | The change log: who asked for each change, and every row it wrote with its old and new values |
| `live.txt` | What live timing would publish after every step |
| `pdf.txt` | The text of every PDF: start lists, results, protocols and the timing report |
| `fis.txt` | The results XML and the timing report XML |

The comparison is exact. An identity is written as its table and row number, so a difference shows which row it is in.

The fixed references predate the change log entries for opening a run, holding or resuming a channel and choosing the next finisher. The replay derives these actions from the recorded operator steps and the run on screen. It checks each new receipt and its matching change in order, including the operator, time, run, start list, revision and action details. A missing, extra or mismatched action fails the race. Only then does the replay compare all the original rows with their original numbering. Random races, crash tests and the reference writer retain the full log.

The recordings also predate the source details on timing report stamps. The recorded operator fills missing times and confirms the report in the step that saves it. The replay checks the entry method, evidence, author, confirming operator and confirmation time on each sync time, association and copy in the first and last bibs. It then compares all original fields, including the capture references and verification flags, against the fixed files.

The application takes the present time, new identities, draw seeds and the name of the Windows account from `RaceEnvironment`. The test supplies the clock, the seeds and the racer identities of the recording. The draw sorts racers without a FIS code by their identity, so a Club race needs those too. Every other identity is a rising number, and the clock stands still during a step, so a race runs the same way every time.

The timing devices are scripted, but the capture, the event file and the calculations are the real ones.

### A changed reference

A changed reference is a decision of a person. It needs a commit of its own with the reason, and the maintainer's approval. No test run changes a reference. This writes the present ones to a folder, where they can be compared and copied from:

```powershell
$env:OPENSKITIME_WRITE_RACE_REFERENCES = 'C:\temp\race-references'
dotnet test --project tests/OpenSkiTime.Desktop.Tests -c Release --filter-class "*RaceReplayTests"
```

## Random races

`RandomRace` builds a race from a seed: the racers, the runs, what happens on the course and what the operator does. Races with an even seed are calm, and their right results are known from the course. In races with an odd seed the devices send broken, repeated and late input and the operator also makes mistakes. During every race the test checks that

- a refused decision changes nothing;
- undo brings back the earlier results and adds history;
- the capture journal holds what the devices sent, unchanged and in order;
- an independent calculation gives the same times and ranks.

Two seeds run on every pull request. The workflow [`rehearsal.yml`](../.github/workflows/rehearsal.yml) runs every night for a fixed time. It makes new races with the code of the tag `baseline/ai-control-0b`, the last one before the code was moved, and runs the same races with the present code. The results, the event file, the live timing, the PDFs and the XML must be the same. A seed that fails becomes a recorded race.

To run it on a branch, or on your own computer:

```bash
gh workflow run rehearsal.yml --ref <branch>
```

```powershell
$env:OPENSKITIME_WRITE_RANDOM_RACES = 'C:\temp\races'    # in a working copy of the baseline
$env:OPENSKITIME_RANDOM_SEED = '1000'; $env:OPENSKITIME_RANDOM_MINUTES = '5'
dotnet test --project tests/OpenSkiTime.Desktop.Tests -c Release --filter-method "*RandomRaceTests.WriteRandomRaces"

$env:OPENSKITIME_REPLAY_RANDOM_RACES = 'C:\temp\races'   # in the present working copy
dotnet test --project tests/OpenSkiTime.Desktop.Tests -c Release --filter-method "*RandomRaceTests.RunWrittenRandomRacesAgain"
```

`races.txt` in the folder has one line for each race and `failed/` the reason of each failure. The event file comparison uses the tables and columns of the baseline.

The random race writer at `baseline/ai-control-0b` used schema 5, before the change log and command receipts existed. A random recording can omit `changes.txt` only if its event file has neither history table. Supplied change logs are always compared. The replay also checks the current file for a committed desktop receipt for creating the series. The fixed reference races still require their complete change logs.

The schema 5 writer used the same operator steps to complete the timing report as the fixed races. When comparing with this writer, replay checks the new time sources separately as described above. Comparisons between present-day recordings retain the full source data.

## Crashes

`CrashTests` runs a recorded race in a process of its own and kills it just before or just after one of its changes is saved to the event file. The test then opens the file again and checks that

- the file is not damaged;
- nothing is missing that the operator had seen as saved, and the journal has no gap;
- a decision of the operator was saved as a whole or not at all;
- the operator is told about the interrupted capture;
- the race can be run to its end and has the same results as without the interruption.

After the crash the test does what an operator would do: puts the inputs on, sends the lines that did not reach the file, corrects the expected racers, reads the missing impulses from the memory of the device and gives a saved impulse its racer. Three moments are tested on every pull request and random ones every night:

```powershell
$env:OPENSKITIME_CRASH_MINUTES = '5'; $env:OPENSKITIME_CRASH_SEED = '1'
dotnet test --project tests/OpenSkiTime.Desktop.Tests -c Release --filter-method "*CrashTests.RacesGoOnAfterCrashesAtRandomMoments"
```

Races with an Equivalent Electronic Time are left out, because an EET uses only the times of one clock session. After an interruption the application calculates it from other racers.

## Planted faults

A rehearsal that cannot fail proves nothing. `scripts/plant-faults.mjs` plants 44 faults one at a time in a copy of the source, for example rounding instead of truncation, a lost HOLD, a missing audit row or a swapped run, and runs the rehearsal. On 2026-12-28 it noticed all of them. The script tests check that every fault still has its place in the source.

```bash
node scripts/plant-faults.mjs --workers 3
```

## What the recordings do not cover

- **Event files of older versions.** Their upgrade is tested by the tests of `SeriesMigrations`.
- **What leaves the computer:** sending results to FIS, the connection to a live server, Race Radio, printed receipts and backups. They have tests of their own. Before a send is complete the application stores nothing about it, so a crash during a send has nothing to check yet.
- **The layout of the PDFs.** Their text is compared, not where it stands.
- **After a crash, the results XML.** The application refuses it, because a capture that was cut off never gets an end time.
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

The recordings are not replaced. The recorder shows how they were made.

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
