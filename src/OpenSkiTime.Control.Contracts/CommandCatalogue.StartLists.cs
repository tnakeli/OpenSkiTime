namespace OpenSkiTime.AiControl;

public static partial class CommandCatalogue
{
    private static IEnumerable<ControlCommand> StartLists()
    {
        CommandParameter first = new("first_bib", ParameterKind.WholeNumber, "First bib of Run 1.") { Minimum = 1, Maximum = 99999 };
        CommandParameter skip = new("skip", ParameterKind.Text, "Skipped bibs, e.g. 13,27,40-42. Use none to clear.");
        CommandParameter block = new("block", ParameterKind.WholeNumber, "Redraw only this numbered saved Club block.") { Minimum = 1 };
        CommandParameter field = new("field", ParameterKind.Choice, "Separate Club field. Omit for all entrants or FIS.") { Choices = ["Male", "Female"] };
        CommandParameter[] options =
        [
            s_competition, s_run, field, first, skip,
            new("first_group", ParameterKind.WholeNumber, "Run 1 FIS first group size.") { Minimum = 1, Maximum = 15 },
            new("reverse", ParameterKind.WholeNumber, "Run 2 FIS reversal, 15 or 30.") { Minimum = 15, Maximum = 30 },
            new("blocks", ParameterKind.Text, "Ordered Club blocks as a JSON array with classes and options. See the start list guide."),
            new("results_path", ParameterKind.Text, "Absolute local TSV path for external Bib, Time and optional Status when no timing exists.")
        ];
        var preview = Basis("startlists.preview with the same options");
        yield return new("startlists.preview", RiskClass.Read,
            "Validate the run settings and show draw inputs or the proposed later order. Never draws a seed.",
            "entrants, settings, lost moves and the command to use.", [.. options, block, s_limit, s_cursor]);
        yield return new("startlists.prepare", RiskClass.Change, "Draw a new list or prepare a later run without dropping moves.",
            Saved, [RequestId, preview, .. options]);
        yield return new("startlists.redraw", RiskClass.Approval, "Redraw Run 1 or recreate a later list that drops manual moves.",
            Saved, [RequestId, preview, .. options]);
        yield return new("startlists.block", RiskClass.Approval, "Redraw one saved Club block, retaining the other blocks' draw seeds.",
            Saved, RequestId, preview, s_competition, s_run, field, block with { Required = true });
        var list = s_list with { Required = true };
        yield return new("startlists.move", RiskClass.Change, "Move a starter, keeping their bib and recording the reason and Jury reference.",
            Saved, RequestId, Basis("startlists.show"), s_competition, s_run, list, s_bib with { Required = true },
            new("position", ParameterKind.WholeNumber, "New start position.") { Required = true, Minimum = 1 },
            new("reason", ParameterKind.Text, "Reason for the move.") { Required = true },
            new("jury", ParameterKind.Text, "Jury decision reference, required in runs 1 and 2."));
        yield return new("startlists.bibs", RiskClass.Change, "Number the Run 1 starters in the current order.",
            Saved, RequestId, Basis("startlists.show"), s_competition, s_run, list, first with { Required = true }, skip);
    }
}
