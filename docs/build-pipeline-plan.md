# Faster build, test and release pipeline plan

Prepared 2026-12-27. The original measurements below cover successful first attempts of `Checks` from 1 to 27 December that included the Windows tests (86 pull request runs and 39 master runs) and the maintainer's laptop (i7-11850H, 16 threads, 32 GB). Targets are estimates.

## Follow-up on 2026-12-29

Phases 1 and 2 set up the split checks and release gates. The first release tag will exercise the gate with signing.

**Phase 3.** A standalone backup latency run completed 22 backups during 300 measured writes. Under concurrent Windows publishing it completed 23. Both retained all 900 packets. Neither exhausted the four backup attempts, so the production retry limit stays unchanged. A later concurrent run did exhaust those attempts. A longer instrumented test identified SQLite busy recovery (261) on the first read inside BackupDatabase. A deferred read snapshot now uses the normal command timeout there. In the 1,200-write comparison the revised service completed 113 concurrent backups without a recovery error. The local core suite now runs up to four classes at once, isolating the latency measurement and the process-wide migration observer. CI keeps each core shard serial. The two-run fixture used by the desktop layout test waits for the simulator's durable processing acknowledgement and checks the new observation on every pulse. This removes hundreds of polling delays while retaining the complete race and every layout assertion.

**Phase 4.** The desktop starts the control panel, which alone starts the three live helpers. Publish them directly under the panel. Skip their build-only project references in the Windows packaging path to avoid extra executable stubs, and verify one copy apiece in the package test. The portable ZIP uses the .NET directory compressor. Installer and ZIP use the same smaller input. Keep separate self-contained runtimes since the server needs ASP.NET Core and each process must start offline without a machine-wide runtime. A shared runtime would require a new launch and servicing design. Leave the installer compression level unchanged until equivalent signed-package measurements justify a trade-off. Existing installations may retain unused files from earlier releases.

## Goal

The maintainer waits for at most one full test run per change, and it runs in CI. A release does not repeat it, but refuses a commit without a green one.

| | Today | Target |
|---|---|---|
| Pull request, wait for all checks | median 23 min, 80 % of runs 19–29 | about 10 min |
| Full Windows test runs from a feature pull request to its release | up to 5: pull request, master, release pull request, master, tag | 3 when the release pull request changes only the version and changelog: pull request, master in the background, release commit on master |
| Tag to "ready to sign" | 18–30 min | about 5 min when `Checks` is already green, otherwise about 12 min from the merge |
| Local tests before a pull request | full suite, about 10 min one project at a time, often repeated | affected projects only, 3–7 min |

## Decisions

Made by the maintainer on 2026-12-27:

1. **The full suite runs only in CI.** The laptop runs the tests affected by a change.
2. **Merging before green is allowed** after review for ordinary changes, but not for timing, persistence or migrations.
3. **The installer check is not needed on every pull request.** It runs on packaging changes, on version changes and weekly. This plan runs it on every master push, which covers the last two and delays nobody.
4. **The "branch must be up to date" rule is dropped.**
5. **A Windows release may go out although `Container security` is red.** The Linux container is not in the Windows package. The finding still blocks a live server release.

Out of scope: the agent factory. Its pull requests go through the same CI, but its own process is not changed here.

Not planned:

- **Automatic merging when green.** It would need the approval requirement removed, because the only maintainer cannot approve their own pull request. After that, anything with write access could merge without a person.
- **Reusing a pull request's result on master.** It would save a background run that nobody waits for. In return it needs a proof mechanism across runs, with rules for forged, conflicting, cancelled and outdated results. A release commit changes the version and needs its own run in any case.

## Where the time goes

### Checks (`ci.yml`)

`Windows tests` determines the whole waiting time; every other job finishes in about 5 minutes or less. Steps on pull request #290:

