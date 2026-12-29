namespace OpenSkiTime.AiControl;

public static partial class CommandCatalogue
{
    private static IEnumerable<ControlCommand> LiveChanges()
    {
        const string result = "Local request recorded. Check live.status for the worker and server state.";
        var basis = Basis("live.status");
        var channel = new CommandParameter("channel", ParameterKind.Choice, "Choose an operator-configured channel.")
            { Required = true, Choices = ["Local", "Cloud", "FIS"] };
        var web = channel with { Choices = ["Local", "Cloud"] };
        yield return new("live.open", RiskClass.Change, "Open the Live panel for a pre-draw race or the competition open in Timing.",
            result, RequestId, basis, s_competition);
        yield return new("live.start", RiskClass.Approval, "Local starts without approval when radio is off. Local with radio, Cloud and FIS ask by default. Local and Cloud follow the series. FIS covers this competition only.",
            result, RequestId, basis, s_competition, channel);
        yield return new("live.stop", RiskClass.Change, "Stop a channel. Its existing public page may remain available.",
            result, RequestId, basis, s_competition, channel);
        yield return new("live.refresh", RiskClass.Change, "Refresh a running channel within its existing publication scope.",
            result, RequestId, basis, s_competition, channel);
        yield return new("live.delete", RiskClass.Approval, "Remove the current public session and its data.",
            result, RequestId, basis, s_competition, web);
        yield return new("live.delete-all", RiskClass.Approval, "Delete all data in this public session, including documents and results.",
            result, RequestId, basis, s_competition, web);
        yield return new("live.entries", RiskClass.Approval, "Publish the pre-draw entry list on Local and Cloud.",
            result, RequestId, basis, s_competition);
        yield return new("live.hide-entries", RiskClass.Change, "Withdraw the pre-draw entry list.",
            result, RequestId, basis, s_competition);
        yield return new("live.radio", RiskClass.Approval, "Save this competition's race radio settings. Provider credentials and service region stay in the application.",
            result, RequestId, basis, s_competition,
            new("local", ParameterKind.YesNo, "Enable commentary on Local."),
            new("cloud", ParameterKind.YesNo, "Enable commentary on Cloud."),
            new("budget", ParameterKind.Text, "Competition budget in USD, 0 to 1000. Use a decimal point."),
            new("llm", ParameterKind.Choice, "Commentary provider.") { Choices = ["openai", "gemini", "simulation"] },
            new("llm_model", ParameterKind.Text, "Commentary model from the panel's price list."),
            new("tts", ParameterKind.Choice, "Voice provider.") { Choices = ["azure", "google", "google-gemini", "elevenlabs", "openai", "simulation"] },
            new("tts_model", ParameterKind.Text, "Speech model from the panel."),
            new("voice_a", ParameterKind.Text, "First voice name or ID."),
            new("voice_b", ParameterKind.Text, "Second voice name or ID."),
            new("curation", ParameterKind.YesNo, "Use curation."),
            new("context", ParameterKind.Text, "Event context, up to 2000 characters."),
            new("notes", ParameterKind.Text, "Curation notes, up to 1000 characters."),
            new("lexicon", ParameterKind.Text, "Pronunciations, separate lines with a literal backslash and n."),
            new("music", ParameterKind.Text, "Absolute local folder of authorized MP3 files, or remove. Omit to keep the operator's choice."));
        var posts = Basis("announcements.list for this competition");
        yield return new("announcements.post", RiskClass.Approval, "Publish an announcement for the selected race.",
            Saved, RequestId, posts, s_competition, new("text", ParameterKind.Text, "One line of up to 250 characters.") { Required = true });
        yield return new("announcements.clear", RiskClass.Change, "Withdraw one active announcement, preserving its history.",
            Saved, RequestId, posts, s_competition, new("announcement", ParameterKind.Text, "ID from announcements.list.") { Required = true });
        yield return new("announcements.clear-all", RiskClass.Approval, "Withdraw all reviewed announcements for the race.",
            Saved, RequestId, posts, s_competition);
    }
}
