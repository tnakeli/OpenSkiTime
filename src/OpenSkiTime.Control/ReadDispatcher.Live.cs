using System.Globalization;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.AiControl;

/// <summary>The desktop owns the connected panel, the credentials and the current live projection.</summary>
public sealed record ControlLive(Func<LiveWork, CommandContext, CancellationToken, Task> Apply);
public sealed record LiveWork(Guid Competition, LiveInstruction? Instruction, AnnouncementChange? Announcement = null,
    Func<CommandContext, CancellationToken, Task>? Commit = null);

public sealed partial class ReadDispatcher
{
    internal LiveReview? LiveReview => desktop("live.status").Live;

    private static ReadBasis LiveBasis(ReadBasis basis, Guid? published, LiveReview? panel) =>
        basis with { Evidence = ReadQuery.Digest(new { published, panel }) };

    private async Task<ControlReply> LiveStatusAsync(ReadQuery query, CancellationToken ct)
    {
        if (workspace.IsOpen)
        {
            var series = await workspace.ReadRaceIndexAsync(ct);
            query.Basis = query.Basis with { Series = series.Id, SeriesRevision = series.Revision };
        }
        var state = desktop("live.status");
        var panel = state.Live;
        var published = workspace.Session.Published;
        if (panel?.Series != query.Basis.Series || panel?.Competition != published) { panel = null; }
        query.Basis = LiveBasis(query.Basis, published, panel);
        // No raw settings, credentials, operator text, file paths or panel errors on the public control pipe.
        return query.Answer(new
        {
            published, state.Channels, ready = panel is not null, panel?.PreDraw, panel?.Entries,
            fisCodex = panel?.Fis.Codex, activeFisCodex = panel?.Fis.ActiveCodex,
            radio = panel?.Radio is { } radio ? new
            {
                radio.LocalEnabled, radio.CloudEnabled, radio.BudgetUsd, radio.LlmProvider, radio.LlmModel,
                radio.TtsProvider, radio.TtsModel, radio.Curation, music = radio.MusicFolder.Length > 0, panel.RadioEditing
            } : null
        });
    }

    private ReadBasis AnnouncementBasis(ReadBasis basis, IReadOnlyList<CompetitionAnnouncement> announcements) =>
        basis with { Evidence = ReadQuery.Digest(new { announcements, panel = LiveReview }) };

    private static ControlException PanelUnavailable() => new(ControlErrors.Blocked,
        "Open Live for this competition and check live.status before continuing.");

    private static void CheckDestinations(LiveReview panel)
    {
        if (new[] { panel.Local, panel.Cloud, panel.Fis }.Any(x => x.Publishing && x.ActiveAddress is null))
        { throw new ControlException(ControlErrors.Blocked, "Check the active channel addresses in Live before publishing."); }
    }

    internal static string Addresses(LiveReview panel)
    {
        static string Channel(string name, LiveBinding binding) =>
            $"{name} · {binding.ActiveAddress ?? binding.Address ?? "unavailable"}" +
            (binding.ActiveCodex is { } codex ? $" · codex {codex}" : "");
        return string.Join("\n", Channel("Local", panel.Local), Channel("Cloud", panel.Cloud), Channel("FIS", panel.Fis));
    }

    internal PreparedChange ReviewDocument(PreparedChange change, ControlLive? live)
    {
        var panel = LiveReview;
        if (panel is null && workspace.Session.Published is null) { return change; }
        if (panel is null || panel.Series != change.Target.SeriesId || panel.Competition != workspace.Session.Published || live is null)
        { throw PanelUnavailable(); }
        CheckDestinations(panel);
        var work = new LiveWork(panel.Competition, new(panel, LiveAction.Check), Commit: change.Save);
        return change with
        {
            Preview = change.Preview + $"\nLocal · {panel.Local.ActiveAddress ?? panel.Local.Address}\nCloud · {panel.Cloud.ActiveAddress ?? panel.Cloud.Address}",
            Fingerprint = ReadQuery.Digest(new { change.Fingerprint, panel }), ViaPanel = true,
            Save = (context, token) => live.Apply(work, context, token)
        };
    }

