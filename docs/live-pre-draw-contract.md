# Live pre-draw contract (127-B)

Status: **proposed design**. Maintainer approval of this document gates implementation task 127-C. Until it is approved, no production code, schema, website page, changelog or test changes for pre-draw live timing.

Scope: how the live timing server, its public Live API v1, the race page, favorites and the race radio represent and serve a race **before the draw** (entries are known, bibs and a start list are not), and how that race becomes a normal live race when the first start list is published. All examples are synthetic.

## 1. Problem

A race exists for organizers and spectators long before the first start list. Today nothing can be published before a start list exists: the desktop builds a snapshot only from a saved timing run (`MainViewModel.BuildLiveSnapshotAsync` throws "Choose a saved timing run." otherwise), and the server answers a session without state as `Awaiting` (viewers), 404 (`GET .../state`) and "not listed" (`GET /api/sessions`).

Every v1 contract assumes a drawn race:

- `LiveSnapshot.Validate` requires `Runs` with 1..99 entries and a `CurrentRun` that exists in `Runs`; every competitor needs a unique bib 1..99999.
- `RacePhases.Derive` starts with `state.Runs.First(x => x.Number == state.CurrentRun)` and would throw without a run.
- The three example readers, the race page and the published JSON Schema (closed: unknown properties are rejected by the validator used in `scripts/tests/live-api.test.mjs`) all read `currentRun`, `runs` and bibs.

## 2. Decisions

These are decisions for 127-C, not open questions.

| # | Decision |
|---|---|
| D1 | **No artificial Run 1.** A race without a start list is never published as a v1 snapshot with an empty or invented Run 1 and invented bibs (section 3.1). |
| D2 | Pre-draw is an **explicit session status `PreDraw`, carried only by Live API version 2**. Version 2 is requested by the reader (`WatchSync(sessionId, 2)`, `?api=2`); the server serves **both versions during a transition window**. |
| D3 | **Version 1 is frozen.** A v1 reader (HTTP or SignalR) never sees a pre-draw payload: the session is not listed, `GET .../state` answers 404, `WatchSync(id, 1)` gets `Awaiting`. Its first data is the first Live snapshot, exactly as today. |
| D4 | Pre-draw to Live is a **new generation** delivered as a complete `Sync` (never a `Delta`), accepted only with Run 1 as current run and a non-empty start order (section 6). |
| D5 | **The publisher owns the no-downgrade guarantee** (section 7). The server's 409 is a best-effort guard inside one server process. |
| D6 | `LiveProtocol.Version` 2 → 3 (publisher API) and `LiveSync.Version` 1 → 2 (viewer API), each with a dual-version window (section 11). |
| D7 | Entry names are published only when the organizer chose to (`entriesPublished`); otherwise the server never receives them (section 5.4). |

## 3. Options evaluated

### 3.1 Option A: artificial Run 1 in v1 (rejected)

Publish a v1 snapshot with `currentRun: 1`, a Run 1 with `startOrder: []`, and the entries as `competitors`.

- Competitors need bibs, so bibs would have to be invented. They would change at the draw, so the `competitors` list, every `Delta` base and every favorite's displayed bib change at the draw while the page shows "Run 1".
- `listCreatedAt` is required and non-default, so a start-list creation time would be invented for a list that does not exist.
- Readers present it as a real run: the example readers print `Run 1` lines and `changes()` treats every missing row as `Ready`; the page shows a run selector, a results table and `Run 1` statistics.
- `RacePhases.Derive` returns `BeforeStart` for such a state, so the race radio would believe the race is about to start; `RadioCondition` kinds `Starters` and `NextStarter` would be evaluated against an empty list.
- It cannot be told apart from a real, drawn Run 1 whose start list is empty after withdrawals, so no reader could ever show an honest "not drawn yet".

Rejected. This is also a hard constraint of the work order.

### 3.2 Option B: new status value inside v1 (rejected as the only mechanism)

Send `status: "PreDraw"` in `Sync`/`Beacon` of `WatchSync(id, 1)`.

- Works only for SignalR. `GET /api/sessions` and `GET .../state` have no place for it: `State` requires `currentRun` and `runs`.
- The published schema is closed and `tests/live-api/verify.mjs` validates every message the server sends against it; `SessionStatus` is checked against the server enum (`scripts/tests/live-api.test.mjs`, test at line 18). A new value would fail both guards and break the promised v1 contract text ("Ignore what you do not know" covers new properties and statuses, but the schema and its published checks say otherwise).
- It would expose children's names to every existing consumer that never asked for them.
- The readers happen to survive it (every reader maps any status other than `Live` and `Deleted` to `awaiting`), but that is an accident of their code, not a promise.

### 3.3 Option C: separate versioned API served in parallel (accepted as the carrier)

Version 2 of the viewer API adds `PreDraw`; version 1 stays byte-identical. The server answers both for a transition window.

### 3.4 Recommendation: C carrying an explicit status (D2)

Version 2 is the existing version-negotiation mechanism used the way it was designed: `WatchSync(sessionId, version)` already refuses unknown versions with a `HubException` and the Live API page already promises "an incompatible change gets a new version ... the previous version keeps working for a transition period". Inside version 2 the pre-draw condition is an explicit status, not a fake run. Opt-in matters for three reasons: nothing changes for existing readers, names of entrants reach only readers that asked for them, and a reader that understands only v1 cannot mistake a pre-draw payload for a race.

## 4. Version and capability negotiation

### 4.1 SignalR

