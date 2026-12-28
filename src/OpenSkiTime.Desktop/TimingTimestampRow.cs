using System.ComponentModel;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed record TimingTimestampCell(Guid ListId, ObservationReview Review, TimingDecision Decision)
{
    public TimingAudit? AssignmentAudit { get; init; }
    public long? ObservationAuditId { get; init; }
    public string Key => Review.Observation.Key;
    public string Time => TimingTime.FormatTimeOfDay(Review.Observation.DeviceTicks);
    public int Channel => Review.Observation.Channel!.Value;
    public string Position => TimingViewModel.TimingPositionLabel(Channel);
    public string State => Review.Ignored ? "Ignored" : Review.Bib is null ? "Unassigned"
        : TimingForerunner.IsKey(Review.Bib.Value) ? "Forerunner" : $"Bib {Review.Bib}";
    // Operator-entered (not received from a device); shown as a small mark next to the time: "m" for a hand/B time,
    // "e" for an EET replacement and "r" for a System A time read from the device record.
    public bool IsManual => Review.Observation.ManualEntry;
    public string Mark => Review.Observation.EntrySource switch
    {
        ManualTimeSource.Eet => "e",
        ManualTimeSource.DeviceRecord => "r",
        _ => IsManual ? "m" : ""
    };
    public string Hint => $"{Position} · {Time}{(IsManual || Review.Observation.Memory is not null ? " · " + Review.Observation.Message : "")} · {State}. "
        + "Drop a competitor here to assign this timestamp. Double-click to enter a missing time manually.";
}

public sealed record TimingTimestampRow(string Key, int? Bib, string Name, IReadOnlyList<TimingTimestampCell?> Cells)
{
    public string? ForerunnerLetter { get; init; }
    // The impulse of a row without timestamp cells, for its place in arrival order.
    public string? ArrivalKey { get; init; }
    // Name parts for the person name rule: a regular prefix, the bold surname and the regular rest.
    public string Prefix { get; init; } = "";
    public string Surname { get; init; } = "";
    public string FirstName { get; init; } = "";
    public bool IsForerunner => ForerunnerLetter is not null;
    public string BibText => ForerunnerLetter is { } letter ? $"F · {letter}" : Bib?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";

    internal static IEnumerable<TimingTimestampRow> SortByTime(IEnumerable<TimingTimestampRow> rows, int cellIndex, ListSortDirection direction)
    {
        long? Ticks(TimingTimestampRow row) => row.Cells[cellIndex]?.Review.Observation.DeviceTicks;
        var withMissingLast = rows.OrderBy(row => Ticks(row) is null);
        var byTime = direction == ListSortDirection.Ascending
            ? withMissingLast.ThenBy(Ticks) : withMissingLast.ThenByDescending(Ticks);
        return byTime.ThenBy(row => row.Key, StringComparer.Ordinal);
    }

