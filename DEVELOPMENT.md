# Development Setup

## Prerequisites

- .NET 10 SDK. `global.json` selects the newest installed 10.0 SDK, so a newer major version on the machine (or on a CI runner) is not used.

## Building and Testing

### Windows

```bash
dotnet test OpenSkiTime.slnx -c Release
```

### Linux

Run the tests:

```bash
dotnet test OpenSkiTime.slnx -c Release
```

## Architecture

See [AGENTS.md](AGENTS.md) for engineering guidelines and development workflow.

## OCR and Platform-Specific Tests

### Receipt OCR — Windows only

Offline receipt OCR (`src/OpenSkiTime.Recognition`) runs a PaddleOCR recognition model on ONNX Runtime and analyses the receipt layout with OpenCvSharp. The project references the Windows x64 OpenCV runtime (`OpenCvSharp4.runtime.win.slim`); a Linux build would add `OpenCvSharp4.official.runtime.linux-x64.slim`. The first build downloads the pinned model to `obj/models` and verifies its SHA-256. The timing feature tests and most domain/persistence tests run on Linux, but OCR receipt recognition tests are skipped.

The synthetic test receipts are generated on Windows by `tests/OpenSkiTime.Tests/Fixtures/generate-receipts.ps1` and `generate-blurred-receipt.ps1`.

When running tests locally on Linux, OCR tests are excluded:

```bash
dotnet test OpenSkiTime.slnx -c Release --filter-not-class "*TimingReceiptOcrTests"
```

### Timy USB Support — Windows only

The native USB library for ALGE Timy timing devices is Windows-only. These tests are also skipped on Linux.

A build from source does not contain ALGE's USB library, so a real Timy reports it as missing. Download it once per clone with `pwsh scripts/Get-AlgeComponents.ps1`: the reviewed files land in the Git-ignored `artifacts/alge`, and later Debug and Release builds copy them to the application's `alge` folder, as in the installed application. See [Timing](docs/timing.md).

### Credential Storage — Platform-specific

Windows-specific credential storage (Windows Data Protection API) tests only run on Windows.

### Desktop Workflow Tests — Headless environment only

The headless Avalonia testing environment on Linux has limitations with complex UI layout and navigation tests. These tests are included in the Windows CI where the full Avalonia rendering pipeline is available.

## Testing

The test projects use xUnit.net v3 on Microsoft.Testing.Platform. The root `global.json` opts `dotnet test` into that platform, so VSTest-only options such as `--logger` are not available. The VSTest `--filter` syntax selects no tests. Use `--filter-method "*Name*"` (wildcards only at the start and end) or `--filter-class`, and exclude classes with `--filter-not-class "*ClassName"`. Filter one test project at a time: a project in which the filter selects no tests fails the run. To write a TRX report, add `--report-xunit-trx`; the reports land in each test project's `bin/<configuration>/<framework>/TestResults` directory.

### Affected tests

