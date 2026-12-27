using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// The outcome of every race of an event file as text that people can read and compare line by line: start lists, times,
/// ranks, received impulses, corrections, final results and the results XML. Internal IDs and the times when something
/// was saved are left out, because they differ every time a race is run.
/// </summary>
internal static partial class RaceOutcome
{
    private static readonly AlgeDecoderFactory s_decoders = new();

    public static async Task<string> ReadAsync(SeriesWorkspace workspace)
    {
        // Applies to this method only: the culture of an async method does not reach its caller.
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var text = new StringBuilder();
        void Line(int level, string value) => text.Append(' ', level * 2).Append(value.TrimEnd()).Append('\n');

        var series = await workspace.ReadAsync();
        var desk = await workspace.ReadCompetitorDeskAsync();
        var s = series.Values;
        Line(0, $"EVENT {s.Name} | {s.Location} | {s.Organizer} | {s.StartDate:yyyy-MM-dd} - {s.EndDate:yyyy-MM-dd} | {s.Nation} | {s.Season}");
        foreach (var rule in desk.Categories.OrderBy(x => x.Values.DisplayOrder).ThenBy(x => x.Values.Label, StringComparer.Ordinal))
        { Line(1, $"category {rule.Values.Label}: {rule.Values.BirthYearMin}-{rule.Values.BirthYearMax} {rule.Values.Gender}"); }

        foreach (var competition in series.Competitions.OrderBy(x => x.Values.ShortLabel, StringComparer.Ordinal))
        {
            var c = competition.Values;
            Line(0, "");
            Line(0, $"COMPETITION {c.ShortLabel} | {c.Name} | {c.Date:yyyy-MM-dd} | {c.Discipline} | {c.RaceType} | runs {c.RunCount} | intermediates {c.IntermediateCount} | codex {c.FisCode ?? "-"}");
            var entered = desk.Participations.Where(x => x.CompetitionId == competition.Id && x.Participates).Select(x => x.CompetitorId).ToHashSet();
            Line(1, $"ENTRIES {entered.Count}");
            foreach (var racer in desk.Competitors.Where(x => entered.Contains(x.Id)).Select(x => x.Values)
                .OrderBy(x => x.FederationCode, StringComparer.Ordinal).ThenBy(x => x.Surname, StringComparer.Ordinal).ThenBy(x => x.FirstName, StringComparer.Ordinal))
            { Line(2, $"{Racer(racer)} | {racer.BirthYear} {racer.Nation} {racer.Gender} | {racer.Club}"); }

            var lists = (await workspace.ReadStartListsAsync(competition.Id)).Revisions
                .OrderBy(x => x.Plan.RunNumber).ThenBy(x => x.Plan.Gender?.ToString() ?? "", StringComparer.Ordinal).ThenBy(x => x.Revision).ToArray();
            foreach (var list in lists)
            {
                WriteStartList(Line, list);
                await WriteTimingAsync(Line, workspace, list);
            }
            await WriteResultsAsync(Line, workspace, competition, lists);
        }
        return text.ToString();
    }

    private static void WriteStartList(Action<int, string> line, StartListRevision list)
    {
        var plan = list.Plan;
        line(1, $"RUN {plan.RunNumber} START LIST {plan.Gender?.ToString() ?? "all"} revision {list.Revision}");
        line(2, $"rules {plan.RuleVersion} | seed {plan.Seed} | points list {(plan.PointsList.IsNone ? "none" : plan.PointsList.Code)}");
        line(2, $"first group {plan.Options.FirstGroup}, reverse {plan.Options.ReverseCount}, first bib {plan.Options.FirstBib}, skipped {string.Join(',', plan.Options.SkippedBibs ?? [])}");
        foreach (var block in plan.Setup?.Blocks ?? [])
        { line(2, $"block {string.Join('+', block.Classes)} | {block.FirstRun.Kind} | {block.LaterRun.Kind} {block.LaterRun.ReverseCount} {block.LaterRun.NonFinishers} | first bib {block.FirstBib} | seed {block.Seed}"); }
        var names = plan.Entries.ToDictionary(x => x.Entrant.CompetitorId, x => Racer(x.Entrant.Athlete));
        foreach (var change in plan.Changes ?? [])
        {
            var racer = change.CompetitorId is { } id ? names.GetValueOrDefault(id, "?") : change.LateEntry is { } late ? Racer(late.Entrant.Athlete) + " bib " + late.Bib.ToString(CultureInfo.InvariantCulture) : "";
            line(2, $"change {change.Kind} {racer} to {change.ToPosition} | first bib {change.FirstBib} skipped {string.Join(',', change.SkippedBibs ?? [])} | {change.Reason} | {change.Jury?.Reference ?? change.LateEntry?.JuryReference}");
        }
        foreach (var x in plan.Entries.OrderBy(x => x.Position))
        { line(2, $"{x.Position,3}. bib {x.Bib,3} {Racer(x.Entrant.Athlete)} | {x.Group} | {x.Entrant.Class} | {x.Entrant.Points}"); }
    }

