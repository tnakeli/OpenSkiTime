namespace OpenSkiTime.AiControl;

public static partial class CommandCatalogue
{
    private static CommandParameter PdfPath() => new("path", ParameterKind.Text, "Absolute local path of a new PDF file.") { Required = true };

    private static IEnumerable<ControlCommand> Pdfs()
    {
        var basis = Basis("pdf.status for the same scope");
        var scope = s_competition with { Required = false, Description = "Competition from pdf.status. Omit for series scope." };
        var id = new CommandParameter("report", ParameterKind.Text, "Report ID from pdf.status.") { Required = true };
        var title = new CommandParameter("title", ParameterKind.Text, "Document title, up to 100 characters.") { Required = true };
        var source = PdfPath() with { Description = "Existing local PDF up to 10 MiB." };
        static CommandParameter Margin(string name) => new(name, ParameterKind.Text, "Margin in millimetres, 5 to 80. Use a decimal point.");
        CommandParameter[] profile = [Margin("top"), Margin("bottom"), Margin("left"), Margin("right"),
            new("show_codes", ParameterKind.YesNo, "Print competitor codes also on non-FIS reports."),
            new("background", ParameterKind.Text, "Absolute path of a local A4 PDF up to 20 MB, or remove. Omit to keep the current background.")];
        yield return new("pdf.profile", RiskClass.Change, "Save the A4 print settings. Omitted values stay as they are.",
            Saved, [RequestId, basis, .. profile]);
        yield return new("pdf.preview", RiskClass.Change, "Write a preview of the proposed print settings without saving them.",
            Saved, [RequestId, basis, .. profile, PdfPath()]);
        yield return new("pdf.add", RiskClass.Change, "Embed a custom document. It starts off Live.",
            Saved, RequestId, basis, scope, title, source);
        yield return new("pdf.replace", RiskClass.Approval, "Replace an embedded document and withdraw it from Live.",
            Saved, RequestId, basis, scope, id, source);
        yield return new("pdf.rename", RiskClass.Change, "Rename an embedded document. If public, its title changes on Live too.",
            Saved, RequestId, basis, scope, id, title);
        yield return new("pdf.remove", RiskClass.Approval, "Remove an embedded document and its Live selection.",
            Saved, RequestId, basis, scope, id);
        yield return new("pdf.generate", RiskClass.Change, "Generate one new report beside the event. For all, repeat for each eligible report using fresh pdf.status.",
            Saved, RequestId, basis, scope, id);
        yield return new("pdf.regenerate", RiskClass.Approval, "Replace the reviewed PDF Factory output with a fresh report.",
            Saved, RequestId, basis, scope, id);
        yield return new("pdf.forerunners", RiskClass.Change, "Write the recorded forerunner times of every run to a new PDF.",
            Saved, RequestId, basis, s_competition, PdfPath());
        yield return new("pdf.eet", RiskClass.Change, "Write the EET currently assigned to the competitor to a new PDF.",
            Saved, RequestId, Basis("timing.state for this run"), s_competition, s_run, s_list with { Required = true },
            s_bib with { Required = true }, new("position", ParameterKind.Choice, "Position with a saved EET.")
                { Required = true, Choices = ["start", "finish"] }, PdfPath());
        yield return new("live.publish", RiskClass.Approval, "Select a report or embedded document for automatic Local and Cloud publication, including later report generations.",
            Saved, RequestId, basis, scope, id);
        yield return new("live.withdraw", RiskClass.Change, "Withdraw a document from Local and Cloud publication.",
            Saved, RequestId, basis, scope, id);
    }
}
