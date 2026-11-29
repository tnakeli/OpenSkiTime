# Product vision (triage context)

OpenSkiTime is a desktop race-office application for alpine skiing: registration, start lists, timing, results and FIS reporting in one compact workspace. It is used under time pressure in the race office, often offline.

Triage weighs requests against these priorities:

1. **Correct and auditable results.** Timing calculations follow the FIS Timing and Data booklets, keep full timestamp precision, preserve original device input and record every manual correction. Anything that risks this is high risk and needs a narrow scope.
2. **Reliable offline operation.** Local race operation never depends on the network; optional online features (FIS lookups, live timing, publishing) must not block capture.
3. **Operator speed.** Dense, keyboard-friendly, consistent views with clear status and actionable errors.
4. **Portable, safe data.** Each event series is one portable `.ost` file; upgrades are explicit, tested and never lose data.
5. **Simplicity.** Small, direct changes with minimal dependencies. Requests that add configuration, frameworks or features outside the race-office workflow are usually declined or narrowed.

Good factory candidates are well-specified bugs, regression tests, small workflow improvements and documentation fixes. Large features (new device protocols, new FIS integrations, data model changes) should be split, and changes to timing rules or persistence always need the maintainer's careful review.
