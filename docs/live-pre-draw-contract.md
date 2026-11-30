# Pre-draw Live API contract (design for 127-B)

Status: **proposal, awaiting maintainer approval.** Approval of this document gates 127-C (implementation). Nothing in this document is implemented; no production code, schema, website page, test or changelog was changed by it. All examples use synthetic data.

## 1. Problem

A race is often announced and its entry list is known before the draw. Today the server publishes a race only when a complete `LiveSnapshot` exists, and that snapshot cannot describe a race without a start list:

- `LiveSnapshot.Validate` requires at least one run and a `currentRun` that names a run in `runs` (`LiveContracts.cs`). Bibs are integers from 1 and unique; every run's `startOrder` and `results` refer to bibs.
- `GET /api/sessions` lists only sessions that have state (`SessionStore.List`), and `GET /api/sessions/{id}/state` answers 404 without state.
- `WatchSync` answers `Awaiting` for a session without state; the schema documents `Awaiting` as "created but unpublished, not yet restored after a restart, or unknown".

The obvious workaround, a published **artificial Run 1** (empty start order, or placeholder bibs), must be rejected (section 3). The published Live API v1 promises that existing readers keep working (`docs/live-timing.md`, "Live API" section: only compatible additions; an incompatible change needs a new `LiveSync.Version`, a server serving both versions for a transition period, and an announcement in `CHANGELOG-LIVE.md` beforehand).

## 2. Baseline evidence (observed in this design run)

Checks run on the Windows VM without modifying any file (`git status` was clean afterwards):

