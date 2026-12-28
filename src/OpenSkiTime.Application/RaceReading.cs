using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>A read during capture uses the projection of the running device. It is never a source of approval.</summary>
public sealed record RaceReading(RaceSnapshot Race, IReadOnlyList<RunReportData> Runs, Guid? ActiveList, long RunSelection)
{
    public bool IsLive => ActiveList is not null;

    public RunReportData Run(int number)
    {
        var matches = Runs.Where(x => x.List.Plan.RunNumber == number).ToArray();
        return matches.Length == 1 ? matches[0] :
            throw new DomainValidationException("The selected run must have one current start list.");
    }

    public async Task<IReadOnlyList<(RunPlacing Place, int? Rank)>> RankingAsync(RunReportData run, ITimingDecoderFactory decoders)
    {
        ArgumentNullException.ThrowIfNull(run);
        var previous = await PreviousRuns.ReadAsync(run.List, id => Task.FromResult(
            Race.Timing.FirstOrDefault(x => x.List.Id == id) ?? throw new SeriesConflictException()), decoders);
        var categories = Race.Desk.Categories;
        var byCategory = RunRanking.HasCategories(categories, Race.Competition.Values.RaceType);
        var totals = RunRanking.HasTotals(run.List.Plan.RunNumber, Race.Competition.Values.RunCount);
        var places = RunRanking.Places(run.Timing, previous, totals,
            row => byCategory ? CategoryResolver.Resolve(row.Entry.Entrant.Athlete, categories) : "");
        return RunRanking.List(places, totals, categories);
    }

    public TimingReportReadiness Readiness()
    {
        var issues = Runs.Where(x => x.List.Id != ActiveList)
            .Select(x => (x.List.Plan.RunNumber,
                x.Source.Sessions.Count == 0 ? TimingReportCaptureIssue.NotStarted :
                x.Source.Sessions.Any(s => !s.CleanStop) ? TimingReportCaptureIssue.Interrupted : TimingReportCaptureIssue.None,
                x.List.Plan.Entries.Count));
        return TimingReportReadiness.Evaluate(Runs.Select(x => (x.List.Plan.RunNumber, x.Timing)), issues);
    }
}

public sealed partial class SeriesWorkspace
{
    /// <summary>
    /// Bracket the file snapshot with the same immutable live projection. A switch, a new assignment or a different
    /// session during the read means starting over. Never wait for the capture writer or take its state gate here.
    /// </summary>
    public async Task<RaceReading> ReadRaceViewAsync(Guid competitionId, RaceParts parts, ITimingDecoderFactory decoders,
        CancellationToken ct = default)
    {
        var generation = Session.Generation;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var timing = Timing;
            long selection = 0;
            var selected = timing?.ReadSnapshot(out selection);
            var live = timing is { IsActive: true } ? selected : null;
            var race = await ReadRaceAsync(competitionId, parts, ct);
            if (generation != Session.Generation) { throw new SeriesConflictException(); }
            if (!parts.HasFlag(RaceParts.Timing)) { return new(race, [], null, 0); }
            long current = 0;
            var latest = timing?.ReadSnapshot(out current);
            var after = timing is { IsActive: true } ? latest : null;
            if (current != selection || !ReferenceEquals(after, live)) { continue; }
            var runs = race.CurrentLists.Zip(race.Timing, (list, data) =>
                new RunReportData(list, live is not null && list.Id == live.ListId ? live : TimingReplay.Restore(data, decoders), data)).ToArray();
            var active = runs.FirstOrDefault(x => x.List.Id == live?.ListId);
            return new(race, runs, active?.List.Id, selection);
        }
        throw new SeriesConflictException();
    }
}
