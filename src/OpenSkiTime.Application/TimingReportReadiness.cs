using System.Globalization;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public enum TimingReportBlockerKind { Unassigned, Review }

// One unresolved observation of a run. Only run, channel, time of day and a fixed reason text: never the device message,
// operator or any person name.
public sealed record TimingReportObservationBlocker(int Run, TimingReportBlockerKind Kind, string Channel, string TimeOfDay, string Reason)
{
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"Run {Run} · {Kind} · {Channel} · {TimeOfDay} · {Reason}");
}

// Everything that keeps one run from approval: starters without a final classification (bibs only) and unresolved observations.
public sealed record TimingReportRunBlockers(int Run, bool HasNoStarters, IReadOnlyList<int> IncompleteBibs,
    IReadOnlyList<TimingReportObservationBlocker> Observations)
{
    public bool IsBlocked => HasNoStarters || IncompleteBibs.Count > 0 || Observations.Count > 0;
}

// The one policy for "the A timing of a run is ready for the timing report": the same test as before
// (TimingSnapshot.Complete and no TimingSnapshot.Unresolved), now with the reasons. Used by the event file when approving.
public sealed class TimingReportReadiness
{
    public const string Headline = "Resolve all A timing and classifications before approving the report.";
    public const int DefaultMaxLines = 100;

    public IReadOnlyList<TimingReportRunBlockers> Runs { get; }
    public bool IsReady => Runs.Count == 0;

    private TimingReportReadiness(IReadOnlyList<TimingReportRunBlockers> runs) => Runs = runs;

    // Runs are reported in run order, blockers inside a run in a fixed order (starting order for bibs, time of day for observations).
    public static TimingReportReadiness Evaluate(IEnumerable<(int Run, TimingSnapshot Snapshot)> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var blocked = runs.OrderBy(x => x.Run).Select(x => Evaluate(x.Run, x.Snapshot)).Where(x => x.IsBlocked).ToArray();
        return new(blocked);
    }

    public static TimingReportRunBlockers Evaluate(int run, TimingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var incomplete = snapshot.Results
            .Where(x => x.Status is not (TimingStatus.Finished or TimingStatus.DNS or TimingStatus.DNF or TimingStatus.DSQ or TimingStatus.NPS))
            .OrderBy(x => x.Entry.Position).ThenBy(x => x.Bib).Select(x => x.Bib).ToArray();
        var badSplits = snapshot.Results.Concat(snapshot.Forerunners).SelectMany(x => x.Splits)
            .Where(x => x.ObservationKey is not null && x.Hundredths is null).Select(x => x.ObservationKey!).ToHashSet(StringComparer.Ordinal);
        var observations = snapshot.Observations.Where(x => x.State is "Unassigned" or "Review")
            .OrderBy(x => x.Observation.DeviceTicks is null).ThenBy(x => x.Observation.DeviceTicks).ThenBy(x => x.Observation.Key, StringComparer.Ordinal)
            .Select(x => new TimingReportObservationBlocker(run, x.State == "Review" ? TimingReportBlockerKind.Review : TimingReportBlockerKind.Unassigned,
                ChannelLabel(x.Observation), TimeOfDay(x.Observation), Reason(x, badSplits)))
            .ToArray();
        return new(run, snapshot.Results.Count == 0, incomplete, observations);
    }

    // Throws the approval error with the full explanation when any run is blocked.
    public void ThrowIfBlocked()
    {
        if (!IsReady) { throw new DomainValidationException(Describe()); }
    }

    // First line: the general rule. Then, per run in order, its incomplete bibs and each unresolved observation.
    // At most maxLines detail lines are written; the rest is counted so a very long list stays readable.
    public string Describe(int maxLines = DefaultMaxLines)
    {
        var lines = new List<string>();
        foreach (var run in Runs)
        {
            if (run.HasNoStarters) { lines.Add($"Run {run.Run} · No starters in the start list."); }
            if (run.IncompleteBibs.Count > 0)
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture,
                    $"Run {run.Run} · Incomplete bibs ({run.IncompleteBibs.Count}): {string.Join(", ", run.IncompleteBibs)}"));
            }
            lines.AddRange(run.Observations.Select(x => x.Describe()));
        }
        var shown = lines.Take(Math.Max(1, maxLines)).ToList();
        if (lines.Count > shown.Count) { shown.Add(string.Create(CultureInfo.InvariantCulture, $"… and {lines.Count - shown.Count} more.")); }
        return string.Join("\n", shown.Prepend(Headline));
    }

    private static string ChannelLabel(TimingObservation observation)
    {
        var channel = observation.Channel switch { 0 => "Start", 1 => "Finish", >= 2 and <= 21 => "I" + (observation.Channel - 1), _ => "Unmapped" };
        return observation.PhysicalChannel is { } physical && observation.Channel is null or > 21 or < 0
            ? string.Create(CultureInfo.InvariantCulture, $"{channel} (C{physical})") : channel;
    }

    private static string TimeOfDay(TimingObservation observation)
        => observation.DeviceTicks is { } ticks && ticks >= 0 && ticks < DateTime.MaxValue.Ticks
            ? TimingTime.FormatTimeOfDay(ticks, observation.Precision) : "no time";

    private static string Reason(ObservationReview review, HashSet<string> badSplits)
    {
        var o = review.Observation;
        if (review.State == "Unassigned") { return "Not assigned to a competitor"; }
        if (o.Kind == ObservationKind.DeviceCorrection) { return "Device changed an impulse already received"; }
        if (o.Kind == ObservationKind.Invalid) { return "Invalid or unreadable device input"; }
        if (o.Kind != ObservationKind.Impulse || o.DeviceTicks is null) { return "Input without a usable time"; }
        if (o.Channel is null or < 0 || o.Channel > 21) { return "Channel is not mapped to a timing position"; }
        if (badSplits.Contains(o.Key)) { return "Invalid intermediate split"; }
        return "Channel is not used by this competition or needs review";
    }
}
