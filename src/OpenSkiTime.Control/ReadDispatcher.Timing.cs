using System.Globalization;
using OpenSkiTime.Application;
using OpenSkiTime.Timing;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    private static ReadBasis ForTiming(ReadBasis basis, Guid list, int revision, long positions)
        => basis with { List = list, Revision = revision, Evidence = ReadQuery.Digest(new { basis.Evidence, positions }) };

    internal async Task<(RunReportData Run, TimingTarget Stamp, CommandTarget Target, CompetitorTimeEntry? Eet)> TimingTargetAsync(
        Guid instance, CommandArguments args, bool eet, CancellationToken ct, bool clocks = false)
    {
        if (CaptureNeedsStorage() || workspace.Timing is not { } timing)
        { throw new TimingBlockedException("Timing is unavailable or waiting for storage. Check app.status."); }
        var generation = workspace.Session.Generation;
        var competition = ReadQuery.Resolve(await workspace.ReadRaceIndexAsync(ct), args.Text("competition")!).Id;
        var parts = eet || clocks ? RaceParts.Timing | RaceParts.SupportingClocks : RaceParts.Timing;
        var reading = await workspace.ReadRaceViewAsync(competition, parts, decoders, ct);
        var listId = args.Id("list")!.Value;
        var number = args.Number("run")!.Value;
        var run = reading.Runs.SingleOrDefault(x => x.List.Id == listId && x.List.Plan.RunNumber == number)
            ?? throw ReadQuery.Conflict();
        var positions = timing.PositionVersion;
        var basis = RaceBasis(new(instance, generation, null, null), reading, competition, parts);
        var current = ForTiming(basis, listId, run.List.Revision, positions);
        var entry = eet ? PrepareEet(args, reading, run) : null;
        if (entry is not null) { current = EetBasis(current, entry, args); }
        var support = eet ? reading.Race.SupportingClocks.Single(x => x.ListId == listId) : null;
        if (workspace.Session.Generation != generation || args.Text("basis") != ReadQuery.Digest(current) ||
            ReadQuery.Resolve(reading.Race.Series, args.Text("competition")!).Id != competition) { throw ReadQuery.Conflict(); }
        return (run, new(listId, reading.RunSelection, run.Timing.AuditVersion, positions, reading.ActiveList == listId,
                run.Timing.Observations.Count, reading.Race.Series.Revision, support?.Sessions.Count, support?.Packets.Count),
            new(generation, reading.Race.Series.Id, competition, number), entry);
    }

    private async Task<ControlReply> TimingAsync(ReadQuery query, RaceReading reading, int number)
    {
        var requested = query.Args.Text("list");
        var implicitTarget = query.Args.Text("competition") is null;
        var matches = reading.Runs.Where(x => x.List.Plan.RunNumber == number &&
            (requested is null || x.List.Id.ToString().Equals(requested, StringComparison.OrdinalIgnoreCase)) &&
            (!implicitTarget || reading.ActiveList is null || reading.ActiveList == x.List.Id)).ToArray();
        if (matches.Length != 1)
        { throw CommandArguments.Invalid("Choose one current start list. Give its list ID from startlists.list."); }
        var run = matches[0];
        var list = run.List;
        var snapshot = run.Timing;
        var active = reading.ActiveList == list.Id;
        var context = new { list.Plan.CompetitionId, run = number, list = list.Id, list.Revision, active, provisional = true, tickUnit = "100 ns" };
        var positions = workspace.Timing?.PositionVersion ?? 0;
        query.Basis = ForTiming(query.Basis, list.Id, list.Revision, positions);
        switch (query.Name)
        {
            case "timing.state":
                var timing = active ? workspace.Timing : null;
                var state = query.Answer(new
                {
                    context, counts = snapshot.Results.GroupBy(x => x.Status).ToDictionary(x => x.Key.ToString(), x => x.Count()),
                    next = RaceFlow.Waiting(snapshot).Take(5).Select(Person),
                    onCourse = RaceFlow.OnCourse(snapshot).Select(row => new
                    { athlete = Person(row), runningHundredths = timing?.RunningHundredths(row.StartKey) }),
                    snapshot.NeedsReview, snapshot.Unresolved, snapshot.Complete,
                    positions = Enumerable.Range(0, 2 + list.Plan.Competition.IntermediateCount).Select(position =>
                    {
                        var expected = timing?.ExpectedBib(position);
                        return new
                        {
                            position = Position(position), held = timing?.IsHeld(position), expected = Bib(expected),
                            expectedForerunner = Letter(snapshot, expected)
                        };
                    }), follow = timing?.FollowsOrder, pending = timing?.Pending, fault = timing?.Fault is not null, stopping = timing?.IsStopping
                });
                if (active && (timing is not { IsActive: true } || !ReferenceEquals(timing.Snapshot, snapshot) || timing.PositionVersion != positions))
                { throw ReadQuery.Conflict(); }
                return state;
            case "timing.ranking":
                var category = query.Args.Text("class");
                var ranked = await reading.RankingAsync(run, decoders);
                return query.Page(ranked.Where(x => category is null || x.Place.Category.Equals(category, StringComparison.OrdinalIgnoreCase))
                    .Select(Placing), context);
            case "timing.timestamps":
                var filter = query.Args.Text("state");
                var position = query.Args.Text("position")?.ToLowerInvariant();
                if (position is not null && !Enumerable.Range(0, 2 + list.Plan.Competition.IntermediateCount).Any(i => Position(i) == position))
                { throw CommandArguments.Invalid("Give start, finish or a configured intermediate such as i1."); }
                return query.Page(snapshot.Observations.Reverse().Where(x =>
                    (filter is null || x.State.Equals(filter, StringComparison.OrdinalIgnoreCase)) &&
                    (position is null || Position(x.Observation.Channel) == position) &&
                    (query.Args.Number("bib") is not { } bib || x.Bib == bib)).Select(x => Stamp(snapshot, x)), context);
            case "timing.competitor":
                var result = snapshot.Results.FirstOrDefault(x => x.Bib == query.Args.Number("bib")) ??
                    throw CommandArguments.Invalid("The bib is not on this start list.");
                var start = snapshot.Observations.FirstOrDefault(x => x.Observation.Key == result.StartKey)?.Observation.DeviceTicks;
                var finish = snapshot.Observations.FirstOrDefault(x => x.Observation.Key == result.FinishKey)?.Observation.DeviceTicks;
                bool ForCompetitor(TimingDecision d) => d.Bib == result.Bib || d.CompetitorId == result.CompetitorId;
                object Decision(TimingDecision d) => new
                {
                    d.Kind, d.ObservationKey, d.CompetitorId, bib = Bib(d.Bib), forerunnerLetter = Letter(snapshot, d.Bib),
                    d.Ignored, d.Status, d.Hundredths, d.StartOrder, d.Disqualification, d.Timestamp
                };
                return query.Answer(new
                {
                    context, athlete = Person(result), result.Status, result.Hundredths, result.Time, result.StartKey, result.FinishKey,
                    result.StartManual, result.FinishManual, result.StartEet, result.FinishEet, result.Splits, result.Disqualification,
                    timestamps = snapshot.Observations.Where(x => x.Bib == result.Bib).Select(x => Stamp(snapshot, x)),
                    unassigned = snapshot.Observations.Where(x => x.State == "Unassigned" && x.Observation.DeviceTicks is { } ticks
                        && ticks >= start && (finish is null || ticks <= finish)).Select(x => Stamp(snapshot, x)),
                    decisions = snapshot.Audit.Where(x => ForCompetitor(x.Before) || ForCompetitor(x.After)).Select(x =>
                        new { x.Id, x.Operator, x.Reason, x.At, before = Decision(x.Before), after = Decision(x.After), x.ReversesId })
                });
            case "timing.eet-preview":
                var entry = PrepareEet(query.Args, reading, run);
                query.Basis = EetBasis(query.Basis, entry, query.Args);
                return query.Answer(new { context, calculation = entry.Eet, entry.Replacing,
                    time = TimingTime.FormatTimeOfDay(entry.Eet!.ResultTimeOfDay, entry.Eet.ResultPrecision) });
            case "timing.history":
                return query.Page(snapshot.Audit.OrderByDescending(x => x.Id).Select(x => new
                {
                    x.Id, x.At, x.Operator, x.Reason, x.ReversesId, x.BatchId, before = Decision(x.Before), after = Decision(x.After)
                }), context);
            case "timing.clocks":
                return Clocks(query, reading, run);
            default: throw CommandArguments.Invalid("Unknown timing command.");
        }
    }

    private static object Person(TimingResult row) => new
    {
        bib = row.IsForerunner ? (int?)null : row.Bib, row.ForerunnerLetter, row.CompetitorId, row.Entry.Entrant.Athlete.Surname, row.Entry.Entrant.Athlete.FirstName
    };

    private static object Placing((RunPlacing Place, int? Rank) ranked)
    {
        var place = ranked.Place;
        return new
        {
            athlete = Person(place.Result), place.Category, ranked.Rank, runRank = place.Rank, place.Result.Status,
            place.Result.Hundredths, place.Result.Time, gapHundredths = place.Gap, totalHundredths = place.Total,
            totalTime = TimingTime.Format(place.Total), totalGapHundredths = place.TotalGap, place.Result.Splits, place.IntermediateRanks
        };
    }

    private static string? Position(int? value) => value switch
    {
        null => null, 0 => "start", 1 => "finish", _ => "i" + (value.Value - 1).ToString(CultureInfo.InvariantCulture)
    };

    private static int? Bib(int? key) => key is > 0 and < TimingForerunner.FirstKey ? key : null;

    private static string? Letter(TimingSnapshot snapshot, int? key) => key is >= TimingForerunner.FirstKey
        ? snapshot.Forerunners.FirstOrDefault(x => x.Bib == key)?.ForerunnerLetter : null;

    private static object Stamp(TimingSnapshot snapshot, ObservationReview review)
    {
        var o = review.Observation;
        return new
        {
            o.Key, o.SessionId, o.PacketSequence, o.Kind, o.DeviceTicks, o.Precision, time = TimingTime.FormatTimeOfDay(o.DeviceTicks),
            position = Position(o.Channel), o.PhysicalChannel, o.RecordNumber, o.Manual, o.ManualEntry, o.EntrySource,
            o.Memory, bib = Bib(review.Bib), forerunnerLetter = Letter(snapshot, review.Bib), review.State, review.Ignored, review.DuplicateOf
        };
    }

    private ControlReply Clocks(ReadQuery query, RaceReading reading, RunReportData run)
    {
        var supporting = reading.Race.SupportingClocks.Single(x => x.ListId == run.List.Id)
            .ForRun(TimingReplay.UsesTraining(run.Source)).Decode(decoders);
        var hand = HandTimingComparison.Compare(run.Timing, supporting.Where(x => x.Role != AuxiliaryTimingRole.B)
            .Select(x => x.Observation).ToArray(), [0, 1]);
        var backup = new BackupMonitor().Update(run.List.Id, run.Timing,
            supporting.Where(x => x.Role == AuxiliaryTimingRole.B).Select(x => x.Observation).ToArray(),
            workspace.Environment.Clock.GetUtcNow(), new());
        var roles = Enum.GetValues<AuxiliaryTimingRole>().Select(role =>
        {
            var state = workspace.Auxiliary?.State(role);
            return new { role, receiving = state?.IsReceiving == true && state.ListId == run.List.Id };
        }).ToArray();
        var alerts = desktop(query.Name).Warnings;
        var warnings = alerts?.ListId == run.List.Id
            ? new { alerts.Key, total = alerts.Comparison.Warnings.Count, messages = alerts.Comparison.Warnings.Take(3) } : null;
        return query.Page(backup.Rows.Where(x => !x.IsElapsed).Select(x => (object)new
        {
            clock = "B", bib = Bib(x.Bib), position = x.Position.ToLowerInvariant(), x.ATicks, x.BTicks, x.DifferenceTicks,
            a = TimingTime.FormatTimeOfDay(x.ATicks), b = TimingTime.FormatTimeOfDay(x.BTicks)
        }).Concat(hand.Select(x => new
        {
            clock = "hand", bib = Bib(x.Bib), x.ForerunnerLetter, position = Position(x.Position), x.ATicks, x.HandTicks, x.HandPrecision,
            x.DifferenceTicks, x.State, a = TimingTime.FormatTimeOfDay(x.ATicks), hand = TimingTime.FormatTimeOfDay(x.HandTicks)
        })), new { run.List.Plan.CompetitionId, run.List.Plan.RunNumber, roles, warnings, tickUnit = "100 ns" });
    }
}
