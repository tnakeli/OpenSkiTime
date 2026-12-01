using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    private Guid _timingDragWorkspace = Guid.NewGuid();
    private TimingSnapshot? _timestampSnapshot;
    private long _timestampRunSelectionVersion;
    public ObservableCollection<TimingTimestampRow> TimestampRows { get; } = [];

    internal void RefuseTimestampIgnore() =>
        SetStatus("Select only unassigned start, finish or intermediate timestamps.", error: true);

    internal void CancelTimestampIgnore() =>
        SetStatus("Ignore cancelled. Select timestamps to try again.", error: true);

    internal Func<string, string, Task> PrepareTimestampIgnore(TimingTimestampCell[] cells)
    {
        var timing = workspace.Timing;
        var listId = cells[0].ListId;
        var runVersion = _timestampRunSelectionVersion;
        var targets = cells.Select(cell => new TimestampIgnoreTarget(cell.Review, cell.ObservationAuditId)).ToArray();
        return (operatorName, reason) => GuardAsync(async () =>
        {
            if (timing is null || timing != workspace.Timing || cells.Any(x => x.ListId != listId))
            { throw new DomainValidationException("The active series or run changed. Select the timestamps again."); }
            await timing.IgnoreTimestampsAsync(listId, runVersion, targets, operatorName, reason);
            RefreshTiming();
            var count = targets.Length == 1 ? "1 timestamp" : $"{targets.Length} timestamps";
            SetStatus($"Ignored {count}. Select an ignored row to undo the change.");
        });
    }

    internal Task UndoTimestampIgnoreAsync(TimingTimestampCell cell) => GuardAsync(async () =>
    {
        if (workspace.Timing is not { } timing || timing.ListId != cell.ListId || cell.AssignmentAudit is not { } change)
        { throw new DomainValidationException("Select an ignored timestamp in the current run."); }
        if (string.IsNullOrWhiteSpace(TimingOperator))
        { throw new DomainValidationException("Enter the undo operator in Settings → Timing devices, then try again."); }
        await timing.UndoAsync(change.Id, TimingOperator, "Undo timestamp ignore");
        RefreshTiming();
        SetStatus("Timestamp ignore undone. Original observations and audit history retained.");
    });
    private (int CellIndex, ListSortDirection Direction)? _timestampSort;
    internal (int CellIndex, ListSortDirection Direction)? TimestampSort
    {
        get => _timestampSort;
        private set => SetProperty(ref _timestampSort, value);
    }
    [ObservableProperty] private bool _isTimingDragging;
    [ObservableProperty] private string _timingDropHint = "Drag a competitor to At start or a timestamp.";
    // A drag defers timestamp rows; rebuild them through RefreshTiming, which marks the change as a refresh so the
    // grids' resulting selection changes are not taken as the operator choosing another competitor.
    partial void OnIsTimingDraggingChanged(bool value) { if (!value) { RefreshTiming(); } }

    private void RefreshTimestamps()
    {
        long runVersion = 0;
        var snapshot = workspace.Timing?.ReadSnapshot(out runVersion);
        if (IsTimingDragging || ReferenceEquals(snapshot, _timestampSnapshot)) { return; }
        _timestampSnapshot = snapshot;
        _timestampRunSelectionVersion = runVersion;
        var rows = snapshot is null ? [] : TimingTimestampRow.Create(snapshot, TimingCheckpoints.Count);
        if (TimestampSort is { } sort)
        {
            rows = TimingTimestampRow.SortByTime(rows, sort.CellIndex, sort.Direction).ToArray();
        }
        UpdateTimestampRows(rows);
    }

    internal void SortTimestamps(int cellIndex)
    {
        var direction = TimestampSort == (cellIndex, ListSortDirection.Ascending)
            ? ListSortDirection.Descending : ListSortDirection.Ascending;
        TimestampSort = (cellIndex, direction);
        UpdateTimestampRows(TimingTimestampRow.SortByTime(TimestampRows, cellIndex, direction).ToArray());
    }

    private void UpdateTimestampRows(IReadOnlyList<TimingTimestampRow> rows)
    {
        while (TimestampRows.Count > rows.Count) { TimestampRows.RemoveAt(TimestampRows.Count - 1); }
        for (var i = 0; i < rows.Count; i++)
        {
            if (i == TimestampRows.Count) { TimestampRows.Add(rows[i]); }
            else if (TimestampRows[i].Key != rows[i].Key || TimestampRows[i].Name != rows[i].Name || !TimestampRows[i].Cells.SequenceEqual(rows[i].Cells))
            { TimestampRows[i] = rows[i]; }
        }
    }

    public TimingDragCompetitor? CreateTimingDrag(int bib) => workspace.Timing?.Snapshot is { } snapshot
        && snapshot.Participants.FirstOrDefault(x => x.Bib == bib) is { } result
        ? new(_timingDragWorkspace, snapshot.ListId, bib, result.Name, result.StartKey,
            snapshot.Observations.Where(x => x.Bib == bib && !x.Ignored && x.DuplicateOf is null && x.Observation.Kind == ObservationKind.Impulse)
                .Select(x => x.Observation.Key).ToArray()) : null;

    public bool IsCurrentTimingDrag(TimingDragCompetitor? item) => item is not null && item.Workspace == _timingDragWorkspace
        && item.ListId == workspace.Timing?.ListId && TimingRows.Any(x => x.Bib == item.Bib);

    public string? TimingDropProblem(TimingDragCompetitor item, TimingTimestampCell? cell, bool toStart)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!IsCurrentTimingDrag(item)) { return "Choose a competitor in the current run."; }
        if (toStart)
        {
            var result = workspace.Timing!.Snapshot!.Participants.Single(x => x.Bib == item.Bib);
            return result.StartKey == item.StartKey ? null : "The competitor's start changed. Drag again.";
        }
        if (cell is null || cell.ListId != item.ListId) { return "Drop on a recorded timestamp."; }
        return null;
    }

    // Live hover preview only: reads the in-memory snapshot and never touches capture, audit or storage.
    public TimingDropPreview? TimingDropPreviewFor(TimingDragCompetitor item, TimingTimestampCell? cell)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (cell is null || cell.Channel == 0 || TimingDropProblem(item, cell, false) is not null
            || workspace.Timing?.Snapshot is not { } snapshot) { return null; }
        var preview = TimingEngine.PreviewAssignment(snapshot, item.Bib, cell.Key, 0, 1);
        return TimingDropPreview.From(preview);
    }

    public Task DropTimingCompetitorAsync(TimingDragCompetitor item, TimingTimestampCell? cell, bool toStart) => GuardAsync(async () =>
    {
        if (TimingDropProblem(item, cell, toStart) is { } problem) { throw new DomainValidationException(problem); }
        var timing = workspace.Timing!;
        if (toStart)
        {
            if (timing.Snapshot!.Participants.Single(x => x.Bib == item.Bib).Status == TimingStatus.Ready)
            { await timing.MoveWaitingToNextAsync(item.Bib, TimingOperator); }
            else { await timing.MoveToStartAsync(item.ListId, item.Bib, item.StartKey, item.AssignedKeys, TimingOperator); }
        }
        else { await timing.MoveTimestampAsync(item.ListId, item.Bib, cell!.Key, cell.Decision, item.AssignedKeys, TimingOperator); }
        SelectedTimingRow = TimingRows.FirstOrDefault(x => x.Bib == item.Bib);
        RefreshTiming();
        var who = TimingForerunner.IsKey(item.Bib) ? $"Forerunner {SelectedTimingRow?.Result.ForerunnerLetter}" : $"Bib {item.Bib}";
        SetStatus(toStart ? $"{who} restarted at start. Previous impulses retained." + (timing.IsHeld(0) ? " Start remains on hold." : " Next start is ready.")
            : $"{cell!.Position} {cell.Time} assigned to {who}. Original timestamp retained.");
    });

    public string? StartQueueDropProblem(TimingDragCompetitor item, int targetBib)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!IsCurrentTimingDrag(item)) { return "Choose a competitor in the current run."; }
        var waiting = workspace.Timing?.Snapshot is { } snapshot ? RaceFlow.Waiting(snapshot) : [];
        if (!waiting.Any(x => x.Bib == item.Bib) || !waiting.Any(x => x.Bib == targetBib) || item.Bib == targetBib)
        { return "Choose another waiting starter to change the order."; }
        // Forerunners start before every competitor: they are reordered among themselves, never mixed with competitors.
        return TimingForerunner.IsKey(item.Bib) == TimingForerunner.IsKey(targetBib) ? null
            : "Forerunners start before the competitors. Drag a forerunner onto another forerunner to change their order.";
    }

    public Task DropStartQueueAsync(TimingDragCompetitor item, int targetBib, bool visuallyAbove) => GuardAsync(async () =>
    {
        if (StartQueueDropProblem(item, targetBib) is { } problem) { throw new DomainValidationException(problem); }
        // At start lists the next starter at the bottom: above the target means a later start.
        if (TimingForerunner.IsKey(item.Bib)) { await MoveForerunnerInQueueAsync(item.Bib, targetBib, laterThan: visuallyAbove); return; }
        await workspace.Timing!.MoveWaitingRelativeAsync(item.Bib, targetBib, visuallyAbove, TimingOperator);
        RefreshTiming();
        SetStatus($"Bib {item.Bib} moved {(visuallyAbove ? "above" : "below")} Bib {targetBib} in the start queue.");
    });

    public string? StatusDropProblem(TimingDragCompetitor item, string status)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (!IsCurrentTimingDrag(item)) { return "Choose a competitor in the current run."; }
        return status is "DNS" or "DNF" or "DSQ" or "NPS" or "Clear" ? null : "Choose a valid status.";
    }

    public Task DropTimingStatusAsync(TimingDragCompetitor item, string status) => GuardAsync(async () =>
    {
        if (StatusDropProblem(item, status) is { } problem) { throw new DomainValidationException(problem); }
        await ApplyTimingStatusAsync([item.Bib], status);
    });
}