CI runs all tests of every change to application code (see [Checks](docs/architecture.md#publication-paths)). Before a pull request, build the solution and run only the tests that the change affects:

```bash
dotnet build OpenSkiTime.slnx -c Release
```

| Changed | Run | Time |
|---|---|---|
| Documentation, changelog | Nothing | |
| `website/`, `scripts/*.mjs`, `.github/workflows/` | Website and script tests | seconds |
| Scripts of the live page (`src/OpenSkiTime.LiveTiming.Server/wwwroot/`) | Website and script tests, live page tests | seconds |
| `Desktop` | Desktop tests | about 4 min |
| `Control.Contracts`, `Control`, `Cli`, control inventory or reference | Core and desktop tests, then `node scripts/ai-control.mjs` | about 8 min |
| `LiveTiming.*` | Live timing tests and desktop tests | about 7 min |
| `Domain`, `Timing`, `Application`, `Persistence`, `Devices`, `TimyUsbHost`, `Recognition`, `Reporting` | Core tests. CI runs the desktop tests | about 2 min |
| A test file | The test projects that compile it. The desktop tests also compile some files of the other two | |
| Shared build files (`Directory.*.props`, `*.targets`, `global.json`) | Core tests; CI runs the rest | about 3.5 min |

| Tests | Command |
|---|---|
| Core | `dotnet test tests/OpenSkiTime.Tests -c Release` |
| Desktop | `dotnet test tests/OpenSkiTime.Desktop.Tests -c Release` |
| Live timing | `dotnet test tests/OpenSkiTime.LiveTiming.Tests -c Release` |
| Website and scripts | `node website/build.mjs && node website/check.mjs && node --test scripts/tests/*.test.mjs website/tests/*.test.mjs` |
| Live page | `node --test tests/live-api/*.test.mjs` |

The times are from the maintainer's laptop, for one project at a time on a built solution. Test projects run at the same time slow each other down.

The core and desktop tests include whole races, which must keep their outcome. After a change to timing, start lists, results, persistence or the views of race control, run only them with `node scripts/rehearse.mjs` (about 1.5 minutes). [docs/race-rehearsal.md](docs/race-rehearsal.md) describes them.

### Test shards

Local core tests run up to four collections at a time. The backup and WAL latency measurements and migration tests run alone because they measure concurrent disk writes or observe SQLite commits across the process. USB contract tests and the physical bench share a collection because they use the same host. For a serial comparison, add `--parallel none`. CI builds the core tests with `ContinuousIntegrationBuild=true` and runs each shard serially.

CI splits the core tests and the desktop tests between two Windows machines each with a trait. A test or class with `[Trait("Shard", "2")]` runs in the second part and every other test in the first, so a new test needs no trait. When one part becomes clearly slower than the other, move tests between them. Use the durations in the `test-results` artifacts of a `Checks` run, because tests that write to the disk are several times slower in CI than on a developer's computer. To run one part locally:

```bash
dotnet test tests/OpenSkiTime.Desktop.Tests -c Release --filter-trait "Shard=2"
```

### A stalled test

CI stops a test run that takes about twice its normal time. The log then names every test that had been running for over two minutes, on lines that contain `Long Running Test`. The same options work locally:

```bash
dotnet test tests/OpenSkiTime.Desktop.Tests -c Release --long-running 120 --xunit-diagnostics on
```

### Running all tests

```bash
dotnet test OpenSkiTime.slnx -c Release
```

### Running specific test class

```bash
dotnet test tests/OpenSkiTime.Tests -c Release --filter-method "*TimingAssignmentPreviewTests*"
```

### Desktop UI tests (Avalonia headless)

```bash
dotnet test tests/OpenSkiTime.Desktop.Tests/OpenSkiTime.Desktop.Tests.csproj -c Release
```

Note: Some desktop tests require a display server. The CI uses headless Avalonia and may skip UI tests on limited environments.

## Full-race, real-window and Live Timing end-to-end tests

The synthetic 100-athlete two-run slalom (`tests/OpenSkiTime.Tests/FullRace/SyntheticRace.cs`, fixed seed, fictional data only) drives several opt-in suites. Results and evidence are described in `docs/ux-e2e/TEST_REPORT.md`.

| Suite | Command | Notes |
|---|---|---|
| Application boundary (always on) | `dotnet test tests/OpenSkiTime.Tests -c Release --filter-method "*FullRace*"` | The reference race, and the same race with race-day changes (points saved with the series, bibs from 101 with skipped numbers, a start position moved with a reason, three timed forerunners per run). Set `OPENSKITIME_FULL_RACE_REPORT=<absolute dir>` to keep the reference race's `.ost` files and the expected-vs-actual report in a new timestamped subfolder. |
| View coverage screenshots | `OPENSKITIME_VIEW_COVERAGE=<absolute dir> dotnet test tests/OpenSkiTime.Desktop.Tests -c Release --filter-method "*GenerateViewCoverageScreenshotsFromFullRace*"` | Headless renderings of every main view at 1280×800 and 1920×1080. Set `OPENSKITIME_VIEW_COVERAGE_SIZES` (for example `1366x768,1280x720`) for other window sizes in device-independent units; 1920×1080 at 150 % display scaling is 1280x720. |
| Live Timing browser | `OPENSKITIME_LIVE_FULL_RACE=<dir> dotnet test tests/OpenSkiTime.Desktop.Tests -c Release --filter-method "*ExportLiveSnapshotsOfTheFullRace*"`, then `python tests/live-timing-full-race-e2e.py --snapshots <dir> --screenshots <dir>` | Needs a Release build of `OpenSkiTime.LiveTiming.Server`, Python Playwright and Chromium. Loopback only. |
| Real Windows desktop | `dotnet build src/OpenSkiTime.Desktop -c Release`, then `OPENSKITIME_DESKTOP_E2E=1 dotnet test tests/OpenSkiTime.Desktop.E2E -c Release --filter-method "*OperatorRunsTheFullRace*"` | FlaUI drives the built executable with mouse and keyboard on an interactive desktop (~45 min). Do not use the computer while it runs. Local data is redirected with `OPENSKITIME_LOCAL_DATA`, so the operator's own FIS cache and preferences are never used. Not part of `OpenSkiTime.slnx`. |
| Demonstration video | `OPENSKITIME_DESKTOP_E2E=1 OPENSKITIME_DEMO_VIDEO=<dir> OPENSKITIME_DEMO_LIVE_SNAPSHOTS=<dir> dotnet test tests/OpenSkiTime.Desktop.E2E -c Release --filter-method "*RecordDemonstration*"`, then `python scripts/demo-video/compose.py --recording <dir> --output <file.mp4>` | Records the real application with ffmpeg (gdigrab) and composes chapters and captions. Keep the screen awake and unlocked. The application runs in a new folder under `OPENSKITIME_DEMO_ROOT` (default `C:\OpenSkiTimeDemo`, refused inside the user profile); an unrecorded warm-up confirms one file dialog there, so recorded file dialogs, exports and the letterhead stay in that folder. Only the FIS calendar's technical-delegate columns are blurred. |
| Tutorial videos | `python scripts/tutorial-video/narrate.py …`, the `*TutorialTests` or `FullRaceVideoTests` recording, `compose.py` and `check.py` | Narrated use-case videos in Finnish and English, and the full race demonstration in English and Korean; see [Tutorial videos](docs/tutorial-videos.md). Takes over mouse and keyboard, uses the maintainer's ElevenLabs key (billed) and, for `fis-event`, the real FIS and regs.fissi.fi services. |
| Live timing video | `OPENSKITIME_DESKTOP_E2E=1 OPENSKITIME_LIVE_DEMO_VIDEO=<dir> OPENSKITIME_LIVE_DEMO_PYTHON=<python.exe> dotnet test tests/OpenSkiTime.Desktop.E2E -c Release --filter-method "*RecordLiveTimingDemonstration*"`, write `<dir>/cut.json`, then `python scripts/demo-video/compose-live.py --recording <dir> --output <dir> [--music <mp3>]` | A one-minute recording of the live timing control panel and the live page with the race radio playing: four racers timed in real time, two of them DNF. The radio uses this user's current radio configuration (or `OPENSKITIME_LIVE_DEMO_RADIO_SETTINGS`) and keys from Credential Manager, so real providers are billed. The Python needs Playwright and PyAudioWPatch; the page audio is recorded from WASAPI loopback, so mute other sounds. Produces 16:9 (YouTube) and 9:16 (Reels, Shorts) videos. |

On a machine with a short screen-saver timeout, the real-window suites keep the display awake for their own duration and end this session's running non-secure screen saver; a locked session or a password-protected screen saver is never bypassed, and the suites then stop with a clear message. File dialogs are only used for new files in temporary folders, verified with a marker file; a replace prompt is always declined. The suites run one test at a time.
