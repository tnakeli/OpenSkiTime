namespace OpenSkiTime.AiControl;

public static partial class CommandCatalogue
{
    private static IEnumerable<ControlCommand> Results()
    {
        const string send = "Operation ID. Use requests.wait for the submission ID, mode and initial counts. An unknown outcome must be checked in OpenSkiTime. Never repeat the upload.";
        var basis = Basis("results.show, results.files or results.penalty for this race");
        var revision = s_revision with { Required = true, Description = "Exact saved XML revision from results.files." };
        var path = new CommandParameter("path", ParameterKind.Text, "Absolute local path ending in .xml.") { Required = true };
        yield return new("results.create", RiskClass.Change, "Create or reuse the immutable XML revision of the completed FIS race.",
            Saved + " Read results.files for its XML revision.", RequestId, basis, s_competition);
        yield return new("results.export", RiskClass.Change, "Export a saved results revision to a new XML file.",
            Saved, RequestId, basis, s_competition, revision, path);
        yield return new("results.replace", RiskClass.Approval, "Replace an existing XML file with a saved results revision.",
            Saved, RequestId, basis, s_competition, revision, path);
        yield return new("results.test", RiskClass.Change, "Send results to FIS in test mode only. A simulation changes the codex on a copy.",
            send, RequestId, basis, s_competition,
            new("scenario", ParameterKind.Choice, "Choose validation or a simulated FIS response.") { Required = true,
                Choices = ["ValidateOnly", "SimulateSuccess", "SimulateNoPermission"] });
        yield return new("results.send", RiskClass.Approval, "Send official results to FIS for storage and processing.",
            send, RequestId, basis, s_competition);
        yield return new("fis.submission", RiskClass.Change, "Check a submission ID at FIS without uploading anything.",
            "Operation ID. Use requests.wait then lookups.show for mode and processing counts.", RequestId, Basis("app.status"),
            new("submission", ParameterKind.Text, "FIS submission UUID.") { Required = true });
    }
}
