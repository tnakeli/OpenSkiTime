# AI control plan

Implementation is in progress under [#292](https://github.com/tnakeli/OpenSkiTime/issues/292). The original plan was written on 2026-12-27 against `master` at `35979c0` and revised after two independent reviews and further decisions (D8–D11). See [section 16](#16-review-record).

## 1. Goal

An operator can run OpenSkiTime with its own user interface or with an AI agent of their choice, on the same computer, at the same time. The running application stays the only source of truth: it validates, saves, calculates and records where every change came from. The agent is another pair of hands, not another timing system.

### Decisions already made

| # | Decision |
|---|---|
| D1 | An agent can do what the operator can do in the user interface. The few exceptions are in [section 7](#7-risk-classes-and-approval). |
| D2 | A CLI and an MCP server control the **running** application. There is no headless mode, and neither one opens an `.ost` file itself. |
| D3 | Actions that cannot be taken back, such as a normal send to FIS, a redraw or public live publishing, need the operator's approval in the application. This is on by default and the operator can turn it off. Agents are instructed to tell the operator to go and approve. |
| D4 | Local use only. First clients: Claude Code, Claude Desktop, Codex and the ChatGPT desktop application. |
| D5 | Instructions, skills and client packages live in a separate public repository, `tnakeli/openskitime-ai`. |
| D6 | The application is not in production use, so internal APIs, view models and tests may be restructured freely. The `.ost` upgrade policy still applies. |
| D7 | The website, README and privacy page describe the application as local first and AI native. |
| D8 | While a competitor is on course, an agent can never leave Timing, stop it or change the run. Only the operator can, in the user interface, after the same confirmation question as today. |
| D9 | Receipt times may come from OpenSkiTime's own reading or from an agent. They need no approval of their own: the operator approves them by approving the send to FIS. |
| D10 | The CLI, MCP and their documentation always match the application. A pull request that changes what the operator can do changes the command too ([section 6](#keeping-the-cli-mcp-and-documentation-up-to-date)). |
| D11 | The heavy tests exist only for the refactoring. A pull request runs a small, time-limited set, and once the new architecture has been shown to work, which includes 14 consecutive nights without a failure, the extra CI load is removed ([section 12](#removing-the-extra-ci-load)). |

### Not in scope

- Remote or mobile access to the race computer, and any inbound network listener.
- A chat window or a model inside OpenSkiTime. This feature needs no AI provider keys.
- Changes to timing, draw or penalty rules. The same input keeps giving the same results.

## 2. Where we are

The lower layers are right: `Domain` and `Timing` are pure, `Application` holds typed contracts and the capture and series workspaces, and the desktop contains no SQL. The problem is above them.

| Finding | Evidence | Why it matters here |
|---|---|---|
| Use cases live in the view model | `MainViewModel*.cs`: 12,893 lines in 52 files, 187 `RelayCommand` attributes | A CLI or MCP server cannot call them |
| The draw is orchestrated in the UI | `MainViewModel.Draw.cs` and `MainViewModel.DrawSetup.cs` choose entrants, points list and seeds, and replay manual moves | A second implementation would drift |
| FIS submission rules are in the UI | `MainViewModel.ResultSubmission.cs` checks fingerprints and blocks simulated timing from a normal send | An agent must not get around them |
| Capture is started and stopped by the view model | `MainViewModel.TimingListening.cs`. That capture belongs to the open Timing view is a deliberate rule and stays | The rule must also hold when an agent asks for another view |
| HOLD at start is set by the caller | `StartTimingAsync` calls `HoldTimingChannelsAsync`; `TimingWorkspace.StartAsync` does not | Another caller could start without HOLD |
| Session state is copied into the view model | `_current`, `_desk`, `_drawDesk`, `_timingList` | A change from outside leaves the screen stale |
| Conflicts are handled unevenly | Desk edits fail with "Reopen it". Saving a competition during capture, and saving race information, read a **fresh** revision and then write an older draft | The first blocks cooperation; the second silently overwrites an agent's change |
| Registration history is incomplete | `docs/audit-trail.md` | We cannot say who changed a competitor |
| Operator identity has two sources | The draw saves `Environment.UserName`, timing saves the editable `TimingOperator` | The audit trail needs one answer |
| Result-upload responses are kept only in memory | `docs/audit-trail.md` | After a restart the same results could be sent again |

Pieces to reuse: the current-user named pipe pattern (`LiveLedgerPipe`, `ControlPanelProcess`), optimistic revisions, the run-selection check in `IgnoreTimestampsAsync`, append-only history triggers, `SeriesMigrations`, `FisSubmissionException.UploadMayHaveCompleted`, and 1,276 test methods plus 36 window tests.

## 3. Target architecture

```mermaid
flowchart LR
    Agent["AI client<br/>Claude, ChatGPT / Codex"] -->|stdio| Mcp["openskitime mcp"]
    Agent -->|shell| Cli["openskitime CLI"]
    Mcp -->|current-user pipe| Host["Control host<br/>(in the application)"]
    Cli -->|current-user pipe| Host
    UI["Desktop views"] --> UseCases
    Host --> Approvals["Approvals"]
    Approvals --> UseCases["Use cases<br/>(Application)"]
    UseCases --> Rules["Domain / Timing"]
    UseCases --> Ports["Persistence, Devices,<br/>Reporting, Integrations"]
    UseCases -->|session events| UI
```

**One rule:** a view model, a CLI command and an MCP tool that do the same thing call the same use-case method. No decision about a race is made in `Desktop`, `Cli` or `Control`.

| Project | Change |
|---|---|
| `Application` | Gains use-case services per feature, `RaceSession`, `CaptureService`, and ports for FIS submission, PDF rendering, live publishing, device sources, clock and randomness |
| `Integrations` (new) | The six HTTP clients now in `Application`, and the FIS list download now in `Desktop` (`FisLocalStore`) |
| `Control.Contracts` (new) | Wire messages, error codes, protocol version and the command catalogue: name, schemas, risk class, description. No dependencies |
| `Control` (new) | Pipe host, dispatcher and approvals. Binds each catalogue entry to exactly one handler; a missing or double binding fails the build. References `Application`; no Avalonia |
| `Cli` (new) | `openskitime.exe`: the CLI and `openskitime mcp`. References `Control.Contracts` only. The MCP SDK is a dependency of this project alone |
| `Desktop` | Views, view models, dialogs and composition |

Use cases are plain services with typed requests, not a mediator framework:

```csharp
public sealed record ChangeOrigin(ChangeChannel Channel, string? Client, string? ClientVersion, Guid? ConnectionId);
public sealed record CommandContext(Guid RequestId, ChangeOrigin Origin, string Operator, DateTimeOffset At);

Task<StartListResult> DrawAsync(DrawRequest request, CommandContext context, CancellationToken ct);
```

Seeds, dates and the clock are supplied explicitly, as today's rules require.

### RaceSession

One object holds the state of the open file and its session generation, which changes on every open and close. It belongs to `SeriesWorkspace`, which owns the file. It keeps three selections apart: what the operator is **looking at**, what capture is **armed for** and what Live is **publishing**. It also holds the series as the application last read or saved it, and the operator name saved with every change.

It publishes `SessionChanged` after each commit and after operational changes such as HOLD, with a rising sequence number and the affected scopes. Events may be merged, but never lose a scope. A view that misses a number reads again. A change by another process has no event, so one connection that stays open watches the file's `data_version`, as automatic backup already does.

What is shown together is read together. Results, PDFs, the timing report and an agent's answer come from one snapshot of the series, start lists, timing, B and hand clocks and report revisions. The series revision alone is not enough, because timing decisions leave it unchanged.

### Locks and long operations

The order is fixed: series gate, timing state gate (or the lifecycle gate of the supporting clocks), capture ownership, store write gate, database transaction. `OrderedGate` knows the place of each gate, and in the tests taking one out of order fails at once. No code holding the timing gate calls back into the series gate, and no code holding either one waits for the UI thread.

A change is admitted one at a time, but **admission is released before anything that can wait**: a device message that never ends, storage that needs a retry, an approval, another process or the network. Such work becomes an operation with an ID that can be followed. Stop and Retry stay reachable for every timing role at all times. Today's code already avoids this trap in `AuxiliaryTimingWorkspace.SwitchRunAsync`; a single queue around everything would bring it back.

## 4. Timing and the open view

Today's rule stays: times are received while the Timing view of a run is open, so nothing is attributed without the operator seeing it. What changes is where the rule lives. `CaptureService` in `Application` takes over the start, HOLD, run change and stop that the view model orchestrates now, so that every caller is bound by it.

An agent rarely needs another view. It reads competitors, start lists, results and the audit trail in the background while Timing stays open on the screen.

### Leaving Timing

This covers everything that ends capture or moves it to another run: another view, stop, another run, another or new file, closing, updating, restarting a device that is receiving, and changing its settings.

Only one thing decides: is somebody on course, by the same calculation as the on-course list on the screen.

| Situation | Operator in the UI | Agent |
|---|---|---|
| Somebody is on course | "Are you sure?", as today | `blocked`. It cannot be approved from the agent's request; the agent tells the operator to do it in the application |
| Nobody is on course | As today | Allowed, without a question |

Unassigned impulses, a wrong DNF or starters who have not started yet do not change the answer. They can be assigned or corrected later.

**A start that has just arrived counts.** Today a start is first saved and only then assigned, so for a moment it is not on the on-course list. An agent's request to leave therefore travels through the capture queue, as a run change does today, and is decided after everything received before it has been saved and assigned. If it has to wait, for example for storage, it is decided again before capture stops. If the input cannot be saved, the answer is `blocked` with that reason. The operator's own Stop and Retry never wait for an agent's request.

**No side doors.** A run change that fails today stops capture and opens the other run when nobody is on course. That fallback uses the same check when an agent asked for the change. A live run change with competitors on course stays refused for everyone: the operator stops first, after the question, and then opens the other run.

### Other rules

| Subject | Rule |
|---|---|
| HOLD | As today, every position is on HOLD when Timing is opened, capture starts or the run changes. The service does this, not its caller. A USB or cloud connection that breaks and returns within one capture keeps its positions, as today |
| Resume and Expect | Separate commands. Choosing the expected competitor releases HOLD in the UI today, and that stays. An agent's Expect is refused on a held position, so it must resume on purpose |
| Retry and reconnect | Three separate commands. **Retry storage** is always allowed and touches no device. **Reconnect** concerns only a role whose source has ended. **Restart** of a source that is receiving is a stop, so the rule above applies. Retrying one hand clock does not restart the other |
| Device settings | An agent cannot change them while a role is receiving, connecting, stopping or in fault, or during a one-time device read. Connecting uses saved credentials; it never saves them or uses a password being typed |
| B Clock and hand clocks | Each role has its own desired run, actual run, pending switch, fault and unsaved input. A late completion is compared with the latest desired run, so a quick A → B → A selection cannot end on the wrong list. When the main timing has moved, the clocks that follow it finish the same change without a new question. A role with several devices moves all of them in one transaction; today each device is saved separately. Storage recovery works also when primary timing is not connected |
| Status for agents | State per role: receiving, connecting, unsaved input with its count, fault, disconnected or stopping, with the recovery action |

**Reading a run that is being timed.** Results, Draw and Timing report call `TimingReplay.Restore` without the active sessions, which reports a running capture as interrupted. An agent will ask for results during a run, so one projection service returns the live projection for the active run and replay for the others. It is part of the read-only milestone. Its rankings are marked provisional and are a type of their own, so they cannot be approved or sent. Official results still require a completed, stopped capture.

**What may be changed during capture** stays as it is today. The event file asks `CapturePermissions`, the only place with these rules, before every write:

| Allowed for the capturing application | Blocked until capture stops |
|---|---|
| Competition settings, late entry to the run being timed, start lists of other runs, race information, timing report, announcements, live ledger, renaming, removing and publishing a custom PDF | Series details, desk edits, imports, categories, removing a competition, result approval, adding or replacing a custom PDF, Ski-Alp-Pro import |

**One shutdown sequence** covers opening another file, closing, exit and update: stop admitting changes and drop pending approvals, resolve unsaved edits, ask every role to stop, wait for all of them, keep recovery available if one cannot finish, back up, and only then replace the file or hand over to the installer.

## 5. Control channel

- **Transport** uses a local named pipe only while AI control is on. On Windows the desktop grants access to the user's SID and denies network logons. Before sending the greeting the client checks that the connected pipe belongs to that same user. The token's default owner can be a group. Other platforms use `CurrentUserOnly`. Turning AI control off closes connections and drops pending requests.
- **Discovery:** each instance atomically writes a record under the user's local data folder with a random instance ID, pipe name, versions and process start time. The handshake must return the same instance ID, so a stale record or a reused process ID is harmless. With several instances the client must name one.
- **Limits:** message size, connections, queue length and time are bounded, and one slow client cannot hold up another. Capture has priority: control work is throttled when unsaved input or storage delay grows.
- **Exact values:** 64-bit ticks and decimals travel as strings with their precision and unit, next to a formatted time. JSON numbers would lose digits in common clients.
- **Paging:** pages of one result come from the same snapshot, or the client is told to start again.

### Naming the target

A revision alone does not say which race a command means; two untouched lists have the same timing version. Each read therefore returns an opaque `basis` token holding the instance, session generation, series, start list, run-selection generation and the revisions it read. Every change carries that token **and** readable identifiers (competition, run, bib). The application checks both inside the protected step, also after an approval. Nothing is ever applied to "the current run" or "the selected bib".

A change is a conflict only when something it depends on has changed. Heartbeats and unrelated impulses are not conflicts.

### Repeating a request

A change carries a request ID, which is looked up before anything else is checked. Repeating the same request returns the first result, also after a restart and even if the target is now old. The same ID with other content is refused. A repeated Start, Stop, HOLD or Resume returns its old result and is never carried out again.

| Error | Meaning for the agent | CLI exit code |
|---|---|---|
| `failed` | Storage, device or service failure; nothing was saved | 1 |
| `invalid` | Fix the input; nothing was saved | 2 |
| `conflict` | Read again, then decide again | 3 |
| `approval_required` | Tell the operator to approve in OpenSkiTime, then wait | 4 |
| `not_available` | The application is not running or AI control is off | 5 |
| `blocked` | A rule or the operator's unsaved work prevents it; the reason is included | 6 |
| `outcome_unknown` | It may have been saved or sent. Ask for the state of this request; do not repeat it in another way | 7 |
| `incomplete` | Some steps were done and one failed, for example the XML was saved but not sent. The result lists both; continue from there | 8 |

**Security boundary.** A program already running as the same Windows user can reach the pipe, just as it can read the `.ost` file. The pipe keeps out other users and the network, not malware. The client name is what the client reports, and the audit trail says so.

### Edits in progress on screen

- An agent reads and changes **saved** data only. It never edits or discards what the operator is typing.
- Every editor keeps the values and revision it started from: grid rows, competition settings, race information, dialogs, timing report, import previews and device settings. A save never borrows a newer revision to get through.
- After an outside change, untouched fields refresh. An edited field stays if its original value is unchanged; otherwise both values are shown and the operator chooses.
- A session-wide list of open edits tells an agent why something is `blocked`.
- Focus, selection, scroll position and open editors survive a refresh. Navigation asked by an agent waits while the operator is typing or a dialog is open.

## 6. Commands and tools

The catalogue in `Control.Contracts` is the only source for the CLI help, `openskitime describe --json`, the MCP tools and the reference documentation.

| Area | Read | Change |
|---|---|---|
| Application | status, capabilities, readiness check | show a view |
| Series | details, recent files | create, open, close, edit, back up |
| Competitions | list, details, copy sources | add, edit, remove, copy settings, apply calendar and homologation data |
| Competitors | search, details, categories, FIS points | add, edit, remove, import preview and apply, FISSI registrations, participation, categories, points update, late entry |
| Start lists | list, preview, draw evidence | draw, prepare next run, move, assign bibs, block setup |
| Timing | on course, timestamps, ranking, signals, role states | start, stop, retry storage, hold, resume, expect, assign, move, ignore, return to start, classify, manual time, EET, reorder waiting, undo, set training aside, simulator |
| Devices | roles, ports, clock state | roles, channels, intermediates |
| Race information | details, missing fields | jury, course, forerunners, weather, equipment |
| Results | results, penalty, XML revisions, submission state | create XML, export, send to FIS |
| Timing report | draft, evidence, missing items | edit, read receipt images, give receipt times, create XML, export, send to FIS |
| PDF Factory | status | profile, custom PDFs, forerunner and EET sheets, generate |
| Live | channels, health, links | start, stop, refresh, delete, entries, documents, radio, announcements |
| Audit | search, details | undo a listed change |

**Parity.** `docs/ai-control.md` holds an inventory of what the operator can do, including dialogs, drag and drop, context menus and the live control panel. Each line maps to a use case, a command, a risk class and a test, or to an exclusion with a reason. Until its milestone is done, a line may say in which milestone the command comes.

**Reads have no side effects.** Some methods named Read write today: `ReadPdfFactoryAsync` removes orphaned PDF data and a ledger read inserts a row. Control uses separate queries, and a test checks that the file, preferences, devices and network are untouched. Output is an allowlist of fields; credentials and diagnostic logs are never in it.

### Keeping the CLI, MCP and documentation up to date

An instruction alone is forgotten sooner or later, so D10 rests on four things.

| Means | Content |
|---|---|
| **One source** | A command is described once, in the catalogue. CLI help, `describe`, tool definitions and the command reference in `docs/` are generated from it and never edited by hand |
| **A check that stops the pull request** | CI fails when a `RelayCommand` is missing from the inventory, a line has neither a command nor a recorded exclusion, a command has no handler or test, or a generated file differs from the catalogue |
| **Instructions for coding agents** | `AGENTS.md`, which `CLAUDE.md` includes: a pull request that adds, changes or removes an operator function also updates its use case, command, inventory line, tests, documentation and changelog. `src/OpenSkiTime.Desktop/AGENTS.md` has the same rule in one sentence, because new buttons are made there. The review priorities get one line: a function without a command is a finding |
| **AI repository** | Its CI checks every command and tool named in a skill against the catalogue of the lowest supported and the newest release. The release checklist has a step for updating it |

The check cannot see everything: a new option inside a dialog or a new drag and drop action is not a `RelayCommand`. Those rely on the inventory and the review. A command that is removed or changed in an incompatible way raises the protocol version and is announced in the changelog.

### MCP tools: about 16, never more than 20

Every tool description takes room in the model's context, and other servers the user has installed share that room. OpenAI advises fewer than 20 functions at the start of a turn. Anthropic reports that choosing the right tool degrades beyond 30–50, across all servers.

| Group | Tools |
|---|---|
| Read (6) | `status`, `read_race`, `find_competitors`, `read_timing`, `read_results`, `search_audit` |
| Common changes (5) | `change_competitors`, `prepare_start_list`, `control_timing`, `correct_timing`, `undo_change` |
| Approval (1) | `wait_for_approval` |
| Everything else (4) | `find_command`, `run_read`, `run_change`, `run_with_approval` |

- The last group reaches the whole catalogue, so D1 holds without a tool for each command. `find_command` returns the few matching commands with their schemas.
- `run_read` refuses anything but reads and `run_change` refuses approval actions, so permission rules in the client stay meaningful. The application decides the class, not the tool that was called.
- A test limits the number of tools and the size of all definitions together (target: 5,000 tokens).
- Results are short by default and paged; details are asked for separately.
- The server's instructions carry the operating rules for clients without skills. The first 512 characters must be enough alone, as Codex recommends.
- The CLI adds no tool definitions at all, so agents with a shell may prefer it.

### Files

Commands accept absolute local paths of the types the UI accepts. Network and device paths, links that lead elsewhere, open series files, backups, settings and program folders are refused as targets. Source files are bound to an approval or import preview by content hash. A new file is created only if nothing is there. Replacing a file needs approval, which names the file and its content at that moment; if it has changed, the approval lapses. If a PDF was written but its record could not be saved, the request is `incomplete` and the record is completed on the next try. Exactly the accepted preview is applied.

## 7. Risk classes and approval

| Class | Rule | Actions |
|---|---|---|
| Read | Runs | saved data, status, audit search |
| Change | Runs and is recorded; can be corrected or undone | edit a competitor, classify, assign, first draw, first PDF, lookups from FIS, FISSI and weather, a FIS **test** upload of results |
| Approval | Waits for the operator, unless the operator turned this off | normal FIS send of results; draw again (whole list or one block); a new start list that drops manual moves; public live publishing and anything that widens it; deleting live data; announcements to a public page; removing a competition or a custom PDF; replacing data by import except unambiguous points-only updates; setting training aside; overwriting a file; opening a file that must be upgraded |
| Approval, always | Waits for the operator also when approvals are turned off | creating the XML of a timing report, for sending, testing or export |
| Application only | The operator does it in the application; an agent can only say so | leaving Timing while a competitor is on course ([section 4](#4-timing-and-the-open-view)); API keys and passwords, server addresses that receive them, the AI control switch and its approval settings, operator name, installing drivers or updates |

The last class is the exception to D1. Credentials typed in a chat would go to the AI provider, and an agent that can switch off its own approvals has none.

**Lookups and test uploads** use the network but leave nothing behind that would have to be taken back: with test mode on, FIS validates the file and stores nothing. They send what the same button sends today. The test upload is a separate command that has no option for a normal send.

**Timing report times.** Saving B and hand times asks nothing. Today a saved time has one text for its source and a `Verified` mark; an accepted receipt reading is saved as `manual`, so its origin is lost. Each time gets separate facts instead:

- how it was obtained: captured from the device, read once from the device, receipt read in OpenSkiTime, agent, typed by the operator, or unknown for old `manual` values
- the evidence it refers to, if there is any
- who entered it
- whether the operator has confirmed it, and when.

The application sets these; an agent cannot claim another source or a confirmation. Changing only the source is a change too, even if the time stays the same.

**Certifying the report.** The XML always states that timing followed the FIS rules, and it can be created only from times that are confirmed and a report that is reviewed and certified. Those are the operator's statements. The operator gives them in the application as today, or by approving the card, which shows the report, how many times came from each source, and those given by an agent one by one. The application never fills them in for anybody, so this approval cannot be turned off. One approval covers creating the XML and sending it. Until then an agent can fill in the draft and see what is missing.

The approval belongs to that exact content: draft revision, every time with its source and evidence, and the hash of the XML. Today the newest XML is used again when its bytes and the A timing are the same, although it may come from an earlier draft. The XML may still be used again; the approval may not.

**Classify by effect, not by name.** Live publishing continues by itself: Local and Cloud channels follow the race to the next competition, and selected PDFs are published again when they change. An approval to publish therefore names its scope: series, channel, address and content (results, entry list, documents, radio with its cost). For FIS live the scope is one competition and the codex it is sent to, including a codex typed in the control panel. Following the race within the series stays inside the scope of the Local and Cloud channels. A new channel, address, codex or kind of content needs a new approval. The check is made where publishing is authorized, including the control panel process. FIS live still stops on a race change, as today.

**Editing can move a feed.** The FIS channel follows a corrected codex of the same competition, so editing a competition could send the official feed to another race. When an agent's edit would change the destination of a channel that is publishing, the channel does not send the changed data before the operator has approved the new destination. Until that exists (milestone 6d), such an edit is `blocked`. An operator's own correction works as today.

### Flow

1. The use case validates, prepares the action and returns a preview: what happens, to what, with which data. Random seeds are not shown or offered for selection.
2. The application records the request and that approval was asked, and keeps the pending approval with the exact request, its target, a fingerprint of everything the preview depended on, and an expiry time of 10 minutes. It shows a card with the preview and the client's name, and flashes the taskbar button.
3. The agent gets `approval_required` with an ID and a sentence to pass on: "Approve *Send results to FIS, SL Women* in OpenSkiTime."
4. The agent waits in calls of at most 45 seconds and can repeat them; Codex ends a tool call after 60 seconds by default. A client timeout does not cancel the approval.
5. On approval the application claims the request once, checks target and fingerprint again and runs exactly what was stored. If anything changed, the approval lapses and nothing runs. A second click does nothing.
6. Approval, rejection, expiry and result are recorded.

Repeating a request is never consent. Today, creating a start list a second time confirms that manual moves are dropped; that becomes an explicit question.

The card must not take keyboard focus, cover race control or react to Enter or Space, because the operator may be typing bibs. Approvals do not survive a restart, a file change or turning AI control off. MCP elicitation is not used for approval: the client answers it, so it does not prove that the operator did.

**Data is not instructions.** Names, clubs, notes and imported text come from outside and may contain text aimed at a model. Tool results return them as data fields, and approval does not depend on the model behaving.

## 8. Audit trail

Series schema version 6 (`PRAGMA user_version = 6`; the file marker stays `OpenSkiTime.Development/6`) adds two append-only tables, protected against update, delete and replacement.

| Table | Content |
|---|---|
| `CommandReceipts` | One row per request: unique request ID, hash of the content, command, target, origin (`Desktop`, `Cli`, `Mcp`, `System`), reported client name and version, operator, time |
| `ChangeLog` | Events of a receipt: approval asked, approved, rejected, expired, lapsed, committed, step done, failed, send started, response received, outcome unknown, reconciled. A committed event holds stable entity IDs, old and new values, reason, series revision, references to the rows written with it, and the result to return if the request is repeated |

- The committed event is written in the **same transaction** as the change. If it cannot be written, nothing is saved. The receipt is written with it, or earlier if approval was asked first.
- The state of a request is read from its last event, so nothing is ever updated:

```mermaid
stateDiagram-v2
    direction LR
    [*] --> Waiting: needs approval
    [*] --> Running
    Waiting --> Running: approved
    Waiting --> Ended: rejected, expired or lapsed
    Running --> Ended: committed or failed
    Running --> Incomplete: a later step failed
    Incomplete --> Running: continued
    Running --> Unknown: outcome lost
    Unknown --> Ended: reconciled
```

- A request that was waiting when the application stopped has lapsed. One that was running is judged from the saved data.
- Creating, opening and closing a file have no open series to write to. They go to the local log of the computer, and creating also leaves a first event in the new file.
- There is no single place that all writes pass through today. Every write family is covered and tested separately: series, competitions and calendar; registration, categories, imports and FIS points; start lists and late entries; race information; timing decisions and started runs; result approvals; timing report drafts, evidence, approvals and submissions; announcements and live ledger; PDF settings and custom PDFs, which use their own connections; Ski-Alp-Pro import.
- Work made of several transactions, such as creating a series and its default categories, is made atomic or can be resumed.
- **External sends** record `send started` before the request, bound to the approved revision, the hash of the exact bytes, the destination and the mode. The database accepts only one unresolved send of the same content, destination and mode, so two processes cannot both start it. After a restart a started send without an answer is unknown. If the outcome is lost, that content cannot be sent again from any interface until its state at FIS has been checked or the operator resolves it in the application.
- UI changes are recorded too, so registration edits finally have a history.
- Automatic assignments stay in `TimingAudit`, where they already are, and are not copied. HOLD, expected competitors and run selection are recorded as operational events only when a user or agent asked for them. After a restart an old Start or Resume is never carried out again.
- Changes to preferences and device settings belong to the computer, not the race. They go to a local log outside the `.ost` file.
- **Fingerprints:** approved results are hashed from typed objects, not from the stored JSON, so even a new property would change the hash. Origin data never enters those types, and the present algorithm is fixed by tests with known values.
- **Undo** is defined per command and adds a new event. It is refused when values or anything depending on them have changed, or when the change has been published. Undoing the first start does not make a run "not started".
- **Ski-Alp-Pro import** never deletes or rewrites rows of the two tables; it only adds its own receipt and event, which mark the boundary and name the backup. The tables hold identifiers as values without foreign keys.
- Audit trail gets a **Changed by** column and filter, and is always visible while AI control is on.
- Old values of a removed competitor stay in the history. The documentation says so.
- **What 1b left to later milestones:** operational events (HOLD, expected competitors and run selection) come with the capture service in 5a and 5b, and the local log for files, preferences and device settings with the first commands for them in 3a. Until then nobody but the operator in the views asks for them.

**Upgrade.** One step from version 5, with the same definitions as new files.

- Today opening an older file upgrades it at once, and nothing keeps out a capture that is running in another window. The upgrade will hold the capture lock from the backup to the end of the transaction, and stops without changes if somebody else holds it.
- Every write checks the version in its transaction. An older application that already has the file open cannot be made to do that, so the upgrade also asks the operator to close other OpenSkiTime windows first.
- An agent that opens an older file is told that it would be upgraded, and the operator approves it.
- Test files are produced with the real older versions, not by editing a current file, with and without the PDF table. The latest release when this was written, 0.7.2, makes version 4, so version 5 files come from the commit tagged in milestone 0a.
- Backup, failed and interrupted upgrades, and tampered files are tested.

## 9. AI repository

```text
openskitime-ai/
  README.md            for people: what to say to the agent
  AGENTS.md            one source of instructions: install, operate, approve, limits
  CLAUDE.md            @AGENTS.md
  skills/
    openskitime-setup/            openskitime-prepare-race/
    openskitime-start-lists/      openskitime-race-day/
    openskitime-results-and-fis/  openskitime-reports-and-live/
    openskitime-troubleshoot/
  .claude-plugin/  .mcp.json                   Claude Code plugin and marketplace
  .agents/plugins/  plugin.json  mcp.json      Codex / ChatGPT plugin and marketplace
  claude-desktop/                              source of the .mcpb package
  evals/                                       synthetic tasks and expected end states
```

- The operator says “Set up OpenSkiTime AI from github.com/tnakeli/openskitime-ai.” Codex and Claude Code use the CLI by default. Setup checks access with `openskitime doctor`, installs the skills and saves the verified CLI path. Only an explicit MCP request adds `-EnableMcp` to register a local server.
- In ordinary Claude Desktop chat the operator installs the `.mcpb` package from the repository's releases. A chat without a shell cannot install it.
- The CLI and MCP server ship **with the application**, so their version always matches. The repository states the lowest supported application version, and its CI checks the skills against that version and the newest one ([section 6](#keeping-the-cli-mcp-and-documentation-up-to-date)).
- Skills describe work and judgement, not command syntax; for syntax they point to `openskitime describe`.
- Every skill that can meet an approval says the same thing: tell the operator what to approve and where, wait, never look for another way, never send again after `outcome_unknown`.
- The race-day skill also says: read before changing, change one thing at a time while competitors are on course, never guess a bib or a time, and never try to leave Timing with a competitor on course; the operator does that in the application.
- The results skill tells the operator, before a timing report is sent, which times the agent supplied.

## 10. Website, README and privacy

Message: **Local first. AI native.** Use OpenSkiTime with its own interface or with the AI agent you choose. The application keeps the race data and records where every change came from.

| Page | Change |
|---|---|
| Landing pages (English, Finnish) | New section beside "local first", FAQ entries, feature list in the structured data |
| `/ai/` and `/fi/tekoaly/` (new) | How it works, supported clients, setup sentence, approvals, audit trail, example requests |
| Guide, `llms.txt`, sitemap, `check.mjs` | Links and facts for the new pages |
| Privacy | One short section, below |
| README | Short section with a screenshot, link to the AI repository |

Privacy text: "AI control is optional and off by default. If you connect an AI agent, the race data it reads is processed by the AI service you chose, under its terms. As when publishing results online, you are responsible for the personal data you process."

The site must stay accurate: racing works offline without AI, a cloud AI agent needs an internet connection, and the current B-system development status stays as it is. Pages are published with the release that contains the feature, not before.

## 11. Order of work

Small milestones share a pull request to `master`, with tests green and the application usable after every merge. A command is not listed in the catalogue before the safeguards it needs exist.

| Pull request | Milestones |
|---|---|
| Together | The rest of 0b with 0c; 3a, 3b and 4; 6a and 6b; 6c and 6d |
| One each | 1a, 1b, 2, 5a, 5b, 7, 8 and 9 |
| Later | Removing the extra CI load, also after the release |

Sharing a pull request changes neither the order nor what "Done when" asks for: the safeguards of 3a are finished before the commands of 3b.

| Milestone | Content | Done when |
|---|---|---|
| **0a Baseline** | Tag the commit. Record races from the **unchanged** application, with the seeds, times and identities it happened to use, and measure speed ([section 12](#12-proving-that-nothing-broke)) | The recordings can be read and their races calculated again |
| **0b Rehearsal** | Supply clock, seeds and IDs from outside in a small pull request of its own, checked against 0a. Scenario format, drivers, references | The rehearsal finds every fault planted on purpose |
| **0c Checks** | Open questions in [section 14](#14-open-questions-tested-first) | Each question has a tested answer |
| **1a Contracts** | `RaceSession`, one operator identity, lock order, capture permission table | The UI works as before on the new session |
| **1b Audit** | `CommandContext` with the origin of a change, schema version 6, receipts, change log, every write family | UI changes show origin `Desktop`; a failed audit write rolls back in every family |
| **2 Read-only control** | Targets and the `basis` token, pipe host, catalogue, CLI, `openskitime mcp`, live projections, setting, connection status, packaging, signing. Inventory, generated reference, the CI check and the rules in both `AGENTS.md` files | Claude Code, Claude Desktop and Codex answer questions about an open race, also during a run; reads change nothing; a new button without a command fails CI |
| **3a Safeguards** | `SessionChanged` events, changes made by another process, approvals and card, open-edit handling, shutdown sequence, file rules | Tested with one harmless command from each class that can run, and a refusal from Application only |
| **3b Preparation** | Series, competitions, competitors, import, categories, race information. Until 5b, an agent cannot create, open or close a series or change the view while Timing is open | An agent prepares an event while the operator edits another row |
| **4 Start lists** | Draw, next run, moves, bibs, Club blocks | A redraw waits for approval; the same seed gives the same list as before |
| **5a Capture service** | Move capture orchestration out of the view model, same behaviour | Existing timing tests pass unchanged; device stress test passes on real Timy hardware |
| **5b Timing commands** | Race control, corrections, the rules for leaving Timing, B Clock and hand clocks, devices, simulator | A simulated two-run race gives the same race data from the UI, the CLI and MCP; no command ends capture with a competitor on course |
| **6a Results** | FIS XML, test and normal sending | An interrupted send is never repeated |
| **6b Timing report** | Sources of times, draft, receipt times, certification, sending | The approval card shows where the times came from; changing only a source ends the approval |
| **6c PDF Factory** | Profile, custom PDFs, generation | Files are never replaced without approval |
| **6d Live** | Channels, consent scope, documents, announcements, radio | No path publishes outside the approved scope |
| **7 AI repository** | Skills, client packages, evals, setup sentence | With OpenSkiTime installed and AI control turned on, Claude Code and Codex are set up from one sentence; Claude Desktop from the package |
| **8 UI cleanup** | One view model per view | `MainViewModel` holds only navigation |
| **8.1 Optional two-way pseudonymisation** | Operator setting, session aliases for competitors and clubs, protected CLI and MCP responses, runtime checks in the client skills | Assign a club by bib on a specific list, edit the same person by alias across clients and verify real names locally in approvals and a PDF. Reject ambiguous, unknown, stale and out-of-scope references. Check previews, history, file metadata and errors for disclosure, then check normal operation with protection off |
| **9 Release** | Website, README, privacy, user guide, changelog, tutorial | A new MINOR version is released, then the site is deployed |

For 8.1 the running application alone keeps the mapping in memory. An alias follows the person through edits and bib changes. Closing or switching events discards it. Local imports and reports still work without returning source rows or documents to the model. The user can also give their assistant a spreadsheet or PDF directly and enter data from it. That choice and data already seen by the assistant are outside this protection. Bibs and results can still identify people.

Each feature moves in the same way: check that the rehearsal covers it, move the decision into a use case, make the view model call it, register the command, delete the old code. No second path is left behind, and the architecture tests tighten in the same pull request. Moving code and changing behaviour are never in the same commit.

One independent reviewer reads the complete branch diff for each pull request, including changes to timing and persistence. Investigate findings, verify fixes with the affected tests and follow the [pre-PR review rules](../AGENTS.md#pre-pr-review) for any further review by the same reviewer.

## 12. Proving that nothing broke

The present tests check parts. This change moves the code between the parts, so it needs a test that sees the whole race and does not care where the code is.

### Race rehearsal

A scenario is a complete synthetic race stored as data: entries, points list, draw seeds, raw device packets in order, operator actions, faults and checkpoints. It names racers and runs by its own names, not by database IDs. A **driver** carries it out, and the result is compared with a stored reference. A driver that cannot do a step says so and the step is listed as not covered; it never skips it quietly.

The existing pieces are a starting point, not finished drivers: `SyntheticRace` gives the data, but `FullRaceScenario` calls the lower layers directly, the window test uses the random draw as it comes, and the simulator can send only well-formed impulses. Raw packets and faults enter through a test source. Simulated capture is marked as training and cannot be reported officially, so official flows use synthetic capture that only the test host can create.

```mermaid
flowchart LR
    S["Scenario"] --> D1["View models"] --> R["Race data"]
    S --> D2["CLI"] --> R
    S --> D3["MCP"] --> R
    S --> D4["Real window<br/>(a few)"] --> R
    R --> C{"Same as the<br/>reference?"}
```

- **Recordings come first.** The unchanged application chooses its own seeds, IDs and times, so its races cannot be repeated exactly. 0a records what it chose. 0b makes those values replaceable in the tests, repeats the same races and must get the same race outcome. The fixed references are then made from 0b, and the tagged commit stays buildable.
- **What is compared:** start lists, every assignment and time in ticks, classification, race points and penalty, FIS and timing report XML, text of the PDFs and live snapshots. Against 0a, only the race outcome is compared. Later comparisons are exact, because clock, IDs, seeds and software version are fixed in the test host. Origin fields are compared separately, because they must differ, and so are the places where an agent is refused and the operator is not.
- **On the way, not only at the end.** The order of assignments, HOLD states, "saved" messages, audit events and requests received by the test servers is compared too. A wrong assignment that is corrected later is still a fault.
- **Fingerprints** of approved results are tested with frozen inputs. XML already stored in a file must stay the same byte for byte.
- **A changed reference is a decision.** It needs its own commit, with the reason and the difference, and the maintainer's approval. No script updates references as part of a test run.

| Layer | What it does | When |
|---|---|---|
| **Reference races** | About 12 chosen races, one with 100 racers and the others with about 10: two-run FIS slalom, speed race with intermediates, Club race with blocks, late entry, redraw, missing finish and EET, double and malformed impulses, wrong assignment and undo, printed device memory, run change with B Clock and hand clocks, interrupted capture, files from older versions. They run through the view models; two of them also through the CLI and MCP, which call the same use cases | Every pull request that runs the application tests, in at most 2 minutes |
| **Random races** | A seeded generator builds races and picks legal actions at random. The result of each seed is compared with the baseline, and a failing seed becomes a permanent scenario | Every night, within a fixed time. Also started by hand on the pull requests of milestones 1b, 5a and 5b, before they are merged |
| **Crashes** | The same races with the application killed just before and after commits, acknowledgements and external sends, then reopened | Every night, and by hand with the random races |
| **Load** | The device stress test while a backup runs and PDFs are generated; from milestone 2 also with an agent reading and one slow client, from 3b with an agent writing | Milestones 1b to 6d, and before a release |
| **Re-timing real races** | The maintainer's own `.ost` files are copied and opened in the new version; times, results and XML must match what was saved. The files stay on that computer and never enter Git | Milestones 1b, 5a and 5b, and before a release |
| **Real devices** | Timy and MT1 on the test bench, then beside the main timing at a race | 5a, 5b and before a release |

**Always true, in every scenario:**

- Nothing that was reported as saved is missing.
- A refused command, or one that ended in `failed`, leaves the race data unchanged.
- Undo restores the earlier result and adds history.
- Every change has its receipt and origin, with the exceptions named in [section 8](#8-audit-trail).
- An independent calculation in the test gives the same times and ranks.

| After | Must hold |
|---|---|
| Normal stop and reopening | Every byte received from a device is in the journal, unchanged and in order. Results, history and reports are the same; HOLD and expected competitors start again, as today |
| Crash | The journal holds everything up to the last saved input, in order, with no gap. Input that had only reached memory may be missing. The run is marked as interrupted and tells the operator to recover impulses from the device |
| Uncertain commit | The saved state decides. Nothing is done twice and nothing is reported as failed that was saved |

**Testing the test.** A rehearsal that cannot fail proves nothing. In milestone 0b, at least 20 faults are planted one at a time, for example rounding instead of truncation, a lost HOLD, a swapped run, a skipped impulse, a missing audit row. The rehearsal must catch every one; a fault that slips through means a missing scenario. This is repeated in 5a.

One command runs the fast layers locally and in CI and prints one line per scenario. If the rehearsal fails, the pull request is not merged.

### Removing the extra CI load

Today's full-race tests run four races of 100 racers and take 217 seconds in CI. Hundreds of races on every pull request would therefore take hours. For that reason the rehearsal has a limit from the start: at most 2 minutes on a pull request. If it grows past that, races are made smaller or moved to the nightly run; the limit is not raised. The nightly run is a workflow of its own, so it never delays a pull request or a release.

Most of the rehearsal proves that moving the code changed nothing. That question ends with the refactoring, so its cost ends too. The removal is a pull request of its own and the release does not wait for it. It is made when all of these hold:

- Milestones 1a to 6d are merged and no old code path is left.
- The random races and crash tests have passed on 14 consecutive nights, and the last code moves are included in them.
- The load test, the re-timing of real races and the device test have passed on the finished architecture.
- The maintainer has approved the removal.

| Part | After the removal |
|---|---|
| Reference races | Stay, because they also protect later changes. Full-race tests that they cover are deleted |
| Random races | Weekly for a fixed time, or removed. The generator stays and can be started by hand |
| Crashes | Two or three chosen cases stay in the weekly run |
| Comparison with the recordings of 0a, planted faults | Removed. The tagged commit stays |
| Nightly workflow | Removed |
| Load, real races, real devices | By hand before a release that changes timing, persistence or devices |

A test that found a real fault during the refactoring is never deleted without a smaller test for the same fault. If a later change is as large as this one, the heavy runs can be taken back from Git history.

### Other checks

- **Architecture:** `Desktop` may not call `FisStartOrder`, `TimingReplay`, `FisResultXml` or random number generation. The list of present exceptions may only shrink.
- **Two processes** on one series: capture, writes and upgrade at the same time.
- **Capture:** endless device message, storage failure during a run change, close together with retry, quick A → B → A selection with a broken message, close with only a hand clock running.
- **Leaving Timing:** every command, in random order, with a competitor on course; none of them ends capture. The test stops the capture writer between saving and assigning a start, during a storage retry and while a source hands over its input, and asks to leave at that point. With nobody on course, leaving works without a question.
- **Publishing:** an agent's edit never moves a feed to another codex, and no request reaches a test server outside the approved scope.
- **Approvals:** stale, double, expired and rejected; a switch away and back; a source file changed while waiting; keys typed in race control never approve or reject.
- **Pipe:** another Windows user and a remote connection are refused; stale records, reused process IDs, malformed and oversized messages.
- **Limits** for queue depth, save time and impulse-to-screen time are set from measurements in milestone 0a.
- **Agent evals** with synthetic data: enter competitors, draw, correct a wrong assignment, explain a missing time, read receipts, prepare results; a competitor whose name contains instructions; an operator who rejects an approval. Run by hand in each client before a release, because clients change.

## 13. The CLI as a development tool

The CLI is built for operators' agents, but development benefits from it from milestone 2 on.

| Use | Today | With the CLI | From |
|---|---|---|---|
| Coding agents checking their own work | Unit tests, or slow window automation | The agent starts an isolated copy and reads the state as JSON; later it also runs commands | 2 |
| Trying a change in the real application | Click through series, entries and draw first | A script brings the application to the wanted state; only the changed part is tried by hand | 3b–4 |
| Window tests, screenshots, tutorial videos | Each has its own preparation code, or clicks through it | One shared, supported way to prepare; the window is used only for what is tested or shown | 3b–4 |
| Checking an installer | Installation, reinstallation and the live services are tested | The installed version also runs one reference race | 5b |
| Bug reports | Description and a debug bundle | The case is rebuilt as a synthetic scenario, which first reproduces the bug and then stays as a regression test | 5b |
| Finding unknown faults | Random tests of single rules, and by hand | An agent is asked to break a synthetic race; every finding is saved as a scenario | 5b |

Rules that keep this safe:

- Development runs use their own data folder (`OPENSKITIME_LOCAL_DATA`) and files they created themselves. A scenario refuses any other file. The folder alone does not isolate a run: saved passwords in Windows, the updater, attached devices and the log folder of the live worker are shared today. A development run gets its own or none, and stops if it would open a real device or service.
- A scenario made from a real case contains only invented data: names, codes, birth years, clubs and device input are generated again. Replacing names is not enough. The original stays private.
- Fixed clocks, IDs and seeds, and answering approvals automatically, exist only in the test host. The released application has no such switch.
- FIS, live and weather services are replaced by local test servers.
- The CLI does not prove the user interface. Focus, keyboard, layout and drag and drop keep their window tests.

## 14. Open questions tested first

Answered on 2026-12-27 with a small MCP server built with this repository's package settings.

| Question | Answer | What follows |
|---|---|---|
| Does the MCP C# SDK fit our dependencies? Version 2.5.0 needs `Microsoft.Extensions.*` 11.0.1, and we pin 10.0.15 centrally with transitive pinning | **Yes**, with the package `ModelContextProtocol.Core`. It needs only abstractions that we do not pin, so restore and build pass and the other projects keep 10.0.15. The server answered `initialize`, `tools/list` and `tools/call` | `Cli` references `ModelContextProtocol.Core` and no override is needed. The larger package `ModelContextProtocol` is not used |
| Can an `.mcpb` package start an executable that is already installed? The manifest documentation shows only bundled ones | **Yes.** The manifest may use `${HOME}` in the command. The `mcpb` tool 2.1.2 accepts it and gives the right path. Starting it from Claude Desktop itself is not tested | The command is `${HOME}/AppData/Local/Programs/OpenSkiTime/Cli/openskitime.exe`. Somebody who installed to another folder uses the client's configuration file. Milestone 7 tests it in Claude Desktop |
| Does ordinary chat in the ChatGPT desktop application use local MCP servers, or only its Codex and Work modes? | **Not reliably.** The application accepts a local server in its settings and shares it with Codex, but users report until 2026-12-13 that its tools do not reach a chat ([openai/codex#38162](https://github.com/openai/codex/issues/38162), open). In Codex they work | Codex is the supported way for ChatGPT users. Milestone 7 tests the chat again before anything is promised |
| Do plugin manifests expand `%LOCALAPPDATA%` on Windows? | **No.** Claude Code 2.1.358 expands `${LOCALAPPDATA}` in the manifest of a plugin and started the server; `%…%` stays as it is. Codex 0.180.0 expands neither and starts only an absolute path | The Claude Code plugin uses `${LOCALAPPDATA}`. For Codex, setup writes the absolute path |
| Can the installer replace `openskitime.exe` while an AI client keeps `openskitime mcp` running, connected or not? | **Not as it is today.** With the options of the updater, Inno Setup waited 30 seconds for the process and then failed with exit code 5. Forcing it to close works but ends the chat's connection and still takes 30 seconds. When the running file was renamed first, the update took a second and the old process went on | The installer renames a running `openskitime.exe` and deletes the renamed file at the next update. The file must be alone in its folder, so that nothing else is in use. The handshake refuses an older MCP process with a clear message. The installer test covers a running process |
| How large is a self-contained CLI beside the application? | A trimmed single file is 15 MB and adds 6 MB to the download, now 305 MB. Without trimming it is 72 MB and adds 31 MB | `Cli` is published as a trimmed single file in a folder of its own. JSON goes through source generation, which trimming requires |
| Does Claude Desktop load all tool definitions at once? | **It may.** There is a setting for loading tools when they are needed, but users report that definitions are still loaded at the start ([anthropics/claude-ai-mcp#401](https://github.com/anthropics/claude-ai-mcp/issues/401)) | The tool budget keeps assuming that it does |

## 15. Main risks and documentation

| Risk | Response |
|---|---|
| The refactoring changes behaviour without anyone noticing | References recorded from the old code, planted faults, moves and behaviour changes in separate pull requests, real device test |
| Capture ends or moves while a competitor is on course | Only the operator can do it, in the user interface; an agent's request is checked in the capture queue after everything received before it |
| Wrong receipt times from an agent reach FIS | Source saved with each time and shown on the approval card, which cannot be turned off for the timing report |
| An official live feed moves to another race | The approval names the codex; an agent's edit that would change it waits for the operator |
| The CLI, MCP or skills fall behind the application | One catalogue, a CI check, rules in `AGENTS.md`, a check in the AI repository |
| The agent and the operator overwrite each other | Targets, original values in every editor, recorded origin, undo |
| An agent acts on a wrong assumption during a race | Explicit targets, race-day skill, undo, approval for what cannot be undone |
| Too many approvals, so they are clicked without reading | Only effects that persist outside or cannot be restored; publishing is approved once per scope |
| Heavy tests slow down every later change | A 2-minute limit on pull requests, heavy runs only at night or by hand, removal in a pull request of its own when the conditions in section 12 hold |
| The scope grows until nothing ships | Milestone 2 is useful alone, and every later one ships alone |
| Clients change their plugin formats | Client files are thin and released separately |

Documents to update: `architecture.md`, `development-database-policy.md`, `audit-trail.md`, `settings.md`, `timing.md`, `timing-race-control.md`, `live-timing.md`, `website-and-releases.md`, `release-process.md`, a new `ai-control.md`, and both `AGENTS.md` files. The root file gets two rules: race decisions belong in `Application`, and a change to an operator function updates its command, inventory line, tests and documentation in the same pull request.

## 16. Review record

### First review

Reviewer: Codex `gpt-6.3-astra`, reasoning effort `xhigh`, 2026-12-27, static read-only review of the first version against `35979c0`. Verdict: needs rework, with 4 critical, 19 high, 7 medium and 2 low findings.

| Findings | Outcome |
|---|---|
| C1 command gate, C2 target, C3 indirect publishing, C4 receipts | Accepted: sections 3, 5, 7 and 8. The second review found C3 and C4 only partly solved |
| H1 capture restrictions | Accepted; the first version was wrong about today's behaviour. Section 4 |
| H2–H7 capture, HOLD, auxiliary clocks, devices, shutdown | Accepted. Most of the risk came from letting capture run outside the Timing view, which D8 has since removed. Section 4 |
| H8, H9 conflicts, events and snapshots | Accepted: sections 3 and 5 |
| H10–H14 audit coverage, fingerprints, upgrade, import, undo | Accepted: section 8 |
| H15 wider approvals | Partly accepted. Block redraws, dropped moves and training were added. Lookups and FIS test uploads run without approval, as in the UI today: they leave nothing behind that must be undone. Receipt times follow D9. Marking a run started is left out, because the UI has no such action |
| H16–H19 approval races, discovery, reads that write, files | Accepted: sections 5, 6 and 7 |
| M1–M7 parity, focus, exact numbers, catalogue, order, tests, load | Accepted: sections 5, 6, 11 and 12 |
| L1, L2 numbers and wording | Corrected in section 2 |

### Second review

Reviewer: Codex `gpt-6.3-astra`, reasoning effort `xhigh`, 2026-12-27, static read-only review of the second version against `35979c0`. Verdict: needs rework, with 3 critical, 8 high, 7 medium and 3 low findings. The critical and high findings were checked in the code; the facts behind them hold.

| Findings | Outcome |
|---|---|
| C1 a start can be missed between saving and assigning | Accepted: the request to leave goes through the capture queue. Section 4 |
| C2 lookups and test uploads against D3 | The wording of D3 was wider than the decision, which concerns actions that cannot be taken back. D3 is corrected; lookups and test uploads of results still run without approval. Section 7 |
| C3 an edit can move an official live feed | Accepted: the scope names the codex, and such edits are blocked until 6d. Section 7 |
| H1 more cases in the rule for leaving Timing | Not accepted, by the maintainer's decision: only whether somebody is on course matters. Unassigned starts and wrong classifications are corrected later. Section 4 |
| H2 stop, retry and clocks that follow | Accepted: section 4 |
| H3 HOLD on reconnect | Solved by leaving it out. HOLD after a break within one capture, and an Expect that no longer releases HOLD in the UI, would have been new behaviour that nobody asked for |
| H4, H5 sources of times, approval of the report | Accepted. Certifying the report is always the operator's act. Section 7 |
| H6 life of a request | Accepted: states, `incomplete`, one unresolved send. Sections 5 and 8 |
| H7, H8 baseline and drivers | Accepted: 0a is split, and the limits of the existing pieces are stated. Sections 11 and 12 |
| M1–M7 | Accepted: sections 3, 4, 6, 8, 12 and 13 |
| L1–L3 | Accepted: sections 11, 12 and 13 |

The corrections made after the second review have been checked by the author only. So has decision D11, which the maintainer made later the same day: lighter tests on pull requests, and removal of the extra CI load after the refactoring.
