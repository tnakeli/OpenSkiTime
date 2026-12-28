using System.Text.Json;
using System.Text.Json.Nodes;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

/// <summary>Project only reviewed fields. Free text, novel response types, file names and nested records stay local.</summary>
internal sealed class ProtectedReplies(SeriesAliases aliases)
{
    internal static bool IsReference(string? value) => value?.TrimStart() is { } text &&
        (text.StartsWith("Competitor ", StringComparison.OrdinalIgnoreCase) || text.StartsWith("Club ", StringComparison.OrdinalIgnoreCase));

    internal static bool LooksGenerated(string value)
    {
        var suffix = value.Trim().Split(' ')[^1];
        return suffix.Length == 16 && suffix.All(char.IsAsciiHexDigit);
    }

    internal static ControlException InvalidReference() => CommandArguments.Invalid(
        "Use an alias from this window and event. Read competitors.find again.");

    public static async Task<ControlReply> ExecuteAsync(ControlRequest request, SeriesAliases aliases,
        Func<Task<ControlReply>> execute)
    {
        ControlReply reply;
        try { reply = await execute(); }
        catch (ControlException ex) { reply = new(request.Id, Error: new(ex.Code, ex.Message)); }

        // Even a domain validation error can quote input, a saved person's name or an absolute path.
        if (reply.Error is { } error)
        {
            var message = error.Code switch
            {
                ControlErrors.ApprovalRequired => "Review the request in OpenSkiTime, then use requests.wait with the same request ID.",
                ControlErrors.Conflict => "The selection or saved data changed. Read again before deciding.",
                ControlErrors.Invalid => "Check the arguments and aliases. For a bib choose exactly one current list, race and run.",
                ControlErrors.Blocked when error.Message == "The operator rejected this request." => error.Message,
                ControlErrors.Blocked => "Request blocked. Check access, approvals and the current race in OpenSkiTime.",
                ControlErrors.OutcomeUnknown or ControlErrors.Incomplete => "Check the original request in OpenSkiTime. Do not repeat the action.",
                _ => "The request failed. Check the event and local settings in OpenSkiTime."
            };
            return new(reply.Id, Error: new(error.Code, message));
        }
        if (reply.Result is not { } result || request.Command == "app.status") { return reply; }
        var safe = new ProtectedReplies(aliases).Project(request, result);
        return reply with { Result = JsonSerializer.SerializeToElement(safe) };
    }

    private static JsonObject Fields(JsonElement source, string names)
    {
        var result = new JsonObject();
        if (source.ValueKind != JsonValueKind.Object) { return result; }
        foreach (var name in names.Split(' '))
        {
            if (source.TryGetProperty(name, out var value) && value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            { result[name] = JsonValue.Create(value); }
        }
        return result;
    }

    private static JsonElement Child(JsonElement source, string name) =>
        source.ValueKind == JsonValueKind.Object && source.TryGetProperty(name, out var value) ? value : default;

    private static JsonArray Rows(JsonElement source, Func<JsonElement, JsonObject> row)
    {
        var result = new JsonArray();
        if (source.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in source.EnumerateArray()) { result.Add(row(item)); }
        }
        return result;
    }

    private static JsonObject Page(JsonElement source, Func<JsonElement, JsonObject> row)
    {
        var result = Fields(source, "total next");
        result["rows"] = Rows(Child(source, "rows"), row);
        result["context"] = Fields(Child(source, "context"),
            "command id competition competitionId run runNumber revision list active provisional gender sourceNeedsRebuild replaces source usesTiming");
        return result;
    }

    private JsonObject Person(JsonElement row, string key = "competitorId")
    {
        var result = Fields(row, "bib position rank forerunnerLetter gender points previousHundredths");
        if (Child(row, key) is { ValueKind: JsonValueKind.String } id && id.TryGetGuid(out var person))
        { result[key] = aliases.Competitor(person); }
        if (Child(row, "club") is { ValueKind: JsonValueKind.String } club)
        { result["club"] = aliases.Club(club.GetString()); }
        return result;
    }

    private JsonObject Competitor(JsonElement row)
    {
        var result = Person(row, "id");
        var races = Child(row, "races");
        if (races.ValueKind == JsonValueKind.Array)
        {
            var entries = new JsonArray();
            foreach (var race in races.EnumerateArray())
            {
                if (race.ValueKind == JsonValueKind.String && race.TryGetGuid(out var id)) { entries.Add(id); }
                else
                {
                    var entry = Fields(race, "id entered importedBib");
                    entry["places"] = Rows(Child(race, "places"), x => Fields(x, "number listId revision bib position"));
                    entries.Add(entry);
                }
            }
            result["races"] = entries;
        }
        return result;
    }

    private JsonObject Preview(JsonElement row)
    {
        var entrant = Child(row, "entrant");
        if (entrant.ValueKind != JsonValueKind.Object) { entrant = row; }
        var result = Person(entrant);
        // Only later runs have an outer StartListEntry. Never expose a prospective first-run draw.
        if (Child(row, "entrant").ValueKind == JsonValueKind.Object)
        {
            result["bib"] = row.GetProperty("bib").GetInt32();
            result["position"] = row.GetProperty("position").GetInt32();
        }
        var athlete = Child(entrant, "athlete");
        if (Child(athlete, "club") is { ValueKind: JsonValueKind.String } club)
        { result["club"] = aliases.Club(club.GetString()); }
        return result;
    }

