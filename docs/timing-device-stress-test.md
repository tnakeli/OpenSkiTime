# Timing device stress test

This test answers one question: does every impulse reach the computer when several devices receive a signal at the same instant? Another timing program is known to lose the time of one device when start and finish signals arrive together. OpenSkiTime is tested here with a more demanding setup: two devices over USB and one through the ALGE Results service, six channels in all.

## Setup

| Role | Device | Connection | Channels |
|---|---|---|---|
| Primary timing (A) | Timy3 | USB | C0 start, C1 finish |
| B Clock | Timy | USB | C0 start, C1 finish |
| Hand 1 (Hand Start) | MT1 | ALGE Results | C0 |
| Hand 2 (Hand Finish) | the same MT1 | ALGE Results | C1 |

The inputs of all devices are wired together, so one signal reaches all six channels at once and every device should record the same time. Device clocks may differ by a constant and drift slightly.

The signals are recorded by OpenSkiTime itself, in the Timing view of a test event with synthetic competitors. Never run this test in the event file of a race.

## Method

`scripts/timing-device-stress.py` reads the raw input that OpenSkiTime saved in the event file (read-only, also while timing runs). It decodes the input independently of the application, so the result covers the whole path from the device to the disk. It then:

1. removes the constant clock difference of each device from A (at most 5 s, `--max-offset`);
2. puts impulses within 250 ms of each other together as one press;
3. reports every press that some channel did not deliver, repeated impulses and connection notices;
4. follows the record numbers of each Timy. A Timy numbers every record it stores, so a skipped number is an impulse that was lost on the way to the computer, while numbers that run on past a missing impulse show that the device itself did not record it (a loose wire, for example);
5. reports how much later than A each other channel reached the computer;
6. with `--interval 60`, for a synchronized signal every minute: also reports minutes that no device delivered, and the drift of each device clock.

The test passes when every press was received from every channel.

Printing the memory of a Timy also sends every stored record over USB. The script recognizes such a listing and does not count its old records as signals. An impulse given while the device prints arrives as part of the listing and counts.

To repeat it:

1. Create a test event with a competition and a Run 1 start list, choose the devices in **Settings → Timing devices** and open **Timing**. Signals shown in Settings are not recorded.
2. Follow the presses with `python scripts/timing-device-stress.py --file <event>.ost --expect 30 --watch`, or run it afterwards without `--watch`. `--report <file>.md` writes the tables below, and `--since`/`--until` choose a part of the recording.
3. Leave at least 2–3 seconds between manual signals. Devices have a dead time of their own for each channel.

## Capture under load with one USB Timy

The automated test `CaptureKeepsEveryPacketDuringBackupPrintingAndConcurrentClients` sends 240 simulated impulses. The bench variant uses a real Timy in the same workload. Both create a temporary event, start on HOLD and run a backup, PDF generation, an idle pipe client, a timing read and a competition edit. After a clean stop the tests compare the saved packets with the original input byte for byte and replay the event from disk. The USB variant also checks the Timy's record numbers. This test covers a single device. Use the wired setup above to check simultaneous delivery across devices.

On a Windows test bench, close other timing applications, attach one Timy in PC Timer mode and point the test at the directory containing the reviewed ALGE library. From the repository root in PowerShell, run

```powershell
$env:OPENSKITIME_TIMY_SDK = (Resolve-Path artifacts/alge).Path
$env:OPENSKITIME_TIMY_BENCH = '1'
try {
    dotnet test tests/OpenSkiTime.Tests -c Release --filter-method "*TimyBenchKeepsEveryPacketUnderLoad*"
} finally {
    Remove-Item Env:OPENSKITIME_TIMY_BENCH, Env:OPENSKITIME_TIMY_SDK
}
```

Once the USB host is running, give 30 live impulses on C0 or C1, at least 2–3 seconds apart. Do not list or clear the device memory during the test. The workload repeats until 30 impulses have arrived or the ten-minute limit expires. A timeout does not establish that the device lost any signals. The temporary event and its backups are removed at the end.

For an unattended USB test with a Timy sending its time of day once per second, set `OPENSKITIME_TIMY_BENCH` to `clock` and use the filter `*TimyBenchSavesTheRunningClockUnderLoad*` in the same commands. In 130 seconds the test must record at least 120 time-of-day messages with exactly one second between every pair. It checks the input stream before display filtering and verifies the journal after stopping. Only recognized running-time display packets may be absent. This checks continuous reception under load. Only the manual test exercises the start and finish inputs.