    private static async Task WriteTimingAsync(Action<int, string> line, SeriesWorkspace workspace, StartListRevision list)
    {
        var data = await workspace.ReadTimingAsync(list.Id);
        if (data.Sessions.Count == 0 && data.Audit.Count == 0) { return; }
        var timing = TimingReplay.Restore(data, s_decoders);
        var numbers = timing.Observations.Select((x, i) => (x.Observation.Key, Number: i + 1)).ToDictionary(x => x.Key, x => x.Number);
        string Impulse(string? key) => key is null ? "-" : numbers.TryGetValue(key, out var number) ? "#" + number.ToString(CultureInfo.InvariantCulture) : "?";
        var bibs = timing.Participants.ToDictionary(x => x.CompetitorId, x => x.Bib);

        line(1, $"RUN {list.Plan.RunNumber} TIMING revision {list.Revision} | {(TimingReplay.UsesTraining(data) ? "training" : "real timing")} | {(timing.Complete ? "complete" : "not complete")}");
        foreach (var session in data.Sessions)
        { line(2, $"capture {session.Options.Device} | {(session.CleanStop ? "closed" : "interrupted")} | {Packets(data.Packets.Where(x => x.SessionId == session.Id))}"); }
        foreach (var x in timing.Results.OrderBy(x => x.Rank ?? int.MaxValue).ThenBy(x => x.Bib))
        {
            line(2, $"{x.Rank?.ToString(CultureInfo.InvariantCulture) ?? "-",3} bib {x.Bib,3} {x.Name} {x.Status} {(x.Status == TimingStatus.Finished ? x.Time : "")}{Marks(x)}"
                + $" | start {Impulse(x.StartKey)} finish {Impulse(x.FinishKey)}{string.Concat(x.Splits.Select(p => $" I{p.Number} {p.Time}"))}"
                + $"{(x.Disqualification is { } dsq ? $" | gate {dsq.Gate} {dsq.Reason} ({dsq.Judge})" : "")}{(x.Status == TimingStatus.Review ? " | " + Plain(x.Detail) : "")}");
        }
        foreach (var x in timing.Observations)
        {
            var o = x.Observation;
            line(3, $"#{numbers[o.Key]} {Position(o.Channel)} {Time(o)} -> {(x.Bib is { } bib ? "bib " + bib.ToString(CultureInfo.InvariantCulture) : "nobody")} | {x.State}{(x.DuplicateOf is null ? "" : " of " + Impulse(x.DuplicateOf))}"
                + $"{(o.Kind == ObservationKind.Impulse ? "" : " | " + o.Kind + ": " + Plain(o.Message))}{(o.EntrySource is { } source ? " | typed " + source : "")}{(o.Memory is { } memory ? " | memory " + memory : "")}");
        }
        foreach (var (audit, i) in data.Audit.OrderBy(x => x.Id).Select((x, i) => (x, i + 1)))
        {
            var reverses = audit.ReversesId is { } id ? $" | reverses change {data.Audit.OrderBy(x => x.Id).TakeWhile(x => x.Id != id).Count() + 1}" : "";
            line(3, $"change {i}: {Decision(audit.Before)} => {Decision(audit.After)} | {audit.Operator} | {Plain(audit.Reason)}{reverses}");
        }

        var auxiliary = await workspace.ReadAuxiliaryTimingAsync(list.Id);
        foreach (var x in auxiliary.Sessions.OrderBy(x => x.Role).ThenBy(x => x.Capture.StartedAt))
        { line(2, $"{x.Role} capture {x.Capture.Options.Device} | {(x.Capture.CleanStop ? "closed" : "interrupted")} | {Packets(auxiliary.Packets.Where(p => p.SessionId == x.Capture.Id))}"); }
        foreach (var x in auxiliary.Decode(s_decoders).Where(x => x.Observation.Kind != ObservationKind.Information)
            .OrderBy(x => x.Role).ThenBy(x => x.Observation.DeviceTicks).ThenBy(x => x.Observation.Channel))
        { line(3, $"{x.Role} {Position(x.Observation.Channel)} {Time(x.Observation)}{(x.Observation.Kind == ObservationKind.Impulse ? "" : " | " + x.Observation.Kind + ": " + Plain(x.Observation.Message))}"); }

        string Decision(TimingDecision d) => string.Join(' ', new[]
        {
            d.Kind.ToString(), d.ObservationKey is null ? null : Impulse(d.ObservationKey),
            d.CompetitorId is { } racer ? "racer bib " + (bibs.TryGetValue(racer, out var known) ? known.ToString(CultureInfo.InvariantCulture) : "?") : null,
            d.Bib is { } b ? "to bib " + b.ToString(CultureInfo.InvariantCulture) : null, d.Ignored ? "ignored" : null, d.Status?.ToString(),
            d.Hundredths is { } h ? TimingTime.Format(h) : null, d.StartOrder is null ? null : "order " + d.StartOrder,
            d.Disqualification is { } dsq ? ($"gate {dsq.Gate} {dsq.Reason} ({dsq.Judge})") : null,
            d.Timestamp is { } t ? ($"{Position(t.Channel)} {TimingTime.FormatTimeOfDay(t.DeviceTicks, t.Precision)} {t.Source}{(t.Eet is null ? "" : $" correction {t.Eet.CorrectionTicks}")}") : null
        }.Where(x => x is not null));
    }

