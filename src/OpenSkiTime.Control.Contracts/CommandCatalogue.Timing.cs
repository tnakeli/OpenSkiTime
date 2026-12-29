namespace OpenSkiTime.AiControl;

public static partial class CommandCatalogue
{
    public static bool IsTimingCorrection(string name) => name is "timing.classify" or "timing.signal" or "timing.time" or
        "timing.timestamp" or "timing.enter" or "timing.eet" or "timing.return" or "timing.reorder" or "timing.undo";

    private static IEnumerable<ControlCommand> TimingChanges()
    {
        yield return new("devices.configure", RiskClass.Change, "Replace saved roles with all clocks and device reads stopped. Chosen Timys fill known serial numbers on unedited report rows. Hidden edits are preserved.",
            Saved, RequestId, Basis("devices.list"),
            new("assignments", ParameterKind.Text, "JSON array of {role,source,channel}. Roles Start, Finish, i1…i20, BackupStart, BackupFinish, HandStart, HandFinish. Sources Simulator, TimyUsb (optional usbId), Mt1Serial (port, optional baudRate), ReplayFile (path), AlgeResults (accountFrom saved role, deviceId).") { Required = true },
            new("start_ms", ParameterKind.WholeNumber, "B start warning in milliseconds.") { Minimum = 1, Maximum = 10000 },
            new("finish_ms", ParameterKind.WholeNumber, "B finish warning in milliseconds.") { Minimum = 1, Maximum = 10000 },
            new("wait_seconds", ParameterKind.WholeNumber, "Missing signal wait in seconds.") { Minimum = 1, Maximum = 300 });
        yield return new("devices.fetch", RiskClass.Change, "Fetch MT1 device IDs and names from ALGE Results using the saved account of a role.",
            "operation ID, state and expiry. Use requests.wait, then lookups.show.", RequestId, Basis("devices.list"),
            new("role", ParameterKind.Text, "A saved ALGE Results role such as Start or HandFinish.") { Required = true });
        CommandParameter[] run = [RequestId, Basis("timing.state for this run"), s_competition, s_run, s_list with { Required = true }];
        CommandParameter role = new("role", ParameterKind.Choice, "One clock, including all its device connections.")
            { Required = true, Choices = ["A", "B", "HandStart", "HandFinish"] };
        CommandParameter position = new("position", ParameterKind.Text, "start, finish or a configured intermediate such as i1.") { Required = true };
        CommandParameter enabled = new("enabled", ParameterKind.YesNo, "Use true to enable or false to disable.") { Required = true };
        CommandParameter why = new("reason", ParameterKind.Text, "Why this timing correction is needed.") { Required = true };
        CommandParameter bib = s_bib with { Required = true };
        CommandParameter letter = new("forerunner", ParameterKind.Text, "Forerunner letter instead of a bib.");
        CommandParameter time = new("time", ParameterKind.Text, "Device time of day, HH:mm:ss with two to seven fractional digits.") { Required = true };
        yield return new("timing.signal", RiskClass.Change, "Assign, move, release or ignore a recorded impulse by key. Moving keeps displaced impulses unassigned.",
            Saved, [.. run, why, new("key", ParameterKind.Text, "Exact timestamp key from timing.timestamps.") { Required = true },
            new("action", ParameterKind.Choice, "Use assign or move with one bib or forerunner. Release clears the assignment or ignore mark.")
                { Required = true, Choices = ["assign", "move", "release", "ignore"] }, s_bib, letter]);
        yield return new("timing.classify", RiskClass.Change, "Set or clear a classification. A disqualification can include the gate, rule and judge.",
            Saved, [.. run, why, s_bib, letter, new("status", ParameterKind.Choice, "Classification or clear.")
                { Required = true, Choices = ["DNS", "DNF", "DSQ", "NPS", "clear"] },
            new("gate", ParameterKind.WholeNumber, "Gate number.") { Minimum = 1 }, new("rule", ParameterKind.Text, "Disqualification details."),
            new("judge", ParameterKind.Text, "Gate judge."), new("expected", ParameterKind.YesNo, "For DNS, require that this bib is still expected at start.")]);
        yield return new("timing.time", RiskClass.Change, "Correct a competitor's elapsed time or remove the correction.",
            Saved, [.. run, bib, why, new("hundredths", ParameterKind.WholeNumber, "Exact elapsed hundredths. Omit only with clear.") { Minimum = 1 },
            new("clear", ParameterKind.YesNo, "Remove the elapsed-time correction.")]);
        yield return new("timing.timestamp", RiskClass.Change, "Record an unassigned manual timestamp for a timing position.",
            Saved, [.. run, position, time, why]);
        yield return new("timing.enter", RiskClass.Change, "Enter a start or finish from a hand clock or device record. Previous impulses remain available for review.",
            Saved, [.. run, bib, position, time, why, new("source", ParameterKind.Choice, "Origin of the typed timestamp.")
                { Required = true, Choices = ["Hand", "DeviceRecord"] }, new("reference", ParameterKind.Text, "Source record or note.")]);
        CommandParameter[] eet = [s_competition, s_run, s_list with { Required = true }, bib, position,
            new("source", ParameterKind.Choice, "Backup source.") { Required = true, Choices = ["SystemB", "HandTime", "PhotoFinish"] },
            new("time", ParameterKind.Text, "Target time of day. Omit only when the backup clock has exactly one matching time."),
            new("references", ParameterKind.Text, "JSON object mapping reference bibs to backup times of day. Captured pairs are used by default."),
            new("exclude", ParameterKind.Text, "JSON object mapping excluded reference bibs to reasons."), why];
        yield return new("timing.eet-preview", RiskClass.Read, "Calculate a replacement time using the same evidence and selection as the EET dialog.",
            "reference pairs, exclusions, source, correction and calculated time.", eet);
        yield return new("pdf.eet-draft", RiskClass.Change, "Print the previewed EET as a draft without saving it to the result.",
            Saved, [RequestId, Basis("timing.eet-preview with the same arguments"), .. eet, PdfPath()]);
        yield return new("timing.eet", RiskClass.Change, "Save the exact previewed replacement time and its supporting calculation.",
            Saved, [RequestId, Basis("timing.eet-preview with the same arguments"), .. eet]);
        yield return new("timing.return", RiskClass.Change, "Return an on-course or finished racer to the start queue, retaining the original impulses.",
            Saved, [.. run, s_bib, letter, why]);
        yield return new("timing.reorder", RiskClass.Change, "Move a waiting bib before or after another waiting bib, or to the next start.",
            Saved, [.. run, bib, new("place", ParameterKind.Choice, "Position in starting order.") { Required = true, Choices = ["before", "after", "next"] },
            new("other", ParameterKind.WholeNumber, "Other bib for before or after.") { Minimum = 1, Maximum = 99999 }]);
        yield return new("timing.undo", RiskClass.Change, "Reverse a specific timing decision or its whole batch, adding history.",
            Saved, [.. run, why, new("audit", ParameterKind.Text, "Decimal decision ID from timing.history.") { Required = true }]);
        yield return new("timing.history", RiskClass.Read, "Inspect timing decision IDs and sources, newest first.",
            "audit rows with decision details, reasons and undo references.", s_timingCompetition, s_timingRun, s_list, s_limit, s_cursor);
        yield return new("timing.late-entry", RiskClass.Change, "Add a late competitor to the current Run 1 list, preserving existing race evidence.",
            Saved, [.. run, bib, why, new("position", ParameterKind.WholeNumber, "Starting position after those already timed.") { Required = true, Minimum = 1 },
            new("class", ParameterKind.Text, "Saved class label, if the race has classes."),
            new("jury", ParameterKind.Text, "Jury decision reference."),
            new("missing_points", ParameterKind.YesNo, "Explicitly acknowledge missing points on the draw edition."),
            new("competitor", ParameterKind.Text, "Saved competitor ID. For a new person give their details instead."),
            new("surname", ParameterKind.Text, "Surname."), new("first_name", ParameterKind.Text, "First name."),
            new("year", ParameterKind.WholeNumber, "Birth year.") { Minimum = 1850 },
            new("code", ParameterKind.Text, "Federation code."), new("nation", ParameterKind.Text, "Three-letter nation."),
            new("club", ParameterKind.Text, "Club name or the exact Club alias supplied by the app."),
            new("club_name", ParameterKind.Text, "Explicit real name beginning with Club, supplied directly by the operator. Omit club."),
            new("gender", ParameterKind.Choice, "Competitor gender.") { Choices = ["Female", "Male", "Other"] }]);
        yield return new("timing.set-aside", RiskClass.Approval, "Keep training input in the previous list and create a fresh revision. Leave Timing first.",
            Saved, run);
        yield return new("timing.ignore-warning", RiskClass.Change, "Ignore the current B Clock warnings. A timing and later warnings are unchanged.",
            Saved, [RequestId, Basis("timing.clocks for this run"), s_competition, s_run, s_list with { Required = true },
            new("warnings", ParameterKind.Text, "The current context.warnings.key from timing.clocks.") { Required = true }]);
        yield return new("timing.open", RiskClass.Change, "Open the saved run in Timing. The same rules as opening Timing in the window apply, including HOLD.",
            Saved, run);
        yield return new("timing.start", RiskClass.Change, "Start receiving on the visible run with the saved devices. All positions start on HOLD.",
            Saved, run);
        yield return new("timing.stop", RiskClass.Change, "Drain and disconnect all clocks. Only the operator can stop with competitors on course.",
            Saved, run);
        yield return new("timing.hold", RiskClass.Change, "Keep incoming impulses at this position unassigned.", Saved, [.. run, position]);
        yield return new("timing.resume", RiskClass.Change, "Release HOLD for this position.", Saved, [.. run, position]);
        yield return new("timing.expect", RiskClass.Change, "Expect a waiting bib or forerunner at a resumed position.",
            Saved, [.. run, position, s_bib, letter]);
        yield return new("timing.clear", RiskClass.Change, "Clear the armed start and finish bibs without releasing HOLD.", Saved, run);
        yield return new("timing.follow", RiskClass.Change, "Follow or stop following the race queues automatically.", Saved, [.. run, enabled]);
        yield return new("timing.retry-storage", RiskClass.Change, "Retry saving queued input without reconnecting any device. Works after A stops.",
            Saved, RequestId, Basis("app.status"), role);
        yield return new("timing.reconnect", RiskClass.Change, "Reconnect a clock whose reader has ended. Other clocks keep receiving.", Saved, [.. run, role]);
        yield return new("timing.restart", RiskClass.Change, "Stop and reopen one receiving clock if nobody is on course.", Saved, [.. run, role]);
        yield return new("timing.pulse", RiskClass.Change, "Send one training impulse to a connected simulator. Cannot send to a real device.",
            Saved, [.. run, role, position, time]);
        yield return new("timing.simulation-clock", RiskClass.Change, "Run or pause the visible training clock.", Saved, [.. run, enabled]);
    }
}