| Step | Time |
|---|---|
| Restore and dependency audit | 0:48 |
| Build | about 1:35 |
| Tests | 12:38 (19:04 on master, same code) |
| Publish, compile and test the installer | 8:32 (Inno Setup 3:53, installer acceptance about 3:00) |
| Upload | 0:26 |

The three test projects run at the same time on one small virtual machine and slow each other down:

| Test project | CI | Local, alone |
|---|---|---|
| `OpenSkiTime.Tests` (1195 tests) | 12:37–19:03 | 3:20, or 1:06–1:09 with test classes in parallel |
| `OpenSkiTime.Desktop.Tests` (421) | 10:38–13:48 | 3:55 |
| `OpenSkiTime.LiveTiming.Tests` (252) | 3:12–3:29 | 2:49 |
| Clean Release build of the solution | about 1:35 | 0:46 (3 s when nothing changed) |

A few tests dominate. In CI, the three `FullRaceScenarioTests` take 217 s, and one desktop test (`EveryMainViewFollowsTheSharedButtonHeaderAndAccentConventions`) takes 87 s. `OpenSkiTime.Tests` runs one test at a time (`TestScheduling.cs`) to avoid disk contention on CI.

### Repeated work

Counted over the last 60 pull request merges on master's first-parent history up to commit `1312a44`:

- **Installer.** It is compiled and tested in every application pull request, on master, on the tag and once more after signing. Only 7 of the 60 changed packaging inputs, and 7 others only raised the version.
- **Release.** A tag runs all tests again (13:52 of a 24-minute build), at the same time as `Checks` tests the same commit. Version 0.7.2 was a 15-line change of the version and changelog. It ran the suite in its pull request, on master and on the tag.
- **"Up to date" rule.** Each merge makes every other open pull request outdated, so it must be updated and tested again.
- **Merging early.** 25 were merged before a run of their last commit had finished green. The run then continues for nothing next to the master run.
- **Pull request, then master.** In 43 of the 60, master had exactly the same files after the merge as the pull request branch. This repetition stays, but in the background.

### Problems that the repetition hides

- **Red commits have been released.** `Windows tests` had failed on the tagged commits of `v0.7.0` and `live-v0.12.2`. The release workflow's own tests happened to pass. Removing the release tests is safe only together with a real gate.
- **Stalled desktop tests.** In 5 of the last 300 `Checks` runs, three of them on master, a test job ran into its 40-minute limit. In the three master runs, the other two test projects had passed and `OpenSkiTime.Desktop.Tests` never finished, twice on Windows and once on Linux. The log does not name the test.
- **Unstable tests.** On 2026-12-21, `CaptureLeasePreventsSecondWriterAndClosingDrainsIntoOriginalFile` failed on master and passed in the pull request with identical files. It concerns capture durability, so it must be understood, not just retried. With a gate, stalled and unstable tests also delay releases.

## CI changes

### 1. What runs when

| Event | Jobs |
|---|---|
| Push to master, weekly schedule, manual run | **Everything, always** |
| Pull request: documentation, website, or version and changelog only | Light checks |
| Pull request: draft | Light checks; the required `Windows tests` stays open |
| Pull request: application code | Light checks, container scan, Windows and Linux tests |
| Pull request: packaging inputs | The same, and the installer check with Windows security |

- **Light checks** are Secrets, Website, Infrastructure and Live API. They always run.
- **Packaging inputs** are `deploy/windows/`, `assets/icons/`, `LICENSE`, `*.csproj`, `*.targets`, `Directory.*.props`, `global.json`, `.github/`, `src/OpenSkiTime.TimyUsbHost/` and the packaging, installer, signing, ALGE and scan scripts, with the `live-smoke.mjs` they call. The list is deliberately short. Other changes can also break the package, for example a renamed file that the packaging script requires; master finds those.
- **Version only** means that `Directory.Build.props` changes nothing but the value of `VersionPrefix`.