    private static async Task WriteResultsAsync(Action<int, string> line, SeriesWorkspace workspace, CompetitionDetails competition, StartListRevision[] lists)
    {
        if (await FinalResults.ReadAsync(workspace, competition, lists) is { } final)
        {
            line(1, "RESULTS");
            foreach (var x in final.Race.Rows.OrderBy(x => x.Rank ?? int.MaxValue).ThenBy(x => x.Entry.Bib))
            {
                line(2, $"{x.Rank?.ToString(CultureInfo.InvariantCulture) ?? "-",3} bib {x.Entry.Bib,3} {Racer(x.Entry.Entrant.Athlete)} | {TimingTime.Format(x.Run1Hundredths)} | {TimingTime.Format(x.Run2Hundredths)} | {TimingTime.Format(x.TotalHundredths)} | {(x.Status == TimingStatus.Finished ? "" : $"{x.Status} run {x.StatusRun}")}");
            }
            if (final.Penalty is { } penalty)
            {
                line(2, $"penalty {penalty.Calculated} applied {penalty.Applied} | A {penalty.SumA} B {penalty.SumB} C {penalty.SumC} | F {penalty.FValue}");
                foreach (var (bib, points) in penalty.RacePoints.OrderBy(x => x.Key)) { line(3, $"bib {bib,3} race points {points}"); }
            }
        }
        foreach (var x in (await workspace.ReadApprovedResultsAsync(competition.Id)).OrderBy(x => x.Revision))
        { line(1, $"RESULTS XML revision {x.Revision} | {x.XmlFileName} | penalty {x.CalculatedPenalty} applied {x.AppliedPenalty} | sha256 {Hash(ComparableXml(x.Xml))}"); }
    }

    /// <summary>The results XML without the version of the program that wrote it.</summary>
    public static string ComparableXml(byte[] xml) => SoftwareVersion().Replace(Encoding.UTF8.GetString(xml), "$1$2");

