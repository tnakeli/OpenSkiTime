using OpenSkiTime.Domain;

namespace OpenSkiTime.Timing;

public static class TimingEngine
{
    public static TimingSnapshot Replay(StartListRevision list, IReadOnlyList<TimingObservation> observations,
        IReadOnlyList<TimingAudit> audit, int startChannel, int finishChannel, IReadOnlyList<TimingForerunner>? forerunners = null)
    {
        ArgumentNullException.ThrowIfNull(list);
        ArgumentNullException.ThrowIfNull(observations);
        ArgumentNullException.ThrowIfNull(audit);
        var decisions = new Dictionary<string, TimingDecision>(StringComparer.Ordinal);
        foreach (var change in audit.OrderBy(x => x.Id)) { decisions[DecisionKey(change.After)] = change.After; }
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        var physical = new HashSet<string>(StringComparer.Ordinal);
        var reviewed = new List<ObservationReview>();
        foreach (var observation in WithManualEntries(observations, audit))
        {
            if (observation.Memory == DeviceMemoryRole.Notice) { reviewed.Add(new(observation, null, false, null, "Notice")); continue; }
            if (observation.Kind == ObservationKind.Information) { continue; }
            decisions.TryGetValue("a:" + observation.Key, out var decision);
            var duplicate = seen.GetValueOrDefault(observation.Fingerprint);
            if (duplicate is null) { seen[observation.Fingerprint] = observation.Key; }
            var changedImpulse = observation.Kind == ObservationKind.Impulse && !observation.ManualEntry && duplicate is null
                && !physical.Add($"{observation.Source}:{observation.DeviceTicks}:{observation.Channel}");
            var bib = decision?.Bib;
            var ignored = decision?.Ignored == true;
            var usable = !changedImpulse && observation.Kind == ObservationKind.Impulse && observation.DeviceTicks is not null
                && (observation.Channel == startChannel || observation.Channel == finishChannel
                    || observation.Channel >= 2 && observation.Channel < 2 + list.Plan.Competition.IntermediateCount);
            var reviewedObservation = changedImpulse ? observation with { Kind = ObservationKind.DeviceCorrection,
                Message = "Previously received impulse changed on the device/server. Review the original assignment: " + observation.Message } : observation;
            var unusedIntermediate = !changedImpulse && duplicate is null && observation.Kind == ObservationKind.Impulse
                && observation.Channel is >= 2 and <= 21
                && observation.Channel >= 2 + list.Plan.Competition.IntermediateCount;
            reviewed.Add(new(reviewedObservation, bib, ignored || unusedIntermediate, duplicate,
                ignored || unusedIntermediate ? "Ignored" : duplicate is not null ? "Duplicate" : !usable ? "Review" : bib is null ? "Unassigned" : "Assigned"));
        }
        // The latest recorded Jury decision of a start-order move, by competitor.
        var juryReferences = (list.Plan.Changes ?? []).Where(x => x.Kind == StartListChangeKind.Move && x.Jury is not null && x.CompetitorId is not null)
            .GroupBy(x => x.CompetitorId!.Value).ToDictionary(x => x.Key, x => x.Last().Jury!.Reference);
        var rows = new List<TimingResult>();
        var assignedByBib = reviewed.Where(x => x.Bib is not null && x.State == "Assigned")
            .GroupBy(x => x.Bib!.Value).ToDictionary(x => x.Key, x => x.Select(r => r.Observation).ToArray());
        // Forerunners use the same impulse rules and get their times (they test the timing), but only competitors are
        // ranked and form the results; live timing and results never carry a forerunner's time.
        var forerunnerRows = new List<TimingResult>();
        foreach (var (forerunner, index) in (forerunners ?? []).Select((x, i) => (x, i)))
        { forerunnerRows.Add(Evaluate(forerunner.Entry(index + 1)) with { IsForerunner = true, ForerunnerLetter = forerunner.Letter }); }
        foreach (var entry in list.Plan.Entries) { rows.Add(Evaluate(entry)); }
        EetPair? StaleEetReference(IEnumerable<TimingObservation> times)
        {
            foreach (var time in times.Where(x => x.EntrySource == ManualTimeSource.Eet))
            {
                if (decisions.GetValueOrDefault(DecisionKey(new(DecisionKind.ManualTime, time.Key)))?.Timestamp?.Eet is not { } eet) { continue; }
                var stale = eet.Pairs.FirstOrDefault(pair => assignedByBib.GetValueOrDefault(pair.Bib) is not { } own
                    || own.Count(x => x.Channel == eet.Channel) != 1 || !own.Any(x => x.Key == pair.AKey && x.DeviceTicks == pair.ATicks));
                if (stale is not null) { return stale; }
            }
            return null;
        }
        TimingResult Evaluate(StartListEntry entry)
        {
            var id = entry.Entrant.CompetitorId;
            var assigned = assignedByBib.GetValueOrDefault(entry.Bib) ?? [];
            var starts = assigned.Where(x => x.Channel == startChannel).ToArray();
            var finishes = assigned.Where(x => x.Channel == finishChannel).ToArray();
            var status = TimingStatus.Ready;
            long? time = null;
            var detail = string.Empty;
            if (starts.Length > 1 || finishes.Length > 1) { status = TimingStatus.Review; detail = "Multiple impulses assigned. Unassign or ignore the extra observation."; }
            else if (starts.Length == 0 && finishes.Length > 0) { status = TimingStatus.Review; detail = "Finish without start."; }
            else if (starts.Length == 1 && finishes.Length == 0) { status = TimingStatus.OnCourse; }
            else if (starts.Length == 1 && finishes.Length == 1)
            {
                var elapsed = Elapsed(starts[0], finishes[0], finish: true);
                if (elapsed.Problem == ElapsedProblem.DifferentClock)
                { status = TimingStatus.Review; detail = "Start and finish belong to different device clock sessions. Correct the time using verified timing."; }
                else if (elapsed.Problem == ElapsedProblem.NotAfterStart)
                { status = TimingStatus.Review; detail = "Finish is not at least one hundredth after start. Check the assigned competitor and device clock."; }
                else if (elapsed.Problem == ElapsedProblem.OverTwoHours)
                { status = TimingStatus.Review; detail = "Elapsed time exceeds two hours. Check the device date or correct the time."; }
                else if (elapsed.Problem == ElapsedProblem.LowPrecision)
                { status = TimingStatus.Review; detail = "Device output precision is too low. Gate inputs need at least milliseconds; device keyboard inputs need at least hundredths."; }
                else
                {
                    status = TimingStatus.Finished;
                    time = elapsed.Hundredths;
                    var sources = new[] { starts[0].EntrySource, finishes[0].EntrySource };
                    if (sources.Contains(ManualTimeSource.Hand)) { detail = "Includes a manually entered time; verify against backup timing."; }
                    else if (starts[0].Manual && !starts[0].ManualEntry || finishes[0].Manual && !finishes[0].ManualEntry)
                    { detail = "Includes a device keyboard impulse; verify against backup timing."; }
                    else if (sources.Contains(ManualTimeSource.Eet)) { detail = "Includes an EET replacement time · see history."; }
                    else if (sources.Contains(ManualTimeSource.DeviceRecord)) { detail = "Includes a System A time entered from the device record · see history."; }
                    else if (starts[0].Memory == DeviceMemoryRole.Recovered || finishes[0].Memory == DeviceMemoryRole.Recovered)
                    { detail = "Includes a System A time received from the device memory · see history."; }
                }
            }
            // A saved EET stays valid only while every System A time it was calculated from is still its reference
            // competitor's only assigned impulse at that position; otherwise it needs a new calculation.
            // Intermediate times depend on the start whatever the result's status.
            var staleStart = StaleEetReference(starts) is not null;
            if (status is TimingStatus.Finished or TimingStatus.OnCourse && StaleEetReference(starts.Concat(finishes)) is { } stale)
            {
                status = TimingStatus.Review; time = null;
                detail = $"The EET uses the System A time of bib {stale.Bib}, which changed afterwards. Calculate the EET again.";
            }
            if (decisions.TryGetValue("t:" + id, out var correction) && correction.Hundredths is { } corrected)
            { time = corrected; status = TimingStatus.Finished; detail = "Corrected time · see history"; }
            if (decisions.TryGetValue("s:" + id, out var classification) && classification.Status is { } classified)
            { status = classified; time = null; detail = "Operator classification · see history"; }
            var splits = Enumerable.Range(1, list.Plan.Competition.IntermediateCount).Select(number =>
            {
                var pulses = assigned.Where(x => x.Channel == number + 1).ToArray();
                var pulse = pulses.FirstOrDefault();
                if (pulse is null) { return new TimingSplit(number, null, null, "Awaiting intermediate"); }
                var elapsed = starts.Length == 1 ? Elapsed(starts[0], pulse, finish: false) : default;
                var valid = pulses.Length == 1 && starts.Length == 1 && elapsed.Problem == ElapsedProblem.None
                    && (finishes.Length == 0 || pulse.DeviceTicks < finishes[0].DeviceTicks);
                return new TimingSplit(number, pulse.Key, valid ? elapsed.Hundredths : null,
                    valid ? "" : "Review intermediate impulses / clock continuity")
                {
                    Manual = pulse.EntrySource == ManualTimeSource.Hand || starts.Length == 1 && starts[0].EntrySource == ManualTimeSource.Hand,
                    Eet = pulse.EntrySource == ManualTimeSource.Eet || starts.Length == 1 && starts[0].EntrySource == ManualTimeSource.Eet
                };
            }).ToArray();
            // Intermediate times measured from an outdated EET start are not valid either.
            if (staleStart) { splits = OutdatedStartSplits(splits); }
            return new(entry, status, time, null, starts.FirstOrDefault()?.Key, finishes.FirstOrDefault()?.Key, detail)
            { Splits = splits, JuryReference = juryReferences.GetValueOrDefault(entry.Entrant.CompetitorId), Disqualification = status == TimingStatus.DSQ ? classification?.Disqualification : null,
              StartManual = starts.Length == 1 && starts[0].EntrySource == ManualTimeSource.Hand,
              FinishManual = finishes.Length == 1 && finishes[0].EntrySource == ManualTimeSource.Hand,
              StartEet = starts.Length == 1 && starts[0].EntrySource == ManualTimeSource.Eet,
              FinishEet = finishes.Length == 1 && finishes[0].EntrySource == ManualTimeSource.Eet };
        }
        var startOrder = OperatedStartOrder(list.Plan, decisions.GetValueOrDefault("q")?.StartOrder);
        TimingSnapshot Snapshot(IReadOnlyList<TimingResult> results)
        {
            // Forerunners test the timing: an inconsistent intermediate of theirs needs review like a competitor's.
            var badSplits = results.Concat(forerunnerRows).SelectMany(x => x.Splits).Where(x => x.ObservationKey is not null && x.Hundredths is null)
                .Select(x => x.ObservationKey!).ToHashSet(StringComparer.Ordinal);
            var finishedTimes = results.Where(x => x.Status == TimingStatus.Finished).Select(x => x.Hundredths).ToArray();
            return new(list.Id, audit.Count == 0 ? 0 : audit[^1].Id,
                results.Select(x => x with { Rank = x.Status == TimingStatus.Finished ? ResultOrder.Rank(x.Hundredths, finishedTimes) : null }).ToArray(),
                reviewed.Select(x => badSplits.Contains(x.Observation.Key) ? x with { State = "Review" } : x).ToArray(), audit.ToArray())
            { StartOrder = startOrder, Forerunners = forerunnerRows };
        }
        // A saved EET must still be the calculation the selection rule gives on the run as it is now (start corrections
        // can change who started before); otherwise it needs a new calculation. The audited calculation is unchanged.
        // A result put in review can make another EET outdated, so this repeats until nothing changes.
        IReadOnlyList<TimingResult> current = rows;
        while (true)
        {
            var snapshot = Snapshot(current);
            var changed = false;
            current = current.Select(x =>
            {
                if (!x.StartEet && !x.FinishEet) { return x; }
                var startProblem = x.StartEet ? EetSelectionProblem(snapshot, x, x.StartKey, decisions) : null;
                var problem = startProblem ?? (x.FinishEet ? EetSelectionProblem(snapshot, x, x.FinishKey, decisions) : null);
                if (problem is null) { return x; }
                var updated = x;
                // The result needs review; intermediate times measured from an outdated start are withdrawn whatever its status.
                if (x.Status is TimingStatus.Finished or TimingStatus.OnCourse) { updated = updated with { Status = TimingStatus.Review, Hundredths = null, Detail = problem }; }
                if (startProblem is not null && x.Splits.Any(s => s.ObservationKey is not null && s.Hundredths is not null)) { updated = updated with { Splits = OutdatedStartSplits(x.Splits) }; }
                changed |= !ReferenceEquals(updated, x);
                return updated;
            }).ToArray();
            if (!changed) { return snapshot; }
        }
    }

