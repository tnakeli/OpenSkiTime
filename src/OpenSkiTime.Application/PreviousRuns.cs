using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

/// <summary>The runs behind a run, back along the start lists each one was made from, the run just before it first.</summary>
public sealed record PreviousRuns(IReadOnlyList<TimingSnapshot> Runs, bool ReachesFirstRun)
{
    public static PreviousRuns None { get; } = new([], false);

    /// <summary>The run just before this one.</summary>
    public TimingSnapshot? Latest => Runs.Count > 0 ? Runs[0] : null;

    /// <summary>The start gaps need every run back to the first one.</summary>
    public IReadOnlyList<TimingSnapshot> ForStartGaps => ReachesFirstRun ? Runs : [];

    public static async Task<PreviousRuns> ReadAsync(StartListRevision list, Func<Guid, Task<TimingReplayData>> read, ITimingDecoderFactory decoders)
    {
        ArgumentNullException.ThrowIfNull(list); ArgumentNullException.ThrowIfNull(read);
        var runs = new List<TimingSnapshot>();
        var later = list;
        while (later.Plan.SourceListId is { } previousId)
        {
            var previous = await read(previousId);
            var restored = TimingReplay.Restore(previous, decoders);
            // A start list made without results (later runs ordered by start order) has no external results to show.
            if (!TimingReplay.HasSourceTiming(previous, decoders) && later.Plan.SourceResults.Count > 0)
            {
                // M4/external inputs remain the authoritative snapshot behind the start list made from them.
                var inputs = later.Plan.SourceResults;
                restored = restored with { Results = restored.Results.Select(row =>
                {
                    var input = inputs.Single(x => x.CompetitorId == row.CompetitorId);
                    return row with { Status = Enum.Parse<TimingStatus>(input.Status.ToString()), Hundredths = input.Hundredths,
                        Detail = $"External Run {previous.List.Plan.RunNumber} result saved with starting order" };
                }).ToArray() };
            }
            runs.Add(restored);
            // A damaged link (another race, not the run before) ends the walk.
            if (previous.List.Plan.RunNumber != later.Plan.RunNumber - 1 || previous.List.Plan.CompetitionId != later.Plan.CompetitionId) { break; }
            later = previous.List;
        }
        return new(runs, runs.Count == list.Plan.RunNumber - 1 && later.Plan.RunNumber == 1);
    }
}
