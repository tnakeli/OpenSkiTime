namespace OpenSkiTime.Timing;

public sealed record BackupComparisonRow(int Bib, string Position, long? ATicks, long? BTicks,
    long? DifferenceTicks, string Warning, bool IsElapsed = false)
{
    // False for A observations that existed before this B session connected; they are never reported as missing.
    public bool Monitored { get; init; } = true;
    // The warning the operator chose to ignore; Warning is then empty and the row no longer counts as a problem.
    public string IgnoredWarning { get; init; } = "";
    // Identity of the A impulse, B-only impulse or elapsed pair the row describes.
    public string RowKey { get; init; } = "";
}
public sealed record BackupMonitorSnapshot(IReadOnlyList<BackupComparisonRow> Rows, IReadOnlyList<string> Warnings);

// Operational comparison only. All clock context is supplied and this class cannot alter timing results.
public sealed class BackupMonitor
{
    private Guid? _session;
    private Guid? _list;
    private readonly HashSet<string> _beforeConnection = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _firstSeen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _firstSeenB = new(StringComparer.Ordinal);
    // Warnings the operator ignored, by row identity and warning text: a different later warning on the same row shows again.
    private readonly HashSet<string> _ignored = new(StringComparer.Ordinal);
    private BackupMonitorSnapshot _last = new([], []);
    private TimingObservation[] _bOnly = [];
    private TimingSnapshot? _lastA;
    private IReadOnlyList<TimingObservation>? _lastB;
    private long _lastTolerance;
    private IReadOnlyList<EvidenceMatch> _matches = [];
    private Dictionary<string, TimingObservation> _aByKey = new(StringComparer.Ordinal);
    private Dictionary<string, TimingObservation> _bByKey = new(StringComparer.Ordinal);

