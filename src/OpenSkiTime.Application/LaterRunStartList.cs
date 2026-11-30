using System.Globalization;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public static class LaterRunStartList
{
    public static bool TimingHasBegun(TimingReplayData data, ITimingDecoderFactory? decoders)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.List.StartedAt is not null || HasTimingInput(data, decoders);
    }

    private static bool HasTimingInput(TimingReplayData data, ITimingDecoderFactory? decoders)
    {
        if (data.Audit.Any(x => x.After.Kind != DecisionKind.StartOrder)) { return true; }
        RequireDecoderForPackets(data, decoders);
        return decoders is not null && data.Sessions.Any(session => TimingReplay.HasDecodedImpulse(session,
                data.Packets.Where(p => p.SessionId == session.Id && p.Protocol != TimingReplay.TransportStatus)
                    .OrderBy(p => p.Sequence), decoders, includeLogicalChannels: true));
    }

    private static void RequireDecoderForPackets(TimingReplayData data, ITimingDecoderFactory? decoders)
    {
        if (decoders is null && data.Packets.Any(x => x.Protocol != TimingReplay.TransportStatus))
        { throw new DomainValidationException("The timing decoder is unavailable. Reopen the event with timing support to check the recorded device input."); }
    }

    // An opened device and a queue move alone leave manually supplied results in charge.
    public static TimingSnapshot? RestoreSource(TimingReplayData data, ITimingDecoderFactory? decoders)
    {
        ArgumentNullException.ThrowIfNull(data);
        if (data.Sessions.Count == 0) { return null; }
        RequireDecoderForPackets(data, decoders);
        if (!HasTimingInput(data, decoders)) { return null; }
        return decoders is not null ? TimingReplay.Restore(data, decoders)
            : TimingEngine.Replay(data.List, [], data.Audit, 0, 1, data.Forerunners);
    }

    public static bool UsesSourceResults(StartListPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return plan.SourceListId is not null && (plan.Setup is null || plan.SourceResults.Count > 0);
    }

    public static string IncompleteMessage(int runNumber, TimingSnapshot source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var bibs = source.Results.Where(x => x.Status is not (TimingStatus.Finished or TimingStatus.DNS
            or TimingStatus.DNF or TimingStatus.DSQ or TimingStatus.NPS)).Select(x => x.Bib).Order();
        return FormattableString.Invariant($"Run {runNumber} is incomplete. Finish or classify these bibs in Timing: {string.Join(", ", bibs.Select(BibNumber))}.");
    }

    public static string? Validate(StartListPlan plan, StartListRevision previous, TimingSnapshot? source)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(previous);
        if (source is null || !UsesSourceResults(plan)) { return null; }
        if (!source.Complete) { return IncompleteMessage(previous.Plan.RunNumber, source); }

        var current = source.ToRunFinishes();
        try
        {
            var recalculated = plan.Setup is { } setup
                ? FlexStartOrder.LaterRun(previous, current, setup)
                : FisStartOrder.SecondRun(previous, current, plan.Options.ReverseCount);
            recalculated = FisStartOrder.WithChanges(recalculated, plan.Changes);
            if (Order(plan).SequenceEqual(Order(recalculated))) { return null; }
        }
        catch (DomainValidationException)
        {
            // A changed field can leave no qualifiers or invalidate a recorded move.
        }

        var saved = plan.SourceResults.ToDictionary(x => x.CompetitorId);
        var latest = current.ToDictionary(x => x.CompetitorId);
        var changes = previous.Plan.Entries.OrderBy(x => x.Bib).Select(entry =>
        {
            var before = saved.GetValueOrDefault(entry.Entrant.CompetitorId);
            var after = latest.GetValueOrDefault(entry.Entrant.CompetitorId);
            return before == after ? null : $"Bib {BibNumber(entry.Bib)} {Result(before)} → {Result(after)}";
        }).OfType<string>();
        var details = string.Join("; ", changes);
        var message = FormattableString.Invariant($"Run {previous.Plan.RunNumber} timing changed and the Run {plan.RunNumber} start order no longer matches.");
        if (details.Length > 0) { message += " " + details + "."; }
        return message + FormattableString.Invariant($" Recreate the Run {plan.RunNumber} start list in Start lists.");
    }

    public static (StartListPlan Plan, IReadOnlyList<string> Unreplayed) ReplayChanges(
        StartListPlan recreated, StartListPlan previous)
    {
        ArgumentNullException.ThrowIfNull(recreated);
        ArgumentNullException.ThrowIfNull(previous);
        var unreplayed = new List<string>();
        foreach (var change in previous.Changes ?? [])
        {
            try { recreated = FisStartOrder.Apply(recreated, change); }
            catch (DomainValidationException ex)
            {
                var entry = previous.Entries.FirstOrDefault(x => x.Entrant.CompetitorId == change.CompetitorId);
                var description = change.Kind == StartListChangeKind.Move && entry is not null
                    ? FormattableString.Invariant($"Move bib {entry.Bib} to position {change.ToPosition}")
                    : change.Kind == StartListChangeKind.ImportOrder ? "Imported start order" : "Recorded start-list change";
                unreplayed.Add($"{description}. {ex.Message}");
            }
        }
        return (recreated, unreplayed);
    }

    private static IEnumerable<(int Position, int Bib, Guid CompetitorId)> Order(StartListPlan plan)
        => plan.Entries.OrderBy(x => x.Position).Select(x => (x.Position, x.Bib, x.Entrant.CompetitorId));

    private static string BibNumber(int bib) => bib.ToString(CultureInfo.InvariantCulture);

    private static string Result(RunFinish? result) => result switch
    {
        null => "no result",
        { Status: FinishStatus.Finished } => RunResultInput.FormatTime(result.Hundredths),
        _ => result.Status.ToString(),
    };
}
