using System.Globalization;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private async Task<PreparedChange> PrepareEetSheetAsync(Guid instance, ControlCommand command, CommandArguments args, CancellationToken ct)
    {
        var draft = command.Name == "pdf.eet-draft";
        var generation = workspace.Session.Generation;
        var name = args.Text("competition")!;
        var id = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), name).Id;
        var parts = draft ? RaceParts.Timing | RaceParts.SupportingClocks : RaceParts.Timing;
        var reading = await workspace.ReadRaceViewAsync(id, parts, decoders, ct);
        var race = reading.Race;
        var number = args.Number("run")!.Value;
        var run = reading.Runs.SingleOrDefault(x => x.List.Id == args.Id("list") && x.List.Plan.RunNumber == number)
            ?? throw ReadQuery.Conflict();
        var snapshot = run.Timing;
        var basis = ForTiming(RaceBasis(new(instance, generation, null, null), reading, id, parts),
            run.List.Id, run.List.Revision, workspace.Timing?.PositionVersion ?? 0);
        var entry = draft ? PrepareEet(args, reading, run) : null;
        if (entry is not null) { basis = EetBasis(basis, entry, args); }
        if (ReadQuery.Resolve(race.Series, name).Id != id || args.Text("basis") != ReadQuery.Digest(basis))
        { throw ReadQuery.Conflict(); }
        var result = snapshot.Results.SingleOrDefault(x => x.Bib == args.Number("bib"))
            ?? throw CommandArguments.Invalid("Give a competitor bib on this start list.");
        var start = args.Text("position") == "start";
        var key = start ? result.StartKey : result.FinishKey;
        var saved = !draft && (start ? result.StartEet : result.FinishEet)
            ? snapshot.Audit.LastOrDefault(x => x.After.Kind == DecisionKind.ManualTime && x.After.ObservationKey == key &&
                x.After.Timestamp?.Eet is not null) : null;
        var calculation = entry?.Eet ?? saved?.After.Timestamp?.Eet ??
            throw new ControlException(ControlErrors.Blocked, "No saved EET at this position. Use pdf.eet-draft for a preview.");
        var status = saved is null ? $"Calculated by {workspace.Session.Operator} (draft)" :
            FormattableString.Invariant($"Saved to the result {saved.At:yyyy-MM-dd HH:mm:ss zzz} by {saved.Operator}. History: {saved.Reason}");
        var values = race.Competition.Values;
        var label = string.Join(" | ", new[] { values.Name, values.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            values.Discipline.ToString(), run.List.Plan.Gender is { } gender ? GenderLabels.Format(gender) : "",
            values.FisCode is { Length: > 0 } codex ? "Codex " + codex : "", $"Run {number}" }.Where(x => x.Length != 0));
        var opposite = snapshot.Observations.FirstOrDefault(x => x.Observation.Key == (start ? result.FinishKey : result.StartKey))?.Observation;
        var net = EetSheetBuilder.NetTime(calculation.Channel, calculation.ResultTimeOfDay, calculation.ResultPrecision, true, opposite);
        var sheet = EetSheetBuilder.Build(calculation, snapshot.StartOrder,
            snapshot.Results.ToDictionary(x => x.Bib, x => new EetSheetName(x.Entry.Entrant.Athlete.Surname, x.Entry.Entrant.Athlete.FirstName)),
            snapshot.Results.Where(x => x.Status != TimingStatus.Finished).ToDictionary(x => x.Bib, x => x.Status.ToString()),
            race.Series.Values.Name, label, net.StartsWith("Net ", StringComparison.Ordinal) ? net[4..] : net,
            draft, status, workspace.Environment.Clock.GetLocalNow());
        return await NewSheetAsync(new(generation, race.Series.Id, id, number), args, () => Printer.Print(sheet), ct);
    }

    private static Dictionary<int, string> EetValues(string? text)
    {
        if (text is null) { return []; }
        var values = new Dictionary<int, string>();
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind != JsonValueKind.Object) { throw new JsonException(); }
            foreach (var property in json.RootElement.EnumerateObject())
            {
                if (!int.TryParse(property.Name, NumberStyles.None, CultureInfo.InvariantCulture, out var bib) ||
                    bib < 1 || property.Value.ValueKind != JsonValueKind.String ||
                    property.Value.GetString()?.Trim() is not { Length: > 0 } value || value.Any(char.IsControl) ||
                    !values.TryAdd(bib, value)) { throw new JsonException(); }
            }
        }
        catch (JsonException) { throw CommandArguments.Invalid("Give a JSON object with one text value per reference bib."); }
        return values;
    }

    private CompetitorTimeEntry PrepareEet(CommandArguments args, RaceReading reading, RunReportData run)
    {
        var bib = args.Number("bib")!.Value;
        var channel = args.Text("position") switch
        {
            "start" => 0, "finish" => 1,
            _ => throw CommandArguments.Invalid("EET requires start or finish.")
        };
        var source = Enum.Parse<EetBackupSource>(args.Text("source")!);
        var role = source == EetBackupSource.SystemB ? AuxiliaryTimingRole.B :
            channel == 0 ? AuxiliaryTimingRole.HandStart : AuxiliaryTimingRole.HandFinish;
        var evidence = reading.Race.SupportingClocks.Single(x => x.ListId == run.List.Id);
        var backup = source == EetBackupSource.PhotoFinish ? [] : evidence.ForRun(TimingReplay.UsesTraining(run.Source))
            .Decode(decoders).Where(x => x.Role == role).Select(x => x.Observation).ToArray();
        var prepared = EetPreparation.Prepare(run.Timing, bib, channel, backup, new BackupComparisonPolicy().PairingToleranceTicks);
        var typed = EetValues(args.Text("references"));
        var exclude = EetValues(args.Text("exclude"));
        var eligible = prepared.StartOrder.Where(x => x.A is not null).Select(x => x.Bib).ToHashSet();
        if (!eligible.IsSupersetOf(typed.Keys) || !eligible.IsSupersetOf(exclude.Keys) || typed.Keys.Any(exclude.ContainsKey))
        { throw CommandArguments.Invalid("Use eligible reference bibs. Do not supply a time for an excluded bib."); }

        static (long TimeOfDay, int Precision, string? Key) Value(string? supplied, TimingObservation? captured)
        {
            var text = captured is { DeviceTicks: { } ticks } ? TimingTime.FormatTimeOfDay(ticks, captured.Precision) : null;
            if (!TimingTime.TryTimeOfDay(supplied ?? text ?? "", out var parsed, out var digits) || digits < 2)
            { throw CommandArguments.Invalid("Give a backup time of day with two to seven fractional digits."); }
            return (parsed, digits, supplied is null || supplied == text ? captured?.Key : null);
        }

        var values = new Dictionary<int, (long TimeOfDay, int Precision, string? Key)>();
        foreach (var item in prepared.StartOrder.Where(x => x.A is not null && !exclude.ContainsKey(x.Bib)))
        {
            if (typed.TryGetValue(item.Bib, out var time) || item.Backup is not null) { values[item.Bib] = Value(time, item.Backup); }
        }
        var target = Value(args.Text("time"), prepared.ProposedTarget);
        var selection = EetPreparation.SelectReferences(prepared, values, exclude.Keys.ToHashSet(), target.TimeOfDay);
        var skipped = prepared.StartOrder.Where(x => exclude.ContainsKey(x.Bib)).Select(x => new EetExclusion(x.Bib, exclude[x.Bib]))
            .Concat(selection.Skipped.Where(x => x.Unavailable == EetPreparation.NoBackupTime)
                .Select(x => new EetExclusion(x.Bib, EetPreparation.NoBackupTime))).ToArray();
        var result = EetCalculator.Calculate(bib, channel, source, target.TimeOfDay, target.Precision, target.Key,
            selection.Pairs, skipped, args.Text("reason")!.Trim());
        return new(bib, channel, ManualTimeSource.Eet, Eet: result,
            Replacing: CompetitorTimeEntry.AssignedKeys(run.Timing, bib, channel),
            ReferenceKeys: CompetitorTimeEntry.EligibleKeys(EetPreparation.Placed(prepared, result.ResultTimeOfDay)));
    }

    private static ReadBasis EetBasis(ReadBasis basis, CompetitorTimeEntry entry, CommandArguments args)
        => basis with { Evidence = ReadQuery.Digest(new
        {
            basis.Evidence, entry, time = args.Text("time"), references = args.Text("references"), exclude = args.Text("exclude")
        }) };
}
