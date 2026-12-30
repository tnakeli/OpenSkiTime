# Changelog: OpenSkiTime desktop application

All notable changes to the Windows application are recorded here. Each section becomes the release notes of the matching `vX.Y.Z` GitHub release. The hosted live timing server is versioned separately; see [CHANGELOG-LIVE.md](CHANGELOG-LIVE.md).

The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow [Semantic Versioning](https://semver.org/). While the version is `0.x`, the `.ost` series format is not yet stable between releases.

## [Unreleased]

## [0.8.3] - 2026-12-30

This release includes all changes since 0.8.0, including 0.8.1 and 0.8.2, which had no public downloads. It uses live protocol 2 and keeps the same `.ost` format as 0.8.0 (version 6).

### Added

- **Save several sets of age classes.** In Competitors → Category rules, give each set a name and choose **Save rules for reuse**. Load one set at a time, even when age ranges overlap between sets. Your previous set appears as **Saved rules**. The CLI and MCP can also list, save and load named sets.
- **Share category rules between computers.** In Competitors → Category rules, choose **Save to file…** to save the current rules in an `.ostrules` file. Use **Load from file…** to review and apply them in another event. The file contains no competitor details or times.
- **Keep first-run results alongside the final results.** In PDF Factory, choose **Results - Run 1** for a multi-run Club race. It ranks each class by the first run alone and saves a separate `_Results_Run1.pdf`. Once the next run starts, **Generate All** leaves that file alone. **Results** keeps the existing `_Results.pdf` filename for the whole race.

### Changed

- The [English](https://openskiti.me/ai/) and [Finnish](https://openskiti.me/fi/tekoaly/) guides explain how to run a race offline without AI and how an optional assistant can help with race programmes, entry lists, missing times and cup standings. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- New illustrated guides in English and Finnish cover [TIMY3 USB setup](https://openskiti.me/guide/alge-timy3-usb/), [EET for a missing finish](https://openskiti.me/guide/fis-eet/) and the [FIS timing report](https://openskiti.me/guide/fis-timing-report/). The [Finnish download](https://openskiti.me/fi/lataa/) and [getting-started guide](https://openskiti.me/fi/opas/) cover installation, club start lists and timing practice. The website also clarifies driver installation, FIS submissions and parallel testing.
- Live timing settings now direct organizers to their own server operator for Cloud publishing access. Local viewing on the race computer works without a key.

### Fixed

- The local live results page now lists all classes in the selected run's start order once that run is complete. During the run, the active class still appears first.
- Club results stay preliminary until each field with entries has a start list and results. With separate women's and men's lists, results entered for the next draw now appear even when the other field uses electronic timing.

## [0.8.0] - 2026-12-29

This version uses live protocol 2.

This version changes the `.ost` series format to version 6. A file opened in it is upgraded once, after a backup copy is saved next to it, and can no longer be opened in 0.7.2 or earlier.

### Added

- **Print forerunner times** in Timing opens a PDF with the saved times from every run of the selected race. Timing continues while you print. ([#283](https://github.com/tnakeli/OpenSkiTime/issues/283))
- **Compare consecutive starters.** From Run 2 onward, turn on **Details** in Timing to see the gap to the preceding starter in **At start**. The gap uses the combined times of all previous runs. ([#284](https://github.com/tnakeli/OpenSkiTime/issues/284))
- Timy USB running-time displays go to a rotating local log available in debug bundles. Series files keep the evidence needed for replay and reclaim significant unused space on close when timing is idle. ([#276](https://github.com/tnakeli/OpenSkiTime/issues/276))
- Unexpected interface errors show a notice and keep timing running. On restart after an interruption, check clock memory and create a local debug bundle from the notice. Review failure reports before sharing. ([#288](https://github.com/tnakeli/OpenSkiTime/issues/288))
- **Use an AI assistant with the open race.** The [OpenSkiTime AI setup guide](https://github.com/tnakeli/openskitime-ai) covers Codex, Claude Code and the Claude Desktop extension. Start with read access and a practice event. Race operation still works offline without an AI service. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Follow and correct timing through the CLI or MCP.** Check the start order, competitors on course, unassigned impulses and provisional rankings. Corrections keep the raw input and record the reason. While a competitor is on course, only the operator in OpenSkiTime can leave Timing, stop capture or change runs. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Use pseudonyms for competitors and clubs.** Select this option in Settings → AI control. Both the CLI and MCP can use a current start list and bib or a saved competitor's alias. Real names stay visible on the desktop and in local documents. Bibs and results can still identify people. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Choose a window before reading a race.** When several windows are open, MCP asks for the intended instance ID. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Check a local connection with `openskitime doctor`.** Verify the desktop version and access level without printing race data or opening an event. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **See which AI permissions are on.** In Settings → AI control, checkboxes show access, pseudonyms and optional approvals. Codex and Claude Code use the CLI by default. You can opt into MCP. Claude Desktop uses the MCP extension. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Update points without an extra confirmation.** CLI and MCP imports skip the approval card when only points change and every competitor matches without a warning, a clear or an entry or bib assignment. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Manage Live from local tools.** Local starts without an approval prompt when race radio is off. Local with radio, Cloud and FIS still ask by default. Review the destination, FIS codex and radio budget in OpenSkiTime. Start or stop channels, manage pre-draw entry names and announcements, and withdraw public sessions. Server addresses and credentials remain under operator control. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Use PDF Factory from local tools.** Preview and save print settings, create race reports, print forerunner and EET sheets, and manage custom documents. By default, replacing an existing PDF or selecting a document for Live requires approval in OpenSkiTime. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Read race data from local tools.** Turn on read access in Settings → AI control to let a command line or an MCP client ask the running application about start lists, times, results and the audit trail. Access starts off. Results during a run are provisional. A client can send personal race data to its provider, so check its privacy settings before connecting. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Control changes separately from reads.** In Settings → AI control, choose whether local tools can edit saved data. Review irreversible actions in the application. An approval expires after ten minutes and applies only to the change shown. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Prepare a race through the CLI or MCP.** Create an event, enter competitors, preview imports, check FIS and fissi.fi data, and prepare start lists. Review redraws and dropped manual moves in OpenSkiTime. OpenSkiTime chooses the draw seed. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Prepare and send FIS results from local tools.** Create or export a saved results file, run a test upload, send official results and follow processing. OpenSkiTime asks before an official upload or file replacement by default. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Review timing reports prepared by local tools.** Read receipts or a backup clock, check the source of each time and review the complete report in OpenSkiTime. Creating, sending, testing or exporting a timing report always needs your approval, even when other approvals are turned off. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **The event file tells who made every change.** Each change of the race is saved together with its origin, the operator name, the time, and the old and new values, also for registrations, competitions, categories and settings, which had no history before. In the advanced mode, Audit trail shows it as **ChangeLog**, with a **Changed by** column and filter. The history begins when the file is created or upgraded. The old values of a removed competitor stay in it, so remember that when you share a file. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))

### Changed

- **Competitions** is now **Races** so it is easier to distinguish from **Competitors**.
- **Organization** has moved from Competitors to Races. Select a race to edit its jury, course setters and forerunners. ([#277](https://github.com/tnakeli/OpenSkiTime/issues/277))
- Scroll bars are wider, darker and always visible. They have their own space beside the grid. ([#278](https://github.com/tnakeli/OpenSkiTime/issues/278))
- The Run 1 start list PDF shows start positions in grey. The order and the on-screen list stay the same. ([#280](https://github.com/tnakeli/OpenSkiTime/issues/280))
- **Interrupted FIS uploads stay blocked.** Results and Timing report remember an unanswered upload across restarts. After checking with FIS, record the verified outcome in OpenSkiTime before sending the same file again. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **OpenSkiTime asks before it upgrades an older event file.** The question names the file and its backup copy. Close the file in other OpenSkiTime windows first: an upgrade stops without changing anything while another window receives times for the file. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Timys are chosen by serial number.** Settings → Timing lists each Timy by model and serial number (for example *Timy3 - 567890*) instead of its USB port. The number is the one printed under the device: a Timy3 reports it itself. An older Timy does not; it is listed by its internal number (*HW_SN*) until you enter the printed one once in **Serial no.** The chosen Timy is found in any USB port, so moving a cable or a loose one no longer loses the choice. Timys chosen by USB port in an earlier version change to their serial number when Settings → Timing is opened with them connected. A Timy that does not report a number is still listed by its USB port.
- **The Timy firmware version is read from the device** and filled in Settings → Timing devices.
- **The timing report takes the Timy serial numbers from Settings.** The serial number of the Timy chosen for primary timing and for the B Clock is filled in the report equipment (*Timer A*, *Timer B*, and the start timers when the start has a Timy of its own). Check the model and homologation there.
- **Timing devices in Settings has more room.** Settings are wider, device names are shown whole, the signals fit on one line, and the firmware and baud rate fields have labels. The channel is chosen from a list (C0–C8).
- **Hand Start and Hand Finish may use the same Timy or MT1** on different channels, for example when testing with the devices at hand. Only a COM port still serves one of them. Hand clocks stay separate from primary timing and the B Clock.
- **One operator name for everything that is saved.** The operator name in Settings → Timing devices is now saved also with draws, changes to a start list and approved results. Earlier a draw was saved with the name of the Windows user. If the field is empty, the Windows user name is used. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))

### Fixed

- PDF Factory shows the **Open** button as soon as the first PDF is ready. ([#279](https://github.com/tnakeli/OpenSkiTime/issues/279))
- PDF Factory marks a report as **Outdated** only when its printed content changes. Reports generated in an earlier version may need to be generated again once. ([#281](https://github.com/tnakeli/OpenSkiTime/issues/281))
- **Generate All** skips the referee report for each unfinished run. You can still print that report separately to fill in by hand. ([#282](https://github.com/tnakeli/OpenSkiTime/issues/282))
- An unsaved timing report row in a hidden tab no longer blocks Timy setup through CLI or MCP. The edited row stays intact and OpenSkiTime identifies any serial number to check. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- The window stays responsive while creating an event series or saving a race. The status bar shows progress while the application saves the file and loads the cached FIS points list in the background. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- Choosing a Timy through the CLI or MCP now updates its serial number, firmware and timing report equipment without opening Settings. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- In **Competitors**, the yellow **POINTS** highlight now clears when an approved import saves the points. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- After midnight, the backup monitor, hand comparison and timing report match clocks that assigned the same impulse to neighbouring days. Ambiguous readings still need review. ([#258](https://github.com/tnakeli/OpenSkiTime/issues/258))
- Choosing another FIS season, timing device or report model keeps the clicked value even when an old choice is no longer available. ([#288](https://github.com/tnakeli/OpenSkiTime/issues/288))
- Online backups now wait for a brief database recovery lock before copying the series during capture. ([#139](https://github.com/tnakeli/OpenSkiTime/issues/139))
- **A new event series is saved whole or not at all.** Its default categories were saved after the file had been created, so an interruption between them left a file without categories. ([#292](https://github.com/tnakeli/OpenSkiTime/issues/292))
- **Printing the memory of a Timy during timing no longer adds old times to the race.** The Timy sends every stored record to the computer while it prints, and they were taken for new impulses and assigned to the next competitors. OpenSkiTime now recognizes the printout and leaves the old records out, also for the B Clock and hand clocks. An impulse given while the device prints is still timed. An impulse that the device recorded during the run but the computer never received, for example because of a loose cable, is offered in Timestamps as *Unassigned impulse · from device memory* and is never assigned automatically. ([#289](https://github.com/tnakeli/OpenSkiTime/issues/289))
- **Same as Start includes the MT1.** With ALGE Results, Finish and intermediates take the MT1 chosen for Start until another one is chosen for them. Earlier the device stayed empty and nothing was received.
- **Settings shows in each row why its device is not received.** The reason was only at the top of the page while the row said *No signals yet*, and a wrong setting of one hand clock kept the other one from being shown.
- **Choosing another MT1 no longer closes the program.** It happened in Settings → Timing devices when the saved ALGE Results device was not in the account's device list and another one was chosen in its place. ([#288](https://github.com/tnakeli/OpenSkiTime/issues/288))

## [0.7.2] - 2026-12-15

This version uses live protocol 2 and keeps the `.ost` series format of 0.7.0.

### Added

- **Race setup view.** Race setup in one view, an organization tab for Competitors, and copying settings and competitors from another race. A copy source from an older version is read without upgrading it.
- **Intermediates from timing roles.** Intermediate times come from the configured timing roles.
- **Registrations from regs-youth.fissi.fi** for non-FIS competitions, with an API key of their own in Settings. The club is read from the fissi.fi services.
- **B Clock in Timing:** a B times toggle, an Ignore B warning, and a warning about B impulses without an A time.
- **Timing ranking:** run rank in the run columns, and with **Details** the gap to the fastest in the run columns and TOTAL.
- **Nation column** in the On course list.
- **Clear button** for the equipment rows of the timing report.
- **Details in Timing.** A **Details** toggle in the Timing header, left of the live timing channels, shows nation, club and the gaps to the fastest. It is off by default to keep the race panes readable, and remembered for this user.
- **Youth races found by their date.** A competition that is not a FIS race and has no registration codex is looked for in regs-youth.fissi.fi by the codexes of its date (`YYYYMMDDXX`, for example `2026121101`). The race is used only when its discipline, gender and place agree with the competition and no other competition of the day could be the same race.

### Changed

- **Live timing keeps running** when the race changes and when the panel window is closed. Local and Cloud follow the new race; FIS Live Timing stops and asks you to press Start on the FIS card for the new race.
- **Forerunners leave the live page** when the first racer starts.
- **Start order:** Up/Down redraw the grid, and Draw #n can be redrawn.
- **Live difference** is shown without minutes under one minute, and the run start time accepts a one-digit hour.
- **PDF Factory:** event series entries are grouped by gender. Competitor codes appear only in FIS reports unless the profile asks for them.
- **Timing report:** the FIS timing level follows the race category, with a narrow selector and short level names. Unassigned impulses are shown as information only and never block the report. Synchronization check times are recorded as entered and are not validated, because they are often read by a person.
- **Timing:** a DNS, DNF or DSQ that was just set is shown with the latest finishers.

### Removed

- **Start order:** Merge/Split and the TSV/print view.

### Fixed

- **Penalty calculation:** missing FIS points are counted only within the five selected finishers.
- **Gender of youth racers.** Athletes from a mixed regs-youth.fissi.fi race get the gender the service gives for each of them, not the race's.
- **Ranking columns in Timing** are wide enough for their intermediate times, ranks and gaps.

## [0.7.1] - 2026-12-15

Not published. Its changes are in 0.7.2.

## [0.7.0] - 2026-12-13

This version uses live protocol 2 and changes the `.ost` series format to version 4. Series files from earlier versions are upgraded when opened; a backup copy is kept next to the file. Files saved by this version cannot be opened by 0.6.5 or earlier.

### Added

- **Hand clocks.** **Settings → Timing devices** has an optional **Hand clocks** card for a hand clock at the start, at the finish or both, each on a device of its own. Hand clocks are recorded while Timing is open, like the B Clock, and never change race times. **Hand times** in Timing shows each hand time beside its A time with the difference, and the timing report fills the hand start and hand finish times of its samples from them.

### Changed

- **Timys and COM ports are chosen from lists.** Settings → Timing and the timing report device read list the Timys connected to this computer, named by their USB port, and the COM ports with the name of the device behind them. A Timy is recognized by its USB port: keep each Timy in the same port. A chosen device that is not connected stays selected and is marked. A Timy saved by an earlier version (a connection number) is chosen again from the list; Settings and Timing say so.

### Fixed

- **B and hand times from another run.** ALGE Results reads its history again on its regular checks, on reconnects and when Timing is opened again, so a B or hand clock could receive another run's triggers. A trigger taken while another run was being timed (and this one was not) is kept as raw input but is no longer counted as a time of this run, in Timing, in the timing report, in EET or at report approval. This also applies to files from earlier versions.
- **Timing report after setting training times aside.** B and hand times filled from a training run's recordings are no longer restored into the report of the real run; the cells are filled again from the real run's own recordings. The earlier saved report revision keeps them.
- **Two Timys over USB at the same time.** Primary timing and the B Clock (or a device read) can each receive from their own Timy. Before, only the first connection received anything, because ALGE's library opens every connected Timy.
- **The COM port list in Settings → Timing** is filled when Settings opens, not only after Timing has been opened.

## [0.6.5] - 2026-12-10

This version uses live protocol 2 and keeps the `.ost` series format of 0.6.0.

### Added

- **Test codex for FIS live timing.** The FIS Live Timing card of the live timing control panel shows the codex taken from the competition, and another codex can be typed to publish to a FIS test event. The typed codex is not saved and ends when the panel switches to another competition.
- **PDF Factory groups.** The reports are grouped into **Event series** and **Competition**, each of which can be folded. Folded groups are remembered for this user, also after a restart.

### Changed

- **About is the last Settings tab**, after Backups, in the view and in the Settings menu.
- **FIS TCP host defaults to `livedata.fis-ski.com`** in the live timing control panel.

### Fixed

- **Clearing the last announcement clears it on FIS live timing.** FIS has no command that withdraws a message, so OpenSkiTime now sends an empty message in its place; before, the cleared text stayed on the FIS page. A FIS channel that starts without active announcements also empties a message left by an earlier session. ([#148](https://github.com/tnakeli/OpenSkiTime/issues/148))

## [0.6.4] - 2026-12-06

This version uses live protocol 2 and keeps the `.ost` series format of 0.6.0.

### Changed

- **Receipt photographs are read with a new recognition engine.** A text recognition model (PaddleOCR) now reads ALGE receipts locally in place of Tesseract, guided by the receipt's layout: the evenly spaced printed rows are found anywhere in the photograph, curled or slanted rows are straightened, and only digits are read where the receipt prints them. Running row numbers and increasing times tie the rows together. On real receipts almost every row is now proposed, including small receipts in large or messaging-app photographs that previously gave no proposals. Rows read unclearly, rows out of printed order, rows whose time had to be chosen from the neighbouring rows and rows at the edge of the photograph are marked for review instead of being proposed. Photographs of screens are no longer recognized.

## [0.6.3] - 2026-12-06

This version uses live protocol 2 and keeps the `.ost` series format of 0.6.0. It is published to verify updating an installed 0.6.2 with **Download update** and **Restart to update** in **Settings → About**.

### Changed

- **ALGE driver is installed in Settings → Timing.** When a timing role uses Timy USB and the ALGE driver is missing, Settings → Timing shows **Install ALGE driver**, where the devices are configured and tested. Timing no longer asks to install the driver; it only shows a status message that points to Settings → Timing.

## [0.6.2] - 2026-12-06

This version uses live protocol 2 and keeps the `.ost` series format of 0.6.0. Install it once from the download page: 0.6.0 and 0.6.1 cannot update themselves to it.

### Fixed

- **Download update accepts the published installer.** The update check no longer rejects a signed OpenSkiTime installer with "The installer product version did not match the update offer." Updating from 0.6.0 or 0.6.1 still needs this version installed once from the download page. ([#154](https://github.com/tnakeli/OpenSkiTime/issues/154))

## [0.6.1] - 2026-12-06

This version uses live protocol 2 and keeps the `.ost` series format of 0.6.0. It has no application changes and is published to verify updating an installed 0.6.0 with **Download update** and **Restart to update** in **Settings → About**.

## [0.6.0] - 2026-12-05

This version uses live protocol 2. Series files from earlier versions are upgraded when opened; a backup copy is kept next to the file. Files saved by 0.6.0 cannot be opened by earlier versions. Runs timed by earlier versions keep their results.

### Added

- **Check for updates.** OpenSkiTime checks for a newer release shortly after startup and when you open **Settings → About**. Select **Check now** to check again. The title bar shows **Update available** when a newer version is available. ([#125](https://github.com/tnakeli/OpenSkiTime/issues/125), [#152](https://github.com/tnakeli/OpenSkiTime/issues/152), [#153](https://github.com/tnakeli/OpenSkiTime/issues/153))
- **Confirm a redraw.** Before **Draw again** replaces a saved Run 1 list or **Draw block again** replaces a Club block, OpenSkiTime warns that you will lose recorded moves and bib changes. Cancel to keep the current list. ([#160](https://github.com/tnakeli/OpenSkiTime/issues/160))
- **Sort timestamps in Timing.** Click **START** or **FINISH** to sort by time of day. Click again to reverse the order. Rows without a time in that column stay at the bottom. ([#172](https://github.com/tnakeli/OpenSkiTime/issues/172))
- **Racers on course: confirm before leaving Timing.** Leaving Timing for another view, opening or closing an event series, or closing OpenSkiTime while competitors are on course asks first; **Stay in Timing** keeps capture running.
- The Club later-run options **Reverse start order**, **Reverse results** and **Same order** are now documented: the first and last use the saved previous-run start list and can be prepared once the previous run has started, while **Reverse results** in any block requires previous-run results. ([#230](https://github.com/tnakeli/OpenSkiTime/issues/230))
- **Restart to update** in **Settings → About** installs a verified newer version on installed Windows copies when you choose to restart. OpenSkiTime reopens the previous event series after a successful update and points you to the installer log if the running version does not match the update. ([#155](https://github.com/tnakeli/OpenSkiTime/issues/155), [#223](https://github.com/tnakeli/OpenSkiTime/issues/223))
- **Announcements…** is available during FIS-only live timing after the draw. FIS receives the newest active notice, shortened to 200 characters when needed, and falls back to the next active notice when the newest is cleared. ([#148](https://github.com/tnakeli/OpenSkiTime/issues/148))
- **Jury reference for start-order moves.** Moving a starter in Start lists (Run 1 or Run 2) now requires the Jury reference, operator and reason, and records them with the time in the start-list history. Timing shows the Jury reference of a moved starter in At start, and the audit trail lists it with the revision. Earlier series files open unchanged. ([#214](https://github.com/tnakeli/OpenSkiTime/issues/214))
- **Custom PDFs** in PDF Factory add your own documents, such as event rules or a course map, with a title and a scope of the whole series or one competition. Rename, replace, open and remove them in the view; the PDF and its original file name are saved in the series file and travel with **Backup / transfer**. Tick **Live** to share one on the Local and Cloud live pages; nothing is shared until you do, and FIS live timing never receives PDFs. ([#151](https://github.com/tnakeli/OpenSkiTime/issues/151))
- **Download update** in **Settings → About** lets operators of installed Windows copies download and cancel an offered installer. About shows progress and saves the installer only after verification. If the download fails, About offers the download page. ([#154](https://github.com/tnakeli/OpenSkiTime/issues/154))
- Start Local or Cloud live timing from Competitions before drawing Run 1 for Club and FIS competitions. Manage announcements for the selected race and refresh the public race header after saving changes. The public page can show entry names when enabled. Opening Timing after saving the start list publishes results on the same URL. ([#147](https://github.com/tnakeli/OpenSkiTime/issues/147))
- **Automatic series backups** make verified copies of changed series every five minutes and at race boundaries. Choose the destination in **Settings → Backups** and see the last successful backup or any warning in the status bar, including an overdue warning if the backup requested when you re-enable automatic backups has yet to succeed after ten minutes. ([#133](https://github.com/tnakeli/OpenSkiTime/issues/133), [#139](https://github.com/tnakeli/OpenSkiTime/issues/139), [#140](https://github.com/tnakeli/OpenSkiTime/issues/140))
- **Live** in PDF Factory shares selected, verified reports with Local and Cloud live race pages. The selection travels with the series, and a replacement goes live after it uploads successfully. ([#150](https://github.com/tnakeli/OpenSkiTime/issues/150))
- **Return to start** in Timing's on-course, ranking and latest-finisher menus returns one racer to the start queue. You can also drop the racer anywhere in **At start**. Resetting recorded finish or result times requires confirmation and retains the original impulses and audit history. ([#175](https://github.com/tnakeli/OpenSkiTime/issues/175))
- **Enter time…** in the Timing TIMESTAMPS header and **Enter Start/Interm/Finish time…** in the TIMESTAMPS right-click menu open the manual timestamp editor for a missing impulse, in addition to double-click and F2. Validation and correction history are unchanged. ([#196](https://github.com/tnakeli/OpenSkiTime/issues/196))
- **Announcements…** in Timing posts and clears race notices while Local or Cloud live timing is running. Posts and clears stay in the series file with the operator and time, and the upgrade saves a backup of older series files. ([#127](https://github.com/tnakeli/OpenSkiTime/issues/127), [#145](https://github.com/tnakeli/OpenSkiTime/issues/145))
- **Ignore selected timestamps…** in Timing marks one or more unassigned start, finish or intermediate timestamps as ignored after confirmation. The operator and reason are recorded for each timestamp, and the whole selection can be restored in one undo. ([#129](https://github.com/tnakeli/OpenSkiTime/issues/129), [#142](https://github.com/tnakeli/OpenSkiTime/issues/142))
- **Add competitor…** adds late or omitted entrants to a saved Club or FIS Run 1 list from Timing or Start lists. In Timing, it works before, during and after capture. The dialog supports saved competitors, offline FIS lookup and manual entry, and records the operator's reason and any required Jury decision. Recreate affected later start lists before timing those runs. ([#124](https://github.com/tnakeli/OpenSkiTime/issues/124), [#158](https://github.com/tnakeli/OpenSkiTime/issues/158))
- **Competition Entries by Points (PDF Factory).** A seeding list of one competition, ordered by the saved FIS points of its discipline (lowest first, equal points share a rank). Athletes without points follow in a separate section, and FIS competitions are split by gender. ([#130](https://github.com/tnakeli/OpenSkiTime/issues/130))
- **Timing report: confirm extra impulses.** When the only thing blocking **Save to XML** or **Send to FIS** is extra unassigned timing impulses, the report lists each one (run, channel, time of day) and asks for the operator and a reason. After confirmation, the impulses are ignored and the report is approved in one step, with the operator and reason recorded for each impulse. Cancelling, or any error, changes nothing. Impulses that may belong to a competitor, review items and unfinished starters stay blocked. ([#144](https://github.com/tnakeli/OpenSkiTime/issues/144))

### Changed

- **PDF Factory tables sort, filter and resize per column**, with the same header buttons as Competitors.
- **Add competitor…** no longer has an **Enter manually** button: search the FIS list, or simply type the competitor's details. Editing a chosen FIS match turns it back into a typed entry. ([#124](https://github.com/tnakeli/OpenSkiTime/issues/124))
- **ALGE Timy USB files are included.** The Windows installer and portable package include ALGE-TIMING's Timy USB driver setup and USB library, with ALGE-TIMING's permission. When Timing uses a Timy over USB and the driver is missing, OpenSkiTime offers to start the driver setup. A library copied to `%LOCALAPPDATA%\OpenSkiTime	imy-usb` is still used first.
- **Timing report: actionable approval errors.** When **Save to XML** or **Send to FIS** is stopped because the timing is not ready, the report lists each blocking run with its unfinished bibs and every unresolved observation with its channel, time of day and reason, instead of one general message. Missing fields are listed with them, and a run without started or finished capture is named too. The list shows every blocker, scrolls inside its panel and shows no competitor names or raw device data. ([#143](https://github.com/tnakeli/OpenSkiTime/issues/143))
- **Competitors can be saved unfinished.** A name in capitals that cannot be split into surname and first name (from regs.fissi.fi or a paste) is now a note on the row and no longer blocks **Save**. A Code change on a name match still needs **Match checked**.
- **Update from FIS list** also updates unsaved rows, so competitors just read from regs.fissi.fi get their names, clubs and points from the FIS list before the first **Save**.
- **Competitors fill the window.** The grid takes the free height, so its header and horizontal scroll bar stay in view and the mouse wheel no longer scrolls the page under it. Scroll bars are always visible and Shift with the mouse wheel scrolls sideways. The update and category tools below the grid open one at a time, warnings fold into one line, and a row to check shows ⚠. Points columns of disciplines without a competition in the series are hidden.
- **A Save stopped by an unconfirmed match** selects the row and shows it, also when a column filter hid it, and the message names the competitor, the reason and where **Match checked** is. The note below the grid wraps, so **Match checked** never ends up out of view.

### Fixed

- **Timing: a racer on course keeps running after returning to Timing.** A Timy over USB delivers the time of day it held from the previous visit first, and that late reading was taken for a changed device clock: the running time stopped and the finish gave *No time*. A late reading now waits for the next one, so the start and finish stay on one clock. Timing recorded by earlier versions keeps its results; correct such a result with **Edit result**.
- **PDF Factory opens in the report order** on every visit; a column sort lasts for the visit.
- **PDF Factory: Start lists no longer turn Outdated after timing.** Start lists and entry reports now change their status only when their own content changes (competitors, saved start lists, event information or layout), not on every timing capture.
- **PDFs selected for Live are shared before the draw too.** When live timing was started from Competitions before the draw, no PDF reached the Local or Cloud page; series PDFs and the competition's PDFs are now listed under **Documents** from the start. ([#147](https://github.com/tnakeli/OpenSkiTime/issues/147), [#150](https://github.com/tnakeli/OpenSkiTime/issues/150))
- **Timing buttons share one compact size.** **Add competitor…**, **Edit result…**, **Live timing…**, the training buttons and the other header and status bar actions in Timing are as low as **Forerunners** and **Enter time…**, so the queues keep more rows, and the labels of **Add competitor…** and **Forerunners** line up. **Announcements…** sits beside **Live timing…** while the control panel is open and is also in the control panel itself; in Competitions it is shown with **Live timing…** for the selected competition.
- **Removing a competition with announcements** now says that its announcement history keeps it, like start-list history and race information, instead of reporting a general data rule error. Announcements can be posted before the draw, so this also applies to a competition without a start list. ([#145](https://github.com/tnakeli/OpenSkiTime/issues/145))
- **A malformed timing packet no longer locks a later start list.** A packet kept as raw input without a timing impulse (for example from the simulator or a replay file) no longer stops redrawing the start list or adding a late entry, the same rule that already applied to starting capture. The packet stays unchanged with the start-list revision that received it.
- **Timing status bar** keeps a long message, such as an ignored finish impulse or a HOLD notice, apart from SELECTED and the race counters at 980 px width. The message wraps in the space left of them, and the capture label moves to the line below. ([#234](https://github.com/tnakeli/OpenSkiTime/issues/234))
- **At start header** in Timing keeps its title, starter count, **Add competitor…** and **Forerunners** fully visible in narrow windows; the actions move to a second row when they do not fit. ([#233](https://github.com/tnakeli/OpenSkiTime/issues/233))
- **Publish entry names** applies rapid changes in order and restores the checkbox if a withdrawal fails to prepare. An unsuccessful attempt to open another competition before the draw keeps the active race publishing. ([#147](https://github.com/tnakeli/OpenSkiTime/issues/147))
- **Run 2 is no longer blocked by every Run 1 audit change.** A later start list stays valid while the start order recalculated from the current Run 1 results is unchanged: an ignored impulse, a status set and cleared, or a time correction that keeps the order no longer stops saving, exporting, marking started or capture. A correction that changes the order, or an incomplete Run 1, still blocks them, now also after a start-queue move or an empty capture session, and the message names the changed bibs with their previous and current result and the run number. Recreating a later list keeps the manual moves that still apply and lists any that do not by bib before they are dropped. ([#131](https://github.com/tnakeli/OpenSkiTime/issues/131))
- **Timy USB: a blocked ALGE library is named.** When Windows has marked `AlgeTimyUsb.dll` as downloaded from the internet (it does so for files extracted from a downloaded ZIP), Settings and Timing now say so and tell how to unblock it, instead of reporting `FileLoadException`. The installation guide includes the Unblock step.

## [0.5.2] - 2026-11-26

Version 0.5.1 was not published. This version uses live protocol 2 and keeps the `.ost` series format of 0.5.0. Results of a run timed across several visits to the Timing view can show Review in 0.5.0, which does not verify the device clock between them.

### Changed

- **No more Connect.** Timing is received while the Timing view is open and stops when the view is left; a message warns when competitors are on course. Device settings can always be edited, are saved as you type and take effect at once. **Settings → Timing devices** shows device signals while it is open, also without a run; they are not recorded. The **Connect**, **Disconnect** and **Save timing settings** buttons are gone.
- **Timy USB library:** OpenSkiTime no longer downloads anything from ALGE, and **Set up USB library** is gone (ALGE had removed the file, so the button failed with 404). Install ALGE's driver and copy ALGE's library to the folder given in the guide, once per race computer. ALGE's current library `AlgeTimyUsb.dll` (2026.10.1) is supported; a library installed earlier keeps working.
- **Training and real times:** a run with training times offers **Set training times aside** when a real device is used. The training stays in the file unchanged with the earlier start list revision.

### Fixed

- Opening Timing with the wrong device no longer locks the run. Only received impulses and saved timing decisions decide whether a run is real or training and whether its start list can be redrawn.
- A competitor who starts before and finishes after a visit to another view is timed normally when a single timing device is used and its clock ran on unchanged. With several devices such a result needs review.
- An impulse on a channel without a timing role is listed in **Timestamps** with its channel.
- A Timy USB connection that cannot be opened is retried until it works.

## [0.5.0] - 2026-11-25

This version uses live protocol 2 and keeps the `.ost` series format of 0.4.0: series files from 0.3.0 and 0.4.0 open unchanged.

### Added

- **Update from regs.fissi.fi** in Competitors reads the registered athletes of every competition in the series from the public API of the Finnish registration site by codex. The API key is saved in **Settings → API keys** (formerly **FIS**). New competitors, changed details, entries and removed entries are highlighted for review and kept with **Save**. Competitions with a saved start list are left as they are.
- **Audit trail** (Settings → About → Advanced, advanced mode only): browse and filter saved timing decisions and corrections, start list revisions, raw timing input, diagnostics and the current series state. Viewing changes nothing in the series. **Create debug bundle…** saves a ZIP for support after you review its contents; the complete series, with personal race data, is included only if you choose it. Nothing is sent.

### Changed

- **Entry lists and start lists (PDF):** column widths follow the content, so codes, years, nations and points are no longer broken onto several lines when a series has many competitions. Event Series Entries print the competition headings upwards, and lists by nation or category print the column headings once per page. PDFs generated earlier show as Outdated.
- Later versions will upgrade series files when they are opened, after saving a backup copy next to the file (`<name>.v1-backup-<time>.ost`). If an upgrade cannot be completed, the file is left unchanged. A file saved in a newer format is refused with a request to update OpenSkiTime. 0.5.0 itself needs no upgrade.

### Security

- Opening an event series file checks that its database structure is exactly the one this version creates. A file whose history protection was removed, or that carries its own triggers, is refused with an error and left unchanged. Files created by OpenSkiTime open as before.
- A series file with unreadable saved data shows an error instead of closing the application.

## [0.4.0] - 2026-11-08

This version uses live protocol 2 and keeps the `.ost` series format of 0.3.0: series files from 0.3.0 open unchanged. Do not open a series that contains EET or device-record times with 0.3.0, which shows them as plain manual times.

### Added

- **Edit result** (Timing → Ranking heading, formerly *Edit classification*) has three tabs, Alt+1/2/3: **Status** for DNS/DNF/DSQ/NPS as before, **Time of day** and **EET**.
- **Time of day:** enter a missing or wrong start or finish for one competitor. *A device tape / memory* is the System A time printed or stored by the timing device when the impulse never reached the computer (for example a loose USB cable); it needs milliseconds and counts as System A. *Hand / B (not EET)* is a backup reading, marked **m**. The net time is previewed while typing; the replaced impulse stays in Timestamps; an entry that would put the result in review is refused and nothing is saved.
- **EET (Equivalent Electronic Time)** for a missing System A start or finish, by the FIS Timing Booklet (Alpine 2.67, section 14), from System B, photo finish or hand time. The table lists the run in the order the competitors started; the ten nearest started before are used, completed with those after when needed. Captured B or hand-timing readings fill in automatically when they belong to one competitor beyond doubt; any value can be typed. A reference can be left out with a reason. The sum, the rounded correction, the EET and the net time are shown as they change. The saved EET is marked **e**, keeps its complete calculation in the history and is listed in the timing report as a replacement with the reason chosen. A saved EET goes back to review when its reference times or the start order change later.
- **Save PDF** on the EET tab prints the calculation in the layout of the booklet examples, with signature lines for the chief of timing and the technical delegate. Before saving it prints a draft.

### Changed

- The Timestamps grid marks an entered time **m** (hand or B), **e** (EET) or **r** (System A time from the device record).

## [0.3.0] - 2026-11-08

This version uses live protocol 2. It changes the `.ost` series format (start lists of all genders, up to 99 runs). Series files from earlier versions cannot be opened; create a new series file.

### Added

- **Club races with classes:** a Club (non-FIS) competition can hold several classes, men and women together in one start list, and any number of runs (1–99, for example a training race of 20 runs). Classes are the category rules of the series.
- **Flexible start order:** in Start lists every class is a start block. Blocks can be reordered, merged into one drawn group and split again. For the first run choose *Draw all* or *By points* (best group drawn, the rest in points order, lower or higher points better, 0 as no points). For each later run choose *Reverse start order* (no results needed), *Reverse results* (the best N or all; DNF/DSQ start last or not at all) or *Same order*. *Draw block again* draws one class again without changing the others. Every list is saved with its settings and seeds and can be verified like a FIS draw.
- **Bibs per block:** first bibs are calculated from the order, the number of starters, the first bib and the skipped bibs; type a first bib for a block to leave a gap, and the blocks after it follow.
- **Default classes for every season:** a new event series starts with the age classes of its season (girls N and boys M 10, 12, 14, 16, 18, 21 and general), with birth years that move on every season. *Default classes (replace)* in the category rules loads them again.
- **Points for all disciplines:** a **POINTS** column in Competitors (typed, pasted from Excel or imported) is used by the draw instead of the discipline's FIS points.
- **Results PDF for Club races:** one file with the jury and the courses, every class ranked by total time, and those who did not start, did not finish or were disqualified, by run. It says PRELIMINARY until every run is finished.
- **Timing report for Club races:** the timing report can be prepared for every competition; a Club race gets it as a PDF from PDF Factory, without XML or FIS submission.
- **Send to FIS:** results and timing reports are sent to FIS from the application, with a test mode that uses FIS's reserved test codices, a clear verdict of FIS's answer and the raw response on request. The results XML follows the FIS Alpine Result XML specification 2.13. The FIS Member Section token has its own place in Settings.
- **Typed B and hand times checked against System A** as they are entered in the timing report: a small difference is a warning, a large one an error that blocks the XML.
- **Chief of timing** in the race information.
- **Race radio (optional):** short Finnish AI commentary for Local and Cloud live timing viewers. Enable it per competition in the live timing control panel's *Race radio* card, choose the language model and speech provider, set a spending limit (a hard stop) and add event background and pronunciations if needed. Provider keys are saved in Settings → Live timing → *Race radio provider keys* (Windows Credential Manager). Results are called unofficial, and timing capture and live publishing are never affected. *Simulation* providers rehearse it offline without cost. Optional background music from a folder of MP3 files can be turned off by viewers.
- **Replay file follows the file during capture:** a replay file connected as timing keeps being read, so impulses appended while connected (for example by the real-time rehearsal script `scripts/race-replay.py`) are captured as they arrive. Replay lines may name the bib explicitly.
- **Live timing server load:** the Local and Cloud cards of the live timing control panel show the server's viewers, response times, CPU, memory and queued work. Needs live timing server 0.5.0 or later.

### Changed

- **Timing ranking and live page:** in a race with classes the class of the latest finisher (or of the racer on course) is listed first, and ranks are within the class. A FIS race is ranked race-wide.
- **Start lists:** the list keeps its place when it is drawn again; start list PDFs, TSV and the print view show the class of every starter, and a Run 2 start list shows the gap to the Run 1 leader instead of points.
- **New look:** every view uses the same cards, 12-column layout and colours; person names follow one rule everywhere (surname in bold capitals, then the first name), and nations show their flag in desktop views and PDF reports.
- **PDF Factory** keeps each competition's files in a subfolder named after its short name. Official Results can be generated as a draft before approval. Penalty rule tables of 2025/26 are accepted.
- **Updated components:** the application and the live timing control panel use Avalonia 12; Entity Framework Core, SQLite and the other .NET libraries are on their latest servicing releases.

### Removed

- The report history expander of the timing report; report revisions stay in the event file.

### Fixed

- **FIS calendar loads despite incomplete races:** one race without a codex (or another unusable row) no longer rejects the whole FIS calendar. Races without a codex are imported and the codex can be entered in Competitions later.

### Security

- **FIS live timing logs without racer data:** the local live timing diagnostic log no longer stores racer names, nations, clubs or FIS codes from FIS messages. Full protocol tracing is opt-in with the `OST_FIS_WIRE_TRACE=1` environment variable.

## [0.2.0-preview.2] - 2026-10-14

This version uses live protocol 1 and keeps the `.ost` series format of 0.2.0-preview.1; its series files open unchanged.

### Security

- **Signed releases:** the installer, its uninstaller and the OpenSkiTime programs are digitally signed and timestamped with the project's Certum code signing certificate issued to Teemu Niemi. Check the installer's *Digital Signatures* tab before running it. Windows SmartScreen may still warn about a new download until it has built a reputation.

## [0.2.0-preview.1] - 2026-10-14

This version uses live protocol 1 and changes the `.ost` series format (saved FIS points). Series files from earlier versions cannot be opened; create a new series.

### Added

- A competitor cannot be entered in a competition of the other gender. Ticking or pasting such an entry is refused with the reason, and saving checks it on every path. Existing wrong entries in older files do not block other changes and can always be removed.
- **Forerunners in Timing:** the **Forerunners** button in At start enters, edits or copies from Run 1 the run's forerunners during the race. They are the same forerunners as in Results, start before the competitors, are timed and audited like competitors but marked in their own colour. Timing shows their times (below the competitors in Ranking, without a rank) to check the timing; they are never ranked, never in the results and never published with a time in live timing.
- **Start lists:** before the first draw, every entered competitor is shown with the discipline points the draw will use, sorted by points; points that differ from the loaded FIS list are highlighted as errors. Bibs can start from any number and skip listed numbers (for example `13, 27, 40-42`), and can be reassigned as often as needed. A competitor can be moved to another start position with a reason, keeping the assigned bib. Every change is saved and audited as a new start-list revision.

### Changed

- **Browse FIS homologations** lists every homologated course in the competition's nation for the discipline, sorted by place and course, and preselects the course with the current homologation code or at the competition location (also for combined locations such as "Passo Stelvio | Bormio"). A moved race, a wrong location or a race without a FIS calendar entry can choose any course; nothing is applied until Apply homologation.
- **FIS draw with an older points list:** a points list that is not valid on the competition date no longer blocks the draw. Start lists shows which list the draw will use or used, with a clear NOT VALID warning, and the status after the draw repeats it.
- **FIS points are saved with the event series.** Update from FIS list stages the new list's points as highlighted changes and Save keeps them, together with the list's code and validity. The draw uses the saved points, so a series moved to another computer draws the same way. Points of competitors added from the FIS search are saved with them; use Update from FIS list and Save for imported or typed-in competitors.
- **Competitors:** the buttons are now **Undo** (was Review changes), **Save** (was Save changes) and **Update from FIS list** (was Stage updates for existing competitors).
- **Draw / Create start list** is always available. When a start list cannot be created, pressing it states the reason; for a FIS race with entries of the wrong gender the reason names those competitors.
- **Gender** is shown as Men / Women (Mixed for competitions) everywhere instead of the codes M / W / A.
- **Refreshed appearance:** a denser, higher-contrast look across the application and the Live timing control panel. Navy header, blue for actions and selection, a strong blue edge on selected rows, clearer keyboard focus, readable disabled controls, aligned figures in grids and compact rows and toolbars. The navy bar is now the window's title bar with the OpenSkiTime logo, the active competition and run, and **File** and **Settings** menus. New series, Open file, recent files, Backup / transfer and Close file are in **File**. The separate competition selector is removed; choose the competition and run in the Start lists, Timing, Results, Timing report and PDF Factory menus. Navigation items no longer show numbers.
- **Timing view:** device, B clock and live-timing status in one light strip under the navigation, with the clocks on the left (A with its START, intermediate and FINISH switches, then B) and live-timing channels and the device time on the right; the clock groups wrap instead of being cut off in a narrow window; pane headings show counts (At start, On course); DNS, DNF, DSQ, NPS, Clear status and Prepare Run 2 are below the On course list; running times are larger; the correction bar is above the classification editor; the starters/finished summary is in the status bar. Shortcuts, drag and drop and all timing functions are unchanged.

### Fixed

- **Browse FIS homologations** works again for competitions with a gender.
- **Release checksums:** `SHA256SUMS.txt` uses LF line endings throughout, so `sha256sum -c` verifies it directly. The release notes give a PowerShell command for checking downloads on Windows.

## [0.1.0-preview.2] - 2026-10-05

Second preview for rehearsals and evaluation. This version uses live protocol 1 and keeps `.ost` compatibility: series files from 0.1.0-preview.1 open unchanged. Do not open a series that contains manual timestamps with 0.1.0-preview.1, which does not understand them.

### Added

- **Manual timestamps:** if an impulse never arrives, double-click a START, INTERM or FINISH cell in the Timestamps view (or press F2) to enter the time of day by hand. The new row is marked as manually entered, the entry is recorded with operator and reason, and an assigned manual time is shown with a small "m". A result that uses a manual time asks for verification against backup timing.
- **Ranking:** the time column is named after the current run (Run 1, Run 2), each intermediate has its own column with the rank at that intermediate, and from Run 2 on the previous run's time is shown with its rank in parentheses. Equal times share a rank.
- **Simulator:** the simulation time follows the PC clock, so Start, Finish and intermediates can be pressed directly. Pause the clock to type a time of your own.
- **Simulator as B Clock:** for training, the simulator can be chosen as the B Clock source when primary timing is the simulator or a replay file. Test B start and Test B finish create backup impulses that are kept apart from A timing.

### Changed

- **Save Course & Homologation** now shares the course only with races of the same discipline, and the checkbox names the discipline (for example "all Giant Slalom races"). Saving the TD to all races is unchanged.
- **Cloud live timing** waits up to two minutes for a hosted server that is waking from idle and shows "Waking the live timing server" meanwhile, instead of failing. Stop takes effect immediately.

### Fixed

- Live timing no longer stops updating with "Live timing state could not update" when the number of intermediates is changed while live timing is running.
- Toolbar buttons (Open file, the competition picker) keep readable light text when hovered, pressed or open.

## [0.1.0-preview.1] - 2026-10-04

First public preview of the Windows application, for rehearsals and evaluation. Do not rely on it alone for an official race without independent backup timing.

### Added

- **Event series:** portable `.ost` series files with backups, transfer copies and recent files; optional import of an event and its competitions from the public FIS calendar.
- **Competitions:** race identity, schedule, FIS category, course, homologation and technical delegate editing, with shared course and TD saves across the series.
- **Competitors:** keyboard-friendly registration grid, Excel paste with highlighted review, category rules and an optional offline FIS points list.
- **Start lists:** FIS first-run draw for two-run SL/GS and single-run DH/SG with saved seeds and replay verification; Run 2 preparation from classified Run 1 results; TSV export and printable view.
- **Timing:** ALGE Timy 2/3 native USB, MT1 USB/serial and ALGE Results service adapters, plus simulator and ASCII replay. At start, Running, Timestamps and Ranking views, channel HOLD, impulse assignment and audited DNS/DNF/DSQ/NPS classification. Original device input and correction history are kept in the series file.
- **Results:** race information, jury and per-run course details, FIS penalty calculation, TD-approved immutable XML revisions and optional FIS submission in test mode.
- **Timing report:** automatic A timing, optional B and hand-clock evidence, local receipt OCR with operator review, and timing report XML (FIS submission in test mode only).
- **PDF Factory:** entry lists, start lists, referee forms, penalty calculations, approved results and timing reports, with optional A4 backgrounds and margins.
- **Live timing:** FIS TCP/HTTPS publishing, an offline local browser view and Cloud publishing to a server such as `live.openskiti.me`, controlled from a separate live timing panel. Cloud publishing requires a publisher key issued by the server operator. This version uses live protocol 1.
- **Settings → About:** software version and implemented FIS rule season (2026-27).
- Windows x64 per-user installer and portable ZIP, both including the .NET runtime.

### Known limitations

- The installer and executables are not code-signed; Windows may show an unknown-publisher warning.
- Series files from earlier development builds are rejected, and a later preview may not open files from this one: automatic schema upgrades are not available yet. Incompatible files are left unchanged. Keep backups.
- Local category draws, special Cup, youth, snow-seed and three-run formats are not supported. Automatic backup-time substitution and production FIS submission are pending.
- ALGE native USB needs the vendor driver and SDK, installed separately.

[Unreleased]: https://github.com/tnakeli/OpenSkiTime/compare/v0.8.3...HEAD
[0.8.3]: https://github.com/tnakeli/OpenSkiTime/compare/v0.8.0...v0.8.3
[0.8.0]: https://github.com/tnakeli/OpenSkiTime/compare/v0.7.2...v0.8.0
[0.7.2]: https://github.com/tnakeli/OpenSkiTime/compare/v0.7.0...v0.7.2
[0.7.1]: https://github.com/tnakeli/OpenSkiTime/compare/v0.7.0...v0.7.1
[0.7.0]: https://github.com/tnakeli/OpenSkiTime/compare/v0.6.5...v0.7.0
[0.6.5]: https://github.com/tnakeli/OpenSkiTime/compare/v0.6.4...v0.6.5
[0.6.4]: https://github.com/tnakeli/OpenSkiTime/compare/v0.6.3...v0.6.4
[0.6.3]: https://github.com/tnakeli/OpenSkiTime/compare/v0.6.2...v0.6.3
[0.6.2]: https://github.com/tnakeli/OpenSkiTime/compare/v0.6.1...v0.6.2
[0.6.1]: https://github.com/tnakeli/OpenSkiTime/compare/v0.6.0...v0.6.1
[0.6.0]: https://github.com/tnakeli/OpenSkiTime/compare/v0.5.2...v0.6.0
[0.5.2]: https://github.com/tnakeli/OpenSkiTime/compare/v0.5.0...v0.5.2
[0.5.0]: https://github.com/tnakeli/OpenSkiTime/compare/v0.4.0...v0.5.0
[0.4.0]: https://github.com/tnakeli/OpenSkiTime/compare/v0.3.0...v0.4.0
[0.3.0]: https://github.com/tnakeli/OpenSkiTime/compare/v0.2.0-preview.2...v0.3.0
[0.2.0-preview.2]: https://github.com/tnakeli/OpenSkiTime/compare/v0.2.0-preview.1...v0.2.0-preview.2
[0.2.0-preview.1]: https://github.com/tnakeli/OpenSkiTime/compare/v0.1.0-preview.2...v0.2.0-preview.1
[0.1.0-preview.2]: https://github.com/tnakeli/OpenSkiTime/compare/v0.1.0-preview.1...v0.1.0-preview.2
[0.1.0-preview.1]: https://github.com/tnakeli/OpenSkiTime/releases/tag/v0.1.0-preview.1
