using System.Globalization;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public enum TimingReportBlockerKind { Review }

// Why the timing capture of a run cannot be used: no capture session exists for its published start list, or one did not stop cleanly.
public enum TimingReportCaptureIssue { None, NotStarted, Interrupted }

// How the event file tells the desktop which kind of refusal an approval error is, without parsing its text.
public enum TimingReportApprovalFailureKind
{
    Other, Blockers, Fields
}

public static class TimingReportApprovalFailure
{
    private const string Key = "OpenSkiTime.TimingReportApprovalFailure";
    public static DomainValidationException Tag(DomainValidationException exception, TimingReportApprovalFailureKind kind)
    {
        ArgumentNullException.ThrowIfNull(exception);
        exception.Data[Key] = kind.ToString();
        return exception;
    }
    public static TimingReportApprovalFailureKind KindOf(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);
        return exception.Data[Key] is string text && Enum.TryParse<TimingReportApprovalFailureKind>(text, out var kind) ? kind : TimingReportApprovalFailureKind.Other;
    }
}

// One observation of a run that needs review. Only run, channel, time of day and a fixed reason text: never the device message,
// operator or any person name. An Unassigned impulse is never one: it is information only (a test pulse, a gate
// passage while the course is set), the same as an ignored one, and needs no action.
public sealed record TimingReportObservationBlocker(int Run, TimingReportBlockerKind Kind, string Channel, string TimeOfDay, string Reason)
{
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"Run {Run} · {Kind} · {Channel} · {TimeOfDay} · {Reason}");
}

// Everything that keeps one run from approval: starters without a final classification (bibs only) and unresolved observations.
public sealed record TimingReportRunBlockers(int Run, bool IsBlocked, bool HasNoStarters, IReadOnlyList<int> IncompleteBibs,
    IReadOnlyList<TimingReportObservationBlocker> Observations, TimingReportCaptureIssue CaptureIssue = TimingReportCaptureIssue.None);

// The one policy for "the A timing of a run is ready for the timing report": TimingSnapshot.Complete and no observation in
// Review, with the reasons. Unassigned impulses do not count. Used by the event file when approving and by the desktop.
public sealed class TimingReportReadiness
{
    public const string Headline = "Resolve all A timing and classifications before approving the report.";

    public IReadOnlyList<TimingReportRunBlockers> Runs { get; }
    public bool IsReady => Runs.Count == 0;

    private TimingReportReadiness(IReadOnlyList<TimingReportRunBlockers> runs) => Runs = runs;

    // Runs are reported in run order, blockers inside a run in a fixed order (starting order for bibs, time of day for observations).
    public static TimingReportReadiness Evaluate(IEnumerable<(int Run, TimingSnapshot Snapshot)> runs)
        => Evaluate(runs, []);

    // Capture issues are merged with the snapshots of the runs that have one. A run without a capture session has no snapshot:
    // its starters come from the published start list.
    public static TimingReportReadiness Evaluate(IEnumerable<(int Run, TimingSnapshot Snapshot)> runs,
        IEnumerable<(int Run, TimingReportCaptureIssue Issue, int Starters)> captureIssues)
    {
        ArgumentNullException.ThrowIfNull(runs);
        ArgumentNullException.ThrowIfNull(captureIssues);
        var snapshots = runs.ToArray();
        var issues = captureIssues.Where(x => x.Issue != TimingReportCaptureIssue.None).ToDictionary(x => x.Run);
        var evaluated = snapshots.Select(x => Evaluate(x.Run, x.Snapshot) with
            { CaptureIssue = issues.TryGetValue(x.Run, out var issue) ? issue.Issue : TimingReportCaptureIssue.None })
            .Concat(issues.Values.Where(i => snapshots.All(r => r.Run != i.Run))
                .Select(i => new TimingReportRunBlockers(i.Run, true, i.Starters == 0, [], [], i.Issue)));
        return new(evaluated.Where(x => x.IsBlocked || x.CaptureIssue != TimingReportCaptureIssue.None).OrderBy(x => x.Run).ToArray());
    }

    public static TimingReportRunBlockers Evaluate(int run, TimingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        // The canonical TimingSnapshot predicates decide, applied to one result or one observation at a time, so these lists cannot
        // disagree with TimingSnapshot.Complete and TimingSnapshot.NeedsReview.
        var incomplete = snapshot.Results
            .Where(x => !(snapshot with { Results = [x] }).Complete)
            .OrderBy(x => x.Entry.Position).ThenBy(x => x.Bib).Select(x => x.Bib).ToArray();
        var badSplits = snapshot.Results.Concat(snapshot.Forerunners).SelectMany(x => x.Splits)
            .Where(x => x.ObservationKey is not null && x.Hundredths is null).Select(x => x.ObservationKey!).ToHashSet(StringComparer.Ordinal);
        var observations = snapshot.Observations.Where(x => (snapshot with { Observations = [x] }).NeedsReview > 0)
            .OrderBy(x => x.Observation.DeviceTicks is null).ThenBy(x => x.Observation.DeviceTicks).ThenBy(x => x.Observation.Key, StringComparer.Ordinal)
            .Select(x => new TimingReportObservationBlocker(run, TimingReportBlockerKind.Review,
                ChannelLabel(x.Observation), TimeOfDay(x.Observation), Reason(x, badSplits)))
            .ToArray();
        return new(run, !snapshot.Complete || snapshot.NeedsReview > 0, snapshot.Results.Count == 0, incomplete, observations);
    }

    // Throws the approval error with the full explanation when any run is blocked.
    public void ThrowIfBlocked()
    {
        if (!IsReady) { throw TimingReportApprovalFailure.Tag(new DomainValidationException(Describe()), TimingReportApprovalFailureKind.Blockers); }
    }

    // First line: the general rule. Then, per run in order, its incomplete bibs and each unresolved observation.
    // Every blocker is listed, so no later run is hidden; the desktop keeps the list in a scrollable panel.
    public string Describe()
    {
        var lines = new List<string>();
        foreach (var run in Runs)
        {
            if (run.CaptureIssue == TimingReportCaptureIssue.NotStarted) { lines.Add($"Run {run.Run} · No timing capture was started for this run."); }
            if (run.CaptureIssue == TimingReportCaptureIssue.Interrupted) { lines.Add($"Run {run.Run} · Timing capture was interrupted; resolve it in Timing."); }
            if (run.HasNoStarters) { lines.Add($"Run {run.Run} · No starters in the start list."); }
            if (run.IncompleteBibs.Count > 0)
            {
                lines.Add(string.Create(CultureInfo.InvariantCulture,
                    $"Run {run.Run} · Incomplete bibs ({run.IncompleteBibs.Count}): {string.Join(", ", run.IncompleteBibs)}"));
            }
            lines.AddRange(run.Observations.Select(x => x.Describe()));
        }
        return string.Join("\n", lines.Prepend(Headline));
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
        if (o.Kind == ObservationKind.DeviceCorrection) { return "Device changed an impulse already received"; }
        if (o.Kind == ObservationKind.Invalid) { return "Invalid or unreadable device input"; }
        if (o.Kind != ObservationKind.Impulse || o.DeviceTicks is null) { return "Input without a usable time"; }
        if (o.Channel is null or < 0 || o.Channel > 21) { return "Channel is not mapped to a timing position"; }
        if (badSplits.Contains(o.Key)) { return "Invalid intermediate split"; }
        return "Channel is not used by this competition or needs review";
    }
}