    public BackupMonitorSnapshot Update(Guid? session, TimingSnapshot? a, IReadOnlyList<TimingObservation> b,
        DateTimeOffset now, BackupComparisonPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(b); ArgumentNullException.ThrowIfNull(policy);
        if (session is null || a is null) { Reset(); return new([], []); }
        if (_session != session || _list != a.ListId)
        {
            Reset(); _session = session; _list = a.ListId;
            foreach (var item in a.Observations) { _beforeConnection.Add(item.Observation.Key); }
        }
        if (!ReferenceEquals(a, _lastA) || !ReferenceEquals(b, _lastB) || policy.PairingToleranceTicks != _lastTolerance)
        {
            var observations = a.Observations.ToDictionary(x => x.Observation.Key, x => x.Observation, StringComparer.Ordinal);
            var targets = a.Results.SelectMany(result => new[] { (Key: result.StartKey, Channel: 0), (Key: result.FinishKey, Channel: 1) }
                .Where(x => x.Key is not null && observations.TryGetValue(x.Key, out var o) && o.DeviceTicks is not null)
                .Select(x => new EvidenceTarget(x.Key!, result.Bib, x.Channel, observations[x.Key!].DeviceTicks!.Value))).ToArray();
            foreach (var target in targets)
            {
                if (!_beforeConnection.Contains(target.Key)) { _firstSeen.TryAdd(target.Key, now); }
            }
            var evidence = b.Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is not null && x.Channel is 0 or 1)
                .Select(x => new EvidenceTimestamp(x.Key, x.DeviceTicks!.Value, x.Precision, x.Channel, x.Message)).ToArray();
            // Assigned passages outside the result rows still compete for the same B impulse.
            var selected = targets.Select(x => x.Key).ToHashSet(StringComparer.Ordinal);
            var others = a.Observations.Where(x => x.Bib is not null && !x.Ignored && x.DuplicateOf is null
                    && x.Observation.Channel is 0 or 1 && x.Observation.DeviceTicks is not null && !selected.Contains(x.Observation.Key))
                .Select(x => new EvidenceTarget(x.Observation.Key, x.Bib!.Value, x.Observation.Channel!.Value, x.Observation.DeviceTicks!.Value));
            _matches = TimingEvidenceMatching.Match([.. targets, .. others], evidence, policy.PairingToleranceTicks, allowAdjacentDay: true)
                .Where(x => selected.Contains(x.Target.Key)).ToArray();
            // B impulses with no A impulse of the same position nearby (assigned or not): A may have missed them.
            var matched = _matches.Where(x => x.Evidence is not null).Select(x => x.Evidence!.Key).ToHashSet(StringComparer.Ordinal);
            var aTimes = a.Observations.Select(x => x.Observation)
                .Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is not null && x.Channel is 0 or 1)
                .Select(x => (Channel: x.Channel!.Value, Ticks: x.DeviceTicks!.Value)).ToArray();
            // Use the same one-day window for nearby unassigned or ambiguous A readings.
            _bOnly = b.Where(x => x.Kind == ObservationKind.Impulse && x.DeviceTicks is { } ticks && x.Channel is 0 or 1 && !matched.Contains(x.Key)
                    && !aTimes.Any(t => t.Channel == x.Channel && Math.Abs(TimingEvidenceMatching.Difference(t.Ticks, ticks, adjacent: true)) <= policy.PairingToleranceTicks))
                .OrderBy(x => x.DeviceTicks).ToArray();
            foreach (var item in _bOnly) { _firstSeenB.TryAdd(item.Key, now); }
            _aByKey = observations;
            _bByKey = b.ToDictionary(x => x.Key, StringComparer.Ordinal);
            _lastA = a; _lastB = b; _lastTolerance = policy.PairingToleranceTicks;
        }
        var rows = new List<BackupComparisonRow>();
        foreach (var match in _matches)
        {
            var warning = _firstSeen.TryGetValue(match.Target.Key, out var seen)
                ? policy.Warning(match.Target.Channel, match.DifferenceTicks, now - seen) : null;
            if (warning is not null && match.State.StartsWith("Ambiguous", StringComparison.Ordinal))
            { warning = "B match ambiguous · check timestamps"; }
            rows.Add(Ignorable(new(match.Target.Bib, match.Target.Channel == 0 ? "Start" : "Finish", match.Target.Ticks,
                match.Evidence?.Ticks, match.DifferenceTicks, warning ?? "") { Monitored = _firstSeen.ContainsKey(match.Target.Key) }, match.Target.Key));
        }
        var byPosition = rows.ToDictionary(x => (x.Bib, x.Position));
        var matchedB = _matches.Where(x => x.Evidence is not null).ToDictionary(x => (x.Target.Bib, x.Target.Channel), x => x.Evidence!.Key);
        foreach (var result in a.Results)
        {
            byPosition.TryGetValue((result.Bib, "Start"), out var start);
            byPosition.TryGetValue((result.Bib, "Finish"), out var finish);
            if (start?.ATicks is not { } aStart || finish?.ATicks is not { } aFinish
                || start.BTicks is not { } bStart || finish.BTicks is not { } bFinish) { continue; }
            var monitored = result.FinishKey is { } finishKey && _firstSeen.ContainsKey(finishKey);
            var aContinuous = _aByKey[result.StartKey!].ClockId == _aByKey[result.FinishKey!].ClockId;
            var bContinuous = _bByKey[matchedB[(result.Bib, 0)]].ClockId == _bByKey[matchedB[(result.Bib, 1)]].ClockId;
            // The pair of A and B impulses the row compares: an ignored warning never covers another attempt of the bib.
            var pairKey = $"elapsed:{result.StartKey}|{result.FinishKey}|{matchedB[(result.Bib, 0)]}|{matchedB[(result.Bib, 1)]}";
            if (!aContinuous || !bContinuous)
            {
                rows.Add(Ignorable(new(result.Bib, "Elapsed", null, null, null,
                    monitored ? "Clock context changed · verify start/finish continuity" : "", true), pairKey));
                continue;
            }
            var elapsedA = aFinish - aStart; var elapsedB = bFinish - bStart;
            if (elapsedA < 0 || elapsedB < 0) { continue; }
            var delta = elapsedB - elapsedA;
            var warning = monitored && Math.Abs(delta) > policy.StartWarningTicks + policy.FinishWarningTicks
                ? "A/B elapsed-time difference" : "";
            rows.Add(Ignorable(new(result.Bib, "Elapsed", elapsedA, elapsedB, delta, warning, true), pairKey));
        }
        // After the elapsed rows: B-only rows have no bib (0), so they are not part of the per-bib lookups above.
        foreach (var item in _bOnly)
        {
            var late = now - _firstSeenB[item.Key] >= TimeSpan.FromTicks(policy.MissingGraceTicks);
            rows.Add(Ignorable(new(0, item.Channel == 0 ? "Start" : "Finish", null, item.DeviceTicks, null, late ? "A signal missing (B only)" : ""), item.Key));
        }
        _last = new(rows, rows.Where(x => x.Warning.Length != 0)
            .Select(x => (x.Bib == 0 ? "B only" : $"Bib {x.Bib}") + $" {x.Position.ToLowerInvariant()}: {x.Warning}").ToArray());
        return _last;
    }

    // Ignores every warning shown now. A warning that appears later, or a different warning on the same row, is shown again.
    public void IgnoreCurrentWarnings()
    {
        foreach (var row in _last.Rows.Where(x => x.Warning.Length != 0)) { _ignored.Add(IgnoreKey(row.RowKey, row.Warning)); }
    }

    private BackupComparisonRow Ignorable(BackupComparisonRow row, string key)
    {
        row = row with { RowKey = key };
        return row.Warning.Length != 0 && _ignored.Contains(IgnoreKey(key, row.Warning)) ? row with { IgnoredWarning = row.Warning, Warning = "" } : row;
    }

    private static string IgnoreKey(string rowKey, string warning) => rowKey + "\n" + warning;

    public void Reset()
    {
        _session = _list = null; _beforeConnection.Clear(); _firstSeen.Clear(); _firstSeenB.Clear(); _ignored.Clear();
        _last = new([], []); _bOnly = [];
        _lastA = null; _lastB = null; _matches = [];
        _aByKey.Clear(); _bByKey.Clear();
    }
}