On 2026-12-28 the unattended check passed with one Timy3. An independent read of the journal while capture was still running saw 127 consecutive seconds without gaps. After shutdown the original packets and the journal matched byte for byte. The manual check on the same day timed out without live start or finish impulses. The multi-device results below come from the earlier wired tests.

## Test 1: manual signals, 2026-12-27

**Passed: 41 signals, 246 impulses, none lost.** 30 signals were planned and 41 were given.

| Channel | Impulses received | Planned |
|---|---:|---:|
| A C0 | 41 | 30 |
| A C1 | 41 | 30 |
| B C0 | 41 | 30 |
| B C1 | 41 | 30 |
| Hand 1 C0 | 41 | 30 |
| Hand 2 C1 | 41 | 30 |

- All channels received every signal at once: 41 complete, 0 incomplete, no repeated impulses and no connection notices. The shortest interval between two signals was 1.6 s.
- C0 and C1 of one device differed by at most 0.1 ms.
- The B clock was 3.2 ms behind A and the MT1 clock 0.7 ms ahead. After removing that, the devices agreed within 0.2 ms in every signal.
- All 82 MT1 triggers arrived by realtime push; the history check had nothing to recover. Arrival varied more than over USB: usually within 0.2 s of the fastest one, once 2.5 s later. That trigger reached both hand clock connections at the same instant, so the delay arose before OpenSkiTime. Its time was correct.
- The application showed the same numbers: *Hand · Start 41 times · Finish 41 times*.
- The application showed *B Clock · time difference warning (13)*. The B times were correct: some signals followed each other within 2 s, so two B times were near one A time, and the application says *B match ambiguous* instead of guessing.

The time is the first impulse of each signal on the clock of A. The other cells are differences from it in milliseconds after removing each device's constant clock difference.

| # | Time (clock of A) | A C0 | A C1 | B C0 | B C1 | Hand 1 C0 | Hand 2 C1 |
|---:|---|---:|---:|---:|---:|---:|---:|
| 1 | 12:26:50.0313 | +0.1 | +0.0 | +0.1 | +0.2 | +0.0 | +0.0 |
| 2 | 12:26:52.9699 | +0.1 | +0.1 | +0.1 | +0.2 | +0.0 | +0.0 |
| 3 | 12:26:56.5853 | +0.0 | +0.0 | +0.1 | +0.1 | +0.0 | +0.0 |
| 4 | 12:27:01.7883 | +0.0 | +0.1 | +0.1 | +0.2 | +0.0 | +0.0 |
| 5 | 12:27:07.5893 | +0.0 | +0.1 | +0.1 | +0.2 | +0.0 | +0.0 |
| 6 | 12:27:10.9643 | +0.0 | +0.1 | +0.1 | +0.1 | +0.0 | +0.0 |
| 7 | 12:27:14.6196 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 8 | 12:27:18.2299 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 9 | 12:27:20.7330 | +0.0 | +0.0 | +0.1 | +0.1 | +0.0 | +0.0 |
| 10 | 12:27:23.1507 | +0.0 | +0.1 | +0.1 | +0.1 | +0.0 | +0.0 |
| 11 | 12:27:25.4753 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 12 | 12:27:28.2345 | +0.0 | +0.1 | +0.1 | +0.1 | +0.0 | +0.0 |
| 13 | 12:27:30.4920 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 14 | 12:27:32.8058 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 15 | 12:27:35.7241 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 16 | 12:27:37.8987 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 17 | 12:27:40.1636 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 |
| 18 | 12:27:42.4838 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 19 | 12:27:44.4152 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 20 | 12:27:46.3032 | +0.0 | +0.1 | +0.0 | +0.1 | +0.0 | +0.0 |
| 21 | 12:27:48.6218 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 |
| 22 | 12:27:52.1103 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 |
| 23 | 12:27:55.3303 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 24 | 12:27:58.1267 | +0.0 | +0.0 | +0.0 | +0.1 | +0.0 | +0.0 |
| 25 | 12:28:00.6411 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 |
| 26 | 12:28:09.8463 | +0.0 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 27 | 12:28:13.4805 | +0.1 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 28 | 12:28:20.4923 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 | +0.0 |
| 29 | 12:28:23.3700 | +0.0 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 30 | 12:28:26.5057 | +0.1 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 31 | 12:28:29.4234 | +0.0 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 32 | 12:28:32.0146 | +0.0 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 33 | 12:28:38.1603 | +0.0 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 34 | 12:28:40.9900 | +0.0 | +0.1 | +0.0 | +0.0 | +0.1 | +0.1 |
| 35 | 12:28:43.5022 | +0.1 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 36 | 12:28:46.9874 | +0.0 | +0.0 | +0.0 | +0.0 | +0.1 | +0.1 |
| 37 | 12:28:49.9696 | +0.1 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 38 | 12:28:52.0920 | +0.0 | +0.1 | +0.0 | +0.0 | +0.1 | +0.1 |
| 39 | 12:28:53.8733 | +0.1 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |
| 40 | 12:28:55.4675 | +0.0 | +0.1 | +0.0 | +0.0 | +0.1 | +0.1 |
| 41 | 12:28:57.1506 | +0.1 | +0.1 | +0.0 | +0.1 | +0.1 | +0.1 |