Because master always runs everything, a wrong classification delays finding a fault until the merge but never hides it. The classification moves to `scripts/ci-scope.mjs` with unit tests in `scripts/tests/`, which the `Website` check already runs. It compares with renames turned off, so that moving a source file into `docs/` still counts as a code change. If the classification fails, everything runs.

A light result must not be mistaken for a full one:

- On a draft, the summary job has another name, `Windows tests (draft)`. The required check is then missing instead of passed, whatever later happens to the draft or its target branch.
- The workflow runs only for pull requests to master. A pull request to another branch gets no checks. After its target is changed to master, the required checks are missing until the next push, or until the pull request is closed and reopened. A branch that still contains the old `ci.yml` is first updated from master.

A pull request without an installer check has no review installer. A manual run on the branch builds one for a rehearsal.

### 2. Installer check as its own job

`Installer check` publishes, compiles, tests and uploads the review package, in parallel with the tests. `Windows package scan` then scans it.

GitHub skips a job whose dependency failed and counts a skipped required check as passed. Two small summary jobs therefore keep the names of the required checks, read the results of their dependencies and use `if: always()`, so that a failed or cancelled run never looks passed:

- `Windows tests` passes only if every test job succeeded, or if the classification succeeded and said that no tests were needed.
- `Windows security` passes only if the installer check and the package scan succeeded, or if the classification succeeded and said that they were not needed.

The tests, the installer check and the scan themselves stay ordinary jobs, so that cancelling a run stops them at once.

### 3. Cancelling runs

Pull request runs are grouped by pull request number, and a new push cancels the previous run, as today. Every other run has its own group and is never cancelled automatically: each master commit keeps its own complete result. Today a new push cancels the previous master run, and GitHub does not guarantee the order, so an older commit can cancel the run of the newest one. The cost is small, because only 2 of the last 58 merges had two others within the previous 12 minutes. Master gets merge commits only, as today; a rebase merge of several commits would give only the last one a run. Remove squash and rebase from the ruleset's allowed merge methods.

A small separate workflow reacts to a closed pull request and joins the group of that pull request. Merging or closing then stops the unfinished run, and only the master run continues.

`ci.yml` must list the event types `opened`, `synchronize`, `reopened` and `ready_for_review`. Without the last one, a draft made ready would keep its light checks and never run the tests.

### 4. Split the Windows tests

Run these in parallel on separate machines:

- `core`: `OpenSkiTime.Tests`, in two shards (one took 14 minutes in CI)
- `desktop`: `OpenSkiTime.Desktop.Tests`, in two shards
- `live`: `OpenSkiTime.LiveTiming.Tests`

Shards use a test trait. One shard runs `--filter-trait "Shard=2"` and the other `--filter-not-trait "Shard=2"`, so a new test without a trait always runs in one of them. Each shard stays serial inside, which keeps the current protection against disk contention. Every shard repeats about 2.5 minutes of restore and build; this is the price of the shorter wait. Give each shard a time limit of about twice its normal duration, so that a stall shows early.

### 5. Tests that CI does not run today

`tests/live-api/pre-draw.test.mjs` has seven tests of the live page's scripts, but no workflow runs them. They pass locally. Add them to `Live API`.

## Release changes

**The tests do not need to run again for a release, provided that the release refuses a commit without a green result.** The current process has no such check.

### Gate

`scripts/assert-checks.mjs` (new, with unit tests) decides whether a commit may be released. It reads the `Checks` runs of exactly that commit from the GitHub API and accepts only `push`, `schedule` and `workflow_dispatch` runs of `ci.yml` in this repository. Pull request runs never count. The newest accepted run decides, with its latest attempt:

| Newest run | Result |
|---|---|
| Finished, and every job required for this product ended as `success` | Pass |
| Finished otherwise: failed, cancelled, or a required job skipped or missing | Stop, name the jobs and print the commands: re-run that run or, for a tag, start a new `Checks` run on it |
| Queued or running | Wait, at most 60 minutes |
| None | Wait two minutes, then stop and, for a tag, print the command that starts a `Checks` run on it |
| API error after retries | Stop |

