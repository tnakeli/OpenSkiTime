namespace OpenSkiTime.AiControl;

public static partial class CommandCatalogue
{
    private static IEnumerable<ControlCommand> Reports()
    {
        var basis = Basis("report.missing for this race");
        var bib = s_bib with { Required = true };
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
