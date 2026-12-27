# Race setup, organization and copying from another race

## Race setup

**Race setup** (after PDF Factory in the navigation) shows every parameter of one race on one page, grouped on tabs, so the operator can check what is still missing before race day. The race is chosen in the picker at the top; the view opens on the active race, or on the first race of the series.

| Tab | Parameters | Saved |
| --- | --- | --- |
| **Competition** | Short name, event name, date, location, nation; in a FIS race also FIS category, codex and season; in any other race the registration codex of regs-youth.fissi.fi. Discipline, gender and runs are shown and editable but always have a value. The number of intermediates is not a parameter here: it comes from the timing configuration (see [Settings](settings.md#timing-devices)). | **Save competition** |
| **Course and TD** | Course, start and finish altitude, vertical drop, course length; in a FIS race also homologation and the technical delegate (surname, first name, nation, number). **Save TD to all races** and **Save Course & Homologation to all … races** work as in Competitions. | **Save competition** |
| **Organization** | The jury (chief of race, referee, course chief, start referee, finish referee, chief of timing), and per run the course setter and forerunners. | Automatically |
| **Runs** | Per run: start time, gates, directions (turning gates), course, altitudes, vertical drop, course length; in a FIS race also the homologation. | Automatically |
| **Timing report** | The timing report defaults of this computer: chief of timing, timekeeper and the six standard equipment rows (brand and model). | **Save report defaults** |

Each tab header shows how many of its parameters are given, for example `5/10`, in an amber chip while something is missing and in a green `✓ 10/10` chip when everything is given. The tooltip of the header and the line at the top of the tab name the missing parameters. Counts follow the editors as the operator types. Weather, snow and temperatures are race-day observations, not parameters, and stay in **Results → Race information**; timing report times are not shown here either.

The Competition and Course and TD tabs edit the same competition editor as **Competitions**, and the Organization and Runs tabs the same race information as **Results → Race information**: every place shows and saves the same values. When the competition editor has unsaved changes of another competition, Race setup keeps them and the Competition and Course and TD tabs stay closed until they are saved or discarded in Competitions. Unsaved race information is saved before Race setup or Results changes race; when it cannot be saved (an invalid value), the race stays as it is and the status line names the field to correct. The timing report defaults are those of **Settings → Timing report**; they apply to every race on this computer.

## Organization in Competitions

**Competitions → Organization** edits the jury, course setters and forerunners of any race, FIS or Club, before the race. Results shows race information only for FIS races, but the jury of every race is printed on the results PDF, so Club races need this place to enter it. It opens for the competition selected in the list on the **Competitions** tab; choose another in the **RACE** picker. All changes save automatically, as in Results.

**Save jury to all races** (under the jury) saves the jury of this race to every race of the series while it is checked: on checking it and on every later jury change. Every function but the technical delegate is copied, blank values included; each race keeps its own technical delegate (from its competition details), course setters, forerunners and run details. All races change in one transaction with the edited race, and a race whose jury is already the same gets no new revision. Unchecking it before the pending save has run keeps that change in this race only. A race whose run count changed since its race information was saved gets an empty entry for a new run; a run beyond the run count is dropped only when nothing was entered for it, otherwise saving asks to correct it. The checkbox starts unchecked for every race. Race information is history: once a race has saved race information it can no longer be removed from the series, as before.

## Copy from another race

Values that are often the same in several races can be copied from another race of this event file or of another event file:

| Where | Copies |
| --- | --- |
| **Competitions** (editor title row) and **Race setup → Course and TD** | Course, homologation, altitudes, vertical drop, course length and technical delegate into the competition editor; review them and **Save competition**. |
| **Competitions → Organization**, **Race setup → Organization** | Jury (not the TD), course setters and forerunners. |
| **Race setup → Runs** | Start time (24-hour; `9:30` or `9.30` is saved as `09:30`), gates, directions and course details per run. |
| **Competitors → Category rules → Copy from event file…** | All category rules of another event file, replacing those of this series. Birth years are copied as they are; check them when the source file is from another season. |

**Copy from…** opens a dialog: choose **This event file** or **Other event file…**, then the race. The dialog lists every value that changes, current and new (category rules with their position in the list), and nothing changes before **Apply**. Applying writes the editors, which save as if the values were typed (race information saves automatically; the competition editor on **Save competition**). Run *n* of the source goes to run *n* of this race; a run the source race does not have is left as it is. A forerunner that already has timing impulses cannot be removed by a copy: the save fails with **Not saved** as if it were deleted by hand.

Another event file is only read. OpenSkiTime checks it read-only (an unsupported, newer or tampered file is rejected), reads it from a temporary copy (an older file format is upgraded in the copy only, without a backup of the original), rejects a file whose race information cannot be read, and deletes the copy afterwards. The other file is never changed and need not be closed elsewhere.
