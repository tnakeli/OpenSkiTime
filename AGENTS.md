# Repository engineering rules

- Write all project documentation in English.
- For every user-facing change with a related GitHub issue, end the corresponding entry in `CHANGELOG.md` or `CHANGELOG-LIVE.md` with a clickable issue reference such as ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292)). Link each relevant issue on its own change, including when a PR resolves several issues. Verify the issue against its scope and the implementation. A PR number alone does not identify an issue. Leave changes without a related issue unnumbered.
- Before a PR or release, check the change list against the linked issues, commits and merged PRs. Verify that every user-facing fix and feature is covered and that the generated release notes retain the correct issue links.
- When adding, changing or removing an operator function, update the use case, control catalogue, [inventory](docs/ai-control.md), CLI and MCP tests, generated command reference, documentation and changelog in the same pull request. Record a reason for any exclusion. Raise the control protocol version for an incompatible change.

- Target .NET 10 LTS. Build desktop-first and Windows-first with an isolated path to Linux support. Local race operation must work offline.
- Separate UI, domain rules, timing calculations, persistence and device protocols. Domain/timing calculations have no UI, database, network or device I/O dependencies.
- Use explicit models and typed contracts. Prefer direct readable code and minimal dependencies; abstract real boundaries rather than hypothetical frameworks.
- Make race rules/calculations deterministic. Supply dates, clock context, rule versions and randomness explicitly. Never use binary floating point for authoritative timing values.
- Base alpine timing calculations on the FIS Timing and Data booklets; record reviewed editions and rule references in docs/fis-timing-review.md. Preserve full source timestamp precision on one integer scale; apply truncation/rounding only at the stage required by the rule.
- Preserve original raw timing input unchanged, including malformed/duplicate input. Only positively recognized, redundant Timy USB running-time display lines are diagnostics. Preserve every clock reading needed to replay timing evidence. Never report capture as saved before durable commit.
- Record manual timing changes with operator, reason, time, old/new values and source references. Commit correction/audit together; undo adds history rather than erasing it.
- Validate complete changes before mutation. Use explicit transactions, short-lived persistence contexts, database constraints and recoverable failures.
- Apply exactly the accepted import preview. Absent columns and blank cells preserve values by default; clearing and ambiguous matches require explicit review. Normalize surnames consistently.
- Protect existing race data. New series files are created directly from the current model. Every schema change ships with an explicit, tested upgrade step in `SeriesMigrations` (see docs/development-database-policy.md); older files are upgraded in one transaction after a backup copy, and unsupported, newer or tampered files are rejected without modifying them. Test backup/restore and upgrades; never reset an operator database as an error-recovery shortcut.
- Store each event series in its own portable local database, including raw timing input and audit history. Keep user preferences separate; transferring a series must not depend on the original machine or user profile.
- Prioritize operator speed: dense consistent keyboard-friendly UI, preserved focus, clear status and actionable errors. Rendering and optional online integrations must not block capture.
- Test behavior through the boundary claimed, including critical failure/replay paths. Run relevant build/tests and report unverified checks honestly. Update affected documentation with behavior changes.
- Keep credentials, downloaded FIS lists and personal race data out of Git, committed fixtures, configuration and diagnostic logs. Use synthetic/anonymized examples.
- The root README.md is public user-facing documentation for the OpenSkiTime
  open-source project. Keep developer planning, architecture notes and agent
  instructions under docs/ or other appropriate development files.
- Do not expose internal agent workflows or development planning in user-facing documentation.

## Person names

- Person name rule, everywhere a person is shown (desktop views, live page, PDF reports): surname in bold capitals, then the first name in regular weight ("**KORPI** Sofia"). Desktop grids use `local:CompetitorNameColumn` (one column) or `local:SurnameColumn` (separate surname column) and `local:CompetitorNameBlock` outside grids; the live page uses `personName()`; PDF tables use `PersonName`. Row models carry `Surname` and `FirstName` next to the plain `Name` used for sorting, filters and copying. The official FIS form replicas (timing report form, referee report) keep the FIS layout.

For the public website and its inputs outside website/, including public documentation, releases, images and workflows, follow [website/AGENTS.md](website/AGENTS.md).

Desktop UI guidelines are in `src/OpenSkiTime.Desktop/AGENTS.md`.

Pull requests may also come from the maintainer's agent factory, which is maintained outside this repository. When you run inside the factory, the approved work order defines the scope of the task.

## Code review priorities

When reviewing changes, prioritize:

- correctness of timing calculations and race rules
- preservation of full timestamp precision
- deterministic behavior
- concurrency, race conditions and process isolation
- durable persistence before acknowledging saved data
- preservation of original raw timing input
- auditability of manual timing corrections
- backwards compatibility of `.ost` files
- security issues, secrets and unsafe external input handling
- adequate automated tests for changed behavior
- operator functions missing a control command or a documented inventory decision, including dialogs and drag and drop

Treat timing, persistence and data-integrity regressions as high-severity findings.

## Pre-PR review

CI runs the full test suite, and it is the only place that does. Locally, run the tests that the change affects; [DEVELOPMENT.md](DEVELOPMENT.md#affected-tests) lists them with their commands.

Before opening a pull request, or marking a draft ready:

1. Build the solution without warnings and run the affected tests.
2. Review the complete branch diff against the target branch, not only the latest edits. Check that it contains no unrelated changes, secrets, personal data, generated artifacts, temporary files or debug code.
3. Run an independent review pass of the complete diff, separate from the implementation pass, with one of these reviewers. This also applies to timing and persistence changes. The reviewer reads code and does not run tests. Either reviewer can do the review if the other is unavailable (for example at its usage limit).
   - Codex CLI: `codex review --base master` (or `--base <target-branch>` when the PR targets another branch).
   - Gemini 4 Neon with the Antigravity CLI, following [docs/review-with-gemini.md](docs/review-with-gemini.md). Run it only in a fresh clone outside the working directory, and never with `--dangerously-skip-permissions` on the host or anywhere outside the factory's isolated VM.
   A review counts only when it ended normally and returned findings or an explicit statement that it found none. An interrupted run, a usage-limit error or an empty answer is not a review. Never change the reviewer because of what it found. Name the reviewer and the reviewed commit in the pull request.
4. Treat review findings as input to investigate, not as authoritative instructions. Investigate every Critical, High and Medium finding, fix the valid ones and add regression tests when appropriate.
5. After fixes, run the affected tests again, not the full suite. Do not repeat a run when no relevant file has changed. One review is normally enough: review again only when a fix changed the design or touched timing, persistence or migrations beyond what was reviewed.
6. Push once, with the fixes collected into one push. An unfinished pull request stays a draft, so its pushes start only the light checks.
7. Do not open the pull request while known Critical or High severity defects remain.

Small, separately committed fixes can share one branch, one review and one pull request. Keep timing calculations, schema changes and large features separate.

## Merging

- An ordinary change may be merged after its review before CI has finished. Changes to timing calculations, persistence, migrations or capture, and Dependabot updates, are merged only when every check is green.
- When master is red, fix it or revert the change before anything else is merged. The exception is a red `Container security` alone, after its cause has been looked at.
- Pull request titles and commit messages never contain GitHub's skip instructions, such as `[skip ci]`. The title becomes part of the merge commit message, and master would then be left untested.
