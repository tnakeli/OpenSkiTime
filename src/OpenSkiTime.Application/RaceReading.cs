using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>A read during capture uses the projection of the running device. It is never a source of approval.</summary>
public sealed record RaceReading(RaceSnapshot Race, IReadOnlyList<RunReportData> Runs, Guid? ActiveList, long RunSelection)
{
    public bool IsLive => ActiveList is not null;

    public async Task<IReadOnlyList<(RunPlacing Place, int? Rank)>> RankingAsync(RunReportData run, ITimingDecoderFactory decoders)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.List.SourceNeedsRebuild)
        { throw new DomainValidationException("Rebuild the start list before reading the ranking."); }
        var previous = await PreviousRuns.ReadAsync(run.List, id => Task.FromResult(
            Race.Timing.FirstOrDefault(x => x.List.Id == id) ?? throw new DomainValidationException("The previous start list is unavailable.")), decoders);
        var categories = Race.Desk.Categories;
        var byCategory = RunRanking.HasCategories(categories, Race.Competition.Values.RaceType);
        var totals = RunRanking.HasTotals(run.List.Plan.RunNumber, Race.Competition.Values.RunCount);
        var places = RunRanking.Places(run.Timing, previous, totals,
            row => byCategory ? CategoryResolver.Resolve(row.Entry.Entrant.Athlete, categories) : "");
        return RunRanking.List(places, totals, categories);
    }

    // Missing or mixed draft fields must not hide a run. Calendar data can use L for women.
    private IEnumerable<RunReportData> ForField(string? field) => field switch
    {
        "M" => Runs.Where(x => x.List.Plan.Gender == Gender.Male),
        "W" or "L" => Runs.Where(x => x.List.Plan.Gender != Gender.Male),
        _ => Runs
    };

    public int[] MissingRuns(string? field = null)
    {
        var fields = ForField(field).GroupBy(x => x.List.Plan.Gender)
            .Select(group => group.Select(x => x.List.Plan.RunNumber).ToHashSet()).ToArray();
        return Enumerable.Range(1, Race.Competition.Values.RunCount)
            .Where(n => fields.Length == 0 || fields.Any(numbers => !numbers.Contains(n))).ToArray();
    }

    // Separate fields may both have a Run 1. Evaluate their evidence independently, as approval
    // does for the field of the draft. A restarted capture cannot clear an earlier interruption.
    public IEnumerable<(StartListRevision List, TimingReportRunBlockers Blocker)> Blockers(string? field = null)
    {
        foreach (var run in ForField(field))
        {
            var number = run.List.Plan.RunNumber;
            var sessions = run.Source.Sessions;
            var issue = sessions.Count == 0 ? TimingReportCaptureIssue.NotStarted :
                sessions.Any(s => (!s.CleanStop || s.StoppedAt is null) && !Race.ActiveCaptureIds.Contains(s.Id))
                    ? TimingReportCaptureIssue.Interrupted : TimingReportCaptureIssue.None;
            var readiness = TimingReportReadiness.Evaluate([(number, run.Timing)], [(number, issue, run.List.Plan.Entries.Count)]);
            foreach (var blocker in readiness.Runs) { yield return (run.List, blocker); }
        }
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
            // Start and switch commit the new sessions before publishing their projection. Do not
            // replay these as interrupted or return the old list as the live one during that gap.
            if (race.Timing.Any(data => data.List.Id != live?.ListId &&
                data.Sessions.Any(s => race.ActiveCaptureIds.Contains(s.Id)))) { continue; }
            var runs = race.CurrentLists.Zip(race.Timing, (list, data) =>
                new RunReportData(list, live is not null && list.Id == live.ListId ? live :
                    TimingReplay.Restore(data, decoders, race.ActiveCaptureIds), data)).ToArray();
            var active = runs.FirstOrDefault(x => x.List.Id == live?.ListId);
            // Replay runs after the database read, without the workspace gate. A file switch
            // during decoding also invalidates the answer, even for another copy of this race.
            if (generation != Session.Generation) { throw new SeriesConflictException(); }
            return new(race, runs, active?.List.Id, selection);
        }
        throw new SeriesConflictException();
    }
}
