namespace OpenSkiTime.AiControl;

public static partial class CommandCatalogue
{
    private static IEnumerable<ControlCommand> Reports()
    {
        yield return new("report.settings", RiskClass.Read, "Inspect saved timing report defaults on this computer.",
            "Equipment, connections, officials and whether their contact details are filled in.");
        yield return new("report.homologations", RiskClass.Change, "Refresh the FIS timing equipment catalogue on this computer.",
            "Operation ID. Use requests.wait and lookups.show for model numbers, categories and validity.", RequestId, Basis("app.status"));
        yield return new("report.configure", RiskClass.Change, "Edit a saved timing report default on this computer. Use report.refresh to bring settings into a draft.",
            Saved, RequestId, Basis("report.settings"),
            new("row", ParameterKind.Choice, "Equipment, person or connection.") { Required = true, Choices = ["TimerA", "TimerB",
                "StartDevice", "StartClock", "FinishCellsA", "FinishCellsB", "TimerStartA", "TimerStartB", "ChiefOfTiming", "Timekeeper",
                "ConnectionA", "ConnectionB", "Voice"] },
            new("field", ParameterKind.Choice, "Field to change. Omit for a connection, a catalogue selection or clearing an equipment row.")
            { Choices = ["Brand", "Model", "Serial", "Homologation", "FirstName", "LastName", "Nation", "Email", "Phone", "Company", "Number"] },
            new("value", ParameterKind.Text, "New value. Connections use Cable, Radio, LAN, WLAN, Mobile, USB or Other."),
            new("clear", ParameterKind.YesNo, "Explicitly clear a field or an entire equipment row."),
            new("operation", ParameterKind.Text, "Completed report.homologations lookup."),
            new("item", ParameterKind.WholeNumber, "Catalogue row from lookups.show. Keeps the serial number.") { Minimum = 1 });
        var basis = Basis("report.missing for this race");
        var bib = s_bib with { Required = true };
        var role = new CommandParameter("role", ParameterKind.Choice, "Clock being read.") { Required = true, Choices = ["B", "HandStart", "HandFinish"] };
        var tolerance = new CommandParameter("tolerance_ms", ParameterKind.WholeNumber, "Maximum difference from A in milliseconds. Defaults to 1000 for B and 2000 for hand time.")
            { Minimum = 1, Maximum = 60000 };
        const string preview = "Operation ID. Use requests.wait then lookups.show to inspect matches before report.apply.";
        var operation = new CommandParameter("operation", ParameterKind.Text, "Operation ID of the temporary read.") { Required = true };
        yield return new("report.receipt", RiskClass.Change, "Read one receipt image locally without saving it or accepting any times.",
            preview, RequestId, basis, s_competition, s_run, role, tolerance,
            new("path", ParameterKind.Text, "Absolute local path to a PNG, JPEG, BMP or TIFF image up to 20 MB.") { Required = true });
        yield return new("report.device", RiskClass.Change, "Read a device temporarily for up to 90 seconds without changing capture settings. Stop early with report.stop.",
            preview, RequestId, basis, s_competition, s_run, role, tolerance,
            new("source", ParameterKind.Choice, "Device or raw timing file.") { Required = true, Choices = ["TimyUsb", "Mt1Serial", "AlgeResults", "ReplayFile"] },
            new("date", ParameterKind.Date, "Device date. Defaults to the race day."),
            new("channel", ParameterKind.WholeNumber, "Start or hand channel, default 0.") { Minimum = 0, Maximum = 8 },
            new("finish_channel", ParameterKind.WholeNumber, "B finish channel, default 1.") { Minimum = 0, Maximum = 8 },
            new("usb_id", ParameterKind.Text, "Timy ID from devices.list."),
            new("port", ParameterKind.Text, "MT1 COM port."), new("baud_rate", ParameterKind.WholeNumber, "MT1 baud rate, default 38400."),
            new("account_from", ParameterKind.Text, "Role with a saved ALGE Results account from devices.list."),
            new("device_id", ParameterKind.Text, "Start or hand device ID from devices.fetch."),
            new("finish_device", ParameterKind.Text, "Optional separate ALGE Results finish device ID."),
            new("path", ParameterKind.Text, "Absolute local path to raw ALGE ASCII."));
        yield return new("report.stop", RiskClass.Change, "Finish a one-time report device read and match its observations.", Saved,
            RequestId, Basis("app.status"), operation);
        yield return new("report.apply", RiskClass.Change, "Apply only the selected evidence matches to the unchanged draft, without confirming them.",
            Saved, RequestId, basis, s_competition, operation,
            new("items", ParameterKind.Text, "Comma-separated match numbers from lookups.show, including any replacements.") { Required = true });
        var clear = new CommandParameter("clear", ParameterKind.YesNo, "Explicitly remove the selected value.");
        yield return new("report.refresh", RiskClass.Change, "Refresh the draft from saved A timing, supporting clocks, race details and local report settings.",
            Saved, RequestId, basis, s_competition);
        yield return new("report.time", RiskClass.Change, "Enter or clear a B, hand or synchronization time. A client entry is always unconfirmed.",
            Saved, RequestId, basis, s_competition,
            new("field", ParameterKind.Choice, "Specify run and bib only for B or hand sample times.") { Required = true,
                Choices = ["BStart", "BFinish", "HandStart", "HandFinish", "Sync", "HandSync", "SyncCheckA", "SyncCheckB", "SyncCheckAStart", "SyncCheckBStart"] },
            s_run with { Required = false }, s_bib, new("time", ParameterKind.Text, "HH:mm:ss with up to seven decimals. Omit only with clear."), clear);
        yield return new("report.edit", RiskClass.Change, "Set the timing level or edit a run comment.", Saved,
            RequestId, basis, s_competition, new("level", ParameterKind.WholeNumber, "FIS timing level.") { Minimum = 0, Maximum = 4 },
            s_run with { Required = false }, new("comment", ParameterKind.Text, "Comment for the given run."), clear);
        yield return new("report.replacement", RiskClass.Change, "Explain or remove a replacement for a missed A time.", Saved,
            RequestId, basis, s_competition, s_run, bib, new("reason", ParameterKind.Text, "Why A was missed."),
            new("source", ParameterKind.Choice, "Replacement used.") { Choices = ["System B", "Manual"] }, clear);
        const string review = "The operator must verify the exact times and certify the report in OpenSkiTime.";
        const string send = "Operation ID. Use requests.wait for the submission. Check unknown outcomes in OpenSkiTime before any new send.";
        yield return new("report.create", RiskClass.ApprovalAlways, "Create timing report XML. " + review,
            Saved + " Read report.files for its XML revision.", RequestId, basis, s_competition);
        yield return new("report.test", RiskClass.ApprovalAlways, "Create and test the timing report at FIS in test mode only. " + review,
            send, RequestId, basis, s_competition, new("scenario", ParameterKind.Choice, "Validation or simulated response.") { Required = true,
                Choices = ["ValidateOnly", "SimulateSuccess", "SimulateNoPermission"] });
        yield return new("report.send", RiskClass.ApprovalAlways, "Create and send the official timing report to FIS. " + review,
            send, RequestId, basis, s_competition);
        var revision = s_revision with { Required = true, Description = "XML revision of the current certified draft from report.files." };
        var path = new CommandParameter("path", ParameterKind.Text, "Absolute local path ending in .xml.") { Required = true };
        yield return new("report.export", RiskClass.ApprovalAlways, "Export a certified timing report to a new XML file.",
            Saved, RequestId, basis, s_competition, revision, path);
        yield return new("report.replace", RiskClass.ApprovalAlways, "Replace an existing XML file with a certified timing report.",
            Saved, RequestId, basis, s_competition, revision, path);
    }
}
