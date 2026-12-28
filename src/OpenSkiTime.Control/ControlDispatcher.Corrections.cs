using System.Globalization;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;

namespace OpenSkiTime.AiControl;

public sealed partial class ControlDispatcher
{
    private async Task<PreparedChange> PrepareTimedListAsync(ControlHello client, ControlCommand command,
        ControlRequest request, CancellationToken ct)
    {
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        var (run, stamp, target, _) = await reads.TimingTargetAsync(client.Instance, args, eet: false, ct);
        var edit = new OpenEdit(EditorKind.StartList, Competition: target.CompetitionId);
        if (command.Name == "timing.set-aside")
        {
            if (workspace.Session.TimingVisible || workspace.Timing?.IsActive == true || workspace.Auxiliary?.IsActive == true || !TimingReplay.UsesTraining(run.Source))
            { throw new TimingBlockedException("Choose a training run and leave Timing first."); }
            return new(target, command.Risk, "Set training aside",
                $"{run.List.Plan.Competition.ShortLabel} · Run {target.Run} · preserve {run.Source.Packets.Count} packets on list revision {run.List.Revision} and create a new list.",
                args.Text("basis")!, edit, (context, token) => workspace.SetTrainingAsideAsync(stamp.ListId, stamp.SeriesRevision, context, token));
        }
        var desk = await workspace.ReadCompetitorDeskAsync(ct);
        var series = workspace.Session.Series ?? throw new SeriesConflictException();
        if (desk.Revision != stamp.SeriesRevision || target.SeriesId != series.Id) { throw new SeriesConflictException(); }
        var id = reads.CompetitorId(args, "competitor");
        var old = id is null ? null : desk.Competitors.SingleOrDefault(x => x.Id == id) ?? throw ReadQuery.Conflict();
        var athlete = CompetitorFields(args, old?.Values, series.Values.EndDate.Year, desk);
        var list = loadedList?.Invoke();
        var (points, info, offline) = LateEntryPoints.Resolve(run.List, desk, list, id, LateEntryPoints.VerifiedMatch(athlete, list));
        return new(target, command.Risk, "Late entry", athlete.Surname, args.Text("basis")!, edit,
            (context, token) => workspace.AddLateCompetitorAsync(new(stamp.ListId, desk.Revision, id, athlete,
                args.Text("class") ?? "", args.Number("bib")!.Value, args.Number("position")!.Value, context.Operator, args.Text("reason")!,
                context.At, args.Text("jury"), args.Flag("missing_points") == true, offline ? points : null, offline ? info : null),
                context with { Timing = stamp }, token));
    }

    private async Task<PreparedChange> PrepareCorrectionAsync(ControlHello client, ControlCommand command,
        ControlRequest request, CancellationToken ct)
    {
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        var (run, stamp, target, eet) = await reads.TimingTargetAsync(client.Instance, args, command.Name == "timing.eet", ct);
        if (!workspace.Session.TimingVisible || workspace.Timing?.ListId != stamp.ListId)
        { throw new TimingBlockedException("Open the run in Timing first."); }
        workspace.Timing.CheckTarget(stamp);
        var reason = args.Text("reason")?.Trim();
        return new(target, command.Risk, "Change timing", command.Summary, args.Text("basis")!,
            new(EditorKind.Timing, Competition: target.CompetitionId), (context, token) =>
            workspace.ChangeTimingAsync(context with { Timing = stamp, TimingReason = reason },
                (timing, bound) => eet is null ? CorrectAsync(command.Name, args, run.Timing, timing, bound, token)
                    : timing.EnterCompetitorTimeAsync(stamp.ListId, eet, bound, reason!, token), token));
    }

