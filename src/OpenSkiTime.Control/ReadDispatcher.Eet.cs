using System.Globalization;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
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