Required jobs:

| | Windows release | Live server release |
|---|---|---|
| Secrets, Website, Infrastructure, Live API, Windows tests, Linux tests | Yes | Yes |
| Installer check, Windows security | Yes | No |
| Container security | No | No |

`Container security` scans the Linux container, which is not in the Windows package. Live deployment scans the exact image that it deploys. An unfixed vulnerability in the Linux base image therefore does not stop a Windows release, but it still blocks a live release. Both `v0.6.5` and `v0.7.0` were released during such a failure.

The gate never runs tests itself. GitHub allows a re-run for 30 days; a new run on the tag is always possible and tests the same commit. A manual live deployment has no tag: re-run the `Checks` run of that commit. If there is none and the commit is still the newest on master, start one with `gh workflow run ci.yml --ref master`; otherwise deploy the current master instead.

GitHub keeps the results of finished jobs when only failed jobs are re-run. The gate is therefore also a step inside every job that signs, deploys or publishes files, directly before that operation. A release that is continued later then notices a newer failed run.

For the same reason, a vulnerability scan counts only when it ran in the same attempt of the workflow. The scan job writes its attempt number as an output, and the job that uses the scan compares it with its own. The attempt number in the GitHub jobs API is not enough, because it is also raised for results that were kept.

### `windows-release.yml` (tag)

1. `gate` waits for the green result of the tagged commit.
2. `package`, in parallel, validates the tag and changelog, publishes the unsigned application and uploads it. This takes about 4–5 minutes (target).
3. The tests, the unsigned installer and its acceptance are removed. `Checks` has done them for the same commit.

The workflow succeeds only when both jobs do, and signing accepts only a successful build.

### `windows-sign.yml`

- Run the gate without waiting twice: before asking for the signing code, and in `publish` before the release is created. This workflow always runs from master, so the gate also covers a tag whose own `windows-release.yml` is older than this change. If the tag is so old that it does not contain the gate script, signing stops.
- `publish` requires a package scan from the same attempt. To continue a release later, re-run the `security` job; GitHub then also runs `publish`, and no new signing code is needed while the signed files are kept (seven days). After that, build the tag again and sign it again.
- The signing handshake, the pinned artifact digest and the complete check of the signed files before publication do not change.
- Also check that the signed installer reports the release version, by the same rules as the application's updater. `Checks` packages use a preview number, so this is the first installer with the final one. Nothing checks this today, and a mismatch once made the updater reject a published installer (fixed in 0.6.2).

### `live.yml`

- Make the gate the first step of `build`, with waiting and a longer job timeout, for tags and for manual runs. No image is then built from a red commit, not even the first image for a new environment, which `deploy=false` builds and which is provisioned by hand. This costs nothing when `Checks` is already green.
- Repeat the gate without waiting as the first step of `deploy`. The `release` job has no gate, because it only records a deployment that has already happened.
- `deploy` requires an image scan from the same attempt. If only the failed job is re-run later, the deployment stops and asks for a re-run of all jobs.
- Remove the repeated live timing tests (2:57 of a 9-minute deployment). `Windows tests` and `Linux tests` both include them.
- The removed step was the only one that compiled `OpenSkiTime.LiveTiming.LoadTest`. Add that project to `OpenSkiTime.slnx`.

A live tag on a commit older than this change, or a re-run of an older deployment, uses that commit's own workflow with its own tests, as today. Only administrators can create such tags, re-runs need write access, and GitHub allows them for 30 days. This is accepted, because redeploying an earlier version is also the way to go back quickly.

## Local pipeline

1. **While working:** build and run the tests of the area being changed.
2. **Before review:** build the solution and run the affected tests from the table below.
3. **Review:** an independent review of the complete diff. The reviewer reads code and does not run tests.
4. **After fixes:** run the affected tests again, not the full suite. Do not repeat a run when no relevant file has changed.
5. **Push once:** open the pull request when the review is finished, and collect fixes into one push. An unfinished pull request stays a draft, so its pushes start only the light checks.

