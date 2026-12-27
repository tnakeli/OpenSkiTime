using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Calculates the races of an event file again from what the file holds: draws from their seeds, later-run orders from the
/// results they used, times and ranks from the raw impulses, and the results XML byte by byte. Returns what differs.
/// The messages name no racer, so the check can also be used on copies of real races.
/// </summary>
internal static class RaceRecalculation
{
    internal sealed record Summary(IReadOnlyList<string> Differences, int StartLists, int Runs, int Times, int ResultFiles);

    private const long TicksPerHundredth = 100_000;

    public static async Task<Summary> CheckAsync(SeriesWorkspace workspace)
    {
        var differences = new List<string>();
        int startLists = 0, runs = 0, times = 0, files = 0;
        var decoders = new AlgeDecoderFactory();
        var series = await workspace.ReadAsync();
        var number = 0;
        foreach (var competition in series.Competitions.OrderBy(x => x.Values.Date).ThenBy(x => x.Values.ShortLabel, StringComparer.Ordinal))
        {
            var where = $"competition {++number}";
            var lists = (await workspace.ReadStartListsAsync(competition.Id)).Revisions;
            foreach (var list in lists)
            {
                startLists++;
                if (Redraw(list.Plan, lists) is { } problem) { differences.Add($"{where} run {list.Plan.RunNumber} start list {list.Revision}: {problem}"); }
                var data = await workspace.ReadTimingAsync(list.Id);
                if (data.Sessions.Count == 0 && data.Audit.Count == 0) { continue; }
                runs++;
                var timing = TimingReplay.Restore(data, decoders);
                times += timing.Results.Count(x => x.Hundredths is not null);
                differences.AddRange(CheckTimes(timing).Select(x => $"{where} run {list.Plan.RunNumber} start list {list.Revision}: {x}"));
            }

            var approved = await workspace.ReadApprovedResultsAsync(competition.Id);
            if (approved.Count == 0) { continue; }
            files += approved.Count;
            var last = approved.MaxBy(x => x.Revision)!;
            if (await FinalResults.ReadAsync(workspace, competition, lists) is not { Penalty: { } penalty } final)
            { differences.Add($"{where}: results XML is saved, but the results cannot be calculated again"); continue; }
            // An earlier results file belongs to the timing of its own moment; only the newest one can still match.
            if (final.SourceFingerprint != last.SourceFingerprint) { differences.Add($"{where}: timing or start lists changed after results XML revision {last.Revision}"); continue; }
            if (penalty.Calculated != last.CalculatedPenalty || penalty.Applied != last.AppliedPenalty)
            { differences.Add($"{where}: penalty {penalty.Calculated}/{penalty.Applied}, saved {last.CalculatedPenalty}/{last.AppliedPenalty}"); }
            if (last.Information is not { } information) { differences.Add($"{where}: the results XML has no race information"); continue; }
            var race = final.Race with { FirstList = final.Race.FirstList with { Plan = final.Race.FirstList.Plan with { Competition = competition.Values } } };
            FisPerson Official(string function) => information.Jury.Single(x => x.Function == function).Person;
            var xml = FisResultXml.Create(race, series.Values, penalty, new(information.Category, Official("TechnicalDelegate"), Official("ChiefRace"),
                information.Runs.Select(x => new FisRunXmlDetails(x.Gates ?? 0, x.TurningGates ?? 0, x.StartTime, x.CourseSetter)).ToArray(), information));
            if (RaceOutcome.ComparableXml(xml) != RaceOutcome.ComparableXml(last.Xml)) { differences.Add($"{where}: results XML revision {last.Revision} differs"); }
        }
        return new(differences, startLists, runs, times, files);
    }

    private static string? Redraw(StartListPlan plan, IReadOnlyList<StartListRevision> lists)
    {
        StartListPlan expected;
        if (plan.RunNumber == 1)
        {
            var entrants = FisStartOrder.BaseEntrants(plan).ToArray();
            expected = plan.Setup is { } setup
                ? FlexStartOrder.FirstRun(plan.CompetitionId, plan.Competition, plan.Gender, entrants, plan.PointsList, plan.Options, setup)
                : FisStartOrder.FirstRun(plan.CompetitionId, plan.Competition, plan.Gender!.Value, entrants, plan.PointsList, plan.Options, plan.Seed);
        }
        else
        {
            if (lists.SingleOrDefault(x => x.Id == plan.SourceListId) is not { } previous) { return "the start list of the previous run is missing"; }
            expected = plan.Setup is { } setup
                ? FlexStartOrder.LaterRun(previous, plan.SourceResults, setup)
                : FisStartOrder.SecondRun(previous, plan.SourceResults, plan.Options.ReverseCount);
        }
        return JsonSerializer.Serialize(FisStartOrder.WithChanges(expected, plan.Changes)) == JsonSerializer.Serialize(plan) ? null : "the draw gives another order";
    }

    // A second, simple calculation next to the application's own: net time is finish minus start cut to hundredths, and a
    // rank is one more than the number of faster times.
    private static IEnumerable<string> CheckTimes(TimingSnapshot timing)
    {
        var observations = timing.Observations.ToDictionary(x => x.Observation.Key, x => x.Observation);
        // The newest net time decision counts; undoing or clearing one gives the racer the measured time again.
        var typed = timing.Audit.Where(x => x.After is { Kind: DecisionKind.Time, CompetitorId: not null }).GroupBy(x => x.After.CompetitorId!.Value)
            .ToDictionary(x => x.Key, x => x.MaxBy(change => change.Id)!.After.Hundredths);
        var finished = timing.Results.Where(x => x.Status == TimingStatus.Finished).ToArray();
        foreach (var x in finished)
        {
            if (x.Rank != 1 + finished.Count(other => other.Hundredths < x.Hundredths)) { yield return $"bib {x.Bib} has rank {x.Rank}"; }
            if (typed.GetValueOrDefault(x.CompetitorId) is { } entered)
            {
                if (entered != x.Hundredths) { yield return $"bib {x.Bib} has {x.Hundredths} hundredths, the operator entered {entered}"; }
                continue;
            }
            if (x.StartKey is null || x.FinishKey is null) { yield return $"bib {x.Bib} has a time without a start and a finish"; continue; }
            var start = observations[x.StartKey]; var finish = observations[x.FinishKey];
            var net = (finish.DeviceTicks - start.DeviceTicks) / TicksPerHundredth;
            if (net != x.Hundredths) { yield return $"bib {x.Bib} has {x.Hundredths} hundredths, expected {net}"; }
        }
    }
}