    public static IReadOnlyList<TimingTimestampRow> Create(TimingSnapshot snapshot, int intermediateCount)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var channels = Enumerable.Range(2, intermediateCount).Prepend(0).Append(1).ToArray();
        var input = snapshot.Observations.Where(x => x.Observation.Kind == ObservationKind.Impulse
            && x.Observation.DeviceTicks is not null && x.DuplicateOf is null
            && x.Observation.Channel is { } channel && channels.Contains(channel)).ToArray();
        // An impulse on a channel without a role has no column; it is listed with its time, so a wrong channel is not
        // mistaken for a device that sends nothing.
        var noRole = snapshot.Observations.Where(x => x.Observation is { Kind: ObservationKind.Impulse, DeviceTicks: not null, Channel: >= 100 }
            && x.DuplicateOf is null).ToArray();
        var history = snapshot.Audit.ToLookup(x => x.After.ObservationKey, StringComparer.Ordinal);
        TimingTimestampCell Cell(ObservationReview review)
        {
            var events = history[review.Observation.Key];
            var assignment = events.LastOrDefault(x => x.After.Kind == DecisionKind.Assignment);
            return new(snapshot.ListId, review, assignment?.After ?? new(DecisionKind.Assignment, review.Observation.Key))
                { AssignmentAudit = assignment, ObservationAuditId = events.LastOrDefault()?.Id };
        }
        IEnumerable<TimingTimestampCell?> Cells(Func<int, TimingTimestampCell?> get) => Enumerable.Range(0, 22)
            .Select(index => index == 0 ? get(0) : index == 21 ? get(1) : get(index + 1));
        var rows = new List<TimingTimestampRow>();
        foreach (var pulse in input.Where(x => x.Bib is null).Reverse())
        {
            var kind = pulse.Observation.ManualEntry ? "manual time" : "impulse";
            var label = (pulse.Ignored ? "Ignored " + kind : "Unassigned " + kind)
                + (pulse.Observation.Memory == DeviceMemoryRole.Recovered ? " · from device memory" : "");
            rows.Add(new(pulse.Observation.Key, null, label,
                Cells(c => c == pulse.Observation.Channel ? Cell(pulse) : null).ToArray()) { Prefix = label });
        }
        foreach (var pulse in noRole)
        {
            var label = $"C{pulse.Observation.PhysicalChannel} · no role · {TimingTime.FormatTimeOfDay(pulse.Observation.DeviceTicks)}";
            rows.Add(new(pulse.Observation.Key, null, label, Cells(_ => null).ToArray()) { Prefix = label, ArrivalKey = pulse.Observation.Key });
        }
        var byBib = input.Where(x => x.Bib is not null).GroupBy(x => x.Bib!.Value).ToDictionary(x => x.Key, x => x.ToArray());
        // Forerunners' impulses stay visible and correctable like a competitor's.
        foreach (var result in snapshot.Forerunners.Concat(snapshot.Results.OrderBy(x => x.Entry.Position)))
        {
            if (!byBib.TryGetValue(result.Bib, out var pulses))
            {
                // A forerunner classified before any impulse keeps a row here, so it can still be selected and its
                // status cleared; forerunners never appear in the ranking.
                if (result.IsForerunner && result.Status is TimingStatus.DNS or TimingStatus.DNF)
                {
                    rows.Add(new($"{result.Bib}:status", result.Bib, $"Forerunner · {result.Name} · {result.Status}", Cells(_ => null).ToArray())
                    { ForerunnerLetter = result.ForerunnerLetter, Prefix = "Forerunner · ", Surname = result.Entry.Entrant.Athlete.Surname,
                        FirstName = $"{result.Entry.Entrant.Athlete.FirstName} · {result.Status}" });
                }
                continue;
            }
            var byChannel = pulses.GroupBy(x => x.Observation.Channel!.Value).ToDictionary(x => x.Key, x => x.ToArray());
            // Keep extra assigned impulses separately; never hide them behind a single chosen timestamp.
            for (var i = 0; i < byChannel.Values.Max(x => x.Length); i++)
            {
                rows.Add(new($"{result.Bib}:{i}", result.Bib, (result.IsForerunner ? "Forerunner · " : "") + result.Name + (i == 0 ? "" : " · extra impulse"),
                    Cells(c => channels.Contains(c) && byChannel.TryGetValue(c, out var values) && i < values.Length ? Cell(values[i]) : null).ToArray())
                { ForerunnerLetter = result.ForerunnerLetter, Prefix = result.IsForerunner ? "Forerunner · " : "",
                    Surname = result.Entry.Entrant.Athlete.Surname, FirstName = result.Entry.Entrant.Athlete.FirstName + (i == 0 ? "" : " · extra impulse") });
            }
        }
        // Use journal arrival order, not device time: clock resets and late packets must not reorder history.
        var arrival = snapshot.Observations.Select((review, index) => (review.Observation.Key, index))
            .ToDictionary(x => x.Key, x => x.index);
        return rows.OrderByDescending(row => row.Cells.OfType<TimingTimestampCell>()
            .Select(cell => arrival[cell.Key]).DefaultIfEmpty(row.ArrivalKey is { } key ? arrival[key] : -1).Max()).ToArray();
    }
}

public sealed record TimingDragCompetitor(Guid Workspace, Guid ListId, int Bib, string Name, string? StartKey,
    IReadOnlyList<string> AssignedKeys, TimingStatus Status);

public sealed record TimingDropPreview(string Bib, string Result, bool IsValid)
{
    public static TimingDropPreview? From(AssignmentPreview preview)
    {
        ArgumentNullException.ThrowIfNull(preview);
        if (preview.Channel is not ({ } channel and > 0)) { return null; }
        var position = channel == 1 ? "Finish" : $"Intermediate {channel - 1}";
        return preview.Hundredths is { } hundredths
            ? new($"Bib: {preview.Bib}", $"{position}: {TimingTime.Format(hundredths)}", true)
            : new($"Bib: {preview.Bib}", preview.Problem ?? "No time", false);
    }
}