    [GeneratedRegex("(<Softwareversion>)[^<]*(</Softwareversion>)")] private static partial Regex SoftwareVersion();
    [GeneratedRegex("[0-9a-f]{32}")] private static partial Regex CompactId();

    private static string Hash(string value) => Hash(Encoding.UTF8.GetBytes(value));
    private static string Hash(byte[] value) => Convert.ToHexString(SHA256.HashData(value))[..16];
    // The original device input must stay the same byte for byte and in the same order.
    private static string Packets(IEnumerable<RawTimingPacket> packets)
    {
        var bytes = packets.OrderBy(x => x.Sequence).Select(x => x.Bytes).ToArray();
        return string.Create(CultureInfo.InvariantCulture, $"packets {bytes.Length}{(bytes.Length == 0 ? "" : " sha256 " + Hash([.. bytes.SelectMany(x => BitConverter.GetBytes(x.Length).Concat(x))]))}");
    }
    private static string Plain(string value) => CompactId().Replace(value.ReplaceLineEndings(" "), "<id>");
    private static string Racer(CompetitorValues x) => $"{x.FederationCode ?? "-"} {x.Surname} {x.FirstName}";
    private static string Position(int? channel) => channel switch { null => "unknown", 0 => "start", 1 => "finish", >= 100 => "C" + (channel.Value - 100).ToString(CultureInfo.InvariantCulture) + " without a role", _ => "I" + (channel.Value - 1).ToString(CultureInfo.InvariantCulture) };
    private static string Time(TimingObservation x) => x.DeviceTicks is { } ticks ? TimingTime.FormatTimeOfDay(ticks, x.Precision) : "--:--:--";
    private static string Marks(TimingResult x) => (x.StartManual ? " m(start)" : "") + (x.FinishManual ? " m(finish)" : "") + (x.StartEet ? " e(start)" : "") + (x.FinishEet ? " e(finish)" : "");
}

/// <summary>Final results of a one-run or two-run race calculated from the saved input, when every run is complete.</summary>
internal sealed record FinalResults(FisRaceResult Race, FisPenaltyResult? Penalty, string SourceFingerprint)
{
    public static async Task<FinalResults?> ReadAsync(SeriesWorkspace workspace, CompetitionDetails competition, IReadOnlyList<StartListRevision> lists)
    {
        if (competition.Values.RunCount > 2) { return null; }
        // Separate lists for men and women are not used by the recorded races.
        var first = lists.Where(x => x.Plan.RunNumber == 1).MaxBy(x => x.Revision);
        var second = lists.Where(x => x.Plan.RunNumber == 2).MaxBy(x => x.Revision);
        if (first is null || (competition.Values.RunCount == 2 && second is null)) { return null; }
        var decoders = new AlgeDecoderFactory();
        var firstData = await workspace.ReadTimingAsync(first.Id);
        var firstTiming = TimingReplay.Restore(firstData, decoders);
        var secondData = second is null ? null : await workspace.ReadTimingAsync(second.Id);
        var secondTiming = secondData is null ? null : TimingReplay.Restore(secondData, decoders);
        if (!firstTiming.Complete || secondTiming is { Complete: false }) { return null; }
        var race = FisRaceResults.Assemble(firstData.List, firstTiming, secondData?.List, secondTiming);
        FisPenaltyResult? penalty = null;
        var information = (await workspace.ReadRaceInformationAsync(competition.Id))?.Values;
        if (competition.Values.RaceType == RaceType.Fis && first.Plan is { PointsList.PenaltyRules: { } rules, Gender: { } gender })
        {
            var category = information is { Category.Length: > 0 } ? information.Category : competition.Values.Calendar?.Category ?? "";
            if (race.Rows.Count(x => x.Status == TimingStatus.Finished) >= 5)
            { penalty = FisPenalty.Calculate(rules.Resolve(category, competition.Values.Discipline, gender), race.PenaltyCompetitors); }
        }
        return new(race, penalty, ResultSourceFingerprint.Create(firstData, secondData));
    }
}
