using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public static class ReportEvidence
{
    public static IEnumerable<TimingReportAssociation> Automatic(TimingReportRun run, TimingSnapshot snapshot,
        IReadOnlyList<AuxiliaryTimingObservation> observations)
    {
        ArgumentNullException.ThrowIfNull(run);
        return Automatic(run, UniquePassages(run.Run, snapshot, observations));
    }

    public static IEnumerable<TimingReportAssociation> Automatic(TimingReportRun run, IEnumerable<TimingReportAssociation> proposals)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(proposals);
        return proposals.Where(x => x.Run == run.Run && (x.Bib == run.First.Bib || x.Bib == run.Last.Bib));
    }

    // A former last finisher can still have saved evidence after the next finisher arrives.
    public static IEnumerable<TimingReportAssociation> UniquePassages(int run, TimingSnapshot snapshot,
        IReadOnlyList<AuxiliaryTimingObservation> observations)
    {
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
                { passages.Add(new($"{run}:{result.Bib}:{channel}", result.Bib, channel, ticks)); }
            }
            Add(result.StartKey, 0); Add(result.FinishKey, 1);
        }
        passages.AddRange(others);
        foreach (var role in Enum.GetValues<TimingReportImageRole>())
        {
            // A reading near another assigned passage cannot be used for either passage.
            var targets = passages.Where(x => role == TimingReportImageRole.B ||
                x.Channel == (role == TimingReportImageRole.HandStart ? 0 : 1)).ToArray();
            var auxiliaryRole = role switch { TimingReportImageRole.B => AuxiliaryTimingRole.B,
                TimingReportImageRole.HandStart => AuxiliaryTimingRole.HandStart, _ => AuxiliaryTimingRole.HandFinish };
            var evidence = observations.Where(x => x.Role == auxiliaryRole).Select(x => x.Observation)
                .Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is not null)
                .Select(x => new EvidenceTimestamp(x.Key, x.DeviceTicks!.Value, x.Precision, x.Channel, "Captured device evidence")).ToArray();
            var proposals = TimingEvidenceMatching.Match(targets, evidence,
                role == TimingReportImageRole.B ? TimeSpan.TicksPerSecond : 2 * TimeSpan.TicksPerSecond, allowAdjacentDay: true);
            foreach (var proposal in proposals.Where(x => x.Evidence is not null).GroupBy(x => x.Evidence!.Key).Where(g => g.Count() == 1))
            {
                var match = proposal.Single(); var found = match.Evidence!;
                if (match.Target.Key.StartsWith("other:", StringComparison.Ordinal)) { continue; }
                yield return new(run, match.Target.Bib, match.Target.Channel, role, ReportTimes.Captured(found));
            }
        }
    }

    public static CaptureOptions DeviceOptions(TimingConnection connection, DateOnly date, AuxiliaryTimingRole role,
        int startChannel, int finishChannel, string? finishId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var type = connection.Source;
        var alge = type == TimingSourceType.AlgeResults;
        var startDevice = connection.AlgeDeviceId;
        var finishDevice = string.IsNullOrWhiteSpace(finishId) ? startDevice : finishId;
        DateTimeOffset? fromUtc = null;
        if (alge)
        {
            if (startDevice.Length == 0 || !startDevice.All(char.IsAsciiDigit) || !finishDevice.All(char.IsAsciiDigit) || date == DateOnly.MinValue)
            { throw new DomainValidationException("Choose the ALGE Results device ID (digits only) and device date."); }
            // Include the whole device day for every local offset, then filter by device date in TimingDeviceRead.
            fromUtc = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddHours(-14);
        }
        connection.Validate("Timing device");
        var endpoint = alge ? $"{startDevice}/{startChannel};{finishDevice}/{finishChannel}" : connection.Endpoint;
        var options = new CaptureOptions(connection.SourceLabel, endpoint, date, startChannel, finishChannel,
            type == TimingSourceType.ReplayFile, "Not queried", alge ? startDevice : null, alge ? finishDevice : null, fromUtc)
        { BaudRate = connection.BaudRate };
        AuxiliaryTimingValidation.Validate(role, options);
        return options;
    }

    public static EvidenceTarget[] Samples(TimingReportRun run, TimingReportImageRole role)
    {
        ArgumentNullException.ThrowIfNull(run);
        return new[] { run.First, run.Last }.Where(x => x.Bib is not null).DistinctBy(x => x.Bib)
            .SelectMany(row => new[] { (Channel: 0, Stamp: row.AStart), (Channel: 1, Stamp: row.AFinish) }
                .Where(p => p.Stamp is not null && (role == TimingReportImageRole.B || p.Channel == (role == TimingReportImageRole.HandStart ? 0 : 1)))
                .Select(p => new EvidenceTarget($"{run.Run}:{row.Bib}:{p.Channel}", row.Bib!.Value, p.Channel, p.Stamp!.Ticks))).ToArray();
    }

    public static EvidenceTimestamp[] Parse(TimingReportImage image, DateOnly date)
    {
        ArgumentNullException.ThrowIfNull(image);
        return image.RecognizedText.Split('\n').SelectMany((line, index) =>
            TimingEvidenceMatching.ParseLine($"image:{image.Id:D}:{index}", line, date,
                image.Role == TimingReportImageRole.B ? null : image.Role == TimingReportImageRole.HandStart ? 0 : 1)).ToArray();
    }

    // A displayed time can have a different date from its source. Only an unambiguous
    // match with the same identity, full adjusted ticks and precision is still current.
    public static bool IsCurrent(TimingReportAssociation saved, IReadOnlyList<TimingReportAssociation> proposals)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(proposals);
        return !IsCaptured(saved) || proposals.Any(x => x.Run == saved.Run && x.Bib == saved.Bib && x.Channel == saved.Channel && x.Role == saved.Role
                && x.Stamp.SourceReference == saved.Stamp.SourceReference && x.Stamp.Ticks == saved.Stamp.Ticks
                && x.Stamp.Precision == saved.Stamp.Precision);
    }

    private static bool IsCaptured(TimingReportAssociation saved) => saved.Stamp.SourceReference != "manual"
        && !saved.Stamp.SourceReference.StartsWith("image:", StringComparison.Ordinal);

    public static bool HasStaleCapture(TimingReportDraft draft, IReadOnlyList<RunReportData> runs,
        IReadOnlyList<AuxiliaryTimingData> clocks, ITimingDecoderFactory decoders)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(runs);
        foreach (var group in draft.Associations.Where(IsCaptured).GroupBy(x => x.Run))
        {
            var data = runs.FirstOrDefault(x => x.List.Plan.RunNumber == group.Key);
            if (data is null) { return true; }
            var auxiliary = clocks.SingleOrDefault(x => x.ListId == data.List.Id)?
                .ForRun(TimingReplay.HasTrainingInput(data.Source)).Decode(decoders) ?? [];
            var proposals = UniquePassages(group.Key, data.Timing, auxiliary).ToArray();
            if (group.Any(x => !IsCurrent(x, proposals))) { return true; }
        }
        return false;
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
            var proposals = UniquePassages(run.Run, data.Timing, auxiliary).ToArray();
            var bibs = data.Timing.Results.Select(x => x.Bib).ToHashSet();
            times.AddRange(draft.Associations.Where(x => x.Run == run.Run && bibs.Contains(x.Bib) && IsCurrent(x, proposals)));
            foreach (var match in Automatic(run, proposals))
            {
                if (!times.Any(x => x.Run == run.Run && x.Bib == match.Bib && x.Channel == match.Channel && x.Role == match.Role))
                { times.Add(match); }
            }
        }
        return ReportTimes.WithAssociations(draft, times.ToArray());
    }
}