| Changed | Run locally | Time |
|---|---|---|
| Documentation, changelog | Nothing | – |
| `website/`, `scripts/*.mjs` | The Node tests and the website check | seconds |
| Scripts of the live page (`LiveTiming.Server/wwwroot/`) | Also the Node tests in `scripts/tests/` and `tests/live-api/` | seconds |
| `Desktop` | Desktop tests | about 4 min |
| `LiveTiming.*` | Live timing and desktop tests | about 7 min |
| `Domain`, `Timing`, `Application`, `Persistence`, `Devices`, `TimyUsbHost`, `Recognition`, `Reporting` | Core tests; CI runs the desktop tests | 3:20 |
| A test file | The test projects that compile it | – |
| Shared build files | Build the solution and run the core tests; CI runs the rest | about 4 min |

The table goes to `DEVELOPMENT.md` with the exact commands. A script that selects the tests is not needed now; consider one only if the rules turn out not to be enough.

**Rules to update.** The pre-PR steps in `AGENTS.md` say "run all relevant builds, tests" and "repeat the review after significant fixes", which agents read as the full suite and many rounds. Replace them with the steps above and add:

- Changes to timing calculations, persistence, migrations or capture are merged only when the pull request is green.
- When master is red, it is fixed or the change is reverted before anything else is merged. The exception is a red `Container security` alone, after its cause has been looked at: it must not stop a Windows release.
- Pull request titles and commit messages do not contain GitHub's skip instructions such as `[skip ci]`. The title becomes part of the merge commit message and would skip the master run. The gate would then stop a release of that commit.

These are working rules: the maintainer's bypass is not blocked technically, but a release from a red commit is.

## Grouping changes

The repository is on GitHub. GitLab's *merge trains* correspond to GitHub's *merge queue*, which tests several pull requests as one group. To our knowledge it is available only for repositories owned by an organization, and this one belongs to a personal account; check this in GitHub's documentation before relying on it. Moving the repository would also affect signing, Azure federation, container addresses and update links, so it is not worth it for this alone.

These give most of the benefit:

- **Batch pull request.** Collect small, separately committed fixes into one branch, review the combined diff once and run CI once. Pull request #245 already worked this way. Keep timing calculations, schema changes and large features separate, so that a failure or a revert stays easy to handle.
- **Several merges in a row.** Nobody has to wait between them. Each gets its own master run in the background, and the last one tests the combined result.
- **No "up to date" rule.** Pull requests need no update after every merge, because master tests the merged result.
- **Dependabot.** Group all GitHub Actions updates into one pull request and the remaining NuGet packages into another. Security updates stay separate. Merge these only when green, because nobody has tested them locally.

## Phases

| Phase | Content | Effect |
|---|---|---|
| 1. Remove repetition | CI changes 1–3, release gates, "up to date" rule, Dependabot groups, `AGENTS.md` and `DEVELOPMENT.md`, stalled desktop tests and capture lease test | Most pull requests skip the 8.5-minute installer check and wait about 14 min, 80 % of runs 10–20 (target). The laptop no longer runs the full suite. |
| 2. Split the Windows tests | CI change 4 | Pull request wait to about 10 min, and a tag pushed right after its merge is ready in about 12 |
| 3. Slow and unstable tests | Backup latency test, slow desktop test, parallel core tests | Fewer false failures, core tests in about 1 min locally |
| 4. Package size and compression | See below | Shorter installer check, signing and downloads |

After phase 1 alone, a tag pushed right after its merge still waits for a master run of about 10–20 minutes.

**Phase 3.** Running test classes in parallel cut the core tests from 200 s to 66–69 s on the laptop. In one of two runs, `SeriesBackupLatencyTests` failed with "database is busy or locked". Before switching, run the latency tests alone and check whether the backup's retry limit is adequate under heavy disk load, because an operator's computer can also be busy. CI stays serial until parallel runs have proved stable there.