    private static TimingSplit[] OutdatedStartSplits(IEnumerable<TimingSplit> splits) => splits
        .Select(x => x.ObservationKey is null ? x : x with { Hundredths = null, Detail = "Review: the EET start needs a new calculation" }).ToArray();

    private static string? EetSelectionProblem(TimingSnapshot snapshot, TimingResult result, string? key, Dictionary<string, TimingDecision> decisions)
    {
        if (key is null || decisions.GetValueOrDefault(DecisionKey(new(DecisionKind.ManualTime, key)))?.Timestamp?.Eet is not { } eet) { return null; }
        try
        {
            var prepared = EetPreparation.Placed(EetPreparation.Prepare(snapshot, result.Bib, eet.Channel, [], 0), eet.ResultTimeOfDay);
            return EetPreparation.SelectionMatches(prepared, eet) ? null
                : "The EET references are no longer the competitors started nearest before (start order changed). Calculate the EET again.";
        }
        catch (DomainValidationException) { return "The EET references can no longer be checked. Calculate the EET again."; }
    }

    // Operator-entered timestamps come only from audited ManualTime decisions (their latest state, so an undo removes
    // the entry and a redo restores it). Each is placed in journal order right after the device impulse it was entered
    // against, so history order is the same live and after reopening; entries made before any device input lead.
    private static IEnumerable<TimingObservation> WithManualEntries(IReadOnlyList<TimingObservation> observations,
        IReadOnlyList<TimingAudit> audit)
    {
        var latest = new Dictionary<string, TimingAudit>(StringComparer.Ordinal);
        foreach (var change in audit.Where(x => x.After.Kind == DecisionKind.ManualTime).OrderBy(x => x.Id))
        { latest[change.After.ObservationKey!] = change; }
        var manual = latest.Values.Where(x => x.After.Timestamp is not null).Select(change =>
        {
            var entry = change.After.Timestamp!;
            var label = entry.Source switch
            {
                ManualTimeSource.DeviceRecord => "System A time from the device record",
                ManualTimeSource.Eet => "EET replacement time",
                _ => "Manual time"
            };
            return new TimingObservation(change.After.ObservationKey!, Guid.Empty, 0, "Manual entry",
                "manual-entry:" + change.After.ObservationKey, ObservationKind.Impulse, entry.Channel, entry.DeviceTicks,
                entry.Precision, null, !entry.IsSystemA, entry.ClockId, $"{label} entered by {change.Operator} · {change.Reason}")
            { ManualEntry = true, EntrySource = entry.Source };
        }).ToArray();
        if (manual.Length == 0) { return observations; }
        var byReference = manual.Where(x => latest[x.Key].After.Timestamp!.ReferenceKey is not null)
            .ToLookup(x => latest[x.Key].After.Timestamp!.ReferenceKey!, StringComparer.Ordinal);
        var keys = observations.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
        var merged = new List<TimingObservation>(observations.Count + manual.Length);
        merged.AddRange(manual.Where(x => latest[x.Key].After.Timestamp!.ReferenceKey is null));
        foreach (var observation in observations)
        {
            merged.Add(observation);
            merged.AddRange(byReference[observation.Key]);
        }
        merged.AddRange(manual.Where(x => latest[x.Key].After.Timestamp!.ReferenceKey is { } reference && !keys.Contains(reference)));
        return merged;
    }