    internal async Task<PreparedChange> PrepareLiveAsync(Guid instance, ControlCommand command, CommandArguments args,
        ControlLive? live, CancellationToken ct)
    {
        if (live is null) { throw PanelUnavailable(); }
        var generation = workspace.Session.Generation;
        var series = await workspace.ReadRaceIndexAsync(ct);
        var name = args.Text("competition")!;
        var race = ReadQuery.Resolve(series, name);
        var panel = LiveReview;
        var published = workspace.Session.Published;
        var target = new CommandTarget(generation, series.Id, race.Id);
        var basis = new ReadBasis(instance, generation, series.Id, series.Revision);
        var heading = $"{series.Values.Name} · {race.Values.ShortLabel} · {race.Id}";
        if (command.Area == "announcements")
        {
            var saved = await workspace.ReadRaceAsync(race.Id, RaceParts.Announcements, ct);
            if (saved.Series.Revision != series.Revision || saved.Series.Id != series.Id ||
                ReadQuery.Resolve(saved.Series, name).Id != race.Id) { throw ReadQuery.Conflict(); }
            basis = AnnouncementBasis(basis with { Competition = race.Id }, saved.Announcements);
            if (ReadQuery.Digest(basis) != args.Text("basis") || panel != LiveReview) { throw ReadQuery.Conflict(); }
            if (panel is null || panel.Series != series.Id || panel.Competition != race.Id || published != race.Id ||
                !(panel.Local.Publishing || panel.Cloud.Publishing || panel.Fis.Publishing)) { throw PanelUnavailable(); }
            if (command.Name == "announcements.post") { CheckDestinations(panel); }
            var change = Announcement(command.Name, args, saved.Announcements);
            var review = string.Join("\n", saved.Announcements.Where(x => change.Id is null || change.Id == x.Id)
                .Select(x => $"{x.Id} · {x.Text}"));
            return Plan($"Announcements · {change.Action}", $"{heading}\n{Addresses(panel)}\n{change.Text ?? review}",
                new(race.Id, new(panel, LiveAction.Check), change));
        }
        basis = LiveBasis(basis, published, panel);
        if (ReadQuery.Digest(basis) != args.Text("basis")) { throw ReadQuery.Conflict(); }
        if (command.Name == "live.open")
        {
            if (panel is not null && panel.Competition != race.Id && (panel.Local.Publishing || panel.Cloud.Publishing || panel.Fis.Publishing))
            { throw new ControlException(ControlErrors.Blocked, "Stop the current channels before choosing another race from Live."); }
            return Plan("Open Live", heading, new(race.Id, null));
        }
        if (panel is null || panel.Competition != race.Id || panel.Series != series.Id || published != race.Id)
        { throw PanelUnavailable(); }
        if (command.Name is "live.radio" or "live.entries") { CheckDestinations(panel); }

        if (command.Name is "live.entries" or "live.hide-entries")
        {
            if (!panel.PreDraw) { throw new ControlException(ControlErrors.Blocked, "Use entry visibility only before the draw."); }
            var show = command.Name == "live.entries";
            return Plan(show ? "Publish entries" : "Withdraw entries",
                $"{heading}\nLocal · {panel.Local.ActiveAddress ?? panel.Local.Address}\nCloud · {panel.Cloud.ActiveAddress ?? panel.Cloud.Address}",
                new(race.Id, new(panel, LiveAction.Entries, Entries: show)));
        }
        if (command.Name == "live.radio")
        {
            if (panel.RadioEditing) { throw new ControlException(ControlErrors.Blocked, "Finish the radio edits in the Live panel."); }
            var radio = Radio(args, panel.Radio);
            var detail = $"{heading}\n{Addresses(panel)}\n{RadioDetails(radio)}\nVoices · {radio.VoiceA} / {radio.VoiceB} · curation {radio.Curation}";
            if (radio.EventContext != panel.Radio.EventContext) { detail += $"\nContext · {radio.EventContext}"; }
            if (radio.CurationNotes != panel.Radio.CurationNotes) { detail += $"\nNotes · {radio.CurationNotes}"; }
            if (radio.Lexicon != panel.Radio.Lexicon) { detail += $"\nPronunciations · {radio.Lexicon}"; }
            return Plan("Save race radio settings", detail,
                new(race.Id, new(panel, LiveAction.Radio, Radio: radio)));
        }
        var kind = args.Text("channel") switch
        {
            "Local" => PublisherKind.Local, "Cloud" => PublisherKind.Cloud, "FIS" => PublisherKind.FisHttps,
            _ => throw CommandArguments.Invalid("Choose Local, Cloud or FIS.")
        };
        var action = command.Name switch
        {
            "live.start" => LiveAction.Start, "live.stop" => LiveAction.Stop, "live.refresh" => LiveAction.Refresh,
            "live.delete" => LiveAction.Delete, "live.delete-all" => LiveAction.DeleteAll,
            _ => throw CommandArguments.Invalid("Unknown Live action.")
        };
        var destination = panel.Binding(kind);
        var start = action == LiveAction.Start;
        var endpoint = start ? destination.Address : destination.ActiveAddress;
        if (endpoint is null || action == LiveAction.Refresh && !destination.Publishing ||
            action is LiveAction.Delete or LiveAction.DeleteAll && destination.Session is null)
        { throw new ControlException(ControlErrors.Blocked, "Check the configured address and active channel in Live."); }
        var scope = $"{heading}\n{args.Text("channel")} · {endpoint}";
        if (start || action == LiveAction.Refresh) { scope += $"\nTime zone · {panel.TimeZone}"; }
        if (kind == PublisherKind.FisHttps)
        {
            var codex = start ? destination.Codex : destination.ActiveCodex;
            if (start && (race.Values.RaceType != RaceType.Fis || panel.PreDraw || codex is null))
            { throw new ControlException(ControlErrors.Blocked, "Select a FIS run and check its codex in the Live panel."); }
            scope += $"\nOfficial FIS feed for this competition only · codex {codex}";
        }
        else if (start)
        {
            scope += $"\nFollow this series · results, announcements and selected documents · pre-draw entries {(panel.Entries ? "on" : "off")}";
            scope += panel.Radio.Enabled(kind) ? $"\nRadio for this competition · {RadioDetails(panel.Radio)}" : "\nRadio off";
        }
        else if (action is LiveAction.Delete or LiveAction.DeleteAll)
        { scope += $"\nRemove session {destination.Session} with all results and documents."; }
        var plan = Plan($"{action} · {args.Text("channel")}", scope, new(race.Id, new(panel, action, kind)));
        // Local is restricted to loopback HTTP. Starting commentary can also start paid external services.
        return start && kind == PublisherKind.Local && !panel.Radio.LocalEnabled ? plan with { Risk = RiskClass.Change } : plan;

        PreparedChange Plan(string title, string preview, LiveWork work) =>
            new(target, command.Risk, title, preview, ReadQuery.Digest(new { basis, command.Name, work.Instruction }),
                new(EditorKind.Live, Competition: race.Id), (context, token) => live.Apply(work, context, token)) { ViaPanel = true };
    }