**Phase 4.** The installer is 319 MB and the portable ZIP 465 MB, because the package holds five self-contained programs and a second copy of three of them for the live control panel. Compiling the installer, each transfer and each installation depend on this size. Study first whether the programs can share one runtime and whether the copies can be removed. That is a change to the product and needs its own plan. Smaller options are fast compression for review installers and multithreaded compression for releases, after comparing the installer size.

### Implementation order in phase 1

1. **Stalled desktop tests and the capture lease test:** releases will depend on a green run, so fix these first. Make CI name any test that runs unusually long, then find the cause of the stall. One cause on Linux was found and fixed; the cause on Windows was not. The maintainer decided on 2026-12-27 to continue with pull request B anyway: a stall is rare, the log now names the test, and a stalled run only delays a release until `Checks` is run again.
2. **Pull request A, `ci.yml`:** separate installer job, summary jobs, classification, concurrency groups, the workflow for closed pull requests, `LoadTest` in the solution, the missing live page tests, and the gate script with its tests but without use. The release workflows still run their own tests.
3. **Pull request B, release workflows:** the gate in all three, then the repeated tests removed. It needs the job names from A.
4. **Settings and rules:** the "up to date" rule, the allowed merge methods, Dependabot, `AGENTS.md` and `DEVELOPMENT.md`.

Change the live ruleset only through the GitHub settings or a single API call, and update `deploy/azure/Configure-Repository.ps1` to match. Do not run that script for this: it also turns off live and website deployment.

To roll back, revert B before A. The settings in step 4 are independent of both. The first release after B needs a commit that contains A, because older commits have neither the `Installer check` job nor the gate script.

### Acceptance

Verify these with real runs or, where that is not practical, with unit tests of the scripts:

- **Pull requests:** failed test job, failed installer check, cancelled run, failed classification, draft made ready, documentation only, version only, source file moved to `docs/`, closed while running, target changed to master, draft whose target is changed away and back, fork.
- **Master:** two merges in a row both get a complete result; re-run of an older commit while a newer one is running.
- **Gate:** green commit, tag pushed right after the merge, failed run, failed run whose failed jobs were re-run successfully, cancelled run, several runs of one commit with different results, only a pull request run, container scan failure alone, no run, API error, a publication job re-run alone after a newer failed run.
- **Signing:** an installer with a wrong version number; `publish` re-run alone stops because of the old scan, and re-running `security` continues without a new code.
- **Live:** a failed gate leaves production unchanged, for a tag and for a manual deployment; `deploy=false` from a red commit builds no image; re-running only `deploy` stops because of the old scan.

Compare the median waiting time before and after each phase.

Documents to update with the implementation: `docs/release-process.md`, `docs/software-supply-chain.md`, `docs/architecture.md`, `docs/website-and-releases.md`, `docs/review-with-gemini.md` and `DEVELOPMENT.md`. The supply-chain document promises a Windows package scan for every pull request, which will no longer be true.

## Risks

| Risk | Control |
|---|---|
| A skipped or cancelled job looks successful | Summary jobs check every result; the release gate accepts only `success` by job name |
| A packaging fault is found only after the merge | Installer check on every master run, and full acceptance of the signed files before publication |
| A fault is found only after an early merge | Allowed only for ordinary changes; master always runs everything, and a release needs it green |
| A release waits because master is red | Intended. A rare stall on Windows is still possible; run `Checks` again and look at the test that the log names. Linux tests also become a condition; today a red Linux run blocks nothing |
| A failed release build is not fixed in time | As today: GitHub allows re-runs for 30 days and the unsigned build is kept for one day. After that, publish a new patch version |
| Several merges at once fill the runner queue | Rare; closed pull requests stop their runs. A personal account has a limit on concurrent jobs, which we have not checked. If the queue delays releases, use fewer shards; master runs are never cancelled |
