# Changelog: OpenSkiTime live timing server

All notable changes to the hosted live timing server (`live.openskiti.me`) are recorded here. Each section becomes the release notes of the matching `live-vX.Y.Z` GitHub release. The desktop application is versioned separately; see [CHANGELOG.md](CHANGELOG.md).

Server versions are independent of application versions. Compatibility between them is defined by the **live protocol** version (`LiveProtocol.Version`). A server lists the protocol it supports; an application release states the protocol it uses. Increment the protocol only for an incompatible publishing API change.

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/).

## [Unreleased]

## [0.12.3] - 2026-12-30

Live protocol: 2

### Changed

- The live server asks crawlers to skip all paths and marks responses as non-indexable. Spectators can still follow links from the organizer.

### Fixed

- When a run finishes, the results page returns all classes to that run's start order. The last finisher remains visible above the table.

## [0.12.2] - 2026-12-15

Live protocol: 2

### Changed

- Forerunners leave the race page when the first racer of the run starts, also a forerunner whose finish was never taken. A DNS or NPS marked ahead of time does not count as a start.
- The difference to the leader is shown in seconds under one minute (`+1.23`) and with minutes only from one minute on (`+1:02.34`).

## [0.12.1] - 2026-12-05

Live protocol: 2

### Changed

- Shared PDFs have their own view: a **Documents** button beside the Run buttons (or **Entries** before the draw) shows the document list instead of the results, and a Run button returns to the race. ([#150](https://github.com/tnakeli/OpenSkiTime/issues/150))

### Fixed

- The race page shows its **Documents** again. A page that subscribed with Live API v2 never asked for the document list, so published PDFs stayed hidden although the server listed them. ([#146](https://github.com/tnakeli/OpenSkiTime/issues/146), [#150](https://github.com/tnakeli/OpenSkiTime/issues/150))

## [0.12.0] - 2026-12-05

Live protocol: 2

### Added

- Live API v2 adds pre-draw races with `?api=2` and `WatchSync(sessionId, 2)`. The race page can show announcements and optional entries before the draw. Live API v1 keeps working for at least 12 months after this release, and publisher protocol stays at version 2. ([#147](https://github.com/tnakeli/OpenSkiTime/issues/147))
- Live race pages show a **Documents** section with PDF titles, update times and sizes. The section updates as reports change, and the previous copy stays online while a replacement uploads. ([#150](https://github.com/tnakeli/OpenSkiTime/issues/150))

- Live race pages show organizer announcements on desktop and mobile. Posts and clears update the page immediately, and full Live API snapshots include active announcements. ([#145](https://github.com/tnakeli/OpenSkiTime/issues/145))
- Sessions can carry PDF documents for their viewers, for example a start list. Documents are content addressed (SHA-256), held in the server's memory only and removed with the session, a restart or when the organizer drops them. A file is at most 10 MiB, a session has at most 20 documents and 50 MiB, and the server holds at most 256 MiB in all (`LiveTiming__DocumentMaxMegabytes`); an upload over a limit is refused and never evicts another session's documents. The PDF is served as `application/pdf` with `nosniff`, an inline `Content-Disposition` and a restrictive `Content-Security-Policy`. An upload is checked (session token first, then size, `%PDF-` and hash) before anything is stored, a slow upload never delays result publishing (the publisher cancels a running upload when results become pending), and concurrent uploads count against the server-wide limit before any byte is read. `GET /api/capabilities` tells publishers whether a server supports documents; older servers do not, and result publishing is unchanged (live protocol stays 2). ([#149](https://github.com/tnakeli/OpenSkiTime/issues/149))

- The race list and race pages now have a favicon (`favicon.svg`, `favicon.ico`) and an iPhone home-screen icon (`apple-touch-icon.png`), served by the live server itself and cached by browsers for a day. ([#128](https://github.com/tnakeli/OpenSkiTime/issues/128))

### Fixed

- PDF uploads yield to live result publishing by default. The server caps concurrent PDF downloads and returns HTTP 503 when all download slots are in use, leaving connection capacity for results. ([#200](https://github.com/tnakeli/OpenSkiTime/issues/200))

## [0.11.0] - 2026-11-25

Live protocol: 2

### Added

- Reading published races is now a documented public API, version 1: [Live API](https://openskiti.me/live-api/) with OpenAPI, JSON Schema and JavaScript, .NET and Java example readers. The server itself did not change for this; live 0.10.0 already works. An incompatible change to the API will be announced here beforehand.

### Security

- One publisher key holds at most 25 live sessions (`LiveTiming__MaxSessionsPerPublisher`), so one key cannot fill the server. Deleting a session frees its slot, but a key with 100 deleted sessions (four times the limit) whose tokens have not yet expired cannot create new ones. Removing a key revokes the tokens it issued. Tokens issued by earlier versions stay valid until they expire.
- The server-wide music limit counts received tracks, so a declared playlist no longer blocks other sessions.
- Over the server-wide clip limit, clips are evicted from the session holding the most clip bytes, so one session cannot silence another.
- Subscriptions on a viewer connection are paced like resync requests.

## [0.10.0] - 2026-11-08

Live protocol: 2

### Added

- Race page for races with classes (Club races of OpenSkiTime 0.3.0 and later): the results are listed class by class, each class under its own heading. The **active class** comes first: the class of the latest finisher (or DNF/DSQ), else of the racer on course or next to start; the other classes follow in start order. Ranks, differences, totals and **+/−** are within the class. A race without classes looks as before.
- Races with up to 99 runs (for example training races) can be published.

### Changed

- Person names follow one rule everywhere on the page: surname in bold capitals, then the first name in regular weight.

### Security

- The server image installs the fixed `apt` and `libapt-pkg` packages (CVE-2026-109518).

## [0.9.0] - 2026-10-25

Live protocol: 2

### Changed

- Race pages receive each change as a small delta instead of the complete results after every update, which cuts the server's outbound traffic for large audiences. Every page still converges to the published results: a page that misses a change notices it (at the latest from a sync message every 30 seconds) and fetches the complete state again.
- Pages opened before this release keep working unchanged and receive the complete results after every update. That compatibility path will be removed in a later release.

### Fixed

- A race deleted while a page was disconnected now shows **Session ended** when the page reconnects, instead of keeping the last results as waiting for the publisher indefinitely. (A server restart in between still forgets the deletion.)
- A page that subscribed while results were being published, or results published at the same moment, could briefly receive an older state after a newer one; every page now receives a race's updates in order.

## [0.8.1] - 2026-10-25

Live protocol: 2

### Changed

- Race page: **+/−** now follows the provisional standing during the run. Racers who were ahead after the previous run and are still to come count as ahead. So a racer passed by one of them keeps their value, one passed by someone from behind loses a place, and every finish or drop-out behind updates the value. When everyone has run it equals the final places gained.

## [0.8.0] - 2026-10-25

Live protocol: 2

### Added

- Race page: every time shows its rank at that point in brackets, the fastest in bold: intermediate and sector times among the run's times there, and run times by their run rank.
- From Run 2 on, a **+/−** column shows the places gained or lost since the previous run, like the "Pr" column of FIS live timing (▲ up, ▼ down, ◀ unchanged).

### Changed

- On phones, places gained sit under rank and bib, and the nation is shown with the club under the name, leaving room for the times and their ranks.

## [0.7.0] - 2026-10-25

Live protocol: 2

### Added

- Race page: search racers by name, club, nation or bib, and keep searches as filters with Enter. Select nations and clubs in the race statistics to add them as filters too; several of one kind show the racers of any of them. Filters show as removable chips with the number of racers shown; ranks stay those of the whole race.
- Favorites: a star on each racer makes them a favorite in the viewer's own browser (never sent to the server). **★ Favorites** shows only them, and the front page lists the favorites with their results in every race being published.
- The race page footer shows how many viewers are watching the race now.

### Fixed

- Race page: the banner follows the course from the top: the racer after next, the next racer, then the racers on course from the one who started last down to the one nearest the finish. Both groups were shown in start order.
- Race radio: speech no longer drifts behind the race while the radio plays. A conversation that could not start within 15 seconds of its arrival because others were playing is skipped, as when joining. The hosts' own talk stops at its next sentence when race news arrives.

## [0.6.0] - 2026-10-24

Live protocol: 2

### Changed

- Race page: the banner follows the course with one row per racer and a pictogram: the next two racers in the start gate, everyone on course with the running time, and the latest finisher with time and rank. The competition name has place, discipline and date under it.
- A race whose racers all have the same nation shows no nation information.
- The banner is as wide as the results, and a highlighted result row has one frame around the whole row.

### Fixed

- Country flags show on Windows desktop browsers too, drawn with a bundled flag font (Twemoji Country Flags, CC-BY 4.0) where the system has no flag emoji.
- A racer on course always has a ticking running time, in the banner and in the results, also when the timing device's start time or date differs from real time; the time then runs from when the viewer saw the start.

## [0.5.0] - 2026-10-24

Live protocol: 2

### Added

- Race page: the country flag beside each nation code (where the device draws flag emoji) with the country name as tooltip, the next two racers in the start gate, and race statistics under the results: racers, nations and clubs, and per run the starters, finished, DNS, DNF and DSQ. Racers by nation and by club open on click.
- Phones get two-line cells (name over club, Run 1 over Run 2, total over difference) instead of a wide table that scrolls sideways.
- Operator load report `GET /api/sessions/{id}/stats` (session token): viewers now and over the last hour, viewers on the whole server, response times, CPU, memory and queued work. The live timing control panel of the next OpenSkiTime release shows it for Local and Cloud. Compatible addition; live protocol stays 2.

### Changed

- Race page: no status column; DNS, DNF, DSQ and NPS are shown in the run's time column and a racer on course has the running time there. The latest finisher stays highlighted for ten seconds instead of six.

### Fixed

- Race radio: the viewer no longer waits for a line of a conversation that the server already withdrew.

## [0.4.1] - 2026-10-23

Live protocol: 2

### Fixed

- Race radio: a line that becomes outdated while it plays (a start or finish moves places and counts on) is no longer cut off mid-word; it is spoken to the end and the rest of its conversation is skipped.

## [0.4.0] - 2026-10-23

Live protocol: 2

### Added

- Optional race radio: viewers can press ▶ Radio on the race page to hear short Finnish AI commentary when the organizer has enabled it. The control appears only while the radio is healthy and never starts playing by itself. Clips are kept only in memory, expire within minutes, are dropped when the results contradict them and are deleted with the session. Optional background music chosen by the organizer plays softly under the commentary and can be turned off with ♪ Music; it is kept in memory (`LiveTiming__RadioMusicMaxMegabytes`, default 256) and deleted with the session.

### Changed

- Live protocol 2: adds the radio status, clip and music endpoints, the `Radio` announcement and the competition's optional run count. Publishers using protocol 1 are refused with HTTP 426; update OpenSkiTime to publish to this server.

## [0.3.0] - 2026-10-14

Live protocol: 1

### Added

- Forerunners: the race page shows each forerunner's progress (at start, on course, finished, DNS/DNF) and includes forerunners on course in the banner. Their times are never published.

### Changed

- The top of the race page is one compact bar (two rows on phones): competition, run and split selectors, update time and connection. The page no longer repeats the product name; it is in the browser tab title.
- On course is a list: every racer on course of the current run, one per line, with a running time that ticks in real time. The banner also shows the last finisher of the current run with time and rank, or DNF/DSQ when that was the latest outcome, highlighted for a few seconds when it changes.
- Refreshed live results page: light theme by default with white surfaces and strong blue accents, a compact header and run selectors so the results start higher on phones, larger result text and aligned times. Viewers whose device uses a dark theme keep a dark page.
- When every starter of the current run has finished or been classified, the race banner shows "Run N complete" instead of an empty "On course · —".

## [0.2.0] - 2026-10-05

Live protocol: 1

### Added

- Viewers can switch between intermediate times (from the start) and sector times (between consecutive timing points, the last sector ending at the finish), each in its own column. The choice is remembered in the browser.
- From Run 2 on, the race view shows each earlier run's time next to the current run and always shows the total.

### Changed

- Viewers follow the race to the new current run when it changes; a run picked by the viewer stays selected only until the race moves on.

## [0.1.3] - 2026-10-04

Live protocol: 1

### Added

- Responses and `/health` report the supported live protocol version. Publishers that declare a different protocol are refused with HTTP 426 before any change, and the application reports that the server is incompatible.

## [0.1.2] - 2026-10-04

Live protocol: 1 (implicit)

### Fixed

- Active publishers restore the full live state after a server restart, new revision or scale to zero, and connected viewers reconnect.

## [0.1.1] - 2026-10-04

Live protocol: 1 (implicit)

### Fixed

- Deployment waits for the new revision before verification.

## [0.1.0] - 2026-10-04

Live protocol: 1 (implicit)

### Added

- First hosted deployment: public race list, responsive race view, publisher keys for session creation and `security.txt`.

[Unreleased]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.12.3...HEAD
[0.12.3]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.12.2...live-v0.12.3
[0.12.2]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.12.1...live-v0.12.2
[0.12.1]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.12.0...live-v0.12.1
[0.12.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.11.0...live-v0.12.0
[0.11.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.10.0...live-v0.11.0
[0.10.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.9.0...live-v0.10.0
[0.9.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.8.1...live-v0.9.0
[0.8.1]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.8.0...live-v0.8.1
[0.8.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.7.0...live-v0.8.0
[0.7.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.6.0...live-v0.7.0
[0.6.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.5.0...live-v0.6.0
[0.5.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.4.1...live-v0.5.0
[0.4.1]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.4.0...live-v0.4.1
[0.4.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.3.0...live-v0.4.0
[0.3.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.2.0...live-v0.3.0
[0.2.0]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.1.3...live-v0.2.0
[0.1.3]: https://github.com/tnakeli/OpenSkiTime/releases/tag/live-v0.1.3
[0.1.2]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.1.1...live-v0.1.2
[0.1.1]: https://github.com/tnakeli/OpenSkiTime/compare/live-v0.1.0...live-v0.1.1
[0.1.0]: https://github.com/tnakeli/OpenSkiTime/tree/live-v0.1.0