| Check | Result |
|---|---|
| `node --test scripts/tests/live-api.test.mjs` | **Passed**: 8 tests, 8 pass, 0 fail (schema references, documented statuses and versions equal the server's, one SignalR client for Java reader/page/verification, page JSON samples match the schema, validator self-test, reader and page follow the same rules over random message sequences, changes between states, integer time formatting). |
| `node tests/live-api/verify.mjs --readers=js` | **Could not run**: `ERR_MODULE_NOT_FOUND` for `@microsoft/signalr`. `tests/live-api/node_modules` does not exist, `npm ci` needs the network, and the VM is offline. The server assembly (`src/OpenSkiTime.LiveTiming.Server/bin/Release/...`) was also not built, to keep the tree unmodified. |
| `verify.mjs` with the .NET and Java readers | **Not run.** `dotnet` exists; `java` and `mvn` are not installed. |
| End-to-end behavior of readers against a server | **Unverified here.** The statements about the .NET and Java readers below come from reading `live-reader.cs` and `LiveReader.java`, not from running them. |

So the compatibility matrix in section 6 is grounded in source reading plus the passing `live-api.test.mjs`; the multi-runtime `verify.mjs` run is a human verification step and a mandatory exit criterion for 127-C (section 10).

## 3. Options evaluated

| Option | Description | Verdict |
|---|---|---|
| **A. Artificial Run 1** | Publish a normal `LiveSnapshot` with `currentRun: 1`, a Run 1 with empty `startOrder`/`results`, and (for entries) invented bibs. | **Rejected.** See below. |
| **B. Additive status in v1** | Add a status such as `PreDraw` to `LiveSessionStatus`, send it to every `WatchSync(id, 1)` subscriber, list pre-draw races in `/api/sessions`. | Not recommended: changes what existing readers receive and what the list promises. |
| **C. Version-gated pre-draw (recommended)** | v1 is frozen. A new viewer synchronization version 2 (`WatchSync(id, 2)`) and new `/api/v2/...` read endpoints expose pre-draw. The server serves v1 and v2 at the same time. A v1 reader sees a pre-draw session exactly as it sees an unpublished one today (`Awaiting`, absent from the list, 404 on state). | **Recommended.** |

Why the artificial Run 1 is ruled out:

1. **It lies to v1 readers.** A reader or page that shows "Run 1" presents a run that does not exist: `live.js` buttons per run, run counters, `Run 1 to start` for favorites (`outcome` maps `Ready` to "to start"), statistics (starters, still to start) and `Run N complete` (`complete` requires `startOrder.length > 0`, so an empty Run 1 is never "complete" but a placeholder one could be).
2. **It breaks radio rules.** `RacePhases.Derive` returns `BeforeStart` for Run 1 with no started rows; the producer allows `NextStarter`, `EventContext` and `General` in that phase (`RadioProducer.cs`). A fake Run 1 would let the hosts talk about a "next starter" who does not exist.
3. **It needs fake bibs.** `Competitor.bib` is required, unique, 1 to 99999, and results/start orders refer to it. Any invented bib would later change at the draw, so the same `bib` would identify different racers across states; v1 deltas key rows by `bib` (`merge`), so a re-numbering is only representable as a complete state, and readers that cache by bib show wrong racers.
4. **It makes the transition invisible.** Without a distinct state, a reader cannot tell "not drawn yet" from "drawn, nobody started", so it cannot explain the wait or avoid showing ranks.
5. **It conflicts with the schema's meaning.** `listCreatedAt` is "when the start list of the run was created"; a placeholder would have to invent it.

Why not option B: it keeps one version but makes the same `Sync` message carry a status that v1 readers were never promised. The schema text does say new status values may be added and readers ignore what they do not know, and the readers do degrade safely (section 6). But the same promise covers the **list**: `GET /api/sessions` is documented as "every race with published state", and the front page and the favorites code fetch `/state` for every listed race and rely on a 200. Listing a pre-draw race to v1 clients would produce a stream of 404s and a race that appears in third-party apps with nothing to show. Option C gives pre-draw-aware clients the full information and costs v1 clients nothing.

## 4. Recommended design

### 4.1 Principles

1. **v1 is frozen.** `GET /api/sessions`, `GET /api/sessions/{id}/state`, `WatchSync(id, 1)`, `Resync`, `Sync`, `Delta`, `Beacon` and the schema's `Race`, `State`, `SyncMessage`, `DeltaMessage`, `BeaconMessage` keep their current meaning. Pre-draw adds nothing to them.
2. **Pre-draw is a state of the session before the first run exists**, not a run. It ends exactly when the publisher publishes the first complete `LiveSnapshot` (a real Run 1 with a real start order and real bibs).
3. **No downgrade.** A session never returns from `Live` to `PreDraw`. A re-draw before the start is a normal `Live` change (Run 1 start order changes are already sent as a full `Sync`; `LiveSync.Delta` returns null when `StartOrder` changes).
4. **One source of truth.** The server stores one pre-draw document and one snapshot per session; v1 and v2 views are projections of them. It never stores two versions of the race.

### 4.2 Pre-draw document

Published by the desktop publisher with a new endpoint `PUT /api/sessions/{id}/pre-draw` (bearer publisher token, same validation limits and text rules as the snapshot; rejected with 409 once the session has a `LiveSnapshot`). Shape (JSON, camelCase like the rest of the API):

```json
{
  "competition": { "name": "Synthetic Cup GS", "place": "Example Hill", "discipline": "GS", "date": "2027-02-14",
                   "isFis": false, "codex": "", "gender": "W", "category": "U16",
                   "intermediateCount": 2, "slope": "", "runCount": 2 },
  "entries": [
    { "lastName": "Testova", "firstName": "Anna", "nation": "FIN", "club": "Example SC", "fisCode": "", "category": "U16" }
  ],
  "entriesPublished": true,
  "updatedAt": "2027-02-13T18:00:00+02:00",
  "paused": false
}
```

- `entries` has **no `bib`** property. `entriesPublished: false` (the operator's choice, off by default because an entry list is personal data) sends `entries: []`; the race is then announced without names.
- `competition` is the existing `Competition` object, so a pre-draw race list entry and a live one have the same metadata. `runCount` carries the planned runs (0 when unknown, as today).
- The server assigns a `generation` and a `revision` to the pre-draw document like it does for state, so v2 clients can detect gaps.

### 4.3 Read API, version 2

Everything below is new and additive. Nothing existing is changed.

#### `GET /api/v2/sessions`

Returns every race the server knows to be live or pre-draw, newest date first (same ordering as v1). Each item is the v1 `Race` object plus:

| Property | Type | Meaning |
|---|---|---|
| `phase` | `"PreDraw"` or `"Live"` | `PreDraw`: no start list yet. `Live`: a `LiveSnapshot` exists (including a drawn race nobody has started). |

`GET /api/sessions` (v1) returns exactly what it returns today: only `Live` races. 429 behaves as today.

#### `GET /api/v2/sessions/{id}/state`

Returns the same envelope as the `Sync` message (schema `SyncMessage`) extended by `preDraw`:

```json
{ "status": "PreDraw", "generation": "g-4f1c", "revision": 3, "state": null, "preDraw": { "...": "the document of 4.2" } }
```

- `status` `Live`: `state` set, `preDraw` null: identical to the v1 `Sync` content.
- `status` `PreDraw`: `state` null, `preDraw` set, `generation` and `revision` set.
- Unknown, awaiting, deleted or expired: 404, like v1 (HTTP cannot carry the `Deleted`/`Awaiting` distinction any better today).
- `GET /api/sessions/{id}/state` (v1) still answers 404 for a `PreDraw` session.

### 4.4 SignalR

| Message / method | v1 subscriber (`WatchSync(id, 1)`) | v2 subscriber (`WatchSync(id, 2)`) |
|---|---|---|
| Reply to `WatchSync`, `Resync` | `Sync{status: Awaiting}` while `PreDraw`, as for any session without state. | `Sync{status: PreDraw, generation, revision, state: null, preDraw}`. |
| Pre-draw change (entries edited, pause, metadata) | Nothing sent (v1 clients are not woken by data they cannot show). | `Sync{status: PreDraw}` with the new `revision` (a pre-draw document is small and bounded, so no delta; always the complete document). |
| First publication of a `LiveSnapshot` | `Sync{status: Live, generation: new, revision, state}`, exactly the message sent today when a session first gets state. | The same `Sync{status: Live}` message. |
| Later changes | `Delta` / `Sync` as today. | Unchanged from v1. |
| `Beacon` about every 30 s | `{status: Awaiting}` while `PreDraw`. | `{status: PreDraw, generation, revision}`. |
| `Deleted` | As today. | As today. |

Rules:

- `WatchSync` accepts the versions the server supports, `{1, 2}`; today it throws `HubException("Unsupported sync version.")` for any value other than `LiveSync.Version`. The version a client sends selects the message variant for that connection. `Context.Items["sync"]` becomes the version number (or the group is per version), so the feed sends each connection the variant it asked for.
- `PreDraw` has a generation and revision **only for v2 clients**. A v2 reader applies the same rule as for `Live`: a `Sync` is the newest message on its connection. A v2 `Beacon` confirms the reader's state only when **status, generation and revision all match** the state the reader holds; any difference asks for `Resync()` (for example the reader holds `PreDraw` generation g1 revision 1 and the beacon says `Live` generation g2 revision 1). Revision alone is never compared across statuses or generations, because the first `Live` generation also starts at revision 1. Existing v1 resync behavior is unchanged. 127-C must test a page that misses the transition `Sync` when both revisions are 1.
- The v2 `Sync` for `PreDraw` keeps the reader state machine unchanged except for a fourth phase value `predraw` (it shows entries). A reader written for v2 that sees `Sync{Live}` replaces everything.
- **Clearing the pre-draw view.** Unlike `awaiting`, which today retains the last rendered state, `predraw` data is never retained. A v2 page discards its pre-draw document and rendered entry rows on `Sync{Awaiting}` (expiry, rollback, restart before restore), `Deleted`, fallback to `WatchSync(id, 1)` or `Watch`, `Sync{PreDraw}` with `entriesPublished: false` (list withdrawn; only the session header remains), `Sync{Live}` (replaced by real state), and a failed `Resync`. It then shows the matching status text with no names. 127-C page tests must cover each case on a page that has already displayed entries.
- A server that does not know version 2 answers `WatchSync(id, 2)` with the existing "Unsupported sync version." error. The page already handles this by falling back (`live.js`: an error reply to `WatchSync` leads to `Watch`); for v2 the fallback must go to `WatchSync(id, 1)` first (section 7).
- `Watch(sessionId)` (pre-sync pages) is untouched: it receives `State` only after a snapshot exists and `null` otherwise, so it never sees pre-draw.

### 4.5 Capability and version negotiation

- `GET /health` gains an additive `capabilities` array, for example `{ "status": "Running", "processId": 1, "protocol": 2, "capabilities": ["viewer-sync-1", "viewer-sync-2", "pre-draw"] }`. Clients ignore unknown properties; older servers lack it, which means "viewer-sync-1 only".
- A viewer client chooses its version itself: it calls `WatchSync(id, 2)` and, on the hub error, `WatchSync(id, 1)`. This needs no extra round trip on current servers and lets a new page work against an older server after a rollback.
- Responses to `/api/v2/...` are the capability signal for the HTTP side; a 404 on `/api/v2/sessions` from an older server means "v1 only".
- Publisher side: `LiveProtocol.Version` stays **2**. The pre-draw endpoint is purely additive; an older server answers it with 404/405 and the new desktop reports "this server cannot publish a pre-draw race, update the server" and stays unpublished. The publisher learns about support from `capabilities` in `/health` before it calls the endpoint. The existing check refuses a request with a different declared protocol with HTTP 426 (`Program.cs`), so a bump to 3 would lock out every deployed desktop at once; avoid it unless an existing publishing endpoint changes incompatibly (it does not here).

### 4.6 Pre-draw to first-run transition

1. Publisher creates the session as today (`POST /api/sessions`), then `PUT .../pre-draw` (optional, repeatable).
2. The draw is done on the desktop and the first run's start list exists. The publisher publishes the first full `LiveSnapshot` with `PUT .../state`. **This is the transition.** It is atomic on the server: the pre-draw document is removed and the state stored in one lock; no message ever shows both.
   **Ordering.** The store lock alone does not order broadcasts: a pre-draw update could release the lock, and its `Sync{PreDraw}` could then be sent after the first `Sync{Live}`, so a v2 page would replace real results with the entry list. Therefore every pre-draw mutation *and its broadcast*, the first publication (`PUT .../state`) and its broadcast, deletion, the replies to `WatchSync` and `Resync`, and the `Beacon` of a session run under the same per-session `LiveFeed` gate (one lock or one serialized queue per session, held from the store change to the send). With this gate no `Sync{PreDraw}` can follow the first `Sync{Live}` of a session on any connection, and the rule "a `Sync` is the newest message on its connection" holds. 127-C must add a concurrent test: a pre-draw update races the first publication many times, and no connection ever receives `PreDraw` after `Live` for the same session.
3. All subscribers receive `Sync{status: Live}` with a new `generation`. v1 readers apply it like the first state after an `Awaiting` (their phase goes from `awaiting` to `live`). v2 readers replace the pre-draw view.
4. `GET /api/sessions` now lists the race; `GET /api/v2/sessions` changes its `phase` from `PreDraw` to `Live`. The session ID does not change.
5. Entries are not merged into the snapshot automatically. The snapshot's `competitors` list is authoritative and carries bibs; a pre-draw entry list is then dropped (not retained, not served).
6. If the publisher withdraws pre-draw (e.g. the race is cancelled), `DELETE /api/sessions/{id}` behaves as today.
7. A session with a pre-draw document but no snapshot expires and counts toward the publisher's session limit exactly like an unpublished session today (`MaxSessionsPerPublisher`); the pre-draw document has the same fourteen-day maximum lifetime and RAM-only storage rule as the state. After a server restart the session is `Awaiting` until the publisher restores it, as today. The publisher restores from its own authoritative race state: until it has published a first real run it restores the pre-draw document; **once it has published its first real run it restores only a full snapshot for that session ID, never the pre-draw document**, and the session stays `Awaiting` until that snapshot is accepted. The server never accepts a pre-draw `PUT` for a session that has received a snapshot, so an open v2 page cannot return from `Live` to the entry list. 127-C must add a restart-after-transition test.

## 5. Behavior for older clients

| Client | What it experiences |
|---|---|
| v1 reader (any example reader, `WatchSync(id, 1)`) | A pre-draw session is not in `/api/sessions`. If the ID is known (from a link), `/state` returns 404 and the hub reports `Awaiting`. When the first run is published it receives `Sync{Live}` and works exactly as before. No unknown message, property or status ever reaches it. |
| Page of the current release, already open | Same as v1 (it speaks `WatchSync(id, 1)`): "Awaiting publisher", then the live race when the first run arrives, with no reload. Its front page does not list pre-draw races. |
| Page from before viewer synchronization (`Watch`) | Receives no message before the first state, as today. |
| New page against an old server | `WatchSync(id, 2)` fails with the "Unsupported sync version." error, the page subscribes with `WatchSync(id, 1)` and behaves like the old page (no pre-draw view). |
| New server restarted or rolled back while pages are open | A rollback to a v1-only server answers v2 resubscriptions with the error; pages fall back to v1 and show "Awaiting publisher" for pre-draw races, which is the pre-draw behavior of that server anyway. |

## 6. Compatibility matrix

Evidence column: **S** = source reading in this run; **T** = `node --test scripts/tests/live-api.test.mjs` passed (section 2); **V** = needs `tests/live-api/verify.mjs`, not run here.

| Consumer | File | Depends on | Effect of the recommended change | Evidence |
|---|---|---|---|---|
| JavaScript reader | `website/live-api/live-reader.mjs` | `WatchSync(sessionId, 1)`; `Sync` status: anything other than `Live`/`Deleted` becomes phase `awaiting`; `Beacon` agrees with `awaiting` for any non-Live, non-Deleted status; `currentRun`/`runs` required in `Live` state; `merge` requires listed runs to exist | **No change needed.** Never receives `PreDraw` (v1 subscribers get `Awaiting`). Even if a future server sent an unknown status, it degrades to `awaiting`, not an error. | S, T (random-sequence test compares reader and page), V |
| .NET reader | `website/live-api/live-reader.cs` | Same: `SyncMessage(string Status, ...)`, `Phase.Awaiting` for non-Live, non-Deleted; `WatchSync", sessionId, 1`; unknown properties ignored (comment: "Properties not listed here are ignored") | **No change needed.** | S (not run), V |
| Java reader | `website/live-api/LiveReader.java` | `String status`, `"Live".equals`, `"Deleted".equals`, else `AWAITING`; `WatchSync", sessionId, 1`; Gson ignores unknown JSON properties by default | **No change needed.** | S (not run), V |
| Race page sync | `wwwroot/live-sync.js` (`liveSyncVersion = 1`) | `liveSyncFull`: `Awaiting` keeps last results; beacon agreement by status | **No change for v1 behavior.** A v2 page adds phase `predraw` and the version fallback. | S, T |
| Race page | `wwwroot/live.js` | `next.currentRun`, `next.runs`; `WatchSync(id, liveSyncVersion)`; error reply → `Watch` fallback; front page reads `/api/sessions` then each `/state` | v1 flow unchanged. A v2 page: connects with `WatchSync(id, 2)`, falls back to 1, then to `Watch`; renders an entry list for `PreDraw`; front page uses `/api/v2/sessions` when available. | S |
| Schema and test | `website/live-api/live-api.schema.json`, `scripts/tests/live-api.test.mjs` | Test asserts `SessionStatus.enum` equals the server enum `LiveSessionStatus`, the page quotes `WatchSync(sessionId, <LiveSync.Version>)`, and the three readers contain `"WatchSync", sessionId, <LiveSync.Version>` | **These tests will fail by design when `LiveSync.Version` becomes 2 or `PreDraw` is added to the enum**, and must be updated in 127-C: the readers keep `1` and the test must be changed to "the readers declare a supported version". This is a test-harness change inside 127-C, not here. | T (current), S |
| Verification | `tests/live-api/verify.mjs` | Drives a real server: schema-checks every message; all three readers must output identical lines through a lost message, a restart and a deletion | **Baseline gap:** not run here (section 2). 127-C extends it with a pre-draw scenario (section 10). | V (not run) |

Open point for the maintainer: `verify.mjs` validates every message against the schema; the v2 messages need their own schema definitions (`SyncMessageV2`, `PreDrawDocument`, `RaceV2`) so v1 definitions stay byte-identical.

## 7. Versions and migration

| Item | Proposal | Reason |
|---|---|---|
| `LiveSync.Version` | `1` → `2`: the server supports **{1, 2}**; the constant for the newest version becomes 2 and a `Supported` set is added. | v2 adds a new message variant selected by `WatchSync`. v1 stays accepted. |
| `LiveProtocol.Version` (publisher) | Stays **2**. | The publisher change is additive (new endpoint and `/health.capabilities`); a bump would make every deployed desktop fail with HTTP 426. |
| OpenAPI | `info.version` 1.0.0 stays for v1 paths; v2 paths are documented in a separate section or document `1.1.0`. | v1 content is unchanged. |
| JSON Schema | Additive definitions only; v1 definitions unchanged. | See section 6. |
| Example readers | Keep v1 in their current files. A v2 reader variant (adds `PreDraw` phase) is published only after the server is deployed. | Existing readers must not need an update. |

Dual-version window: from the first server release serving v2 until a separate maintainer decision to retire v1. **This proposal sets no end date for v1**: v1 is the promised API and remains supported while it is documented. Retiring it needs its own announcement.

Timeline (proposed, for the maintainer to confirm):

1. **Approval** of this document (human gate).
2. **Advance notice** in `CHANGELOG-LIVE.md`, under `[Unreleased]`, before the release that enables v2: "Live API: an optional version 2 adds a pre-draw state for races without a start list. Version 1 is unchanged and keeps working; nothing changes for existing readers." Published at least **30 days** before the server release that serves v2, even though v1 is unaffected, because the changelog is where the Live API page promises announcements. (Nothing in v1 is removed, so no longer period is needed.)
3. **127-C**: implement the server (dual `WatchSync`, `PUT .../pre-draw`, v2 endpoints, `/health.capabilities`), the desktop publisher (pre-draw publishing guarded by the capability), the page, schemas, tests, and `docs/live-timing.md`.
4. **Server release** deployed first, **desktop/page** afterwards: the new desktop must find `pre-draw` in `capabilities`, so server-before-desktop is the only safe order. Page and server ship together (the page is served by the server).
5. **Website documentation** (`website/pages/live-api.html`, `openapi.json`, schema) is published **with** the server release, not before it, so the documented API exists when readers find it. The v1 sections are not edited.
6. A v1 sunset, if ever wanted, is a separate decision with its own `CHANGELOG-LIVE.md` notice and transition window.

## 8. Favorites

Favorites are browser-local (`live-favorites.js`, key `openskitime.live.favorites`, never sent to the server). A favorite is `{code, lastName, firstName, nation, club}` and never contains a bib. `liveIsFavorite` matches by FIS code when both have one, else by last and first name. Therefore **bib assignment cannot invalidate a favorite**; no storage change and no migration are needed.

| Moment | Race page | Front page |
|---|---|---|
| Pre-draw, v1 page | Race is "Awaiting publisher"; no stars (no list). | Race not listed; favorites show nothing for it. |
| Pre-draw, v2 page, `entriesPublished: true` | Entry list in published order (alphabetical or as the publisher sends it), each row with the star; `liveIsFavorite` works on the entry (it uses names and FIS code only). Starring stores the same favorite as in a live race. No bib, no times, no ranks, no filters on status. Text: "Draw not done yet". | The race listing carries only summary metadata and `phase`, so the front page requests `GET /api/v2/sessions/{id}/state` for each `PreDraw` race (as it already does for live races) and matches favorites against `preDraw.entries` when `entriesPublished` is true; on a match it lists the race with "Entered, no start number yet". If the draw happened between the list request and the state request, the envelope has `status: Live` and the page handles it as a live race (matching the snapshot as today). A 404 (deleted or expired) skips the race. |
| Pre-draw, `entriesPublished: false` | "Entry list not published", no stars. | Race listed with "Draw not done yet" for nobody; favorites show nothing. |
| First run published, not started | Normal race page; favorite rows show `Run 1 to start` (existing `outcome`); bib appears from the snapshot. A page open in pre-draw replaces the entry list with the results view with no reload. | Existing behavior: reads `/state` of the (now listed) race. |
| Run started and later | Existing behavior unchanged. | Existing behavior unchanged. |

A favorite not matched by any entry (misspelled or missing) shows nothing; there is no fuzzy matching, as today.

## 9. Race radio

Radio is gated by published state: `SessionStore.Room` throws `LiveConflictException` (409) when the session has no state, `SessionStore.Announce` returns `Available = false` without state, and `RadioPlayback.Available` requires `state is { Paused: false }`, an enabled room, no exhausted budget and a heartbeat within 30 seconds (`HeartbeatTimeout`). **Pre-draw is already "no radio" by these rules, and the design keeps it that way.**

| Item | Pre-draw | At the transition and after |
|---|---|---|
| `RacePhases.Derive(LiveSnapshot, now)` | **Not called.** It needs a snapshot and takes `state.Runs.First(x => x.Number == state.CurrentRun)`. The design does **not** add a `PreDraw` value to `RacePhase` (that would change a shared enum used by the worker and the server, and every clip's `Phases`). | First snapshot with Run 1 and no started row: `BeforeStart` (existing). Producer sources allowed there (`NextStarter`, `EventContext`, `General`) become valid because a real start order exists. |
| `SessionStore.Room` | 409 for radio status, music and clip uploads while pre-draw. The radio worker treats this like "session not restored after a restart" (existing handling: retry, no clip generation, no cost). | Works once the snapshot exists. |
| `RadioPlayback.Available` / `SessionStore.Announce` | `Available = false`, no clips, no music. The viewer hides the radio button (`live-radio.js`: `button.hidden = !available`). | Available when enabled and a heartbeat is fresh. |
| Heartbeats | The worker's heartbeat (`PUT .../radio/status`) is refused (409) pre-draw, so no stale heartbeat can make radio appear available. The first heartbeat after the snapshot starts the 30-second window. | Heartbeat timeout rules unchanged. |
| Clips | None can exist: upload needs a room. Clips never carry pre-draw conditions. | Existing `Phases` and `Conditions` apply (`Playable`). A clip tied to `CurrentRun`/bib conditions cannot outlive a re-draw because `Holds` fails when the start order changes. |
| Pause | n/a | A paused state makes radio unavailable, as today. |

The radio worker receives the live projection from the desktop; the desktop must not give it a synthetic snapshot for a pre-draw race (that would be an artificial Run 1 by another route). While no start list exists the worker is idle.

Radio text must not announce an entry list as a start order. Any later "entry list" radio source is out of scope and needs its own design.

## 10. Requirements for 127-C

Gates before implementation (all by maintainer): approve option C; approve `LiveSync.Version` 2 with {1, 2} accepted; approve `LiveProtocol.Version` staying 2 with `/health.capabilities`; approve the notice and release order in section 7.

127-C acceptance additions that follow from this design:

1. All v1 messages and endpoints are byte-compatible with a recorded v1 transcript (golden test for list, state, `Sync`, `Delta`, `Beacon` of a pre-draw session seen by a v1 subscriber: `Awaiting`).
2. `verify.mjs` gets a pre-draw scenario: pre-draw publication, v1 readers (js, dotnet, java) see `Awaiting` and then the first run; a v2 subscriber sees `PreDraw` and then `Live`; a lost message, a restart and a deletion during pre-draw. It must be run with **all three** readers on a machine with network access for `npm ci` and a JDK 17+ with Maven; the result is recorded in the pull request.
3. Server tests for: `WatchSync(id, 2)` and `(id, 1)` in the same session; unsupported version (3) error unchanged; atomic transition; 409 for a pre-draw document once a snapshot exists; radio 409/unavailable pre-draw; session limits and expiry with a pre-draw document; the 426 behavior for protocol 2 unchanged.
4. Page tests (`scripts/tests/live-sync*.test.mjs`): v2 → v1 → `Watch` fallback order; `predraw` phase; transition without reload; favorites matching entries.
5. Documentation updated with the behavior: `docs/live-timing.md` (including its sentence that `Watch` will be removed later: unchanged), `docs/race-radio.md` (pre-draw unavailability), website Live API page (timing in section 7).

## 11. Risks and open questions

- **Entry list privacy.** Publishing names before the draw is the operator's decision; the design defaults to off. The maintainer should confirm.
- **Pre-draw document size.** Same competitor limit as the snapshot (2000); text validation as for snapshot strings.
- **Session ID reuse.** A race published again can get a new ID (documented); not changed.
- **v2 readers must ignore unknown statuses** as v1 readers do, so a later status does not repeat this exercise.
- **Unverified here:** runtime behavior of the .NET and Java readers, the full `verify.mjs`, and any server-side behavior described under "127-C"; they are specified, not tested.