## Test 2: synchronized signal every minute, 2026-12-27

**No impulse that a device recorded was lost.** A GPS-synchronized time signal was connected to the same inputs once a minute for 2 h 13 min (12:36–14:49 device time), with OpenSkiTime receiving all the time. Of 134 signals, 124 were received from all six channels. The other 10 did not reach three of the device inputs because of a loose wire.

| Channel | Impulses received | Not recorded by the device (loose wire) |
|---|---:|---:|
| A C0 | 124 | 10 |
| A C1 | 124 | 10 |
| B C0 | 134 | 0 |
| B C1 | 124 | 10 |
| Hand 1 C0 | 134 | 0 |
| Hand 2 C1 | 134 | 0 |

The record numbers of both Timys ran on without a gap through the whole test: A 0164–0413, B 0162–0419. There were no connection notices.

| Device clock against the signal | At the start | At the end | Drift |
|---|---:|---:|---:|
| A (Timy3) | −1.5 ms | −4.3 ms | −1.3 ms/h |
| B (Timy) | −5.7 ms | −18.2 ms | −5.6 ms/h |
| MT1 | −0.4 ms | +0.3 ms | +0.3 ms/h |

- **Loose wire at 13:37–13:41 and 13:46–13:50 (device time).** Ten signals were missing from A C0, A C1 and B C1, while B C0 and both MT1 channels received them. Nothing was lost on the way to the computer: the record numbers of both Timys ran on without a gap, and the memory of the Timy3, printed on the device after the first break, has no records between 13:36:00 and 13:41:59.
- **The device memory confirms the capture.** The printout also came over USB. All 216 impulses that the computer had received from the Timy3 by then were in its memory with the same number, channel and time, and the memory held nothing that the computer had missed.
- **Impulses given while the Timy3 prints are delayed, not lost.** The signal of 13:44:00 arrived 16 s late, within the listing.
- **Defect found: OpenSkiTime takes a printed memory for new impulses.** Two printouts added about 2,500 old records. In a race they would have been assigned to the next competitors ([#289](https://github.com/tnakeli/OpenSkiTime/issues/289)). OpenSkiTime now recognizes a printout, see [Timing](timing.md). The recorded input of this test, decoded again with that rule, gives 388 impulses, every one once, including the four given while the device printed, and no clock reset.
- **An older Timy loses time when it prints its memory.** This was found after the test, when the printouts were tried with both Timys. The clock of the Timy with firmware V14.41 stood still for 12 s during one of two printouts. The Timy3 (V24.C1) kept its time. See [Timing](timing.md) for what this means in a race.
- **Delay of ALGE Results** compared with A over USB, for the same signal. The time itself comes from the MT1, so the delay does not change it:

  | Test | Channel | Median | 90 % within | Longest |
  |---|---|---:|---:|---:|
  | 1 | C0 | 0.44 s | 1.45 s | 2.80 s |
  | 1 | C1 | 0.25 s | 0.36 s | 0.66 s |
  | 2 | C0 | 0.48 s | 0.63 s | 1.47 s |
  | 2 | C1 | 0.30 s | 0.40 s | 1.25 s |
- **Application load.** Memory use stayed at about 510 MB until the printouts, rose to 640 MB with their 2,500 false impulses and was 570 MB at the end. Processor use was 11 % of one core before the printouts and 16 % after them.
