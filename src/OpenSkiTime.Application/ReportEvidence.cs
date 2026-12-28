using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public static class ReportEvidence
{
    public static IEnumerable<TimingReportAssociation> Automatic(TimingReportRun run, TimingSnapshot snapshot,
        IReadOnlyList<AuxiliaryTimingObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(observations);
        // Other assigned A passages (forerunners, a second impulse under review) compete for readings too; they never
        // get report cells.
        var selected = snapshot.Results.SelectMany(x => new[] { x.StartKey, x.FinishKey }).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var others = snapshot.Observations.Where(x => x.Bib is not null && !x.Ignored && x.DuplicateOf is null
                && x.Observation.Channel is 0 or 1 && x.Observation.DeviceTicks is not null && !selected.Contains(x.Observation.Key))
            .Select(x => new EvidenceTarget("other:" + x.Observation.Key, x.Bib!.Value, x.Observation.Channel!.Value, x.Observation.DeviceTicks!.Value)).ToArray();
        var readings = snapshot.Observations.ToDictionary(x => x.Observation.Key, x => x.Observation);
        var passages = new List<EvidenceTarget>();
        foreach (var result in snapshot.Results)
        {
            void Add(string? key, int channel)
            {
                if (key is not null && readings.GetValueOrDefault(key)?.DeviceTicks is { } ticks)
                { passages.Add(new($"{run.Run}:{result.Bib}:{channel}", result.Bib, channel, ticks)); }
            }
            Add(result.StartKey, 0); Add(result.FinishKey, 1);
        }
        passages.AddRange(others);
        foreach (var role in Enum.GetValues<TimingReportImageRole>())
        {
            // Every A passage of the run is a candidate, so a reading near another competitor is never taken for a sample;
            // only sample cells are filled.
            var targets = passages.Where(x => role == TimingReportImageRole.B ||
                x.Channel == (role == TimingReportImageRole.HandStart ? 0 : 1)).ToArray();
            var auxiliaryRole = role switch { TimingReportImageRole.B => AuxiliaryTimingRole.B,
                TimingReportImageRole.HandStart => AuxiliaryTimingRole.HandStart, _ => AuxiliaryTimingRole.HandFinish };
            var evidence = observations.Where(x => x.Role == auxiliaryRole).Select(x => x.Observation)
                .Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is not null)
                .Select(x => new EvidenceTimestamp(x.Key, x.DeviceTicks!.Value, x.Precision, x.Channel, "Captured device evidence")).ToArray();
            var proposals = TimingEvidenceMatching.Match(targets, evidence,
                role == TimingReportImageRole.B ? TimeSpan.TicksPerSecond : 2 * TimeSpan.TicksPerSecond);
            foreach (var proposal in proposals.Where(x => x.Evidence is not null).GroupBy(x => x.Evidence!.Key).Where(g => g.Count() == 1))
            {
                var match = proposal.Single(); var found = match.Evidence!;
                if (match.Target.Key.StartsWith("other:", StringComparison.Ordinal) ||
                    match.Target.Bib != run.First.Bib && match.Target.Bib != run.Last.Bib) { continue; }
                yield return new(run.Run, match.Target.Bib, match.Target.Channel, role, ReportTimes.Captured(found));
            }
        }
    }


    public static TimingReportDraft Refresh(TimingReportDraft draft, IReadOnlyList<RunReportData> runs,
        IReadOnlyList<AuxiliaryTimingData> clocks, ITimingDecoderFactory decoders)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(runs);
        var times = new List<TimingReportAssociation>();
        foreach (var data in runs)
        {
            var run = draft.Runs.Single(x => x.Run == data.List.Plan.RunNumber);
            var auxiliary = clocks.SingleOrDefault(x => x.ListId == data.List.Id)?
                .ForRun(TimingReplay.HasTrainingInput(data.Source)).Decode(decoders) ?? [];
            var keys = auxiliary.Where(x => x.Observation.Kind == ObservationKind.Impulse)
                .Select(x => x.Observation.Key).ToHashSet(StringComparer.Ordinal);
            var bibs = data.Timing.Results.Select(x => x.Bib).ToHashSet();
            times.AddRange(draft.Associations.Where(x => x.Run == run.Run && bibs.Contains(x.Bib) &&
                (x.Stamp.SourceReference == "manual" || x.Stamp.SourceReference.StartsWith("image:", StringComparison.Ordinal)
                 || keys.Contains(x.Stamp.SourceReference))));
            foreach (var match in Automatic(run, data.Timing, auxiliary))
            {
                if (!times.Any(x => x.Run == run.Run && x.Bib == match.Bib && x.Channel == match.Channel && x.Role == match.Role))
                { times.Add(match); }
            }
        }
        return ReportTimes.WithAssociations(draft, times.ToArray());
    }
}