    // Timy keyboard impulses carry the manual marker and may contain only hundredths.
    // They use the same exact scale/calculation; this does not claim automatic gate timing or verified EET.
    private static bool HasUsablePrecision(TimingObservation observation) => observation.Precision >= (observation.Manual ? 2 : 3);

    // The one elapsed-time rule shared by results, splits and drag previews: same clock session,
    // usable source precision, at most two hours, then subtraction on the full tick scale before
    // truncation to hundredths. A finish must be at least one hundredth after start; an
    // intermediate only has to be later than start.
    public static TimingElapsed Elapsed(TimingObservation start, TimingObservation end, bool finish)
    {
        ArgumentNullException.ThrowIfNull(start);
        ArgumentNullException.ThrowIfNull(end);
        if (start.DeviceTicks is not { } startTicks || end.DeviceTicks is not { } endTicks)
        { throw new ArgumentException("Elapsed time needs two device timestamps.", start.DeviceTicks is null ? nameof(start) : nameof(end)); }
        var elapsed = endTicks - startTicks;
        var problem = start.ClockId != end.ClockId ? ElapsedProblem.DifferentClock
            : elapsed < (finish ? TimingTime.TicksPerHundredth : 1) ? ElapsedProblem.NotAfterStart
            : elapsed > TimeSpan.FromHours(2).Ticks ? ElapsedProblem.OverTwoHours
            : !HasUsablePrecision(start) || !HasUsablePrecision(end) ? ElapsedProblem.LowPrecision
            : ElapsedProblem.None;
        // Alpine elapsed times are truncated, never rounded up.
        return new(problem == ElapsedProblem.None ? elapsed / TimingTime.TicksPerHundredth : null, problem);
    }