1. A v2 reader invokes `WatchSync(sessionId, 2)`.
2. A server that supports v2 answers with `Sync` as specified below.
3. An older server throws `HubException("Unsupported sync version.")` (today's behavior for any version other than 1; `tests/live-api/verify.mjs` pins it with `WatchSync(id, 99)` at line 295). The reader then invokes `WatchSync(sessionId, 1)` on the same connection. The pacing rule in `LiveHub.Subscribe` applies (a repeated subscription to the same session within 2 seconds is ignored, a switch to another session is refused), so the **fallback must wait at least 2 seconds** after the failed attempt, or the new server must not count a refused attempt as a subscription (127-C chooses; it is a required test, section 12).
4. A reader must not rely on the exception text; any error answer to version 2 means "use version 1".
5. The browser page keeps its existing last resort: an error to `WatchSync` falls back to `Watch` (`live.js` line 455).

`WatchSync(id, 1)` keeps its exact current behavior for all sessions. The server keeps one sync group per version (`sync:` and `sync2:`) so a v1 viewer receives only v1 messages.

### 4.2 HTTP

- A v2 reader adds the query parameter `api=2` to `GET /api/sessions` and `GET /api/sessions/{id}/state`.
- A server that supports v2 sets the response header `X-OpenSkiTime-Live-Api: 1, 2` on every response. A reader treats a missing header as "v1 only", so a v2 reader talking to an older server (which ignores the unknown query parameter and answers in v1 shape) detects this without guessing from the body.
- Requests without `api=2` are v1 and byte-identical to today.
- The existing `X-OpenSkiTime-Live-Protocol` header stays the **publisher** protocol (section 8).

### 4.3 Publisher

The publisher reads `GET /health` (`protocol`, plus the new `supportedProtocols`) before it declares a protocol, declares the highest version both sides support, and sends pre-draw only when 3 is supported (section 8). Against a protocol-2 server it behaves as today: nothing is published before the draw.

## 5. Contracts, version 2

Version 1 contracts are unchanged and not repeated. Names follow the existing JSON (camelCase, enums as strings).

### 5.1 `GET /api/sessions?api=2`

Same array and sort order as v1 (race date descending, then `updatedAt` descending, then ID). Each element has all v1 `Race` properties plus `status`:

```json
{ "sessionId": "00000000-0000-4000-8000-000000000001", "status": "PreDraw",
  "name": "Synthetic Cup giant slalom", "place": "Testitunturi", "discipline": "GS", "date": "2026-12-12",
  "gender": "L", "category": "U16", "isFis": false, "codex": "", "updatedAt": "2026-12-01T08:00:00+00:00", "paused": false }
```

- `status` is `Live` or `PreDraw` (Awaiting and Deleted sessions are never listed, as today).
- A `PreDraw` race is listed even when `entriesPublished` is false: the race exists, only its names are withheld.
- Without `api=2` a `PreDraw` session is **not listed**.
- A session leaves the `PreDraw` listing and appears as `Live` in the same list state change that accepts the first snapshot.

### 5.2 `GET /api/sessions/{id}/state?api=2`

v2 always answers the `SyncMessage` envelope that `WatchSync` uses, so that HTTP readers (for example the front page favorites) obtain generation and revision too:

| Session | Status | Body |
|---|---|---|
| Live | 200 | `{ "status": "Live", "generation": "…", "revision": n, "state": { …v1 state… } }` |
| PreDraw | 200 | `{ "status": "PreDraw", "generation": "…", "revision": n, "state": null, "preDraw": { … } }` |
| none | 404 | as today (unknown, not published, not restored after a restart, expired or deleted) |

Without `api=2`: Live answers the bare v1 state; PreDraw answers 404.

### 5.3 SignalR messages for `WatchSync(id, 2)`

`Sync`, `Delta` and `Beacon` keep their names and v1 fields. Differences:

- `status` of `Sync` and `Beacon` may be `PreDraw`. `generation` and `revision` are set for `Live` **and** `PreDraw`; they are null/0 only for `Awaiting` and `Deleted`.
- `Sync` with `status: "PreDraw"` carries `state: null` and `preDraw`. `preDraw` appears only in that case.
- **No `Delta` for `PreDraw`.** Every accepted pre-draw change (entry added, edited, withdrawn, `entriesPublished` toggled, paused) is a complete `Sync` with the same `generation` and `revision + 1`. A pre-draw list is small and changes rarely; a delta format would add risk for no benefit.
- `Resync` is unchanged: the reply is the current `Sync` in the connection's version.
- `Beacon` for `PreDraw` carries `status`, `generation`, `revision`.

`preDraw` object:

```json
{ "version": 4, "competition": { …same object as v1 state.competition… },
  "entriesPublished": true,
  "entries": [ { "id": "e1", "lastName": "KORPI", "firstName": "Sofia", "nation": "FIN", "club": "Synthetic SC", "fisCode": "", "category": "" } ],
  "updatedAt": "2026-12-01T08:00:00+00:00", "paused": false }
```

- `entries` has no bib (none exists before the draw) and no order meaning; it is the publisher's display order.
- Maximum 2000 entries; the same text validation as v1 competitors (320 characters, no control characters); no duplicate `id`. Names need not be unique: two distinct entrants (for example two non-FIS entrants with the same first and last name and no `fisCode`) are both accepted and both published, because the eventual v1 snapshot can represent both with distinct bibs. Each entry carries an opaque, session-scoped `id` (1–64 characters, assigned by the publisher, stable across pre-draw updates of the same session, meaningless to readers, never a person identifier and not carried into the Live state). The server uses it only to detect duplicate rows and viewers use it as the row key. The server does not reject or merge entries because their names or FIS codes match. Favorites matching name-only entries is described in 9.1.
- `entriesPublished: false` requires `entries: []`.
- The v2 status enum is a **separate server type** (`Live`, `Deleted`, `Awaiting`, `PreDraw`). The existing `LiveSessionStatus` stays as is, because the guard test compares the v1 schema enum with it.
- The v2 schema is a new file next to the v1 schema; the v1 schema and its tests are not edited.

### 5.4 Privacy of entry names

A pre-draw list names entrants, often children, before the organizer has published a start list. `entriesPublished` defaults to false. When it is false the publisher sends `entries: []` and the server never holds the names. Turning it from true to false is a normal accepted change (new revision, empty list) and viewers clear their rows (section 9).

### 5.5 Pause, delete, restart, expiry

- **Pause** (`POST .../pause`) on a `PreDraw` session sets `paused: true`, increments the revision and sends `Sync PreDraw` to v2 viewers; v1 viewers receive nothing.
- **Delete** sends `Deleted` to both versions, as today.
- **Restart or expiry** drops the state: both versions get `Awaiting` on subscribing. After a restart the publisher restores the session (section 7). `HasState` of the stats report is true while the server holds either a pre-draw or a Live state, so the publisher does not resend needlessly.
- Pre-draw sessions use capacity (global and per publisher) like any session, as created sessions already do.

## 6. Pre-draw to Live transition

### 6.1 Server rule (publisher protocol 3, and 2)

`PUT /api/sessions/{id}/state` is validated by `LiveSnapshot.Validate` as today. Additionally, **only while the session is `PreDraw`**:

- accepted if and only if `currentRun == 1`, the snapshot contains Run 1, and Run 1's `startOrder` is non-empty;
- anything else (a competition without competitors, an empty start order, `currentRun != 1`) is rejected with 400 and the session **stays `PreDraw`** (no state change, no message to any viewer).

For a session in any other status (`Awaiting`, `Live`) acceptance is **unchanged**, including snapshots that today are valid but unusual (current run 2 after a restart restore, empty competitors). A protocol-2 publisher therefore needs no change. An ordinary write is a write **without** the transition header below; it also covers the first Live write of a session that never had a pre-draw publication (it is accepted from `Awaiting` as today).

### 6.1a Conditional transition write (protocol 3)

A retained transition snapshot (section 7.1) can be delayed, duplicated or retried, so its copies must not be able to change a session after the transition committed. The transition write is therefore **conditional**:

- The publisher sends `PUT /api/sessions/{id}/state` with the request header `X-OpenSkiTime-Live-Transition-From: <generation>`, where the value is the `PreDraw` generation (g1) it last learned from the server (the response of its last `PUT .../pre-draw`, or `GET .../state?api=2`).
- The server evaluates the header **atomically under the session gate**, before `SessionStore.Replace`. It accepts the write if and only if the session is `PreDraw` **and** its pre-draw generation equals the header value (and 6.1 holds). Then the transition of 6.2 happens.
- In every other case the write is **refused with 409** ("Transition not applicable.", distinct from the pre-draw 409 of 7.2) and **nothing changes**: no state, revision, generation or message. This covers: the session is already `Live` (the transition committed, so a late or duplicate copy is harmless whatever else was published since, including a newer Live snapshot at a higher revision); the session is `Awaiting` (restart or expiry); the session is `PreDraw` with another generation (the server restarted and the pre-draw was restored).
- A request without the header is an ordinary write with today's semantics (replacement, the 6.1 rule while `PreDraw`). The header is accepted only for declared protocol 3.
- Only the single first Live write of a session that had pre-draw carries the header. After the publisher confirmed the transition it never sends the header again, so an old copy cannot be revived by a later write: a copy is refused because the session is no longer in the generation it names.
- The refusal is decided by session state, not by timers or in-process memory of requests, so it holds across a restart (an `Awaiting` session refuses it too).

### 6.2 What the server does on acceptance

1. Stores the Live state with a **new generation** and `revision: 1` (the existing rule "state created from nothing starts a new generation", `SessionStore.Replace`; the pre-draw payload is kept in its own field, so `existing.State` is null).
2. Marks the session `FirstRunPublished` in RAM (for the 409 guard).
3. Sends, under the session's gate, in this order:
   - to the v2 sync group: `Sync { status: "Live", generation: new, revision: 1, state }` (never a `Delta`);
   - to the v1 sync group: the same `Sync` (it is today's first-snapshot message; v1 viewers were in `awaiting`);
   - to the legacy `Watch` group: `State(snapshot)`.
4. Sends the `Radio` announcement as after every state change (section 10).

### 6.3 What each reader sees

| Reader | Before the first snapshot | At the first snapshot |
|---|---|---|
| v2 reader | `Sync PreDraw` (g1, r), entry edits as `Sync PreDraw` (g1, r+1…) | `Sync Live` (g2, 1): replaces everything; entries are dropped |
| v1 reader (`WatchSync 1`) | `Sync Awaiting` once, `Beacon Awaiting`, nothing for entry edits | `Sync Live` (g2, 1), as today |
| Legacy `Watch` page | initial `State(null)`, nothing for entry edits | complete `State(snapshot)` |

Both revisions are 1 at the transition (pre-draw may also be at revision 1 if it was published once), and the generation differs; the **beacon compares status, generation and revision together** (section 6.4), so a missed transition `Sync` is always detected.

### 6.4 Beacon agreement (v2 readers and the page)

Today the agreement test is: `Live` requires phase `live` with the same generation and revision; any other status requires the matching phase (`live-reader.mjs` line 48, `live-reader.cs` line 108, `LiveReader.java` line 108, `live-sync.js` line 43). In v2 it is:

- `Live`: phase `live`, same generation, same revision.
- `PreDraw`: phase `preDraw`, same generation, same revision.
- `Awaiting` / `Deleted`: the matching phase.

Disagreement keeps the **existing** behavior: ask for the complete state (`Resync`), randomized 0.5–5 s and at least 3 s after the previous request; repeat after the 30 s timeout. Example: a reader holds `PreDraw` (g1, 1) and misses the transition `Sync`; the beacon says `Live` (g2, 1): status differs, so the reader resyncs. Even if a hypothetical beacon carried `PreDraw` (g1, 1) against a reader at `Live` (g2, 1) or the reverse, the status comparison detects it. A v1 reader in `awaiting` that misses the transition `Sync` is already covered (Live beacon versus phase awaiting).

The first revision of a generation after the transition: a `Delta` for the new generation applies only after the `Sync Live` that created it. A v2 reader in phase `preDraw` that receives a `Delta` (a missed transition `Sync`) follows the existing rule "not live, or another generation: resync".

## 7. No downgrade: the publisher's guarantee

Viewers must never see `Live` go back to `PreDraw` (names without a start list after results were shown). The server cannot guarantee that alone: its state is RAM only and a restart erases any memory of "Live was published".

### 7.1 Publisher rule (normative)

1. The publisher **durably records "first run published" for the session before it sends the first Live snapshot** (the record survives crash and restart; in the series database next to the live session record, with an explicit tested step in `SeriesMigrations` per `docs/development-database-policy.md`).
2. Once recorded, the publisher **never sends pre-draw for that session again**, whatever the server answers, including after a restart, a re-created connection, a resumed session or a server that lost its state.
3. **Pre-draw marker.** Before its first `PUT .../pre-draw` for a session the publisher durably records "pre-draw may have been sent" (with the last known pre-draw generation g1). Only a session with this marker has a transition to complete; for a session without it (it skipped pre-draw, for example the publisher first went online during Run 2, or the server is protocol 2) the **first Live write is an ordinary write of the latest snapshot** with no header and no retained Run 1 snapshot, accepted from `Awaiting` exactly as today (6.1). Nothing in rules 4 and 5 applies to such a session. Every pre-draw request also carries the instance token and write sequence of 8.1; the sequence counter lives in this marker.
3a. **Recovery read before the first conditional write.** The marker means a pre-draw request may have committed with its response lost, so the publisher may not know g1. Whenever the transition is due and the publisher has no confirmed generation (no response of a `PUT .../pre-draw` since its last connection, or an "instance changed" answer), it first reads `GET .../state?api=2` (retrying while the read is unavailable; it sends neither a transition nor a newer snapshot meanwhile). Then: `PreDraw` (g): use g as the header value of 6.1a; `Live`: the transition is confirmed (an earlier copy committed); 404 or `Awaiting`: no pre-draw is on the server, send the **latest** snapshot as an ordinary write (rule 5); if that write is answered 400 because a late pre-draw copy made the session `PreDraw` in between, read again and take the `PreDraw` branch with the retained snapshot; read unavailable: keep retrying, nothing is sent. The first pre-draw upload that committed with a lost response is covered this way: the read supplies its generation.
4. **Retained transition snapshot (sessions with the pre-draw marker only).** Together with the "first run published" record, the publisher durably stores the **qualifying Run 1 snapshot** it is about to send (Run 1 current, non-empty start order, as 6.1 requires). It sends it as the conditional write of 6.1a and retries it, unchanged, until the transition is **confirmed**. Confirmation is decided as follows:
   - 2xx: confirmed.
   - 409 "Transition not applicable.": the publisher reads `GET .../state?api=2`. `Live`: confirmed (the transition committed, perhaps by an earlier copy whose response was lost; the late copy changed nothing). `PreDraw` with another generation g1': retry the retained snapshot with g1'. No state (404, `Awaiting`): the server lost the pre-draw; the transition is moot and the publisher sends the **latest** snapshot as an ordinary write (rule 5).
   - 409 "Pre-draw is not accepted...": confirmed as for `Live`.
   - Timeout or network error: unconfirmed; retry.
   While unconfirmed it sends no newer snapshot, because a server still in `PreDraw` rejects one whose current run is 2 (6.1) and the transition could never complete. Because every copy of the retained snapshot is conditional on g1, a copy that arrives late (after the retry committed and after newer Live snapshots) is refused without changing anything; the publisher needs no knowledge of which copies are still in flight. After confirmation it discards the retained snapshot and publishes the latest snapshot as an ordinary write.
5. If the record exists and the server holds no state (health report `HasState: false` or a 404 / `Awaiting` read), the publisher restores with the **latest full Live snapshot as an ordinary write**, never with pre-draw. A server that has state (`PreDraw` or `Live`) is handled by rule 4 first: an unconfirmed transition is retried with the retained snapshot, never skipped because the server "has state".
6. **Existing resumable sessions (migration).** The control panel restores a `LiveSession` from the Windows Credential Store, and a protocol-2 publisher may already have shown results under that ID before the upgrade, so the new durable marker has no history for it. A resumed session ID therefore has **unknown publication history** unless there is explicit durable evidence that it never went Live, and **unknown history is ineligible for PreDraw**. The `SeriesMigrations` step marks every pre-existing live session record (one created before the marker column existed) as "first run published" (conservative: it may have been Live). Only a session ID created after the upgrade, with the marker explicitly `false`, may publish pre-draw; a credential-backed session without a marker row is treated as published. For such a session the publisher resumes with the latest Live snapshot if it has one, and otherwise publishes nothing and waits; it does not send pre-draw. To use pre-draw for a race that had such a session, the organizer starts a new session ID.
7. Recording before sending costs one possible case: the application stops after recording and before sending. Then the session is `PreDraw` (or absent) on the server and the publisher sends the Live snapshot on recovery. Viewers see no incorrect data, only a later first snapshot.

### 7.2 Server guard: best effort, one process

The server remembers `FirstRunPublished` per session in RAM. A `PreDraw` publish for such a session is refused with **409** and a distinct body ("Pre-draw is not accepted after the first run was published."; not the existing "Full snapshot required."). A publisher that receives this 409 records "first run published" if it had not, stops sending pre-draw and sends the Live snapshot. The guard covers a retry after a lost response within one server process. It is not a guarantee: a restart erases it. A pre-draw request that was already in flight when the restart happened is not covered by this guard but by the instance token of 8.1: the restarted process refuses it ("Server instance changed.").

### 7.3 Lost response, restart and recovery (required scenario)

1. Session is `PreDraw` (g1, r). The publisher records "first run published" and sends the first Live snapshot.
2. The server accepts it (g2, revision 1) and broadcasts it. The response is lost (timeout).
3. The server **restarts** before the publisher retries. All state and the 409 guard are gone; the session is `Awaiting` for every viewer.
4. The publisher does not know whether the server accepted the snapshot. Without the durable record it would treat the session as unpublished and send pre-draw, which the restarted server would accept: viewers would go `Live` → `Awaiting` → `PreDraw`. This is the failure the record prevents.
5. With the record, the publisher retries the retained conditional snapshot (7.1 rule 4). The restarted server holds no state, so it refuses it with 409 "Transition not applicable." without changing anything. The publisher reads the state (absent), concludes the transition is moot and sends the **latest** full Live snapshot as an ordinary write (accepted from `Awaiting`). The server creates a new generation (g3, 1) and viewers get `Sync Live`. v1 and v2 viewers both see Live → Awaiting → Live. They keep the last results while `Awaiting` as today (section 9 covers the pre-draw exception).
6. If the restart does not happen, the retry of the retained snapshot is refused with 409 because the session is `Live` (g2); the publisher reads `Live`, treats the transition as confirmed and continues with the latest snapshot. A stray pre-draw retry would get the 409 guard.
7. **Late copy.** If the original request of step 1 (delayed in the network, not lost) reaches the server after the retry committed and after newer Live snapshots (for example Run 2) were accepted, it names g1, the session is `Live` with another generation, and it is refused with 409 without any state change. Viewers never return to the Run 1 results. The same holds after a restart (the `Awaiting` session refuses it).

### 7.4 First request never arrives, race advances (required scenario)

1. The session is `PreDraw` on the server. The publisher records "first run published", retains the Run 1 snapshot and sends it; the request never reaches the server, which stays `PreDraw` and reports `HasState: true`.
2. Meanwhile the local race advances: Run 1 finishes and Run 2 is current. The publisher's latest snapshot has `currentRun == 2`.
3. Publishing resumes. Sending the latest snapshot would be refused with 400 (6.1). The publisher therefore sends the **retained Run 1 snapshot** first, conditional on g1 (6.1a). The server, still `PreDraw` (g1), accepts it (g2, revision 1) and viewers get `Sync Live`.
4. Confirmed by the 2xx, the publisher drops the retained snapshot and sends the latest snapshot (Run 2 current), now an ordinary replace as today. Viewers briefly see Run 1 as drawn, then the real state; they never see pre-draw again.
5. If the first request had reached the server but the response was lost, step 3 is refused with 409 (the session is `Live`); the publisher reads `Live`, treats it as confirmed and sends the latest snapshot; the same sequence holds. Any copy still in flight is refused for the same reason (7.3 step 7).

## 8. Publisher protocol and endpoint

- New endpoint `PUT /api/sessions/{id}/pre-draw` with a `preDraw` body (session token, same limits as `PUT .../state`), accepted only for protocol 3 and only with the two ordering headers of 8.1. Behavior: replaces the pre-draw state, increments the revision (revision 1 and a new generation on the first call), broadcasts `Sync PreDraw` to v2 viewers only, and sends nothing to v1 and legacy viewers. A withdrawal (`entriesPublished: false`) is an ordinary pre-draw write and is ordered like any other.
- `PUT .../state` with `X-OpenSkiTime-Live-Transition-From` is the conditional transition write of 6.1a; it is refused with 409 and no change unless the session is `PreDraw` in that generation.
- `PUT .../pre-draw` for a session that is `Live` or flagged `FirstRunPublished`: 409 (section 7.2).
- `LiveProtocol.Version` becomes 3; the server accepts declared 2 and 3 during the window (today any other value than the current one is refused with 426, `Program.cs` line 77). Responses carry the highest version in `X-OpenSkiTime-Live-Protocol`; `/health` additionally lists `supportedProtocols`.
- A protocol-2 publisher is untouched: it never calls the new endpoint, and snapshot acceptance for it is unchanged.
- `POST .../events` on a `PreDraw` session keeps answering 409 "Full snapshot required." (an event needs a state); it must not be used before the first snapshot.

### 8.1 Ordered, instance-bound pre-draw writes

A pre-draw request can be delayed, duplicated or retried, and can be in flight across a first Live snapshot or a server restart. Two server-enforced checks, evaluated atomically under the session gate before any change, make such copies harmless. They do not depend on the publisher knowing which copies are still in flight.

1. **Server instance token.** The server creates a random `instanceId` at process start (RAM only, new on every start) and returns it in the response header `X-OpenSkiTime-Live-Instance` of every response and in `/health`. `PUT .../pre-draw` must carry `X-OpenSkiTime-Live-Instance: <value the publisher last read>`. A request naming another instance (the server restarted since the publisher read it) is refused with **409 "Server instance changed."** and changes nothing. A request sent before a restart and delivered after it therefore can never be accepted by the fresh process, whatever the session state is; it cannot create `PreDraw` from `Awaiting` and cannot block a later Live restore.
2. **Write sequence.** Each pre-draw request also carries `X-OpenSkiTime-Live-PreDraw-Sequence: <n>`, a positive integer from a counter the publisher **durably increments before sending** (kept in the pre-draw marker of 7.1 rule 3, so it never goes backwards across a publisher restart). The server keeps the highest accepted `n` per session (RAM, valid because check 1 ties it to one process) and accepts a request only if `n` is greater. Otherwise it answers **409 "Stale pre-draw write."** with no change, no revision and no message. The withdrawal is a request with its own, higher `n`; an earlier upload that is delivered afterwards carries a lower `n` and is refused, so withdrawn names are never republished and the browser need not compensate.
3. After a "Stale pre-draw write." 409 for a request the publisher itself retried, it reads `GET .../state?api=2` and, if the served entries do not reflect its latest intent, sends that intent again with a new, higher `n`. After "Server instance changed." it re-reads the instance (and the state, 7.1 rule 3a) before its next write.
4. The checks apply only to `PUT .../pre-draw`; they are additional to the 409 guard of 7.2 and do not change `PUT .../state` for protocol 2.

## 9. Browser page (race page and front page)

Page rules apply to version 2 of the page (`WatchSync 2` and `api=2`).

- **State machine:** the page phases become `subscribing`, `preDraw`, `live`, `awaiting`, `deleted`. Messages of an abandoned connection never apply (unchanged).
- **Pre-draw view:** competition name and place/date, the notice "Start list not drawn yet", the entry list (person name via `personName()`, nation, club, favorite star), no bib, no run selector, no times, no statistics, no radio control.
- **Rows are cleared, never retained**, and the page never keeps showing names the server no longer serves:
  - `Sync Awaiting`: today the page keeps the last results (`liveSyncFull` line 29; "Waiting for publisher · Last state retained"). That stays for **Live** results. For pre-draw rows it does not: they are cleared and the page shows "Awaiting publisher".
  - `Sync Deleted`: cleared; "Session ended" (unchanged).
  - **Version fallback:** when `WatchSync 2` is refused and the page falls back to `WatchSync 1` or `Watch`, pre-draw rows are cleared first. (A v1 server never serves names.)
  - `Sync PreDraw` with `entriesPublished: false`: rows are cleared and the page shows "The organizer has not published the entry list."
  - `Sync Live`: the pre-draw rows are replaced by the race (new generation).
- **Connection loss:** when the subscription connection is lost (closed, or reconnecting without a confirmed reply), the page **clears the pre-draw rows at once** and shows "Connection lost" with the entry list hidden. It renders pre-draw rows again only after a fresh `Sync PreDraw` with `entriesPublished: true` confirms publication on the new connection. A withdrawal or deletion that happens while the page is offline therefore never leaves names on screen, even if no reconnect ever succeeds. This is the pre-draw exception to the existing "previous state until the reply" rule; **Live results keep the existing rule** (shown with the "Reconnecting" indicator until the reply decides).
- **Already-open pages** (loaded before the server release) run version 1 of the page: they use `WatchSync 1`, see `Awaiting` for a pre-draw race ("Awaiting publisher") and receive the Live state at the first snapshot. They need no reload. Static files are served `no-store`, so a reload loads the new page.
- **New page against an older server** (rollback, or a local live server inside an older desktop): `WatchSync 2` fails, then `WatchSync 1`, then `Watch`, as in section 4.1. The HTTP answers then lack `X-OpenSkiTime-Live-Api`, so the page treats the server as v1 and shows no pre-draw races.
- **Legacy `Watch`** (a page opened before viewer synchronization existed, or a client that never moved): described as it behaves today and unchanged. While the race is pre-draw: initial `State(null)`; nothing for entry edits; a complete `State` with the first snapshot. The old page's `liveSyncLegacy` turns the initial `null` into "Session ended" when it has no earlier state (a page that has not shown the race yet) or "Awaiting" when it has; the first non-null `State` replaces either.

### 9.1 Favorites

Favorites are stored in this browser only (`openskitime.live.favorites`) as FIS code, name, nation and club. They never contain a bib, so they are independent of bib assignment (`live-favorites.js`: `liveFavoriteOf`, `liveIsFavorite` match by FIS code, else by normalized name).

| Situation | Behavior |
|---|---|
| Race page, pre-draw | A star on an entry row toggles the favorite with the same functions (`liveFavoritesToggle`). The row shows `★` if `liveIsFavorite(favorite, entry)`. **★ Favorites** filter shows the favorite entries. |
| Race page, at the transition | Rows are replaced by Live rows; stars are recomputed with the same match, so favorites carry over automatically (bibs now appear). A filter and a search text remain set for the page. |
| Race page, `entriesPublished: false` | No rows, no stars; favorites stay in storage untouched. |
| Front page, pre-draw | The page requests `/api/sessions?api=2` and `/state?api=2` for the listed races (every 30 s, only while the browser has favorites, as today). For a `PreDraw` race the favorite shows "Entered, start list not drawn yet" with no bib, no run and no time. |
| Front page, failed or stalled refresh, offline, version fallback | The front page has no subscription, so it expires pre-draw matches itself. A pre-draw match is shown only from a successful `api=2` read made in the last 60 s (two polling periods). A failed list or state request (network error, non-2xx, timeout) clears all pre-draw matches **at once** and shows the favorite as "Not in a race published here right now."; so does the browser going offline (`offline` event), a 404 for the race, `entriesPublished: false`, and fallback to a server without `X-OpenSkiTime-Live-Api`. Matches reappear only after a later successful read that shows `entriesPublished: true`. Live-race favorites keep today's behavior on a failed refresh. Locally saved favorites are never changed by any of this. **Superseded responses:** the front page refreshes from two triggers (the 30 s poll and the `storage` event handler), so responses can overlap and arrive out of order. Invalidation has two scopes, so one race can never hide another. **Global:** every refresh takes the next value of a monotonically increasing `refreshEpoch` and uses an abort signal; a list response is applied only if its epoch is the newest started one and has not been invalidated. The global epoch is advanced, and all pending requests aborted, only for signals that affect the whole refresh: a failed or non-2xx list read, the `offline` event and version fallback. **Per race:** each race has its own `raceEpoch` (a monotonically increasing counter and its own abort signal for that race's state request). A withdrawal (`entriesPublished: false`), a 404 or a failed state read for race A advances only `raceEpoch(A)`, aborts only A's pending state request and clears only A's match; the pending response of race B is untouched and is applied if it is still the newest for B and carries published entries. A discarded response is neither applied nor counted as a "successful read" for the 60 s rule of its race. Within one race a state older than one already applied (same `generation`, lower `revision`) is discarded too. An older response that carried published entries therefore can never restore a match after a newer response (or event) for the same race cleared it, and a race that keeps answering `entriesPublished: false` cannot keep a favorite of another race hidden across polls. |
| Favorite with several name-only matches | When a favorite has no FIS code and more than one entry matches by normalized name, the race page stars every matching row (as `liveIsFavorite` does) and the front page shows one line "Entered (2 entries share this name), start list not drawn yet" without picking one. After the draw, Live rows are matched as today. |
| Front page, after the first run is published | The next 30-second read returns `Live`; the favorite shows run results exactly as today. No bib was ever stored, so nothing needs migrating. |
| Front page, v1 server or v1 page | `PreDraw` races are not listed: "Not in a race published here right now." (today's text). |
| Favorite not entered, or `entriesPublished: false` | Not shown for that race (names cannot be matched). |

No change to the 200 favorites limit, validation on read or the `storage` event handling.

## 10. Race radio

The radio needs a drawn, running race. In `PreDraw` it is **unavailable**.

| Part | Behavior |
|---|---|
| `RacePhases.Derive` | Not called while `PreDraw`: the pre-draw payload is not a `LiveSnapshot` and `SessionStore.Announce` reads `entry.State`, which is null (it returns `(false, [])` today). 127-C must not give `Derive` an empty `Runs`. |
| `SessionStore.Room` | `Room(id)` throws `LiveConflictException` (409) when `State` is null (`SessionStore.cs`): worker heartbeats and clip uploads for a `PreDraw` session answer 409, as for an unrestored session today. The radio sink already treats 404/409 as "retried on the next clip or heartbeat" (`RadioSink.cs`, line 138); 127-C verifies this with a test. |
| `RadioPlayback.Available` | False while `state` is null. Viewers of both versions receive `Radio { available: false, clips: [] }` at subscribe (`LiveHub.Subscribe` calls `Announce`). The page hides the radio control. |
| Heartbeats | A heartbeat during `PreDraw` stores nothing and creates no room. The first heartbeat after the first snapshot creates the room. |
| Availability predicate | `RadioPlayback.Available(enabled, budgetExhausted, heartbeat, state, now)` is true only if the worker reported **enabled**, the budget is **not exhausted**, the last heartbeat is **no older than 30 s** (`HeartbeatTimeout`) and the Live snapshot is **not paused** (`state is { Paused: false }`). A fresh heartbeat alone is not enough: a first post-transition heartbeat that reports a disabled worker or an exhausted budget, or a paused snapshot, leaves `Available` false and the control hidden. Heartbeat freshness is also refreshed by a **successful clip upload** (`SessionStore.AddClip`), so an upload can establish freshness before any heartbeat request; availability does not depend on a heartbeat-first order. |
| Worker protocol header | `RadioSink` sets its own `X-OpenSkiTime-Live-Protocol` header from `LiveProtocol.Version`. After the bump to 3 it would send 3 to a protocol-2-only server and get 426 on heartbeats and clips while snapshot publishing still succeeds. 127-C must make the radio sink use the **version negotiated for the same target by the publisher** (the highest version it supports that the server lists in `supportedProtocols`, else 2). The radio endpoints are identical in protocols 2 and 3, so 2 is valid for them against any server of the window. |
| Clips | No clip can exist before the first snapshot: `AddClip` needs a room, a room needs state. Nothing from a pre-draw state is spoken. |
| Transition | The announcement after the first snapshot is sent as for any state change; `Radio { available: true }` follows only when the predicate above holds (enabled worker, available budget, fresh heartbeat or clip upload, unpaused Live snapshot). The first derived phase of a drawn, unstarted Run 1 is `BeforeStart` (`Derive`: no started result, run number 1). |

### 10.1 Clips after a re-draw (today's behavior, condition by condition)

A re-draw after the first snapshot is a new complete snapshot with a changed start order; it is never pre-draw again. Clips are kept (the room survives a full replace) and judged by `RadioPlayback.Playable`: not expired (at most 10 minutes), applicable phase, and **every** stored condition holds against the new state (`Holds`):

| Condition | After a re-draw |
|---|---|
| `CurrentRun` | Holds while the current run number is unchanged. |
| `Starters` | Holds only if the start order has the same length. |
| `NextStarter` | Holds only if the same bib is still the first racer with status Ready in the new order. |
| `StatusCount` | Holds if the count of racers with that status in the new order is unchanged. |
| `Status`, `Rank`, `Time`, `TotalRank`, `Total` | Keyed by **bib**. False when the bib is not in the new start order; otherwise evaluated against whoever now has that bib. |
| Phases | Re-derived from the new state. |

Consequence to know: if the re-draw reassigns bibs, a clip whose conditions are only bib-keyed facts that still hold (for example "bib 12 is ready") can stay playable and name the previous bearer of that bib. Today's code has no start-list identity.

**Separate requirement for 127-C (not part of this contract change):** invalidate clips by a start-list revision, for example a `StartList` condition holding the run's `listCreatedAt` or a server-assigned start-list revision counter, so that any change of the start order of the clip's run makes the clip stale at once. Until implemented, the behavior above stands.

## 11. Versions, transition window, notice and migration

### 11.1 Version bumps

| Item | Today | Change |
|---|---|---|
| `LiveSync.Version` (viewer sync) | 1 | **2**; a `MinimumVersion` of 1 stays served. `WatchSync(id, 1)` and `WatchSync(id, 2)` are both accepted during the window. |
| `LiveProtocol.Version` (publisher) | 2 | **3**; the server accepts 2 and 3 during the window. |
| Live API (public documentation) | 1 | 2 for the new pages; v1 documentation stays published. |
| OpenAPI | 1.0.0 | a v2 document (the `api=2` responses); the v1 document is not edited. |
| Live timing server | 0.11.0 | the next minor (0.12.0) serving both versions. |

Both bumps are required: a new endpoint and new publisher semantics (publisher) and a new status and payload (viewer) are incompatible changes for a client that does not know them, even though v1 clients keep working.

### 11.2 Transition window (decision)

- v2 is served **in addition to** v1 from the first server release that contains it; v1 is not scheduled for removal by this change.
- v1 stays served for at least **12 months** after that release. Removal of v1 requires its own work order and an announcement in `CHANGELOG-LIVE.md` at least **90 days** before the release that removes it.
- Protocol 2 publishers are accepted for the same window, so the hosted server can be updated before every desktop is.

### 11.3 Advance notice

- **`CHANGELOG-LIVE.md`:** one `Unreleased → Added` entry before the server release, in the existing style: announces Live API version 2 (`PreDraw`, `api=2`, `WatchSync(id, 2)`), states that version 1 is unchanged and keeps working, and gives the window of 11.2. It ends with the issue link. The entry is written by 127-C; this design task does not edit the changelog.
- **Website documentation** (`website/pages/live-api.html`, schema, OpenAPI): published **with the server release that serves v2**, not earlier, so the documentation never describes behavior the hosted server does not have. The "Versions and stability" article is updated in the same release. The existing guard tests are updated in the same change (section 12.2).
- The notice therefore precedes the release; the pages follow it with the release.

### 11.4 Migration order (gates 127-C; steps ship in this order)

1. Maintainer approves this document.
2. Server: dual-serve (v1 frozen, v2 with `PreDraw`), `PUT .../pre-draw`, transition rule, 409 guard, protocol set {2, 3}. Hosted server deployed. Publisher unchanged, so nothing observable changes except v2 availability.
3. Changelog notice (before step 2's release is tagged) and website documentation (with it).
4. Race page v2 (pre-draw view, favorites, version fallback).
5. Publisher: durable "first run published" record with its `SeriesMigrations` step and tests, pre-draw publishing gated by `/health` `supportedProtocols`, `entriesPublished` setting in the control panel.
6. Example readers: optional update to `WatchSync 2`; they remain valid v1 readers and are not required to change.
7. `tests/live-api/verify.mjs`: new scenarios (12.3).

A publisher at step 5 must not ship before step 2 is deployed on the server it publishes to; the `/health` gate makes the publisher behave as today against an older server.

## 12. Compatibility matrix

Evidence base: static reading of the files named, and the baseline run in section 13. "Today" columns are claims about the current code; "After" columns are the behavior this contract requires and are **not yet verified** by any run.

### 12.1 Matrix

| Consumer | Evidence | Before the first snapshot (after: pre-draw published) | At the transition | Result |
|---|---|---|---|---|
| `live-reader.mjs` | `sync()` lines 20–29: any status not `Live` and not `Deleted` is `awaiting`; `beacon()` lines 45–52; `WatchSync(sessionId, 1)` line 127 | Gets `Sync Awaiting` and `Beacon Awaiting` only (v1 group). `follow` calls `onStatus('awaiting')`: "Waiting for the publisher". List (`/api/sessions`, line 157) does not show the race. | `Sync Live` (g2, 1): `onState`; the reader's no-state case is `changes` = `[]` for the first state | **Compatible, unchanged** |
| `live-reader.cs` | `Sync` 79–91, `Beacon` 104–111, `WatchSync` 213, same mapping | Same | Same | **Compatible, unchanged** |
| `LiveReader.java` | `sync` 81–87, beacon 106–110, `WatchSync` 235 | Same | Same | **Compatible, unchanged** |
| Race page, v1 (open now) `live.js` + `live-sync.js` | `liveSyncFull` lines 22–30, `liveSyncBeacon` 40–46, `live.js` lines 198, 419, 444–456 | `Awaiting publisher` (`render(null)`); no rows | `Sync Live` renders the race | **Compatible, unchanged**; no reload needed |
| Race page, legacy `Watch` | `LiveHub.Watch`, `liveSyncLegacy` lines 49–53, `LiveFeed.WatchAsync` | initial `State(null)` only; nothing for entry edits | complete `State` | **Compatible, unchanged** (described in section 9) |
| HTTP pollers of `/api/sessions` and `/state` | `openapi.json`, `Program.cs` lines 97 and 107 | not listed; `/state` 404 (the documented 404 reasons already include "not published yet") | listed; 200 | **Compatible, unchanged** |
| Publisher protocol 2 (desktop) | `Program.cs` line 77; `StandalonePublisher` line 42 | publishes nothing before the draw (no start list, no snapshot) | publishes as today; acceptance unchanged for non-pre-draw sessions | **Compatible with the dual window** |
| Race page v2 (`WatchSync 2`) | this document | pre-draw view | `Sync Live` replaces it | **New** |
| v2 readers | this document | `Sync PreDraw` | `Sync Live` | **New** |

A v1 reader that received a `PreDraw` status by mistake would treat it as `awaiting` (all readers and the page) and, after `Sync Live`, the beacon check still detects the change; this is a safety net, not the contract: the server never sends it to v1.

### 12.2 Existing tests that pin v1 and must change deliberately in 127-C

These are guards, and they currently pass (section 13). Each ties v1 files together; 127-C changes them in the same pull request as the matching production change, never by weakening an assertion.

| Test (`scripts/tests/live-api.test.mjs`) | What it pins | Needed change |
|---|---|---|
| line 18, "the documented statuses and versions are those of the server" | `SessionStatus.enum` equals the C# `LiveSessionStatus`; the page and each example reader contain `WatchSync(sessionId, <LiveSync.Version>)` | Keep `LiveSessionStatus` as the v1 enum (no `PreDraw` in it). The version check must compare readers to `MinimumVersion` (they stay v1) and the new page and v2 schema to `Version`. |
| line 33, "the JSON samples of the page match the schema" | exactly four named samples on `live-api.html` | v2 samples live on their own page or have their own expected list; the v1 list is not edited. |
| line 57, "the reader follows the same rules as the race page in random message sequences" | `RaceState` equals `liveSync*` for random v1 messages | Stays for v1. Add a second property test for the v2 state machine (phase `preDraw`, beacon agreement of section 6.4). |
| line 38, validator test | closed schema (extra property rejected) | Unchanged; the v2 schema is separate. |

### 12.3 Test list required for 127-C (acceptance)

Server and contract tests:

1. v1 `WatchSync(id, 1)` on a `PreDraw` session: one `Sync Awaiting`; entry edits send **nothing**; `Beacon Awaiting`.
2. v2 `WatchSync(id, 2)` on a `PreDraw` session: `Sync PreDraw` with `generation`, `revision`; an entry edit sends `Sync PreDraw` with `revision + 1`; no `Delta` is ever sent for `PreDraw`.
3. `GET /api/sessions` without `api=2` omits the `PreDraw` session; with `api=2` lists it with `status`. `GET .../state` without `api=2` is 404; with it the envelope.
4. Transition accepted: Run 1 current with a non-empty start order. Transition rejected with 400 and the session stays `PreDraw` (and no message is sent): empty `competitors`/empty Run 1 start order, `currentRun` 2, and a snapshot whose Run 1 start order is empty.
5. Acceptance outside the transition is unchanged: a v1 snapshot for an `Awaiting` session with `currentRun` 2, with empty competitors, and every existing `LiveSnapshot` validation case.
6. Transition delivery: v2 viewers get `Sync Live` (new generation, revision 1) and never a `Delta`; v1 viewers get the same first `Sync Live`; legacy `Watch` viewers get a complete `State`.
7. **Missed transition with both revisions at 1:** a v2 reader at `PreDraw` (g1, 1) misses the transition `Sync`; the next `Beacon` is `Live` (g2, 1); the reader resyncs and ends `Live` (g2, 1). Repeat with equal generation text in a hand-built beacon sequence to show that status alone triggers it. The existing resync behavior (delay window, 30 s timeout) is unchanged, asserted for `PreDraw`.
8. `Delta` received in phase `preDraw` triggers a resync.
9. 409 guard: after the first snapshot, `PUT .../pre-draw` is refused with the distinct body; after a server restart the guard is gone (documented, asserted), which is why scenario 10 exists.
10. Lost response, restart and recovery (section 7.3): publisher test with a fake server that accepts the first snapshot, drops the response, restarts empty; the publisher with the durable record sends the retained conditional snapshot (refused, no state), then the latest Live snapshot as an ordinary write, and never pre-draw; without the record the test shows the downgrade (negative control).
11. `X-OpenSkiTime-Live-Api` header present; absent on an older server fake; `WatchSync(id, 2)` against a v1-only server falls back to 1 (after the pacing wait) and then to `Watch`.
12. Protocol set: a declared protocol 2 and 3 are accepted, 4 is refused with 426; `/health` lists `supportedProtocols`.
13. Pause and delete during `PreDraw` behave as in 5.5.
13a. **Unconfirmed first snapshot:** the first `PUT .../state` never reaches a server that stays `PreDraw`; the local race advances to Run 2; the publisher retries the retained Run 1 snapshot, the server goes `Live`, then the latest (Run 2) snapshot is accepted (section 7.4). Negative control: sending only the latest snapshot is refused with 400 and the session stays `PreDraw`.
13b. **Upgraded resumable session:** a session restored from credentials that was Live under protocol 2 before the upgrade, the server restarts (state and 409 guard lost) before the upgraded publisher resumes, and the local race has no publishable start list: the publisher sends no pre-draw (migrated record is "published"); a new session ID with marker `false` may publish pre-draw.
13c. **Entrants sharing a name:** a field with two non-FIS entrants with the same first and last name and distinct `id`s is accepted with both rows; a duplicate `id` is rejected with 400; the race page stars both rows for such a favorite and the front page shows the ambiguous line.
13e. **Delayed transition copy:** the publisher sends the retained Run 1 snapshot (conditional on g1) and times out; a retry commits the transition (g2) and returns 2xx; Run 2 is accepted as a newer Live snapshot; the original request is then delivered last. Expected: 409 "Transition not applicable.", no change of state, generation, revision or any viewer message; viewers stay on Run 2. Repeat with the server restarted before the late delivery (refused by the `Awaiting` session), with a duplicate delivered while still `PreDraw` (exactly one commit, the other copy refused), and with a request without the header (ordinary replace, unchanged v1 behavior).
13f. **Session that skipped pre-draw:** a new session ID, no pre-draw marker, first online during Run 2 against a protocol 3 server and against a protocol 2 server: the first write is the latest snapshot (current run 2) as an ordinary write without header and is accepted from `Awaiting`; no Run 1 snapshot is retained or required.
13g. **Front-page superseded response:** two overlapping refreshes (poll and `storage` event); the older request returns published entries after the newer one returned a withdrawal. The older response is discarded and the match stays cleared; also after a failed list read, an `offline` event and version fallback invalidate pending requests. **Per-race isolation:** race A answers `entriesPublished: false` (every poll) before slower race B answers with a published favorite: A is cleared, B's response is applied and the B favorite is shown, on the first and on every subsequent poll; a 404 or failed state read for A behaves the same.
13h. **Delayed pre-draw upload after withdrawal:** upload U1 (`entriesPublished: true`, sequence 5) times out in flight; withdrawal W (`false`, sequence 6) succeeds and clears the page; U1 is then delivered. Expected: 409 "Stale pre-draw write.", no change of state, revision or message; no viewer sees the names again. Repeat with U1 duplicated, and with equal sequence.
13i. **In-flight pre-draw across Live and restart:** a pre-draw request is in flight while the first Live snapshot succeeds; the server restarts; the old request is delivered before Live recovery. Expected: 409 "Server instance changed.", the session stays `Awaiting` and the ordinary Live restore (including Run 2) is accepted; viewers never see Live → Awaiting → PreDraw. Negative control without the instance token shows the downgrade.
13j. **Lost response to the first pre-draw upload:** the first upload commits and its response is lost; the publisher knows no generation. At transition time it reads `GET .../state?api=2` (`PreDraw` g: conditional write succeeds; `Live`: confirmed; no state: ordinary latest write; read unavailable: sends nothing and retries; late copy making the session `PreDraw` after a `Awaiting` read: 400, re-read, conditional path).
13d. **Front-page withdrawal while offline:** entry publication is withdrawn and subsequent list polls fail (and the browser goes offline): pre-draw matches are cleared at once and no later than the 60 s expiry; saved favorites are unchanged; a later successful read with `entriesPublished: true` shows them again.
14. A restart during `PreDraw`: both versions get `Awaiting` on subscribing; the publisher restores pre-draw (record false) or Live (record true).

Page tests (extend `scripts/tests` for the page; DOM-free state functions where possible):

15. Rows cleared on `Awaiting`, `Deleted`, version fallback, `entriesPublished: false` and connection loss; never kept after the server stops serving names. Disconnect followed by withdrawal or deletion with no successful reconnect: the rows are already gone. Live results are retained as today.
16. Favorites: star toggles on entry rows; the same favorite is shown on the Live row after the transition; the front page shows "start list not drawn yet" and then the run results; no bib is ever stored.
17. v1 page (already open) against the new server: `Awaiting publisher`, then the race at the first snapshot, without reload.

Radio tests:

18. `Announce` for `PreDraw` is `(false, [])`; heartbeat and clip upload answer 409; the sink retries; no room exists; after the transition the first heartbeat creates the room and `RacePhases.Derive` is `BeforeStart`. The availability assertion uses an enabled worker, an available budget and an unpaused Live snapshot; negative cases (disabled worker, exhausted budget, paused snapshot) stay unavailable after a fresh heartbeat; a clip upload alone refreshes heartbeat freshness.
18a. Radio worker header: an updated installation negotiating protocol 2 against a protocol-2-only server sends heartbeats and clip uploads with header 2 and gets no 426; against a server listing 3 it uses the negotiated value.
19. Re-draw clip behavior per condition (the table in 10.1), pinned as today's behavior.

`tests/live-api/verify.mjs`:

20. A pre-draw phase before "The race" scenario for the three readers (each must show "Waiting for the publisher" before the first publish and must report exactly the same lines as today after it), a raw v2 connection that validates every message against the v2 schema, the transition `Sync`, a lost transition message with the beacon recovery, and a server restart between pre-draw and the first snapshot.

## 13. Baseline evidence (observed, nothing modified)

Run on 2026-11-30 in the Windows work VM, at commit `074f519` (branch `factory-head`), working tree clean before and after.

| Check | Result |
|---|---|
| `node --test scripts/tests/live-api.test.mjs` | **Observed: pass.** Node v22.23.5. 8 tests, 8 pass, 0 fail, 0 skipped, about 0.22 s. Covers schema references, the documented statuses and versions, SignalR client version agreement, JSON samples, the validator, the reader against the page in 300 random message sequences, `changes`, and `time`. |
| `node tests/live-api/verify.mjs` (js, dotnet, java readers against a real server) | **Not run, unverified.** `tests/live-api/node_modules` is absent, `@microsoft/signalr` cannot be resolved, there is no local npm cache and the network is restricted, so `npm ci` cannot run offline (and would write `node_modules`). `src/OpenSkiTime.LiveTiming.Server/bin` is not built (building writes `bin` and `obj`). `java` and `mvn` are not installed, so the Java reader could not run either. .NET SDK 10.0.404 is present. |

What the unverified check means for this document: statements about `verify.mjs` are from reading it (its scenarios: readers see the same lines, a lost `Delta` is recovered by the next change and by a beacon, a restarted server shows `Awaiting` and then the restored state, a run change, pause, `Deleted`, every server message validated against the schema, `WatchSync` with an unsupported version refused). No claim here relies on a run of it. The human verification step: run `node tests/live-api/verify.mjs` with all three readers where the dependencies and a JDK are available, before and after 127-C.

## 14. Out of scope

- Implementing any of this (127-C).
- Invalidating race radio clips by start-list revision (listed in 10.1 as a separate 127-C requirement).
- Removing v1, or any change to the v1 schema, OpenAPI, example readers or website pages.
- A publisher user interface for `entriesPublished` beyond naming the setting.
- Official FIS start list publication or result approval, which are separate workflows.

## 15. Open issues to resolve before 127-C

The independent review of this document found two cases the rules above do not settle yet. 127-C may not start until the maintainer has accepted a resolution for each and this document has been updated.

1. **A transition with no qualifying Run 1 snapshot.** Rule 4 of 7.1 retains the qualifying Run 1 snapshot only immediately before the first Live write. If the server holds `PreDraw` and the operator draws and completes Run 1 while the publisher is offline, the publisher resumes with Run 2 current and has no snapshot with Run 1 current to send as the conditional transition write; a server still in `PreDraw` refuses a snapshot whose current run is 2 (6.1). Candidate resolutions: allow the conditional transition write to carry any qualifying snapshot (any current run with a non-empty start order), or let the publisher delete the pre-draw session and publish under a new session ID.
2. **A missed withdrawal during resync.** Clearing names (4.4, "Clearing the pre-draw view") depends on the page receiving the withdrawing `Sync`. If a page shows entries at revision r and misses the `Sync{PreDraw}` with `entriesPublished: false` at r+1, the beacon mismatch asks for `Resync()`, but under the preserved resync behavior the page keeps the displayed entries until the reply arrives, and keeps them indefinitely if the resync keeps failing. Candidate resolution: a v2 page in phase `preDraw` hides entry names as soon as a beacon disagrees and shows them again only from a successful `Resync` reply.
