namespace OpenSkiTime.AiControl;

public enum ControlView
{
    Series, Competitions, Competitors, RaceSetup, Results, TimingReport, PdfFactory, AuditTrail,
    Settings, TimingDevices, TimingReportSettings, StartLists, RunInput
}

public static partial class CommandCatalogue
{
    private static CommandParameter RequestId => new("request_id", ParameterKind.Text,
        "New UUID per action. Repeat the same ID and arguments only to check the original outcome.") { Required = true };
    private static CommandParameter Basis(string source) => new("basis", ParameterKind.Text,
        $"Exact basis token from {source} in this application instance.") { Required = true };
    private const string Saved = "saved revision as a string, or an approval or error with the request ID.";

    private static IEnumerable<ControlCommand> Preparation()
    {
        yield return new("requests.wait", RiskClass.Read, "Check a change or wait for a lookup or operator decision in OpenSkiTime.",
            Saved, RequestId with { Description = "The original request UUID." },
            new("seconds", ParameterKind.WholeNumber, "Seconds to wait. Omit for an immediate check.") { Minimum = 0, Maximum = 40 });

        CommandParameter operation = new("operation", ParameterKind.Text, "Operation UUID of the lookup in this window.") { Required = true };
        CommandParameter item = new("item", ParameterKind.WholeNumber, "Item number from lookups.show.") { Required = true, Minimum = 1 };
        const string started = "operation ID, state and expiry. Use requests.wait, then lookups.show.";
        yield return new("lookups.show", RiskClass.Read, "Inspect a lookup in this window without contacting the service.",
            "running state or numbered rows with a page cursor.", operation, s_limit, s_cursor);
        yield return new("weather.places", RiskClass.Change, "Search Open-Meteo online for a location.", started,
            RequestId, Basis("app.status"), new("location", ParameterKind.Text, "Location to search for.") { Required = true });
        yield return new("weather.hours", RiskClass.Change, "Fetch an hourly forecast from Open-Meteo for one of the returned locations.",
            started, RequestId, Basis("lookups.show"), operation, item, new("date", ParameterKind.Date, "Forecast day. Defaults to today."));
        yield return new("weather.apply", RiskClass.Change, "Apply a forecast hour without replacing manual measurements.", Saved,
            RequestId, Basis("raceinfo.show"), s_competition, s_run, operation, item);

        yield return new("app.navigate", RiskClass.Change, "Show a view while Timing is closed and the operator is not editing.", Saved,
            RequestId, Basis("app.status"),
            new("view", ParameterKind.Choice, "Destination. TimingDevices opens the device signal monitor.") { Required = true, Choices = Enum.GetNames<ControlView>() },
            s_competition with { Required = false, Description = "Required for StartLists and RunInput, optional for Results, TimingReport or PdfFactory." },
            s_run with { Required = false, Description = "Required for StartLists and RunInput only." });

        yield return new("backups.settings", RiskClass.Read, "Check the saved automatic backup settings on this computer.",
            "enabled flag and backup directory.");
        yield return new("backups.configure", RiskClass.Approval, "Change automatic backup settings on this computer.", Saved,
            RequestId, Basis("backups.settings"), new("enabled", ParameterKind.YesNo, "Enable or disable automatic backups."),
            new("directory", ParameterKind.Text, "An existing absolute local folder separate from the event and application."));
        CommandParameter preset = new("name", ParameterKind.Text, "Category set name, up to 80 characters. Omit for Saved rules.");
        yield return new("categories.presets", RiskClass.Read, "List reusable category sets on this computer.",
            "names of the saved sets. Read categories.preset with the chosen name before copying rules.");
        yield return new("categories.preset", RiskClass.Read, "Read one reusable category set on this computer.",
            "saved rules in display order, or an empty list for a new name.", preset);
        yield return new("categories.store", RiskClass.Approval, "Save this event's age classes under a new name or replace that set on this computer.", Saved,
            RequestId, Basis("categories.preset with the same name"), preset);
        yield return new("categories.load", RiskClass.Approval, "Replace this event's age classes with one saved set.", Saved,
            RequestId, Basis("categories.preset with the same name"), preset);
        CommandParameter rulesPath = new("path", ParameterKind.Text, "Absolute local path ending in .ostrules.") { Required = true };
        yield return new("categories.export", RiskClass.Change, "Save this event's category rules to a new .ostrules file.", Saved,
            RequestId, Basis("categories.list"), rulesPath);
        yield return new("categories.replace", RiskClass.Approval, "Replace an existing .ostrules file with this event's category rules.", Saved,
            RequestId, Basis("categories.list"), rulesPath);

        yield return new("series.edit", RiskClass.Change, "Edit event details. Omitted fields keep their saved values.", Saved,
            [RequestId, Basis("series.show"), new("series", ParameterKind.Text, "Event ID from series.show.") { Required = true },
            .. SeriesFields(required: false)]);

        CommandParameter destination = new("path", ParameterKind.Text, "Absolute local path for a new .ost file. Existing files are refused.") { Required = true };
        CommandParameter source = destination with { Description = "Absolute local path of the saved .ost file." };
        CommandParameter series = new("series", ParameterKind.Text, "Open event ID from app.status.") { Required = true };
        yield return new("series.create", RiskClass.Change, "Create and open a new event with its default age classes.", Saved,
            [RequestId, Basis("app.status"), destination, .. SeriesFields(required: true)]);
        yield return new("series.open", RiskClass.Change, "Open a current-format event. Older files require series.upgrade.", Saved,
            RequestId, Basis("app.status"), source);
        yield return new("series.upgrade", RiskClass.Approval, "Back up, upgrade and open an event from an earlier supported version.", Saved,
            RequestId, Basis("app.status"), source);
        yield return new("series.close", RiskClass.Change, "Close the specified event.", Saved, RequestId, Basis("app.status"), series);
        yield return new("series.backup", RiskClass.Change, "Save a portable backup of the open event without overwriting a file.", Saved,
            RequestId, Basis("app.status"), series, destination);

        CommandParameter race = s_competition with { Required = false, Description = "ID, short label or codex of an existing race. Omit to add a race." };
        CommandParameter year = new("season", ParameterKind.WholeNumber, "FIS season year.") { Required = true, Minimum = 1900, Maximum = 2999 };
        yield return new("fis.calendar", RiskClass.Change, "Fetch the alpine calendar using the saved FIS key.", started,
            RequestId, Basis("app.status"), year, new("search", ParameterKind.Text, "Filter by location, event, nation, organizer or codex."));
        yield return new("fis.check", RiskClass.Change, "Check one calendar event online and preview the proposed event and races.", started,
            RequestId, Basis("lookups.show for fis.calendar"), operation, item,
            new("mode", ParameterKind.Choice, "Create a new file or merge with the open event.") { Required = true, Choices = ["Create", "Merge"] },
            new("location", ParameterKind.Text, "Fallback location for Create."), new("organizer", ParameterKind.Text, "Fallback organizer for Create."),
            new("nation", ParameterKind.Text, "Fallback three-letter nation for Create."));
        yield return new("fis.apply", RiskClass.Approval, "Merge the checked calendar preview into the same event.", Saved,
            RequestId, Basis("lookups.show for fis.check in Merge mode"), operation);
        yield return new("fis.create", RiskClass.Change, "Create and open a new event from the checked calendar preview.", Saved,
            RequestId, Basis("lookups.show for fis.check in Create mode"), operation, destination);
        var raceBasis = Basis("competitions.show for edits or competitions.list for additions");
        yield return new("fis.race", RiskClass.Change, "Fetch one FIS race online and preview its competition details.", started,
            RequestId, raceBasis, race, year, new("codex", ParameterKind.Text, "Four-digit FIS codex.") { Required = true });
        yield return new("fis.save", RiskClass.Change, "Save the competition preview from fis.race for the same target.", Saved,
            RequestId, raceBasis, race, operation, item);
        yield return new("fis.courses", RiskClass.Change, "Fetch valid FIS homologations for the competition.", started,
            RequestId, Basis("competitions.show"), s_competition);
        yield return new("fis.course", RiskClass.Change, "Save a selected homologation from fis.courses to the same race.", Saved,
            RequestId, Basis("competitions.show"), s_competition, operation, item);
        yield return new("fissi.preview", RiskClass.Change, "Fetch and compare registrations for every competition with the saved desk.",
            started, RequestId, Basis("series.show"));
        yield return new("fissi.apply", RiskClass.Approval, "Apply the reviewed fissi.fi registration changes, including entry removals.", Saved,
            RequestId, Basis("lookups.show for fissi.preview"), operation,
            new("reviewed", ParameterKind.YesNo, "Confirm review of all races, warnings, matches and removed entries.") { Required = true });
        yield return new("points.download", RiskClass.Change, "Download and validate the FIS points list for a date without replacing the cache.",
            started, RequestId, Basis("app.status"), new("date", ParameterKind.Date, "Effective date.") { Required = true });
        yield return new("points.store", RiskClass.Change, "Save the first FIS list for offline searches.", Saved,
            RequestId, Basis("lookups.show for points.download"), operation);
        yield return new("points.replace", RiskClass.Approval, "Replace the saved local FIS list with the downloaded list.", Saved,
            RequestId, Basis("lookups.show for points.download"), operation);
        yield return new("points.search", RiskClass.Read, "Search the local FIS list offline. Requires access to local files.",
            "list details and up to 40 matches.", new CommandParameter("search", ParameterKind.Text, "Code or name, at least two characters.") { Required = true });
        CommandParameter code = new("code", ParameterKind.Text, "Exact code from points.search to add one new athlete. Omit for a bulk update.");
        yield return new("points.preview", RiskClass.Read, "Preview an addition or updates to all unique saved codes from the offline list.",
            "proposed competitor details, points and counts of skipped duplicates and missing codes.", code, s_limit, s_cursor);
        yield return new("points.add", RiskClass.Change, "Add one new athlete from the offline FIS list.", Saved,
            RequestId, Basis("points.preview for this code"), code with { Required = true });
        yield return new("points.apply", RiskClass.Approval, "Apply the proposed FIS identities and points, retaining general points.", Saved,
            RequestId, Basis("points.preview without a code"),
            new("reviewed", ParameterKind.YesNo, "Confirm review including missing codes and cleared discipline points.") { Required = true });
        yield return new("competitions.save", RiskClass.Change,
            "Add or edit a race. New races require name, label, date, discipline, type and runs. Omitted settings on an existing race stay unchanged.",
            Saved, RequestId, Basis("competitions.show for edits or competitions.list for additions"), race,
            new("name", ParameterKind.Text, "Race name."), new("label", ParameterKind.Text, "Short label."),
            new("date", ParameterKind.Date, "Race date, yyyy-MM-dd."),
            new("discipline", ParameterKind.Choice, "Alpine discipline.") { Choices = ["Slalom", "GiantSlalom", "SuperG", "Downhill", "AlpineCombined", "Other"] },
            new("type", ParameterKind.Choice, "Race rules.") { Choices = ["Fis", "Club"] },
            new("runs", ParameterKind.WholeNumber, "Number of runs.") { Minimum = 1, Maximum = 99 },
            new("codex", ParameterKind.Text, "FIS codex as text, including leading zeroes."),
            new("course", ParameterKind.Text, "Course name."),
            Metres("start_altitude"), Metres("finish_altitude"), Metres("drop"), Metres("length"),
            new("homologation", ParameterKind.Text, "Homologation number."),
            new("season", ParameterKind.WholeNumber, "FIS season year.") { Minimum = 1900, Maximum = 2999 },
            new("location", ParameterKind.Text, "Race location."), new("nation", ParameterKind.Text, "Three-letter race nation."),
            new("category", ParameterKind.Text, "FIS category."), new("field", ParameterKind.Choice, "Race field.") { Choices = ["W", "M", "A"] },
            new("td_surname", ParameterKind.Text, "Technical delegate surname."), new("td_first_name", ParameterKind.Text, "Technical delegate first name."),
            new("td_nation", ParameterKind.Text, "Technical delegate nation."), new("td_number", ParameterKind.Text, "Technical delegate number."),
            new("share_course", ParameterKind.YesNo, "Apply the course and homologation to all races of this discipline."),
            new("share_td", ParameterKind.YesNo, "Apply the technical delegate to all races."));
        yield return new("competitions.remove", RiskClass.Approval, "Remove an existing race.", Saved,
            RequestId, Basis("competitions.show"), s_competition);

        CommandParameter competitor = new("id", ParameterKind.Text, "Competitor ID or alias from competitors.show. Omit to add a new person.");
        yield return new("competitors.save", RiskClass.Change, "Add or edit a competitor and optionally change one race entry. Omitted fields keep their saved values.",
            Saved, RequestId, Basis("competitors.show for edits or series.show for additions"), competitor,
            new("surname", ParameterKind.Text, "Surname."), new("first_name", ParameterKind.Text, "First name."),
            new("year", ParameterKind.WholeNumber, "Birth year.") { Minimum = 1850 },
            new("code", ParameterKind.Text, "Federation code. Changing it clears the old athlete's points."),
            new("nation", ParameterKind.Text, "Three-letter nation."), new("club", ParameterKind.Text, "Club name or the exact Club alias supplied by the app."),
            new("club_name", ParameterKind.Text, "Explicit real name beginning with Club, supplied directly by the operator. Omit club."),
            new("gender", ParameterKind.Choice, "Competitor gender.") { Choices = ["Female", "Male", "Other"] },
            new("clear", ParameterKind.Choice, "Explicitly erase one optional field.") { Choices = ["first_name", "year", "code", "nation", "club", "gender"] },
            s_competition with { Required = false, Description = "Race to enter or withdraw from. Supply entered too." },
            new("entered", ParameterKind.YesNo, "Whether this person participates in the named race."));
        yield return new("competitors.remove", RiskClass.Approval, "Remove a competitor and their entries.", Saved,
            RequestId, Basis("competitors.show"), competitor with { Required = true, Description = "Competitor ID from competitors.find." });

        CommandParameter category = new("id", ParameterKind.Text, "Rule ID from categories.list. Omit to add a rule.");
        yield return new("categories.save", RiskClass.Change, "Add or edit an age class. New rules require a label and both birth years.", Saved,
            RequestId, Basis("categories.list"), category, new("label", ParameterKind.Text, "Category label."),
            new("min_year", ParameterKind.WholeNumber, "Earliest birth year.") { Minimum = 1850 },
            new("max_year", ParameterKind.WholeNumber, "Latest birth year.") { Minimum = 1850 },
            new("gender", ParameterKind.Choice, "Gender restriction.") { Choices = ["Any", "Female", "Male", "Other"] },
            new("order", ParameterKind.WholeNumber, "Display order.") { Minimum = 0 });
        yield return new("categories.remove", RiskClass.Approval, "Remove an age class.", Saved, RequestId, Basis("categories.list"),
            category with { Required = true, Description = "Rule ID from categories.list." });
        yield return new("categories.defaults", RiskClass.Approval, "Replace all age classes with defaults for this season.", Saved,
            RequestId, Basis("categories.list"));

        CommandParameter path = new("path", ParameterKind.Text, "Absolute local path of the UTF-8 .tsv file, at most 1 MiB.") { Required = true };
        CommandParameter bibRace = s_competition with { Required = false, Description = "Race for an unqualified Bib column. Keep this the same as in the preview." };
        CommandParameter review = new("reviewed", ParameterKind.YesNo, "Set true only after reviewing all warnings, uncertain matches and explicit clears.");
        yield return new("import.preview", RiskClass.Read, "Preview a local competitor table against saved entries. Requires change access.",
            "proposed values, changed fields, matches, review notes, warnings and page cursor. A blank cell preserves a saved value. A tilde clears it.",
            path, bibRace, s_limit, s_cursor);
        yield return new("import.add", RiskClass.Change, "Apply a reviewed table containing only new competitors.", Saved,
            RequestId, Basis("import.preview"), path, bibRace, review);
        yield return new("import.apply", RiskClass.Approval, "Apply a reviewed table. Updating only Points for clear matches skips desktop approval.", Saved,
            RequestId, Basis("import.preview"), path, bibRace, review);

        CommandParameter other = new("path", ParameterKind.Text, "Absolute local path of another .ost file. Omit for the open event. Other files require change access.");
        CommandParameter part = new("part", ParameterKind.Choice, "Group of settings to copy.")
        { Required = true, Choices = ["CourseAndDelegate", "Organization", "Runs", "CategoryRules"] };
        CommandParameter from = new("source_id", ParameterKind.Text, "Source race ID from copy.sources. Omit for CategoryRules.");
        var target = s_competition with { Required = false, Description = "Destination race in the open event. Omit for CategoryRules." };
        yield return new("copy.sources", RiskClass.Read, "List races available for copying.",
            "source event name, category count and races with IDs.", other, s_limit, s_cursor);
        var sourceFile = other with { Description = "Absolute local .ost path or, for CategoryRules, a .ostrules path. Omit for the open event. Other files require change access." };
        yield return new("copy.preview", RiskClass.Read, "Preview changes from another race or a category rules file.",
            "each changed field with its current and proposed values.", part, sourceFile, from, target, s_limit, s_cursor);
        yield return new("copy.apply", RiskClass.Approval, "Apply exactly one previewed group of settings to the open event.", Saved,
            RequestId, Basis("copy.preview"), part, sourceFile, from, target);

        CommandParameter skiFile = new("path", ParameterKind.Text, "Absolute local path of the Ski-Alp-Pro .scdb event or its Ex file.") { Required = true };
        CommandParameter scope = new("scope", ParameterKind.Choice, "Import up to and including this stage.")
        { Required = true, Choices = ["Competitors", "Run1Starters", "Run1Times", "Run2Starters", "Run2Times"] };
        var replace = s_competition with { Required = false, Description = "Existing race to replace completely. Omit to create one." };
        CommandParameter codex = new("codex", ParameterKind.Text, "Optional codex for a new race. Defaults to the one in the file.");
        yield return new("skialp.preview", RiskClass.Read, "Inspect a Ski-Alp-Pro test import in advanced mode with change access.",
            "input files, scope, competitors, notices, run statistics and history to replace.", skiFile, scope, replace, codex);
        yield return new("skialp.import", RiskClass.Approval, "Import Ski-Alp-Pro test data. Replacing a race backs up the whole event first.",
            Saved, RequestId, Basis("skialp.preview"), skiFile, scope, replace, codex);

        var role = new CommandParameter("function", ParameterKind.Choice, "Jury function. Set the technical delegate in competitions.save.")
        {
            Required = true, Choices = ["ChiefRace", "Referee", "ChiefCourse", "StartReferee", "FinishReferee", "ChiefTiming"]
        };
        CommandParameter surname = new("surname", ParameterKind.Text, "Surname.");
        CommandParameter firstName = new("first_name", ParameterKind.Text, "First name.");
        CommandParameter nation = new("nation", ParameterKind.Text, "Three-letter nation.");
        var info = Basis("raceinfo.show");
        yield return new("raceinfo.jury", RiskClass.Change, "Edit a race official. Omitted fields keep their saved values.", Saved,
            RequestId, info, s_competition, role, surname, firstName, nation, new("clear", ParameterKind.YesNo, "Remove this official."),
            new("share", ParameterKind.YesNo, "Copy the whole jury except technical delegates to all races."));
        yield return new("raceinfo.run", RiskClass.Change, "Edit course, setter, weather or start details of a run.", Saved,
            RequestId, info, s_competition, s_run, new("gates", ParameterKind.WholeNumber, "Gate count.") { Minimum = 1, Maximum = 1000 },
            new("turns", ParameterKind.WholeNumber, "Changes of direction.") { Minimum = 1, Maximum = 1000 },
            new("start_time", ParameterKind.Text, "Local start time, HH:mm."),
            new("course", ParameterKind.Text, "Course name."), Metres("start_altitude"), Metres("finish_altitude"),
            Metres("drop"), Metres("length"), new("homologation", ParameterKind.Text, "Homologation number."),
            new("setter_surname", ParameterKind.Text, "Course setter surname."),
            new("setter_first_name", ParameterKind.Text, "Course setter first name."),
            new("setter_nation", ParameterKind.Text, "Course setter nation."),
            new("conditions", ParameterKind.Text, "Weather conditions."), new("snow", ParameterKind.Text, "Snow conditions."),
            new("start_temperature", ParameterKind.Text, "Measured start temperature in °C, as decimal text."),
            new("finish_temperature", ParameterKind.Text, "Measured finish temperature in °C, as decimal text."),
            new("air_temperature", ParameterKind.Text, "Air temperature in °C without a measured location, as decimal text."),
            new("clear", ParameterKind.Choice, "Explicitly erase one field.")
            {
                Choices = ["gates", "turns", "start_time", "course", "start_altitude", "finish_altitude", "drop", "length",
                    "homologation", "setter_surname", "setter_first_name", "setter_nation", "conditions", "snow",
                    "start_temperature", "finish_temperature", "air_temperature"]
            });
        yield return new("raceinfo.forerunner", RiskClass.Change, "Add, edit, move or remove a forerunner or copy Run 1. A timed forerunner must be kept.", Saved,
            RequestId, info, s_competition, s_run,
            new("action", ParameterKind.Choice, "Choose add, edit, remove or copy-first to replace this run's forerunners with Run 1.")
                { Required = true, Choices = ["add", "edit", "remove", "copy-first"] },
            new("letter", ParameterKind.Text, "Forerunner letter or identifier. Omit only for copy-first."), surname, firstName, nation,
            new("position", ParameterKind.WholeNumber, "Place in start order, beginning at one.") { Minimum = 1 });

        static CommandParameter Metres(string name) => new(name, ParameterKind.WholeNumber, "Metres.") { Minimum = 0, Maximum = 9000 };
    }

    private static CommandParameter[] SeriesFields(bool required) =>
    [
        new("name", ParameterKind.Text, "Event name.") { Required = required },
        new("location", ParameterKind.Text, "Location.") { Required = required },
        new("organizer", ParameterKind.Text, "Organizing club.") { Required = required },
        new("start_date", ParameterKind.Date, "First day, yyyy-MM-dd.") { Required = required },
        new("end_date", ParameterKind.Date, "Last day, yyyy-MM-dd.") { Required = required },
        new("nation", ParameterKind.Text, "Three-letter nation.") { Required = required },
        new("season", ParameterKind.Text, "Season, for example 2026/27.") { Required = required }
    ];
}