    // Side-effect free "what if" for assigning one recorded impulse to a competitor. It reads the
    // given snapshot only and applies the same rules Replay would after the existing drop action
    // (which displaces the competitor's other impulses on the same channel).
    public static AssignmentPreview PreviewAssignment(TimingSnapshot snapshot, int bib, string observationKey,
        int startChannel, int finishChannel)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(observationKey);
        var target = snapshot.Observations.FirstOrDefault(x => x.Observation.Key == observationKey)?.Observation;
        if (target is not { Kind: ObservationKind.Impulse, DeviceTicks: { } targetTicks, Channel: { } channel })
        { return new(bib, null, null, "Not a timing impulse"); }
        if (channel == startChannel) { return new(bib, channel, null, "Start timestamp"); }
        var assigned = snapshot.Observations.Where(x => x.Bib == bib && x.State == "Assigned"
            && x.Observation.Key != observationKey).Select(x => x.Observation).ToArray();
        var starts = assigned.Where(x => x.Channel == startChannel).ToArray();
        if (starts.Length == 0) { return new(bib, channel, null, "No start time"); }
        if (starts.Length > 1) { return new(bib, channel, null, "No start time: multiple start impulses"); }
        var finish = channel == finishChannel;
        var elapsed = Elapsed(starts[0], target, finish);
        var problem = elapsed.Problem switch
        {
            ElapsedProblem.DifferentClock => "Invalid: different device clock",
            ElapsedProblem.NotAfterStart => targetTicks < starts[0].DeviceTicks ? "Invalid: time is before start" : "Invalid: time is not after start",
            ElapsedProblem.OverTwoHours => "Invalid: over two hours after start",
            ElapsedProblem.LowPrecision => "Invalid: device precision too low",
            _ => null
        };
        var finishes = assigned.Where(x => x.Channel == finishChannel).ToArray();
        if (problem is null && !finish && finishes.Length > 0 && targetTicks >= finishes[0].DeviceTicks)
        { problem = "Invalid: time is after finish"; }
        return new(bib, channel, problem is null ? elapsed.Hundredths : null, problem);
    }

    public static string DecisionKey(TimingDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        return decision.Kind switch
        {
            DecisionKind.Assignment => "a:" + decision.ObservationKey,
            DecisionKind.Status => "s:" + decision.CompetitorId,
            DecisionKind.Time => "t:" + decision.CompetitorId,
            DecisionKind.StartOrder => "q",
            DecisionKind.ManualTime => "m:" + decision.ObservationKey,
            _ => throw new DomainValidationException("Unknown timing correction.")
        };
    }

    public static IReadOnlyList<int> OperatedStartOrder(StartListPlan plan, string? savedOrder)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (savedOrder is null) { return plan.Entries.OrderBy(x => x.Position).Select(x => x.Bib).ToArray(); }
        var startOrder = ParseStartOrder(savedOrder);
        if (plan.Changes?.Any(x => x.Kind == StartListChangeKind.AddLateEntry) != true) { return startOrder; }
        // Older queue decisions can predate an insertion. Keep their relative order and
        // place each missing bib before its next neighbour in the official order.
        var order = startOrder.ToList();
        int? following = null;
        foreach (var entry in plan.Entries.OrderByDescending(x => x.Position))
        {
            if (!order.Contains(entry.Bib))
            { order.Insert(following is { } bib ? order.IndexOf(bib) : order.Count, entry.Bib); }
            following = entry.Bib;
        }
        return order;
    }

    public static TimingDecision CurrentDecision(TimingDecision target, IReadOnlyList<TimingAudit> audit)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(audit);
        var key = DecisionKey(target);
        return audit.LastOrDefault(x => DecisionKey(x.After) == key)?.After
            ?? new(target.Kind, target.ObservationKey, target.CompetitorId);
    }

    public static void ValidateDecision(TimingDecision decision, TimingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(decision);
        ArgumentNullException.ThrowIfNull(snapshot);
        ValidateDecisionShape(decision);
        if (decision.Kind == DecisionKind.Assignment)
        {
            var observation = snapshot.Observations.SingleOrDefault(x => x.Observation.Key == decision.ObservationKey)
                ?? throw new DomainValidationException("Select a received observation.");
            if (decision.Bib is { } bib)
            {
                var channel = observation.Observation.Channel;
                var intermediates = snapshot.Results.Count == 0 ? 0 : snapshot.Results[0].Splits.Count;
                var knownChannel = channel is 0 or 1 || channel >= 2 && channel < 2 + intermediates;
                if (decision.Ignored || observation.Observation.Kind != ObservationKind.Impulse || observation.DuplicateOf is not null
                    || !knownChannel)
                { throw new DomainValidationException("Only an original timing impulse can be assigned. Other input can be reviewed and ignored."); }
                if (!snapshot.Participants.Any(x => x.Bib == bib)) { throw new DomainValidationException("That bib is not on this run's start list."); }
                // An EET is calculated from one competitor's own backup reading: it never moves to another competitor.
                if (ManualTimestamp.IsKey(decision.ObservationKey)
                    && CurrentDecision(new(DecisionKind.ManualTime, decision.ObservationKey), snapshot.Audit).Timestamp?.Eet is { } eet && eet.Bib != bib)
                { throw new DomainValidationException($"This EET was calculated for bib {eet.Bib}. Calculate a new EET in Edit result for bib {bib}."); }
            }
        }
        else if (decision.Kind == DecisionKind.ManualTime)
        {
            var current = snapshot.Observations.SingleOrDefault(x => x.Observation.Key == decision.ObservationKey);
            if (decision.Timestamp is { } entry)
            {
                var intermediates = snapshot.Results.Count == 0 ? 0 : snapshot.Results[0].Splits.Count;
                if (entry.Channel is not (0 or 1) && entry.Channel >= 2 + intermediates)
                { throw new DomainValidationException("Choose start, finish or an intermediate timing position of this run."); }
            }
            else if (current is { Bib: not null, Ignored: false })
            { throw new DomainValidationException("The manual time is assigned to a competitor. Unassign it before removing it."); }
        }
        else if (decision.Kind == DecisionKind.StartOrder)
        {
            if (decision.StartOrder is { } order && !ParseStartOrder(order).Order()
                .SequenceEqual(snapshot.Results.Select(x => x.Bib).Order()))
            { throw new DomainValidationException("The start order must include every starter exactly once."); }
        }
        else
        {
            var forerunner = snapshot.Forerunners.Any(x => x.CompetitorId == decision.CompetitorId);
            if (!forerunner && !snapshot.Results.Any(x => x.CompetitorId == decision.CompetitorId)) { throw new DomainValidationException("Select a starter in this run."); }
            // A forerunner can be marked as not started or not finished; it has no result to disqualify or correct.
            if (forerunner && (decision.Kind != DecisionKind.Status || decision.Status is TimingStatus.DSQ or TimingStatus.NPS))
            { throw new DomainValidationException("Forerunners can only be marked DNS or DNF; they have no result."); }
            if (decision.Status is not null && decision.Status is not (TimingStatus.DNS or TimingStatus.DNF or TimingStatus.DSQ or TimingStatus.NPS))
            { throw new DomainValidationException("Choose DNS, DNF, DSQ or NPS; clear the classification to use the recorded times."); }
            if (decision.Hundredths is <= 0 or > 720000) { throw new DomainValidationException("A corrected time must be greater than zero and no longer than two hours."); }
        }
    }

    public static void ValidateDecisionShape(TimingDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        if (decision.Disqualification is { } dsq)
        {
            if (decision.Kind != DecisionKind.Status || decision.Status != TimingStatus.DSQ)
            { throw new DomainValidationException("Gate, disqualification reason and judge belong to a DSQ classification only."); }
            dsq.Validate();
        }
        if (decision.Timestamp is { } timestamp && (decision.Kind != DecisionKind.ManualTime || !timestamp.IsValid))
        { throw new DomainValidationException("A manual time needs a timing position, a time of day with at least hundredths and a clock."); }
        var valid = decision.Kind switch
        {
            DecisionKind.ManualTime => ManualTimestamp.IsKey(decision.ObservationKey) && decision.CompetitorId is null
                && decision.Bib is null && !decision.Ignored && decision.Status is null && decision.Hundredths is null
                && decision.StartOrder is null,
            DecisionKind.Assignment => !string.IsNullOrWhiteSpace(decision.ObservationKey) && decision.ObservationKey.Split(':').Length >= 2
                && decision.CompetitorId is null && decision.Status is null && decision.Hundredths is null
                && decision.StartOrder is null && !(decision.Ignored && decision.Bib is not null),
            DecisionKind.Status => decision.CompetitorId is not null && decision.ObservationKey is null && decision.Bib is null
                && !decision.Ignored && decision.Hundredths is null && decision.StartOrder is null
                && decision.Status is null or TimingStatus.DNS or TimingStatus.DNF or TimingStatus.DSQ or TimingStatus.NPS,
            DecisionKind.Time => decision.CompetitorId is not null && decision.ObservationKey is null && decision.Bib is null
                && !decision.Ignored && decision.Status is null && decision.StartOrder is null && decision.Hundredths is null or > 0 and <= 720000,
            DecisionKind.StartOrder => decision.ObservationKey is null && decision.CompetitorId is null && decision.Bib is null
                && !decision.Ignored && decision.Status is null && decision.Hundredths is null
                && (decision.StartOrder is null || ParseStartOrder(decision.StartOrder).Length > 0),
            _ => false
        };
        if (!valid) { throw new DomainValidationException("Invalid timing correction. Choose a single observation, classification or elapsed time."); }
    }

    public static int[] ParseStartOrder(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) { throw new DomainValidationException("Start order is empty."); }
        var parts = value.Split(',');
        if (parts.Any(x => !int.TryParse(x, out var bib) || bib <= 0))
        { throw new DomainValidationException("Start order contains an invalid bib."); }
        return parts.Select(int.Parse).ToArray();
    }

    public static IReadOnlyList<(TimingResult Result, long? Total, int? Rank)> Combined(TimingSnapshot current, TimingSnapshot? previous)
    {
        ArgumentNullException.ThrowIfNull(current);
        var totals = current.Results.Select(row =>
        {
            var earlier = previous?.Results.SingleOrDefault(x => x.CompetitorId == row.CompetitorId);
            long? total = row.Status == TimingStatus.Finished && (previous is null || earlier?.Status == TimingStatus.Finished)
                ? row.Hundredths + (earlier?.Hundredths ?? 0) : null;
            return (Result: row, Total: total);
        }).ToArray();
        return totals.Select(x => (x.Result, x.Total, ResultOrder.Rank(x.Total, totals.Select(y => y.Total)))).ToArray();
    }
}
