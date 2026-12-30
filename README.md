# OpenSkiTime

[![Build, tests and security checks](https://github.com/tnakeli/OpenSkiTime/actions/workflows/ci.yml/badge.svg?branch=master)](https://github.com/tnakeli/OpenSkiTime/actions/workflows/ci.yml?query=branch%3Amaster)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4.svg?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/download/dotnet/10.0)

OpenSkiTime is a desktop race-office application for alpine skiing. It brings registration, start lists, timing and result preparation into one compact workspace. Built with .NET 10 and Avalonia, it runs locally on Windows and keeps each event series in a portable `.ost` file. Local race operation works offline; FIS lookups and online publishing are optional.

[Download for Windows](https://openskiti.me/download/) · [Get started](https://openskiti.me/guide/) · [Tutorials](https://openskiti.me/tutorials/) · [AI setup](https://openskiti.me/ai/)

**For the 2026/27 season, test OpenSkiTime alongside the main timing system. Keep independent timing in place.** See [what has been tested](https://openskiti.me/field-tests/).

![Race control showing the start order, athletes on course, timestamps and ranking](docs/screenshots/overview.png)

*All screenshots show fictional athletes, generated points data and simulated timing. They do not show a real race or an official FIS list.*

## Local first. AI native.

From version 0.8.0, you can ask an AI assistant to check a start list, explain a missing finish time or prepare results while you work in OpenSkiTime. The desktop stays open and records changes in the event file. You can run the entire race offline without an assistant.

Start with a practice event in **Settings → AI control**. To keep names and clubs out of replies, select **Use pseudonyms** before **Allow read access**. Follow the [OpenSkiTime AI setup guide](https://github.com/tnakeli/openskitime-ai). Codex and Claude Code use the CLI by default, with MCP available on request. Claude Desktop uses the MCP extension. **Allow changes** is a separate choice. Review actions such as a redraw in OpenSkiTime before approving them.

With pseudonyms on, you can refer to a starter by their bib on a particular list or copy their alias from **Competitors**. Approvals and locally generated PDFs show real names. Bibs and results can still identify people. Files you give directly to an assistant and information it has already seen are outside this protection.

![AI control settings with local read access on and changes still off](docs/screenshots/14-ai-control.png)

AI control is optional and off by default. If you connect an AI agent, the race data it reads is processed by the AI service you chose, under its terms. As when publishing results online, you are responsible for the personal data you process.

## Race-office workflow

1. **Event series:** create or open a series file, set its dates and organizer, and make a backup or transfer copy. The Open file menu also lists recent series. Optionally import a reviewed event and its competitions from the FIS calendar.
2. **Races:** set race names, dates, disciplines, runs, course details and technical delegates. Filter and sort the competition grid. Course details can be shared with all races of the same discipline and TD information with all races in the series, or copied from a race of another event file. The **Organization** tab holds the jury, course setters and forerunners of each race, also for Club races, and can save the jury to all races. **Race setup** shows every parameter of a race on tabs, with how many are still missing.
3. **Competitors:** edit a dense, keyboard-friendly grid, paste rows from Excel, assign participation per competition, review highlighted changes and save them together. Save and apply category rules. An optional alpine FIS points-list download supports searching and updating athletes by code; the list can then be used offline.
4. **Start lists:** choose a competition and run, draw the first-run bib order, then print it from PDF Factory. For FIS races, prepare Run 2 from classified Run 1 results, with first-run times visible alongside its starters. Club races choose **Reverse start order**, **Reverse results** or **Same order** for each block: **Reverse start order** and **Same order** use the saved previous-run start list and can be prepared once the previous run has started, before its results are classified, when every block uses one of them, while **Reverse results** in any block requires previous-run results. Club races can put several classes, men and women together, in one list and arrange the order of each class and run freely.
5. **Timing:** use **At start**, **Running**, **Timestamps** and **Ranking** to follow the race. Reorder starters, assign impulses, see elapsed times and splits, and classify competitors. Original device input and correction history remain in the event file.
6. **Results:** prepare jury, course, forerunner and weather information; review calculated race points and the FIS penalty; then save the results XML as an immutable revision with **Save to XML**. **Send to FIS** submits the results from the application, with an optional test mode.
7. **Timing report:** review automatically populated A timing, collect optional B and hand-clock evidence, read receipt images or a timing device in one review dialog, and prepare the alpine timing report XML. Equipment and timekeeper defaults are reusable; the report is sent to FIS like the results.

### 1 · Event series

One portable file holds the series, competitions, raw timing input, corrections and approved result revisions. Backups and transfer copies carry this history with them.

**Browse FIS calendar** previews an event's races before filling the series and competitions. Column-header menus filter and sort events by dates, location, nation, event name and race count. Save a public FIS API key in Settings to use this optional online feature; missing details remain editable.

![Event series details for a fictional alpine weekend](docs/screenshots/01-event-series.png)

### 2 · Races

Select a race to edit its identity, schedule, FIS category, course and technical delegate. **Use FIS rules** distinguishes FIS races from local competitions. Optional **Get competition data** and **Browse FIS homologations** help fill race and course details.

**Save Course & Homologation to all Giant Slalom races** (named after the edited race's discipline) shares course details with the series' other races of that discipline. **Save TD to all races** shares TD information with every race in the series. Both apply in one save. Per-run course overrides in Results remain independent.

![Competition grid and editor with fictional women's and men's slalom races](docs/screenshots/02-competitions.png)

### 3 · Competitors

The registration grid keeps participation, identity, category and FIS points visible together. Column filters help find athletes quickly, while reviewed edits can be saved together.

![Competitor grid populated with fictional athletes and generated points](docs/screenshots/03-competitors.png)

### 4 · Start lists

The competition/run selector opens the active start list directly. Run 2 can be prepared while timing capture stays connected.

The [draw fairness and verification guide](docs/fis-draw-fairness.md) explains points groups, the double draw, saved random seeds and replay verification. A runnable example compares the production draw with an independent implementation using synthetic entrants.

![First-run start list drawn for a fictional women's slalom](docs/screenshots/04-start-lists.png)

Club races use a flexible start order: classes are start blocks that are ordered, merged and drawn freely for every run, with first bibs calculated automatically. See [start orders for Club races](docs/non-fis-start-orders.md).

![Start order of a fictional Club race with classes, drawn and points-ordered blocks and calculated bib ranges](docs/screenshots/13-club-start-order.png)

### 5 · Timing and classification

At start, Running and Timestamps show the immediate race state side by side; Ranking keeps the full picture with the two latest finishers, or a DNS, DNF or DSQ just set, pinned above it. Channel HOLD controls retain incoming impulses for review. Ranking columns support filtering and sorting, and keyboard shortcuts and context actions speed up race control.

![Race-control workspace during a simulated run](docs/screenshots/05-timing.png)

**Edit result…** in the Ranking heading opens a dialog where you choose a competitor by bib or name and record DNS, DNF, DSQ or NPS, including after the run or after disconnecting capture. DSQ entries can include a gate, reason or ICR reference, and reporting judge. The same dialog enters a missing start or finish time of day, either the System A time from the timing device's printout or memory or a hand/B reading, and calculates the FIS EET (Equivalent Electronic Time) from System B, photo finish or hand times when System A missed a time. **Save PDF…** saves the EET calculation as a PDF with signature lines for the chief of timing and the technical delegate, to keep with the timing documentation. Corrections record the operator and reason; clearing or undoing a correction adds history and restores the underlying time. Raw input is preserved.

**Print forerunner times** in the Ranking heading opens a printable PDF of the recorded forerunner times of every run of the competition.

![Classification editor with a saved synthetic disqualification, gate, reason and judge](docs/screenshots/06-classification.png)

See [timing setup and operation](docs/timing.md) and [post-run classification](docs/post-run-classification.md) for details.

### 6 · Race information, penalty and XML

Prepare race information before timing begins, or complete it afterwards. Jury members and each run's course setter, course, gates, forerunners, start time, conditions and temperatures are editable. Valid changes save automatically; invalid entries remain visible with a **Not saved** message. An optional weather browser offers today's forecast alongside manually entered measured temperatures.

![Race information with fictional officials, a course setter, forerunner and run conditions](docs/screenshots/07-race-information.png)

After the required runs are complete, Results assembles classified times and race points and calculates the FIS penalty using the saved starter points and matching points-list rule tables. Review the finishers, best starters and calculation with the TD. **Save to XML** stores the exact XML and race-information snapshot as an immutable revision in the event file before the destination picker opens, then writes that saved revision to the file you choose. If you cancel the picker, the revision is kept in the event file.

**Send to FIS** creates or reuses the current XML revision and sends it through the FIS Member API with the FIS Member Section token saved in Settings. Normal mode is the default; **test mode** lets FIS validate the file without storing it. See [race information and XML operation](docs/results-race-information.md) and [FIS penalty calculation](docs/fis-penalty-review.md).

### 7 · Timing report

Review A timestamps and the first, last and fastest samples for each run. An optional B Clock, configured by role in Settings, supplies backup observations without changing race results; a B Clock status shows whether it is behaving as expected. **Show B** in Timing displays the backup comparison for 30 seconds; missing signals and excessive differences remain visible as warnings. Hand clocks at the start and finish can be connected the same way: their times are recorded while Timing is open, can be checked against A in **Hand times**, and fill the hand times of the timing report, without ever changing race times.

Results and Timing report follow the competition chosen in their menus and shown in the title bar; the run remains available when returning to Timing. The report reads that competition's committed timing data automatically and saves edits in the background. Open the B, hand-start or hand-finish dialog to choose, drop or paste receipt images, or to read a Timy, MT1, ALGE Results or replay-file device directly; nothing is saved until you press OK. The Times tab groups synchronization and run timestamps. Local OCR displays detected timestamps in a dialog; OK applies the checked matches. Images and recognition text remain in dialog memory only. Accepted times and report revisions stay in the event file. Create an approved XML revision and use **Save to XML** to export it. **Send to FIS** uses normal mode by default and asks for a confirmation before a real upload; the optional **Test mode** sends without a confirmation and without FIS storing the file. Create local PDFs through PDF Factory. See [timing report operation](docs/timing-report.md) and [Settings](docs/settings.md).

![Timing report with first and last A timestamps from a simulated run](docs/screenshots/08-timing-report.png)

![Receipt OCR dialog showing a synthetic receipt, detected text and four proposed B timestamp matches for operator review](docs/screenshots/09-receipt-ocr.png)

### 8 · PDF Factory

Generate entry lists, saved start lists, referee forms, penalty calculations, approved official results and timing reports from one view. Each row shows its filename and Generated, Outdated or Not generated status. **Generate All** skips unavailable reports, makes a run's referee report once the run is complete, and continues after individual failures. **Open** launches the generated file directly from the event folder. Optional A4 PDF backgrounds and margins are saved with the series; **Preview** shows the margin boundaries before saving. See [PDF Factory operation](docs/pdf-factory.md).

![PDF Factory showing generated report filenames and actions for a fictional slalom race](docs/screenshots/11-pdf-factory.png)

Referee forms use their own FIS layout, fixed margins and no organizer background. The default form fits one A4 page. DSQ, DNS, NPS and DNF tables grow with the saved classifications and continue across pages when needed.

![Referee form with fictional disqualifications and DNS, NPS and DNF bibs](docs/screenshots/12-referee-report.png)

## Timing sources and live publishing

OpenSkiTime has adapters for ALGE Timy 2/3 native USB, MT1 USB/serial and the ALGE Results service. A simulator and ASCII replay are available for practice. Devices are chosen in Settings; timing is received while the Timing view is open, independently of optional online work.

**Live timing** offers FIS TCP/HTTPS for FIS races and a standalone browser view for every race. Local publishing works offline; Cloud publishing uses the same server and can run alongside FIS. A Cloud server accepts new races only from publishers holding a key issued by its operator; save it in Settings → Live timing. You can run your own server, or contact the [maintainer](#maintainer) for a key to use the hosted `live.openskiti.me`. The server's front page lists every race it is publishing. Viewers can search and filter racers by name, club or nation, and star favorite racers, whose results across all published races then appear on the front page; favorites stay in the viewer's own browser. The race page shows how many people are watching. The timing view shows all three statuses and provides Start, Stop, Refresh and session deletion controls. An optional **race radio** can add short Finnish AI commentary for Local and Cloud viewers, with your own provider accounts and a spending limit; it is off by default and never affects timing. See [race radio](docs/race-radio.md). Other services can read published races in real time with the [Live API](https://openskiti.me/live-api/). See [live timing setup and operation](docs/live-timing.md) and [cloud server deployment](docs/live-timing-cloud-deployment.md).

![Live timing browser view with fictional athletes, intermediate times and unofficial rankings](docs/screenshots/10-live-timing.png)

Settings → About shows the software version (Semantic Versioning) and the implemented FIS rule season (2026-27), with links to the license, issue reporting, [security policy](SECURITY.md) and privacy statement.

## Before you install

The application needs nothing else: the Windows installer includes the .NET runtime, installs for the current user without administrator rights and works offline. Timing devices need the following, once per race computer:

- **ALGE Timy 2 / Timy 3 over USB:** the Windows installer and portable package include ALGE's Timy USB driver setup and USB library, with ALGE's permission. When a timing role uses Timy USB and the driver is not installed yet, **Settings → Timing devices** shows **Install ALGE driver**: press it and accept the Windows administrator prompt. Set the Timy to **PC Timer**, [test both channels](https://openskiti.me/guide/alge-timy3-usb/) and open Timing on a practice run to record impulses. USB timing works offline. A newer ALGE library copied to `%LOCALAPPDATA%\OpenSkiTime\timy-usb` is used instead of the included one.
- **ALGE MT1 over USB or serial:** the MT1 appears as a COM port. If Windows shows no COM port for it, install the device's USB driver from ALGE.
- **ALGE Results (cloud):** an ALGE Results account with the Timekeeper role and an internet connection; nothing to install.
- **Simulator:** nothing to install.

Details: [ALGE timing devices](docs/timing.md#alge-timy-2--timy-3-native-usb--windows-x64).

## Current scope

Use the simulator to rehearse the full workflow. At a race, use OpenSkiTime only as a B system alongside the main timing.

OpenSkiTime is in pre-release development. FIS races use the standard FIS draw for two-run SL/GS and single-run DH/SG. Club races use a flexible start order (see [Start orders for Club races](docs/non-fis-start-orders.md)); special FIS Cup, snow-seed and parallel formats are not supported. OpenSkiTime ran as system B at the first Finnish field tests in Levi and Pyhätunturi in December 2026.

Series files from 0.3.0 and later are supported. When a later version changes the file format, it upgrades a file on opening after saving a backup copy next to it. Files of a newer version and earlier development formats are rejected without modification. Keep backups.

## Run from source

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) on Windows. From the repository root:

```powershell
dotnet restore OpenSkiTime.slnx
dotnet build OpenSkiTime.slnx -c Release
dotnet run --project src/OpenSkiTime.Desktop -c Release
```

Run the automated tests with `dotnet test OpenSkiTime.slnx -c Release`.

## Maintainer

OpenSkiTime is developed and maintained by **Teemu Niemi** (GitHub [@tnakeli](https://github.com/tnakeli), <tniemi@gmail.com>). Use [GitHub issues](https://github.com/tnakeli/OpenSkiTime/issues) for bugs and feature requests, and the [security policy](SECURITY.md) for vulnerabilities. Follow the project on [YouTube](https://www.youtube.com/@OpenSkiTime) and [Instagram](https://www.instagram.com/openskitime/).
