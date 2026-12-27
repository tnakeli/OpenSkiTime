using System.Collections.ObjectModel;
using Avalonia.Collections;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed partial class MainViewModel
{
    private TimingSnapshot? _queueSnapshot;
    private readonly RecentOutcomes _recentOutcomes = new();
    private int? _queueArmedStart;
    private int? _queueArmedFinish;
    public int RaceQueueVersion { get; private set; }
    private DataGridCollectionView? _rankingView;
    public ObservableCollection<TimingGridRow> AtStartRows { get; } = [];
    public ObservableCollection<TimingGridRow> RunningRows { get; } = [];
    public TimingRankingRows RankingRows { get; } = [];
    public DataGridCollectionView RankingView => _rankingView ??= new(RankingRows);
    // The two most recent outcomes (latest first) as ranked rows, shown above the full ranking so a new finish and
    // its rank, or a DNS, DNF or DSQ just set, stay visible however the ranking is scrolled, sorted or filtered.
    public ObservableCollection<TimingGridRow> LatestFinisherRows { get; } = [];
    public bool HasLatestFinishers => LatestFinisherRows.Count > 0;
    // Classes rank on their own in a Club race. A FIS race is ranked race-wide, whatever category rules the series has.
    public bool HasTimingCategories => _desk?.Categories.Count > 0 && TimingCompetition is not { Values.RaceType: RaceType.Fis };
    public ObservableCollection<TimingGridRow> OnCourseRows { get; } = [];
    public ObservableCollection<TimingGridRow> FinishedTimingRows { get; } = [];
    public ObservableCollection<int> TimingCheckpoints { get; } = [];
    [ObservableProperty] private string _timingDeviceClock = "--:--:--";
    [ObservableProperty] private bool _startInputOn = true;
    [ObservableProperty] private bool _finishInputOn = true;
    [ObservableProperty] private bool _followTimingOrder = true;
    [ObservableProperty] private bool _showTimingCorrection;
    [ObservableProperty] private string _expectedFinishTime = "—";
    [ObservableProperty] private string _nextStartLabel = "No competitor waiting";
    [ObservableProperty] private string _expectedFinishLabel = "No competitor on course";
    [ObservableProperty] private QueueBanner _nextStartBanner = QueueBanner.Message("No competitor waiting");
    [ObservableProperty] private QueueBanner _expectedFinishBanner = QueueBanner.Message("No competitor on course");
    [ObservableProperty] private string _onCourseLabel = "ON COURSE · 0";
    [ObservableProperty] private string _finishListLabel = "FINISHED · 0";
    [ObservableProperty] private string _startHoldLabel = "Hold start";
    [ObservableProperty] private string _finishHoldLabel = "Hold finish";
    public bool HasTimingIntermediates => TimingCheckpoints.Count > 0;
    public string SelectedTimingIdentity => SelectedTimingBibs.Count > 1
        ? $"{SelectedTimingBibs.Count} competitors selected" : SelectedTimingRow?.Label ?? "Select a competitor";
    // The competitor the status actions apply to, shown above them with the person-name rule.
    public QueueBanner SelectedTimingBanner => SelectedTimingBibs.Count > 1
        ? QueueBanner.Message($"{SelectedTimingBibs.Count} competitors selected")
        : SelectedTimingRow is { } row ? new(row.BibText, row.Surname, row.FirstName, "") : QueueBanner.Message("Select a competitor");
    public string SelectedTimingProblem => SelectedTimingRow?.Result.Status == TimingStatus.Review ? SelectedTimingRow.Detail : "";
    public bool HasSelectedTimingProblem => SelectedTimingProblem.Length > 0;
    public bool CanReturnToStart => SelectedTimingBibs.Count == 1
        && SelectedTimingRow?.Result.Status is TimingStatus.OnCourse or TimingStatus.Finished;
    private ObservationReview? LastFinishObservation => workspace.Timing?.Snapshot?.Observations.LastOrDefault(x =>
        x.Observation.Channel == 1 && (x.State == "Assigned" || x.State == "Unassigned" && x.Observation.Memory is null));
    // Keyboard actions act on what the screen shows. Input processed since the last refresh must not redirect them.
    private ObservationReview? _displayedLastFinish;
    private int? _displayedNextStart;
    public bool CanIgnoreLastFinish => _displayedLastFinish is not null;
    public bool HasUnassignedFinish => _displayedLastFinish?.Bib is null && CanIgnoreLastFinish;
    public string LastFinishLabel => _displayedLastFinish is { } finish
        ? finish.Bib is { } bib ? $"Last finish · Bib {bib} · {workspace.Timing?.Snapshot?.Results.FirstOrDefault(x => x.Bib == bib)?.Time}"
            : "Finish received · choose a competitor" : "No finish received";

    private void RefreshRunningTimes()
    {
        var timing = workspace.Timing;
        foreach (var row in TimingRows.Concat(OnCourseRows).Concat(RunningRows))
        {
            row.Clock.Time = TimingTime.Format(row.Result.Status == TimingStatus.OnCourse ? timing?.RunningHundredths(row.Result.StartKey) : row.Result.Hundredths) + row.ClockManualMark;
        }
        foreach (var row in AtStartRows) { row.Clock.Marker = row.Bib == timing?.ArmedStart ? "▶" : ""; }
        foreach (var row in RunningRows)
        { row.Clock.Marker = row.Bib == timing?.ArmedFinish ? "▶" : ""; }
        ExpectedFinishTime = OnCourseRows.FirstOrDefault(x => x.Bib == timing?.ArmedFinish)?.Clock.Time ?? "—";
    }
    [RelayCommand] private async Task ReturnToTimingAsync()
    {
        if (!HasTimingRun) { return; }
        await TimingListeningTask;
        var entering = !IsTimingSection;
        SwitchSection(WorkspaceSection.Timing);
        if (!IsTimingSection) { return; }
        ConfigureTimingCheckpoints();
        if (entering && workspace.Timing is { IsActive: true } timing)
            { await HoldTimingChannelsAsync(timing); }
        await TimingListeningTask;
    }

    private async Task HoldTimingChannelsAsync(TimingWorkspace timing)
    {
        await timing.HoldAllAsync();
        RefreshTiming();
        OnPropertyChanged(nameof(TimingChannelStates));
    }
    [RelayCommand] private async Task ApplyFollowTimingOrderAsync()
    {
        if (workspace.Timing is { } timing) { await timing.FollowStartOrderAsync(FollowTimingOrder); RefreshTiming(); }
    }
    private void ConfigureTimingCheckpoints()
    {
        TimingCheckpoints.Clear();
        // A race uses as many configured intermediate roles as its competition defines.
        var count = Math.Min(TimingIntermediateRoles.Count,
            TimingCompetition?.Values.IntermediateCount ?? _timingList!.Plan.Competition.IntermediateCount);
        for (var i = 1; i <= count; i++) { TimingCheckpoints.Add(i); }
        _queueSnapshot = null;
        _timestampSnapshot = null;
        OnPropertyChanged(nameof(HasTimingIntermediates));
        OnPropertyChanged(nameof(HasTimingCategories));
        OnPropertyChanged(nameof(TimingChannelStates));
    }

    public IReadOnlyList<bool> TimingChannelStates => Enumerable.Range(0, TimingCheckpoints.Count + 2)
        .Select(channel => workspace.Timing?.IsHeld(channel) != true).ToArray();

    [RelayCommand] private async Task ToggleTimingChannelAsync(string position) => await GuardAsync(async () =>
    {
        if (workspace.Timing is not { IsActive: true } timing) { return; }
        var channel = position switch
        {
            "start" => 0, "finish" => 1,
            _ when position.StartsWith("intermediate:", StringComparison.Ordinal)
                && int.TryParse(position[13..], out var number) && number >= 1 && number <= TimingCheckpoints.Count => number + 1,
            _ => throw new DomainValidationException("Choose a configured timing position.")
        };
        if (channel >= 2 && !timing.ActiveCaptureOptions.Any(x => x.Channel(channel) is not null))
        { throw new DomainValidationException($"Configure the channel for intermediate {channel - 1} in Settings, then reconnect timing."); }
        await timing.ExpectAsync(channel, null, !timing.IsHeld(channel));
        RefreshTiming();
        OnPropertyChanged(nameof(TimingChannelStates));
        var label = channel switch { 0 => "Start", 1 => "Finish", _ => $"Intermediate {channel - 1}" };
        SetStatus(timing.IsHeld(channel) ? $"{label} on HOLD. Original impulses are still saved."
            : $"{label} resumed. Incoming impulses can be assigned.");
    });

    // Timing details: nation, club and the gaps to the fastest. Off by default to keep the race panes readable; remembered
    // for this user like the advanced mode.
    [ObservableProperty] private bool _showTimingDetails;

    // Saved in order off the UI thread: a preferences file held by another window must not stall timing.
    internal Task TimingDetailsSaving { get; private set; } = Task.CompletedTask;

    partial void OnShowTimingDetailsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowStartGap));
        if (!_loadingUiPreferences)
        {
            var preferences = _uiPreferences;
            TimingDetailsSaving = TimingDetailsSaving.ContinueWith(_ =>
            {
                try { preferences.SaveTimingDetails(value); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    Dispatcher.UIThread.Post(() =>
                        SetStatus("Timing details could not be remembered. Check local application data permissions.", error: true));
                }
            }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        }
        // The ranked rows carry their gaps: switch them on the rows already shown, as a refresh, so the grids' selection
        // changes are not taken for the operator's and the selected competitor stays. Nothing is read again, so the other
        // panes, their clocks and the latest impulse shown stay as they are.
        var refreshing = IsRefreshingTimingUi;
        IsRefreshingTimingUi = true;
        try
        {
            RankingRows.UpdateRows(() => SyncTimingRows(RankingRows, RankingRows.Select(x => x with { ShowGaps = value }).ToArray()));
            var rankedByBib = RankingRows.GroupBy(x => x.Bib).ToDictionary(x => x.Key, x => x.First());
            SyncTimingRows(LatestFinisherRows, LatestFinisherRows
                .Select(x => rankedByBib.GetValueOrDefault(x.Bib) ?? x with { ShowGaps = value }).ToArray());
        }
        finally { IsRefreshingTimingUi = refreshing; if (!refreshing) { OnPropertyChanged(nameof(IsRefreshingTimingUi)); } }
    }

    private void RefreshRaceQueues()
    {
        var timing = workspace.Timing;
        var snapshot = timing?.Snapshot;
        if (timing is null || snapshot is null || !HasTimingRun)
        {
            OnCourseRows.Clear(); FinishedTimingRows.Clear(); AtStartRows.Clear(); RunningRows.Clear(); RankingRows.Clear(); LatestFinisherRows.Clear(); _queueSnapshot = null;
            _recentOutcomes.Reset();
            OnPropertyChanged(nameof(ShowJuryColumn));
            OnPropertyChanged(nameof(HasLatestFinishers));
            _displayedLastFinish = null; _displayedNextStart = null;
            return;
        }
        if (!ReferenceEquals(snapshot, _queueSnapshot) || _queueArmedStart != timing.ArmedStart || _queueArmedFinish != timing.ArmedFinish)
        {
            _queueSnapshot = snapshot;
            _queueArmedStart = timing.ArmedStart;
            _queueArmedFinish = timing.ArmedFinish;
            string CategoryOf(TimingResult result) => HasTimingCategories ? CategoryResolver.Resolve(result.Entry.Entrant.Athlete, _desk!.Categories) : "";
            var previousResults = _previousTiming?.Results.ToDictionary(x => x.CompetitorId);
            // Ranking columns rank within the same group as the RK column: the previous run among its finishers and each
            // intermediate among every valid split time of this run, ex aequo sharing a rank.
            long? FinishedTime(TimingResult? result) => result?.Status == TimingStatus.Finished ? result.Hundredths : null;
            var previousFields = (_previousTiming?.Results ?? []).GroupBy(CategoryOf)
                .ToDictionary(x => x.Key, x => x.Select(FinishedTime).ToArray());
            var splitFields = snapshot.Results.GroupBy(CategoryOf).ToDictionary(x => x.Key, x => x.SelectMany(r => r.Splits)
                .GroupBy(split => split.Number).ToDictionary(split => split.Key, split => split.Select(y => y.Hundredths).ToArray()));
            var runFields = snapshot.Results.GroupBy(CategoryOf).ToDictionary(x => x.Key, x => x.Select(FinishedTime).ToArray());
            var combined = TimingEngine.Combined(snapshot, TotalsPrevious).ToArray();
            var bestTotals = combined.Where(x => x.Result.Status == TimingStatus.Finished && x.Total is not null)
                .GroupBy(x => CategoryOf(x.Result)).ToDictionary(x => x.Key, x => x.Min(r => r.Total!.Value));
            var startGaps = StartGaps.ToPreceding(snapshot, _previousRuns);
            static long? Best(long?[]? field) => field?.Where(x => x is not null).DefaultIfEmpty().Min();
            static long? GapTo(long? time, long? best) => time is { } value && best is { } fastest ? value - fastest : null;
            var currentRows = combined.ToDictionary(x => x.Result.Bib, x =>
            {
                var category = CategoryOf(x.Result);
                var previous = previousResults?.GetValueOrDefault(x.Result.CompetitorId);
                var previousField = previousFields.GetValueOrDefault(category);
                var runField = runFields.GetValueOrDefault(category);
                return new TimingGridRow(x.Result, x.Total, x.Rank)
                {
                    PreviousRunTime = previous?.Time ?? "",
                    PreviousRunHundredths = FinishedTime(previous),
                    PreviousRunRank = ResultOrder.Rank(FinishedTime(previous), previousField ?? []),
                    PreviousRunGap = GapTo(FinishedTime(previous), Best(previousField)),
                    RunRank = ResultOrder.Rank(FinishedTime(x.Result), runField ?? []),
                    RunGap = GapTo(FinishedTime(x.Result), Best(runField)),
                    TotalGap = x.Result.Status == TimingStatus.Finished ? GapTo(x.Total, bestTotals.TryGetValue(category, out var best) ? best : null) : null,
                    StartGap = startGaps.TryGetValue(x.Result.Bib, out var startGap) ? startGap : null,
                    IntermediateRanks = x.Result.Splits.Select(split => ResultOrder.Rank(split.Hundredths,
                        splitFields[category].GetValueOrDefault(split.Number) ?? [])).ToArray(),
                };
            });
            foreach (var forerunner in snapshot.Forerunners) { currentRows[forerunner.Bib] = new TimingGridRow(forerunner, null, null); }
            TimingGridRow Map(TimingResult result) => currentRows[result.Bib];
            var onCourse = RaceFlow.OnCourse(snapshot).Select(Map).ToArray();
            SyncTimingRows(OnCourseRows, onCourse);
            var finishOrder = snapshot.Observations.Select((x, i) => (x.Observation.Key, i)).ToDictionary(x => x.Key, x => x.i);
            SyncTimingRows(FinishedTimingRows, snapshot.Results.Where(x => x.FinishKey is not null || x.Status == TimingStatus.Finished)
                .OrderByDescending(x => x.FinishKey is null ? -1 : finishOrder.GetValueOrDefault(x.FinishKey)).Select(Map).ToArray());
            var recent = _recentOutcomes.Update(snapshot.ListId, snapshot.Results,
                FinishedTimingRows.Where(x => x.Result.FinishKey is not null).Select(x => x.Bib));
            var latest = recent.Count > 0 ? recent[0] : (int?)null;
            TimingGridRow Present(TimingGridRow row) => row with
            {
                IsLatestFinish = row.Bib == latest,
                Category = CategoryOf(row.Result)
            };
            SyncTimingRows(AtStartRows, RaceFlow.Waiting(snapshot).Reverse().Select(Map).ToArray());
            OnPropertyChanged(nameof(ShowJuryColumn));
            var arrivalOrder = onCourse.OrderBy(x => x.Bib == timing.ArmedFinish ? 1 : 0)
                .ThenByDescending(x => x.Result.StartKey is null ? long.MinValue : snapshot.Observations
                    .First(y => y.Observation.Key == x.Result.StartKey).Observation.DeviceTicks ?? long.MinValue);
            SyncTimingRows(RunningRows, arrivalOrder.Select(Present).ToArray());
            var ranked = currentRows.Values.Where(x => !x.IsForerunner && x.Result.Status != TimingStatus.Ready && x.Result.Status != TimingStatus.OnCourse)
                .Where(x => x.Result.Status != TimingStatus.Review || x.Result.FinishKey is not null).Select(Present)
                // Only the ranked rows show gaps; the other panes' rows stay as they are when Details changes.
                .Select(x => x with { ShowGaps = ShowTimingDetails }).ToArray();
            // Forerunners that finished or were classified follow the competitors with their times (to check the timing),
            // never with a rank; they are not part of the results.
            var timedForerunners = snapshot.Forerunners.Where(x => x.Status is not (TimingStatus.Ready or TimingStatus.OnCourse))
                .Select(x => currentRows[x.Bib] with { Category = HasTimingCategories ? "Forerunners" : "", ShowGaps = ShowTimingDetails }).ToArray();
            long? RankedTime(TimingGridRow row) => row.Result.Status == TimingStatus.Finished ? ShowTimingTotal ? row.Total : row.Result.Hundredths : null;
            var categoryOrder = _desk?.Categories.GroupBy(x => x.Values.Label).ToDictionary(x => x.Key, x => x.Min(r => r.Values.DisplayOrder)) ?? [];
            if (HasTimingCategories && RankingView.GroupDescriptions.Count == 0)
            { RankingView.GroupDescriptions.Add(new DataGridPathGroupDescription(nameof(TimingGridRow.Category))); }
            else if (!HasTimingCategories && RankingView.GroupDescriptions.Count > 0) { RankingView.GroupDescriptions.Clear(); }
            // The active class is listed first: the class of the latest finisher, else of the competitor on course. The other
            // classes follow in their category order, so the competitors finishing now are always in view.
            var activeCategory = !HasTimingCategories ? null
                : snapshot.Results.FirstOrDefault(x => x.Bib == latest) is { } lastOutcome ? CategoryOf(lastOutcome)
                : RunningRows.FirstOrDefault()?.Category;
            // Ex aequo competitors share a rank and are listed with the higher bib first (ICR 617.3.3), as in official results.
            RankingRows.UpdateRows(() => SyncTimingRows(RankingRows, ranked.OrderBy(x => activeCategory is not null && x.Category == activeCategory ? 0 : 1)
                .ThenBy(x => categoryOrder.GetValueOrDefault(x.Category, int.MaxValue))
                .ThenBy(x => x.Category, StringComparer.Ordinal).ThenByOfficialResult(RankedTime, x => x.Bib).ThenBy(x => x.Position)
                .Select(x => x with { DisplayRank = ResultOrder.Rank(RankedTime(x), ranked.Where(y => y.Category == x.Category).Select(RankedTime)) })
                .Concat(timedForerunners).ToArray()));
            var rankedByBib = RankingRows.GroupBy(x => x.Bib).ToDictionary(x => x.Key, x => x.First());
            SyncTimingRows(LatestFinisherRows, recent.Select(rankedByBib.GetValueOrDefault).OfType<TimingGridRow>().Take(2).ToArray());
            OnPropertyChanged(nameof(HasLatestFinishers));
            RaceQueueVersion++;
            OnPropertyChanged(nameof(RaceQueueVersion));
            OnCourseLabel = $"ON COURSE · {onCourse.Length}";
            FinishListLabel = $"FINISHED · {FinishedTimingRows.Count}";
            _displayedLastFinish = LastFinishObservation;
            OnPropertyChanged(nameof(LastFinishLabel));
            OnPropertyChanged(nameof(CanIgnoreLastFinish));
            OnPropertyChanged(nameof(HasUnassignedFinish));
        }
        string Expected(int channel, string empty) => timing!.IsHeld(channel) ? "HOLD · impulses kept unassigned"
            : snapshot.Participants.FirstOrDefault(x => x.Bib == timing.ExpectedBib(channel)) is { } row
                ? row.IsForerunner ? $"Forerunner {row.ForerunnerLetter} · {row.Name}" : $"{row.Bib} · {row.Name}" : empty;
        QueueBanner Banner(int channel, string empty) => timing!.IsHeld(channel) ? QueueBanner.Message("HOLD · impulses kept unassigned")
            : snapshot.Participants.FirstOrDefault(x => x.Bib == timing.ExpectedBib(channel)) is { } row
                ? new(row.IsForerunner ? $"Forerunner {row.ForerunnerLetter}" : row.Bib.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    row.Entry.Entrant.Athlete.Surname, row.Entry.Entrant.Athlete.FirstName, "")
                : QueueBanner.Message(empty);
        NextStartLabel = Expected(0, "No starter selected");
        NextStartBanner = Banner(0, "No starter selected");
        _displayedNextStart = timing.IsHeld(0) ? null : timing.ExpectedBib(0);
        ExpectedFinishLabel = Expected(1, "No competitor expected");
        ExpectedFinishBanner = Banner(1, "No competitor expected");
        StartHoldLabel = timing!.IsHeld(0) ? "Resume start" : "Hold start";
        FinishHoldLabel = timing.IsHeld(1) ? "Resume finish" : "Hold finish";
    }

    [RelayCommand] private async Task ExpectSelectedAsync(string position) => await GuardAsync(async () =>
    {
        if (SelectedTimingRow is not { } row || workspace.Timing is not { } timing) { return; }
        var channel = position switch
        { "start" => 0, "finish" => 1, _ => throw new DomainValidationException("Choose start or finish.") };
        if (channel == 0) { await timing.MoveWaitingToNextAsync(row.Bib, TimingOperator); }
        else { await timing.ExpectAsync(channel, row.Bib); }
        RefreshTiming();
    });

    [RelayCommand] private async Task MoveStartRowAsync(string direction) => await GuardAsync(async () =>
    {
        if (SelectedTimingRow is not { } row || workspace.Timing is not { } timing) { return; }
        if (row.IsForerunner)
        {
            // Up in At start is a later start: the forerunner swaps with the next waiting forerunner after it (or before it).
            var forerunners = timing.Snapshot is { } snapshot ? RaceFlow.Waiting(snapshot).Where(x => x.IsForerunner).Select(x => x.Bib).ToList() : [];
            var index = forerunners.IndexOf(row.Bib);
            var neighbour = index < 0 ? -1 : index + (direction == "up" ? 1 : -1);
            if (neighbour < 0 || neighbour >= forerunners.Count) { return; }
            await MoveForerunnerInQueueAsync(row.Bib, forerunners[neighbour], laterThan: direction == "up");
            return;
        }
        await timing.MoveWaitingAsync(row.Bib, direction == "up" ? 1 : -1, TimingOperator);
        RefreshTiming();
    });

    [RelayCommand] private async Task HoldTimingPositionAsync(string position) => await GuardAsync(async () =>
    {
        if (workspace.Timing is not { } timing) { return; }
        var channel = position switch
        { "start" => 0, "finish" => 1, _ => throw new DomainValidationException("Choose start or finish.") };
        await timing.ExpectAsync(channel, null, !timing.IsHeld(channel)); RefreshTiming();
    });

    [RelayCommand] private async Task NextStartDnsAsync()
    {
        if (_displayedNextStart is not { } bib || workspace.Timing is not { } timing) { return; }
        await GuardAsync(async () =>
        {
            await timing.ClassifyExpectedStarterAsync(bib, TimingStatus.DNS, TimingOperator,
                string.IsNullOrWhiteSpace(TimingReason) ? "Operator marked DNS" : TimingReason);
            RefreshTiming();
            SetStatus($"Bib {bib}: DNS saved with correction history.");
        });
    }

    [RelayCommand(CanExecute = nameof(CanReturnToStart))]
    private async Task ReturnToStartAsync() => await GuardAsync(async () =>
    {
        if (!CanReturnToStart || SelectedTimingRow is not { } row || _shownTiming is not { } shown
            || CreateTimingDrag(shown, row.Bib) is not { } item || !IsCurrentTimingDrag(item))
        { throw new DomainValidationException("Select one on-course or finished competitor in the active run."); }
        var current = workspace.Timing!.Snapshot!.Participants.SingleOrDefault(x => x.Bib == item.Bib);
        if (current is null || current.Status != row.Result.Status || current.StartKey != row.Result.StartKey
            || current.FinishKey != row.Result.FinishKey || current.Hundredths != row.Result.Hundredths)
        { throw new DomainValidationException("The competitor's timing changed. Check the current row and try again."); }
        await ApplyTimingDropAsync(item, null, toStart: true, allowWaiting: false);
    });

    [RelayCommand] private async Task IgnoreLastFinishAsync() => await GuardAsync(async () =>
    {
        if (workspace.Timing is not { } timing) { return; }
        var last = _displayedLastFinish;
        if (last is null) { return; }
        await timing.CorrectAsync(new(DecisionKind.Assignment, last.Observation.Key, Ignored: true), TimingOperator,
            "False finish impulse — no competitor crossed the finish", new TimingDecision(DecisionKind.Assignment, last.Observation.Key, Bib: last.Bib));
        RefreshTiming();
        SetStatus(last.Bib is { } bib ? $"False finish removed from Bib {bib}. Original pulse retained; competitor returns to the course queue."
            : "Unassigned false finish ignored. Original pulse retained; existing competitor results unchanged.");
    });

    [RelayCommand] private void CorrectCompetitorFinish()
    {
        ShowTimingCorrection = true; ShowAllTimingObservations = true;
        SelectedTimingObservation = TimingObservations.FirstOrDefault(x => x.Key == SelectedTimingRow?.Result.FinishKey);
        SelectedTimingHistory = TimingHistory.FirstOrDefault();
    }

    [RelayCommand] private void CorrectLastFinish()
    {
        ShowTimingCorrection = true; ShowAllTimingObservations = true;
        SelectedTimingObservation = TimingObservations.FirstOrDefault(x => x.Key == _displayedLastFinish?.Observation.Key);
        if (_displayedLastFinish?.Bib is { } bib) { SelectedTimingRow = TimingRows.FirstOrDefault(x => x.Bib == bib); }
    }

    [RelayCommand] private void CloseTimingCorrection() => ShowTimingCorrection = false;

    [RelayCommand] private async Task UndoLastTimingChangeAsync()
    {
        SelectedTimingHistory = TimingHistory.FirstOrDefault();
        await UndoTimingChangeAsync();
    }
}
