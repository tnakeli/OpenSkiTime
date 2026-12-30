# Selection and failure review for #288

Reviewed 2026-12-29. The selection boundary ends after Avalonia has finished enumerating its old indices. Writing the selected property, even indirectly, must leave that list stable. A refresh triggered by another control, command or a data load is a separate operation.

## Dropdowns

The 68 original ComboBox declarations and one new report selector are grouped below by view and bound list. Each repeated instance in a template has the same selection path.

| View | Lists | Effect of the choice |
| --- | --- | --- |
| Main window | SeriesCalendarSeasonChoices, SeriesSeasonChoices, CompetitionSeasonChoices | A former exceptional year can disappear. ChoiceList defers cleanup in all three editors. |
| Race setup | CompetitionSeasonChoices | Same editor and deferred cleanup as Competition. |
| Main window and Race setup | Competitions in both pickers | Flush the previous editor, then load the selected race. A failed flush posts the selection rollback. Neither picker rebuilds the races. |
| Main window and Race setup | Disciplines, CompetitionGenders, CompetitionCategoryChoices in each | Reference choices. Changes affect the competition draft or dependent fields. |
| Main window | CompetitionHomologations, AvailableGenders, CategoryGenderOptions | Apply the selected course or edit the row. The course search supplies results separately. |
| Main window | CategoryPresetNames | Type or choose a set name. Opening the section and saving a set supply the choices. Only Load replaces event rules. |
| Timing settings | Sources, Channels, AlgeDevices, TimyUsbChoices, TimingPortChoices | The first two are fixed per role. Sharing accounts or devices can feed the last three back through a role refresh. ChoiceList preserves selection until cleanup. |
| Settings | BrandChoices, ModelChoices, ReportConnectionModes for A, B and voice, LiveRadioKeyChoices | Brand changes filter models. A model can supply the brand, so its own list also uses ChoiceList. The catalogue supplies brands separately. Other choices set fields. |
| Timing receipt | ReportImportRuns, ReportImageRoles, ReportInputModes, ReportImages | Import options clear dependent previews. Image selection synchronizes a preview row and the bitmap. Only import and removal change images. |
| Timing receipt | ReportDeviceSources, TimyUsbChoices, TimingPortChoices, ReportDeviceBauds, ReportDeviceAlgeDevices for start and finish, ReportDeviceChannels for start, finish and hand | Update connection fields. USB and port use the shared lists. ALGE lookup or account change populates the device list. Choosing either ID only updates its matching selection. |
| Timing report | Runs, Reasons, Sources, ReportLevels | Edit report fields and evidence. No change to own options. |
| Audit trail | AuditSources, AuditCompetitions, AuditChangedByChoices, LocalAuditLogs | Select a filter or local log. Tab, series and explicit refresh supply lists. |
| Debug bundle | DebugLogWindows, ReviewedFailures | Window reloads reports, a report changes displayed detail only. |
| Race information | WeatherPlaces, WeatherHours | A place clears the hours. Fetch supplies the choices. |
| PDF Factory | CustomPdfScopes | A scope changes the target. Series and competition refresh supply the list. |
| Draw | ReverseChoices, FirstRunChoices, BetterPointsChoices, LaterRunChoices, NonFinisherChoices | Edit the plan using fixed rule options. |
| Timing classification | TimingClassifications, TimeEntryPositions twice, TimeEntrySources, EetSources, EetReplacementReasons | Edit a decision or reload evidence rows independently of the option lists. |
| Copy from, FIS test mode, late entry, SkiAlpPro import | Races, FisTestScenarios, LateGender, class, Scopes, Targets | Update the comparison, scenario, entry or replacement preview. Target choices depend on scope. Late entry supplies both lists at dialog creation. |

The mouse tests use `ChooseInOpenList` in the real views. It observes collection mutations while the popup commits the click and checks the item afterwards. Tests exercise stale seasons on both sides of the normal range, the editable series season, missing MT1s, shared clocks, USB, serial and equipment models.

## Other selection controls

| Controls | Result |
| --- | --- |
| ListBox in announcements, late entry and main window FIS search | Selection populates the editor. Refresh and search replace results independently. |
| TabControl in audit, main window, race setup, results, settings, classification and timing report | Fixed tab children. Selection can load the page or refresh dependent lists. |
| Main window grids for calendar events and races, competition view, visible competitors, FIS races and categories | Select the event, competition or editor row. Dependent rows and draft fields can change. Filters, import and data refresh own list changes. |
| Draw blocks, start list, preview and results | Selection affects the active row and available actions. Editing and draw commands rebuild the lists. |
| Race information and organization jury, organization and run forerunners, timing forerunners | Select an editor or current forerunner. Changes to membership use explicit actions. |
| Equipment grids in race setup and settings | Select an equipment row. Edits affect row fields and dependent model choices. |
| Receipt preview and device observations | Synchronize selected image and preview with a recursion guard. Import and reads refresh the lists. |
| Audit records and diagnostic events | Selection loads detail. Search, paging and refresh replace records. |
| Copy changes, custom PDFs and report list, SkiAlpPro statistics, results rows, top ten and best starts | Data or document actions supply rows. No selection-driven mutation of the grid source. |
| Timing start, running, timestamps, finishers, ranking, hand and backup monitor | The timing projection supplies rows. Selection alone does not apply a timing decision. |

## Unexpected errors

- Desktop relay commands (207 including dismissal) and 32 named async void handlers use the UI event boundary. Synchronous commands propagate there. Toolkit async commands propagate unexpected failures through the captured context when executed by the UI. Callers using ExecuteAsync own the returned task. Expected validation, cancellation, conflict and storage paths retain their existing handling. GuardAsync deliberately handles only known failures.
- UI posts, click handlers, async event continuations and posted command failures reach the dispatcher handler. Timer operations can retain an exception on an internal task. The synchronous ticks for live polling, timing refresh, signal display, settings, simulation and the diagnostic heartbeat have explicit guards. Saved-change and control-status ticks use async void on the UI context.
- Detached operations for race setup, draw, results, EET, import, reports, PDF and live publication, dialogs, pipe serving, stale updates and source disposal are observed immediately. Owned tasks keep their normal await and shutdown paths. A final unobserved-task handler records escaped faults.
- A terminating thread exception is recorded through the application domain in desktop and both workers and the Timy host. Native exits can bypass managed handlers. A per-process marker survives forced termination. The next launch checks exclusive ownership and logs the interruption. The process-kill race test also verifies the saved race against the expected durable state.
- Error handling never acknowledges, stops or restarts capture. Only technical identifiers, bounded context and allowlisted messages go into local reports. No operator control command was added for dismissing a local notice or viewing failure data. See [Audit trail](audit-trail.md).
