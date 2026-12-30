# README screenshots

The desktop screenshots are generated against the current source. Every simulated impulse is durably assigned before the timing captures are rendered. The receipt screenshot uses the existing synthetic OCR fixture and the actual recognition and matching workflow.

These images are headless Avalonia captures of a generated demo event. Athlete identities, codes, competition details and FIS-style points data are fictional; timing comes from the simulator. No personal event file or downloaded points list is checked in.

To regenerate the desktop PNGs (01–09, 11, 13, 14 and overview) from the repository root, set `OPENSKITIME_README_SCREENSHOTS` to the absolute path of this directory and run:

```powershell
$env:OPENSKITIME_README_SCREENSHOTS = Join-Path (Get-Location) 'docs/screenshots'
dotnet test tests/OpenSkiTime.Desktop.Tests/OpenSkiTime.Desktop.Tests.csproj -c Release --filter-method "*ScreenshotsFromSyntheticEvent*"
```

The fixture creates its `.ost` file and points-list ZIP under the system temporary directory and removes them after capture.

`14-ai-control.png` shows Settings with read access enabled on a synthetic event. The fixture uses a temporary preferences store and a simulated device list. The multiple-window instructions stay collapsed, keeping the temporary window ID out of the screenshot.

The captures cover the event series, competition editor, competitor grid, first-run start list, timing workspace, overview, saved DSQ classification, automatically saved race-information form, timing-report Times tab, receipt review dialog and PDF Factory. `11-pdf-factory.png` shows real report generation and file status from that synthetic event. The race-information capture is a draft before Run 2; it does not represent approved results or an accepted FIS submission. Synthetic competition codices 9991/9992/9993 and the demo homologation and TD details are illustrative. All preferences and cached lists used by these fixtures live in their temporary folders; they do not read or write the operator's settings. The fixture does not call FIS or weather services.

`12-referee-report.png` is a Poppler rendering of the real PDF produced by the eight-competitor `RefereeReportMatchesFormFieldsAndPreservesEverySelectedRunStatus` case. Names, timing classifications, codex, judge and referee are fictional. Set `OST_PDF_QA_DIRECTORY` to a scratch directory, run the focused core PDF Factory tests, then render `referee-8-15.pdf` at 120 dpi with `pdftoppm -singlefile -r 120 -png`. Only the resulting PNG belongs here; generated PDFs and databases remain outside Git. The official FIS logo's attribution is recorded in [FIS report branding](../fis-report-branding.md).

`10-live-timing.png` shows the actual live server's browser interface, including a connected viewer, intermediate times, two racers on course, ranked finishers and waiting starters. `live-demo.json` contains its fictional snapshot; no publisher credential is stored. To regenerate it in an isolated development browser:

```sh
dotnet build src/OpenSkiTime.LiveTiming.Server -c Release
python -m pip install playwright==1.58.0
python -m playwright install chromium
python scripts/Capture-PublicScreenshots.py --website
```

The Visual previews GitHub workflow runs this browser capture in a Linux CI environment. Its `public-screenshots` artifact includes the live image and desktop/mobile previews of the homepage and guide. The browser is restricted to the loopback demo servers; it cannot reach a real race service. Preview processes are stopped after capture. The public website links gallery images at full resolution and labels all examples as synthetic.

`demo-video.jpg` is the website poster for the YouTube demo video: a 1440-pixel frame at 1:35 of the published video (combined Run 2 ranking), extracted with `ffmpeg -ss 95 -i OpenSkiTime-demo.mp4 -frames:v 1 -vf scale=1440:-1 -q:v 3 demo-video.jpg`. The video is recorded from the running application with 100 synthetic athletes and simulated timing. The video file itself stays outside Git.

`live-radio-video.jpg` is the website poster for the YouTube live timing video: a 1440-pixel frame at 0:30 of the published 16:9 video (live race page after a DNF), extracted with `ffmpeg -ss 30 -i OpenSkiTime-live-radio-16x9.mp4 -frames:v 1 -vf scale=1440:-1 -q:v 3 live-radio-video.jpg`. The video is recorded from the running application with synthetic racers and simulated timing.

`13-club-start-order.png` shows the flexible start order of a Club race: the default classes of the 2026/27 season as start blocks, a merged block, a block with a typed first bib, blocks ordered by points and the calculated bib ranges. It comes from the synthetic event of `GenerateClubStartOrderScreenshotFromSyntheticEvent` (same command as above); no personal data is used.

## Illustrated task guides

The English and Finnish pages share the same English interface images. All four JPEGs are frames from the fictional practice sessions in the [tutorial videos](../tutorial-videos.md), extracted with `ffmpeg -ss SECONDS -i INPUT -frames:v 1 -q:v 3 OUTPUT`. The earlier Settings video shows the role and channel choices before the serial number picker was added.

| File | English source | Seconds |
| --- | --- | --- |
| `timy-usb.jpg` | `OpenSkiTime-settings-en.mp4` | 36.2 |
| `eet-start.jpg` | `b-clock` recording, original window before zoom | 103.5 |
| `eet-finish.jpg` | same `b-clock` recording | 125 |
| `report-times.jpg` | `OpenSkiTime-timing-report-en.mp4` | 41 |

When replacing the EET frames, verify the bib, reference count, sum, correction, time of day and truncated run time against both worked examples.