    private JsonObject Placing(JsonElement row)
    {
        var result = Fields(row, "rank runRank bib status statusRun hundredths time gapHundredths totalHundredths totalTime totalGapHundredths run1Hundredths run2Hundredths racePoints outcome outcomeRun");
        result["athlete"] = Person(Child(row, "athlete").ValueKind == JsonValueKind.Object ? Child(row, "athlete") : row);
        return result;
    }

    private static JsonObject Stamp(JsonElement row) => Fields(row,
        "key sessionId packetSequence kind deviceTicks precision time position physicalChannel recordNumber manual bib state ignored duplicateOf");

    private JsonObject History(JsonElement row)
    {
        var result = Fields(row, "id at reversesId");
        foreach (var key in new[] { "before", "after" })
        {
            var change = Child(row, key);
            var decision = Fields(change, "kind observationKey bib ignored status hundredths startOrder");
            if (Child(change, "competitorId") is { ValueKind: JsonValueKind.String } person && person.TryGetGuid(out var id))
            { decision["competitorId"] = aliases.Competitor(id); }
            result[key] = decision;
        }
        return result;
    }

    private JsonObject Timing(JsonElement source)
    {
        var result = Fields(source, "needsReview unresolved complete follow pending fault stopping status hundredths time startKey finishKey startManual finishManual");
        result["context"] = Fields(Child(source, "context"), "competitionId run list revision active provisional tickUnit");
        result["counts"] = Fields(Child(source, "counts"), "Ready OnCourse Finished Review DNS DNF DSQ NPS");
        result["athlete"] = Person(Child(source, "athlete"));
        result["next"] = Rows(Child(source, "next"), x => Person(x));
        result["onCourse"] = Rows(Child(source, "onCourse"), x =>
        {
            var item = Fields(x, "runningHundredths");
            item["athlete"] = Person(Child(x, "athlete"));
            return item;
        });
        result["positions"] = Rows(Child(source, "positions"), x => Fields(x, "position held expected"));
        result["timestamps"] = Rows(Child(source, "timestamps"), Stamp);
        result["unassigned"] = Rows(Child(source, "unassigned"), Stamp);
        result["decisions"] = Rows(Child(source, "decisions"), History);
        return result;
    }

    private JsonNode Project(ControlRequest request, JsonElement source)
    {
        if (request.CanChange || request.Command == "requests.wait")
        { return Fields(source, "revision state operation expires test"); }
        switch (request.Command)
        {
            case "series.show": return Fields(source, "id startDate endDate races competitors");
            case "competitions.list": return Rows(source, x => Fields(x, "id date discipline raceType runCount entries"));
            case "competitions.show": return Fields(source, "id date discipline raceType runCount intermediateCount");
            case "competitors.find": return Page(source, Competitor);
            case "competitors.show": return Competitor(source);
            case "categories.list": return Rows(source, x => Fields(x, "id gender displayOrder competitors"));
            case "startlists.list": return Rows(source, x => Fields(x, "id runNumber gender revision starters hasCapture sourceNeedsRebuild"));
            case "startlists.show": return Page(source, x => Person(x));
            case "startlists.evidence": return Fields(source, "id revision runNumber seed sourceListId sourceNeedsRebuild");
            case "startlists.preview": return Page(source, Preview);
            case "timing.competitor":
            case "timing.state": return Timing(source);
            case "timing.clocks": return Page(source, x => Fields(x, "clock bib position aTicks bTicks handTicks handPrecision differenceTicks state a b hand"));
            case "timing.eet-preview": return Fields(source, "replacing time");
            case "timing.history": return Page(source, History);
            case "timing.timestamps": return Page(source, Stamp);
            case "timing.ranking":
            case "results.show": return Page(source, Placing);
            case "results.files":
            case "report.files": return Rows(source, x => Fields(x, "id revision draftRevision approvedAt current calculatedPenalty appliedPenalty"));
            case "report.missing":
                var missing = Fields(source, "isLive fis training refresh");
                missing["blockers"] = Rows(Child(source, "blockers"), x => Fields(x, "list gender run isBlocked hasNoStarters captureIssue"));
                return missing;
            case "report.show": return Fields(source, "saved revision");
            case "announcements.list": return Rows(source, x => Fields(x, "id postedAt"));
            case "live.status": return Fields(source, "published ready preDraw entries");
            case "import.preview":
                return new JsonObject
                {
                    ["total"] = Child(source, "total").GetInt32(),
                    ["context"] = Fields(Child(source, "context"), "competition needsReview hasClears additions matches"),
                    ["rowsWithheld"] = true
                };
            case "audit.search": return Page(source, x => Fields(x, "record source at run bib isForerunner"));
            case "audit.show": return Fields(source, "source");
            case "pdf.status": return new JsonObject
            {
                ["reports"] = Rows(Child(source, "reports"), x => Fields(x, "id canGenerate status live")),
                ["custom"] = Rows(Child(source, "custom"), x => Fields(x, "scope competitionId live")),
                ["hasBackground"] = Child(source, "hasBackground").GetBoolean()
            };
            default: return new JsonObject { ["withheld"] = true };
        }
    }
}