    private static Task CorrectAsync(string command, CommandArguments args, TimingSnapshot snapshot,
        TimingWorkspace timing, CommandContext context, CancellationToken ct)
    {
        var reason = context.TimingReason!;
        var list = snapshot.ListId;
        switch (command)
        {
            case "timing.signal":
                return SignalAsync(args, snapshot, timing, context, ct);
            case "timing.classify":
                var bib = TimingBib(args, snapshot);
                var status = args.Text("status") == "clear" ? (TimingStatus?)null : Enum.Parse<TimingStatus>(args.Text("status")!);
                DisqualificationDetails? details = args.Number("gate") is null && args.Text("rule") is null && args.Text("judge") is null
                    ? null : new(args.Number("gate"), args.Text("rule") ?? "", args.Text("judge") ?? "");
                if (details is not null && status != TimingStatus.DSQ)
                { throw CommandArguments.Invalid("Only DSQ takes a gate, rule or judge."); }
                if (args.Flag("expected") == true)
                {
                    if (status != TimingStatus.DNS) { throw CommandArguments.Invalid("Only DNS accepts expected."); }
                    return timing.ClassifyExpectedStarterAsync(bib, TimingStatus.DNS, context, reason, ct);
                }
                return timing.CorrectStatusesAsync([bib], status, context, reason, details, ct);
            case "timing.time":
                var competitor = snapshot.Results.SingleOrDefault(x => x.Bib == args.Number("bib"))
                    ?? throw CommandArguments.Invalid("Give a competing bib on this run.");
                var time = args.Number("hundredths");
                if (time.HasValue == (args.Flag("clear") == true)) { throw CommandArguments.Invalid("Give hundredths or clear, never both."); }
                return timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: competitor.CompetitorId, Hundredths: time), context, reason, ct);
            case "timing.timestamp":
                return timing.AddManualTimestampAsync(list, Position(args.Text("position")!), args.Text("time")!, context, reason, ct);
            case "timing.enter":
                var channel = Position(args.Text("position")!);
                var racer = args.Number("bib")!.Value;
                var entry = new CompetitorTimeEntry(racer, channel, Enum.Parse<ManualTimeSource>(args.Text("source")!),
                    args.Text("time"), args.Text("reference"), Replacing: CompetitorTimeEntry.AssignedKeys(snapshot, racer, channel));
                return timing.EnterCompetitorTimeAsync(list, entry, context, reason, ct);
            case "timing.return":
                var returning = TimingBib(args, snapshot);
                var result = snapshot.Participants.SingleOrDefault(x => x.Bib == returning && x.Status is TimingStatus.OnCourse or TimingStatus.Finished)
                    ?? throw CommandArguments.Invalid("Choose an on-course or finished racer.");
                var keys = snapshot.Observations.Where(x => x.Bib == returning && !x.Ignored && x.DuplicateOf is null &&
                    x.Observation.Kind == ObservationKind.Impulse).Select(x => x.Observation.Key).ToArray();
                return timing.MoveToStartAsync(list, returning, result.StartKey, keys, context, result, ct);
            case "timing.reorder":
                var moving = args.Number("bib")!.Value;
                var other = args.Number("other");
                var place = args.Text("place");
                if ((place == "next") == other.HasValue) { throw CommandArguments.Invalid("Give another bib only for before or after."); }
                return place == "next" ? timing.MoveWaitingToNextAsync(moving, context, ct)
                    : timing.MoveWaitingRelativeAsync(moving, other!.Value, visuallyAbove: place == "after", context, ct);
            case "timing.undo":
                if (!long.TryParse(args.Text("audit"), NumberStyles.None, CultureInfo.InvariantCulture, out var audit) ||
                    !snapshot.Audit.Any(x => x.Id == audit)) { throw CommandArguments.Invalid("Choose a decision from this run's history."); }
                return timing.UndoAsync(audit, context, reason, ct);
            default: throw CommandArguments.Invalid("Unknown timing correction.");
        }
    }

    private static Task SignalAsync(CommandArguments args, TimingSnapshot snapshot, TimingWorkspace timing,
        CommandContext context, CancellationToken ct)
    {
        var key = args.Text("key")!;
        var signal = snapshot.Observations.SingleOrDefault(x => x.Observation.Key == key)
            ?? throw CommandArguments.Invalid("Choose a timestamp on this run.");
        var action = args.Text("action");
        if (action is "release" or "ignore" && (args.Number("bib") is not null || args.Text("forerunner") is not null))
        { throw CommandArguments.Invalid("Omit the bib and forerunner when releasing or ignoring a timestamp."); }
        int? bib = action is "assign" or "move" ? TimingBib(args, snapshot) : null;
        var decision = new TimingDecision(DecisionKind.Assignment, key, Bib: bib, Ignored: action == "ignore");
        var before = TimingEngine.CurrentDecision(decision, snapshot.Audit);
        if (action == "move")
        {
            var source = snapshot.Observations.Where(x => x.Bib == bib && !x.Ignored && x.DuplicateOf is null &&
                x.Observation.Kind == ObservationKind.Impulse && x.Observation.Channel == signal.Observation.Channel)
                .Select(x => x.Observation.Key).ToArray();
            return timing.MoveTimestampAsync(snapshot.ListId, bib!.Value, key, before, source, context, ct);
        }
        return timing.CorrectAsync(decision, context, context.TimingReason!, before, ct);
    }
}
