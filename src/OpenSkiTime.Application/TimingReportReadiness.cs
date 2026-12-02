using System.Globalization;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public enum TimingReportBlockerKind { Unassigned, Review }

// Why the timing capture of a run cannot be used: no capture session exists for its published start list, or one did not stop cleanly.
public enum TimingReportCaptureIssue { None, NotStarted, Interrupted }

// How the event file tells the desktop which kind of refusal an approval error is, without parsing its text.
public enum TimingReportApprovalFailureKind
{
    Other, Blockers, Fields,
    // The confirmed extra impulses no longer match the committed timing: nothing was written, review the updated state again.
    StaleConfirmation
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

// One extra Unassigned impulse the operator may confirm to ignore while approving the report. Only run, channel, time of day at
// source precision and the tokens that prove it is still the very impulse that was reviewed: never a name or device message.
// ListAuditVersion and ObservationAuditId are the audit state of the run and of this impulse when the confirmation was prepared.
public sealed record TimingReportIgnoreTarget(int Run, Guid ListId, string ObservationKey, string Channel, string TimeOfDay,
    long DeviceTicks, int Precision, long ListAuditVersion, long? ObservationAuditId)
{
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"Run {Run} · {Channel} · {TimeOfDay}");
}

// One unresolved observation of a run. Only run, channel, time of day and a fixed reason text: never the device message,
// operator or any person name.
public sealed record TimingReportObservationBlocker(int Run, TimingReportBlockerKind Kind, string Channel, string TimeOfDay, string Reason)
{
    // Set only for an Unassigned impulse that may be ignored after explicit confirmation (see TimingReportReadiness.ExtraImpulseTargets).
    public TimingReportIgnoreTarget? IgnoreTarget { get; init; }
    public string Describe() => string.Create(CultureInfo.InvariantCulture, $"Run {Run} · {Kind} · {Channel} · {TimeOfDay} · {Reason}");
}

// Everything that keeps one run from approval: starters without a final classification (bibs only) and unresolved observations.
public sealed record TimingReportRunBlockers(int Run, bool IsBlocked, bool HasNoStarters, IReadOnlyList<int> IncompleteBibs,
    IReadOnlyList<TimingReportObservationBlocker> Observations, TimingReportCaptureIssue CaptureIssue = TimingReportCaptureIssue.None)
{
    // Blocked by nothing but extra Unassigned impulses, every one of them identifiable: capture is usable, all starters are
    // classified and no Review or ambiguous observation remains.
    public bool IsOnlyExtraImpulses => IsBlocked && CaptureIssue == TimingReportCaptureIssue.None && !HasNoStarters
        && IncompleteBibs.Count == 0 && Observations.Count > 0 && Observations.All(x => x.IgnoreTarget is not null);
}

// The one policy for "the A timing of a run is ready for the timing report": the same test as before
// (TimingSnapshot.Complete and no TimingSnapshot.Unresolved), now with the reasons. Used by the event file when approving and by the desktop.
public sealed class TimingReportReadiness
{
    public const string Headline = "Resolve all A timing and classifications before approving the report.";

    public IReadOnlyList<TimingReportRunBlockers> Runs { get; }
    public bool IsReady => Runs.Count == 0;

    // The operator may confirm these impulses instead of resolving them one by one only when they are the one and only reason
    // that blocks every blocked run.
    public bool CanConfirmExtraImpulses => !IsReady && Runs.All(x => x.IsOnlyExtraImpulses);
    public IReadOnlyList<TimingReportIgnoreTarget> ExtraImpulseTargets => CanConfirmExtraImpulses
        ? Runs.SelectMany(x => x.Observations).Select(x => x.IgnoreTarget!).ToArray() : [];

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
        // disagree with TimingSnapshot.Complete and TimingSnapshot.Unresolved.
        var incomplete = snapshot.Results
            .Where(x => !(snapshot with { Results = [x] }).Complete)
            .OrderBy(x => x.Entry.Position).ThenBy(x => x.Bib).Select(x => x.Bib).ToArray();
        var badSplits = snapshot.Results.Concat(snapshot.Forerunners).SelectMany(x => x.Splits)
            .Where(x => x.ObservationKey is not null && x.Hundredths is null).Select(x => x.ObservationKey!).ToHashSet(StringComparer.Ordinal);
        // Ambiguity is structural, never a time window: an Unassigned impulse stays blocked when any participant still lacks an
        // assigned impulse at its position, because that impulse could be the missing one.
        var participants = snapshot.Participants.ToArray();
        bool PositionOpen(int channel) => participants.Any(p => channel switch
        {
            0 => p.StartKey is null,
            1 => p.FinishKey is null,
            _ => p.Splits.FirstOrDefault(s => s.Number == channel - 1)?.ObservationKey is null
        });
        TimingReportIgnoreTarget? Target(ObservationReview x)
        {
            var o = x.Observation;
            if (x.State != "Unassigned" || o.Kind != ObservationKind.Impulse || o.ManualEntry || o.DeviceTicks is not { } ticks
                || ticks < 0 || ticks >= DateTime.MaxValue.Ticks || o.Channel is null or < 0 or > 21
                || PositionOpen(o.Channel.Value) || badSplits.Contains(o.Key)) { return null; }
            return new(run, snapshot.ListId, o.Key, ChannelLabel(o), TimeOfDay(o), ticks, o.Precision, snapshot.AuditVersion,
                snapshot.Audit.Where(a => a.After.ObservationKey == o.Key).Select(a => (long?)a.Id).Max());
        }
        var observations = snapshot.Observations.Where(x => (snapshot with { Observations = [x] }).Unresolved > 0)
            .OrderBy(x => x.Observation.DeviceTicks is null).ThenBy(x => x.Observation.DeviceTicks).ThenBy(x => x.Observation.Key, StringComparer.Ordinal)
            .Select(x => new TimingReportObservationBlocker(run, x.State == "Review" ? TimingReportBlockerKind.Review : TimingReportBlockerKind.Unassigned,
                ChannelLabel(x.Observation), TimeOfDay(x.Observation), Reason(x, badSplits)) { IgnoreTarget = Target(x) })
            .ToArray();
        return new(run, !snapshot.Complete || snapshot.Unresolved > 0, snapshot.Results.Count == 0, incomplete, observations);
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
        if (review.State == "Unassigned") { return "Not assigned to a competitor"; }
        if (o.Kind == ObservationKind.DeviceCorrection) { return "Device changed an impulse already received"; }
        if (o.Kind == ObservationKind.Invalid) { return "Invalid or unreadable device input"; }
        if (o.Kind != ObservationKind.Impulse || o.DeviceTicks is null) { return "Input without a usable time"; }
        if (o.Channel is null or < 0 || o.Channel > 21) { return "Channel is not mapped to a timing position"; }
        if (badSplits.Contains(o.Key)) { return "Invalid intermediate split"; }
        return "Channel is not used by this competition or needs review";
    }
}