    private AnnouncementChange Announcement(string command, CommandArguments args, IReadOnlyList<CompetitionAnnouncement> active)
    {
        var operation = command switch
        {
            "announcements.post" => AnnouncementAction.Post, "announcements.clear" => AnnouncementAction.Clear,
            "announcements.clear-all" => AnnouncementAction.ClearAll, _ => throw CommandArguments.Invalid("Unknown announcement action.")
        };
        var text = args.Text("text");
        long? id = null;
        if (operation == AnnouncementAction.Post && (!AnnouncementRules.IsValidText(text) || active.Count >= AnnouncementRules.MaxActive))
        { throw CommandArguments.Invalid("Use one line of up to 250 characters with at most ten active announcements."); }
        if (operation == AnnouncementAction.Clear)
        {
            if (!long.TryParse(args.Text("announcement"), NumberStyles.None, CultureInfo.InvariantCulture, out var selected) ||
                active.All(x => x.Id != selected)) { throw CommandArguments.Invalid("Choose an active announcement ID."); }
            id = selected;
        }
        return new(operation, workspace.Session.Operator, workspace.Environment.Clock.GetUtcNow(), text, id)
        { ExpectedActive = active.Select(x => x.Id).ToArray() };
    }

    private static string RadioDetails(RadioConfiguration radio) => FormattableString.Invariant(
        $"Local {radio.LocalEnabled} · Cloud {radio.CloudEnabled} · budget USD {radio.BudgetUsd} · {radio.LlmProvider}/{radio.LlmModel} · {radio.TtsProvider}/{radio.TtsModel} · music {(radio.MusicFolder.Length == 0 ? "off" : radio.MusicFolder)}");

    private RadioConfiguration Radio(CommandArguments args, RadioConfiguration saved)
    {
        var budget = saved.BudgetUsd;
        if (args.Text("budget") is { } text && !decimal.TryParse(text, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out budget))
        { throw CommandArguments.Invalid("Give the radio budget in USD using a decimal point."); }
        var configuration = saved with
        {
            LocalEnabled = args.Flag("local") ?? saved.LocalEnabled, CloudEnabled = args.Flag("cloud") ?? saved.CloudEnabled,
            BudgetUsd = budget, Curation = args.Flag("curation") ?? saved.Curation,
            LlmProvider = args.Text("llm") ?? saved.LlmProvider, LlmModel = args.Text("llm_model") ?? saved.LlmModel,
            TtsProvider = args.Text("tts") ?? saved.TtsProvider,
            TtsModel = args.Text("tts_model") ?? (args.Text("tts") is { } tts && tts != saved.TtsProvider ? "" : saved.TtsModel),
            VoiceA = args.Text("voice_a") ?? saved.VoiceA, VoiceB = args.Text("voice_b") ?? saved.VoiceB,
            EventContext = args.Text("context") ?? saved.EventContext, CurationNotes = args.Text("notes") ?? saved.CurationNotes,
            Lexicon = args.Text("lexicon")?.Replace("\\n", "\n", StringComparison.Ordinal) ?? saved.Lexicon,
            MusicFolder = args.Text("music") switch { null => saved.MusicFolder, "remove" => "", var folder => Files.CheckMusicFolder(folder) }
        };
        if (configuration.LlmProvider != saved.LlmProvider && args.Text("llm_model") is null)
        { throw CommandArguments.Invalid("Give the commentary model when changing provider."); }
        try { configuration.Validate(); configuration.ValidateModels(); }
        catch (LiveValidationException ex) { throw CommandArguments.Invalid(ex.Message); }
        return configuration;
    }
}
