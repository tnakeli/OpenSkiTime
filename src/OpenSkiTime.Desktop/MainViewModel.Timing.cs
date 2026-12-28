using System.Collections.ObjectModel;
using System.Globalization;
using System.ComponentModel;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed record TimingGridRow(TimingResult Result, long? Total, int? TotalRank)
{
    public string PreviousRunTime { get; init; } = "";
    public long? PreviousRunHundredths { get; init; }
    // Rank in the previous run and at each intermediate of this run, within the row's ranking group.
    public int? PreviousRunRank { get; init; }
    // Gap (hundredths) to the fastest of the row's ranking group: previous run, this run and the combined total.
    public long? PreviousRunGap { get; init; }
    public int? RunRank { get; init; }
    public long? RunGap { get; init; }
    public long? TotalGap { get; init; }
    // Hundredths to the athlete before in the start order, from the previous runs' total time (StartGaps).
    public long? StartGap { get; init; }
    public string StartGapText => TimingTime.FormatGap(StartGap);
    public IReadOnlyList<int?> IntermediateRanks { get; init; } = [];
    // Gaps are shown only with the Timing details on; the rank is always shown.
    public bool ShowGaps { get; init; } = true;
    public string PreviousRunRanked => WithRank(PreviousRunTime, PreviousRunRank, ShowGaps ? PreviousRunGap : null);
    // The run time with its rank in this run and the gap to the run's fastest, for example "1:02.34 (3, +0.20)".
    public string RankedRunTime => Result.Status == TimingStatus.Finished ? WithRank(Time + ClockManualMark, RunRank, ShowGaps ? RunGap : null) : Status;
    // The combined time with the gap to the best total, without a rank (RK already ranks it).
    public string RankedTotalTime => Total is null ? TotalTime : ShowGaps && TotalGap is > 0 ? $"{TotalTime} ({Gap(TotalGap.Value)})" : TotalTime;
    public IReadOnlyList<string> RankedIntermediates => Result.Splits
        .Select((x, i) => WithRank(x.Time + SplitMark(x), IntermediateRanks.ElementAtOrDefault(i))).ToArray();
    public string Category { get; init; } = "";
    public int? DisplayRank { get; init; }
    public bool IsLatestFinish { get; init; }
    public string FinishMarker => IsLatestFinish ? "◆" : "";
    public IReadOnlyList<string> Intermediates => Result.Splits.Select(x => x.Time + SplitMark(x)).ToArray();
    // A small "m" marks a time that uses an operator-entered hand time, an "e" one that uses an EET replacement time.
    public static string ManualMark(bool manual, bool eet = false) => manual ? " m" : eet ? " e" : "";
    private static string SplitMark(TimingSplit split) => ManualMark(split.Manual && split.Hundredths is not null, split.Eet && split.Hundredths is not null);
    public string ClockManualMark => ManualMark(Result.Status == TimingStatus.OnCourse && Result.StartManual
        || Result.Status == TimingStatus.Finished && (Result.StartManual || Result.FinishManual),
        Result.Status == TimingStatus.OnCourse && Result.StartEet
        || Result.Status == TimingStatus.Finished && (Result.StartEet || Result.FinishEet));
    public RunningTimeDisplay Clock { get; } = new();
    public int Position => Result.Entry.Position;
    public int Bib => Result.Bib;
    // Forerunners are shown by their identifier (for example "F · A") and never with a time.
    public bool IsForerunner => Result.IsForerunner;
    public string BibText => Result.IsForerunner ? $"F · {Result.ForerunnerLetter}" : Bib.ToString(System.Globalization.CultureInfo.InvariantCulture);
    public string Code => Result.Entry.Entrant.Athlete.FederationCode ?? "";
    public string Name => Result.Name;
    public string JuryReference => Result.JuryReference ?? "";
    public string Surname => Result.Entry.Entrant.Athlete.Surname;
    public string FirstName => Result.Entry.Entrant.Athlete.FirstName;
    public string Status => Result.Status switch { TimingStatus.OnCourse => "On course", TimingStatus.Review => "No time", _ => Result.Status.ToString() };
    public string Time => Result.Time;
    public string DisplayTime => Result.Status == TimingStatus.Finished ? Time + ClockManualMark : Status;
    public string TotalTime => TimingTime.Format(Total);
    public int? Rank => Result.Rank;
    public string Detail => Result.Detail;
    public string Label => $"{Bib} · {Name}";
    public string SplitTimes => string.Join("  ·  ", Result.Splits.Where(x => x.ObservationKey is not null).Select(x => $"I{x.Number} {x.Time}{SplitMark(x)}"));
    public bool HasSplits => Result.Splits.Any(x => x.ObservationKey is not null);
    private static string WithRank(string time, int? rank, long? gap = null) => rank is not { } value ? time
        : gap is > 0 ? string.Create(CultureInfo.InvariantCulture, $"{time} ({value}, {Gap(gap.Value)})")
        : string.Create(CultureInfo.InvariantCulture, $"{time} ({value})");
    // "+0.20", or "+1:02.34" from one minute on; hundredths as ranked, never rounded.
    public static string Gap(long hundredths) => "+" + (hundredths >= 6000 ? TimingTime.Format(hundredths)
        : string.Create(CultureInfo.InvariantCulture, $"{hundredths / 100}.{hundredths % 100:00}"));
}

/// <summary>
/// The next starter or expected finisher as shown in a queue banner: a lead (bib or forerunner), the name by the
/// person name rule, or a note (HOLD, nobody waiting) when there is no racer.
/// </summary>
public sealed record QueueBanner(string Lead, string Surname, string FirstName, string Note)
{
    public static QueueBanner Message(string note) => new("", "", "", note);
}

public sealed class RunningTimeDisplay : INotifyPropertyChanged
{
    private string _marker = "";
    public string Marker { get => _marker; set { if (_marker != value) { _marker = value; PropertyChanged?.Invoke(this, new(nameof(Marker))); } } }
    private string _time = "—";
    public string Time { get => _time; set { if (_time != value) { _time = value; PropertyChanged?.Invoke(this, new(nameof(Time))); } } }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed record TimingObservationRow(ObservationReview Review)
{
    public string Key => Review.Observation.Key;
    public string Time => TimingTime.FormatTimeOfDay(Review.Observation.DeviceTicks);
    public string Channel => Review.Observation.Channel switch { 0 => "Start", 1 => "Finish", >= 2 and <= 21 => "I" + (Review.Observation.Channel - 1), _ => "?" };
    public string Bib => Review.Bib?.ToString(CultureInfo.InvariantCulture) ?? "—";
    public string State => Review.State;
    public string Detail => Review.Observation.Message;
}

public sealed record TimingHistoryRow(long Id, string Time, string Summary, string Operator, string Reason);

public sealed partial class MainViewModel
{
    private readonly HttpClient _timingHttp = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) };
    private DispatcherTimer? _timingTimer;
    private TimingSnapshot? _shownTiming;
    private string? _shownMemoryNotice;
    private long? _memorySince;
    private TimingSnapshot? _previousTiming;
    // Every run before the open one, the latest first (the same as _previousTiming).
    private IReadOnlyList<TimingSnapshot> _previousRuns = [];
    private StartListRevision? _timingList;
    private SimulatorTimingSource? _simulator;
    public ObservableCollection<DrawMenuCompetition> TimingMenu { get; } = [];
    public ObservableCollection<TimingGridRow> TimingRows { get; } = [];
    public ObservableCollection<TimingObservationRow> TimingObservations { get; } = [];
    public ObservableCollection<TimingHistoryRow> TimingHistory { get; } = [];

    [ObservableProperty] private CompetitionDetails? _timingCompetition;
    [ObservableProperty] private int _timingRun = 1;
    [ObservableProperty] private bool _isTimingBusy;
    [ObservableProperty] private bool _isTimingConnected;
    [ObservableProperty] private bool _showAllTimingObservations;
    [ObservableProperty] private bool _showTimingHistory;
    [ObservableProperty] private string _timingDeviceDate = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    // The operator name as typed (Settings > Timing devices, classification dialog). Everything saved carries Operator.
    public string TimingOperator
    {
        get => workspace.Session.OperatorText;
        set
        {
            if (workspace.Session.OperatorText == value) { return; }
            workspace.Session.OperatorText = value;
            OnPropertyChanged();
        }
    }
    internal string Operator => workspace.Session.Operator;

    // Who asks for a change made in these views, and when: every save needs one of its own.
    private CommandContext Command() => workspace.NewCommand();
    [ObservableProperty] private string _timingConnection = "Disconnected";
    [ObservableProperty] private string _timingHoldSummary = "";
    [ObservableProperty] private string _timingAlarm = "";
    [ObservableProperty] private string _timingClockWarning = "";
    public bool HasTimingClockWarning => TimingClockWarning.Length != 0;
    partial void OnTimingClockWarningChanged(string value) => OnPropertyChanged(nameof(HasTimingClockWarning));
    [ObservableProperty] private string _timingSummary = "Choose a saved start list.";
    [ObservableProperty] private string _startBibText = "";
    [ObservableProperty] private string _finishBibText = "";
    [ObservableProperty] private string _armedBibs = "Start —  /  Finish —";
    [ObservableProperty] private string _observationBibText = "";
    [ObservableProperty] private string _timingReason = "";
    [ObservableProperty] private string _correctedTimeText = "";
    [ObservableProperty] private bool _showTimingClassificationEditor;
    [ObservableProperty] private string _timingClassification = "DSQ";
    [ObservableProperty] private string _timingDsqGate = "";
    [ObservableProperty] private string _timingDsqReason = "";
    [ObservableProperty] private string _timingDsqJudge = "";
    private int? _classificationEditorBib;
    public IReadOnlyList<string> TimingClassifications { get; } = ["DSQ", "DNF", "DNS", "NPS", "Clear"];
    public bool IsTimingDsq => TimingClassification == "DSQ";
    partial void OnTimingClassificationChanged(string value) => OnPropertyChanged(nameof(IsTimingDsq));
    partial void OnShowTimingClassificationEditorChanged(bool value)
    {
        if (!value) { return; }
        LoadTimingClassificationEditor(SelectedTimingRow);
        OnResultEditorTargetChanged();
        if (TimingResultTab == 2) { _ = LoadEetAsync(); }
    }

    private void LoadTimingClassificationEditor(TimingGridRow? row)
    {
        _classificationEditorBib = row?.Bib;
        TimingClassification = row?.Result.Status is TimingStatus.DSQ or TimingStatus.DNF or TimingStatus.DNS or TimingStatus.NPS
            ? row.Result.Status.ToString() : "DSQ";
        TimingDsqGate = row?.Result.Disqualification?.Gate?.ToString(CultureInfo.InvariantCulture) ?? "";
        TimingDsqReason = row?.Result.Disqualification?.Reason ?? "";
        TimingDsqJudge = row?.Result.Disqualification?.Judge ?? "";
    }
    [ObservableProperty] private TimingGridRow? _selectedTimingRow;
    public IReadOnlyList<int> SelectedTimingBibs { get; private set; } = [];
    public void SelectTimingBibs(IReadOnlyList<int> bibs, int? activeBib)
    {
        ArgumentNullException.ThrowIfNull(bibs);
        SelectedTimingBibs = bibs.Distinct().ToArray();
        OnPropertyChanged(nameof(SelectedTimingBibs));
        ReturnToStartCommand.NotifyCanExecuteChanged();
        SelectedTimingRow = TimingRows.FirstOrDefault(x => x.Bib == activeBib)
            ?? TimingRows.FirstOrDefault(x => SelectedTimingBibs.Count > 0 && x.Bib == SelectedTimingBibs[0]);
        OnPropertyChanged(nameof(SelectedTimingIdentity));
        OnPropertyChanged(nameof(SelectedTimingBanner));
        OnPropertyChanged(nameof(TimingClassificationTarget));
        OnResultEditorTargetChanged();
    }
    // The competitor the classification dialog edits: the single selected competitor, chosen there by bib or name.
    // Choosing one selects it in every grid; clearing the choice clears the selection, so a save never falls back
    // to a competitor the dialog no longer shows.
    public TimingGridRow? TimingClassificationTarget
    {
        get => SelectedTimingBibs.Count == 1 ? SelectedTimingRow : null;
        set
        {
            if (value?.Bib == TimingClassificationTarget?.Bib) { return; }
            SelectTimingBibs(value is null ? [] : [value.Bib], value?.Bib);
        }
    }

    /// <summary>Chooses the classification competitor from typed text: a bib, or words of the name in any order.</summary>
    public bool ChooseTimingClassificationCompetitor(string? text)
    {
        var query = (text ?? "").Trim();
        var lead = query.Split('·', 2)[0].Trim();
        var candidates = TimingRows.Where(x => !x.IsForerunner).ToArray();
        var matches = int.TryParse(lead, NumberStyles.None, CultureInfo.InvariantCulture, out var bib)
            ? candidates.Where(x => x.Bib == bib).ToArray()
            : candidates.Where(x => MatchesTimingCompetitor(x, query)).ToArray();
        if (query.Length == 0 || matches.Length != 1)
        {
            SetStatus(query.Length == 0 ? "Enter a bib or a name." : matches.Length == 0 ? $"No competitor in this run matches \"{query}\"."
                : $"\"{query}\" matches {matches.Length} competitors. Enter the bib or more of the name.", error: true);
            return false;
        }
        TimingClassificationTarget = matches[0];
        return true;
    }

    /// <summary>Bib prefix, or every typed word found in the surname or first name (case and accents ignored).</summary>
    public static bool MatchesTimingCompetitor(TimingGridRow row, string? query)
    {
        ArgumentNullException.ThrowIfNull(row);
        var text = (query ?? "").Trim();
        if (text.Length == 0 || row.IsForerunner) { return false; }
        if (text.All(char.IsAsciiDigit)) { return row.BibText.StartsWith(text, StringComparison.Ordinal); }
        var compare = CultureInfo.InvariantCulture.CompareInfo;
        var name = row.Surname + " " + row.FirstName;
        return text.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .All(word => compare.IndexOf(name, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0);
    }

    [ObservableProperty] private TimingObservationRow? _selectedTimingObservation;
    [ObservableProperty] private TimingHistoryRow? _selectedTimingHistory;
    public bool HasTimingAlarm => TimingAlarm.Length > 0;
    public bool HasTimingRun => _timingList is not null;
    public bool ShowTimingTotal => TimingRun > 1 && TimingCompetition?.Values.RunCount == 2;
    // The GAP column of the at-start grid: the time to the preceding starter, from Run 2 on.
    public bool ShowStartGap => ShowTimingDetails && TimingRun > 1;
    // The JURY column of the at-start grid appears only while a waiting starter was moved on a recorded Jury decision.
    public bool ShowJuryColumn => AtStartRows.Any(x => x.JuryReference.Length > 0);
    // Totals add the two runs of a two-run race; in a race with more runs each run is ranked on its own.
    private TimingSnapshot? TotalsPrevious => TimingCompetition?.Values.RunCount == 2 ? _previousTiming : null;
    public string PrepareNextRunLabel => $"Prepare Run {TimingRun + 1}";
    public bool CanPrepareNextTimedRun => _shownTiming?.Complete == true && TimingRun < TimingCompetition?.Values.RunCount;
    public string TimingContext => TimingCompetition is { } c
        ? $"{c.Values.ShortLabel}  /  Run {TimingRun} of {c.Values.RunCount}{CompetitionCodexLabel(c.Values)}"
        : "Timing · choose a competition and run";
    public string TimingCaptureLabel => IsTimingConnected ? TimingContext + " · " + TimingConnection : "";
    partial void OnIsTimingConnectedChanged(bool value) => NotifyTiming();
    partial void OnIsTimingBusyChanged(bool value) => NotifyTiming();
    partial void OnTimingAlarmChanged(string value) => OnPropertyChanged(nameof(HasTimingAlarm));
    partial void OnTimingCompetitionChanged(CompetitionDetails? value) => NotifyTiming();
    partial void OnTimingRunChanged(int value) => NotifyTiming();
    partial void OnShowAllTimingObservationsChanged(bool value) { _shownTiming = null; RefreshTiming(); }
    partial void OnSelectedTimingRowChanged(TimingGridRow? value)
    {
        if (value is not null && !SelectedTimingBibs.Contains(value.Bib))
        {
            SelectedTimingBibs = [value.Bib];
            OnPropertyChanged(nameof(SelectedTimingBibs));
        }
        OnPropertyChanged(nameof(SelectedTimingIdentity));
        OnPropertyChanged(nameof(SelectedTimingBanner));
        OnPropertyChanged(nameof(TimingClassificationTarget));
        OnResultEditorTargetChanged();
        OnPropertyChanged(nameof(SelectedTimingProblem));
        OnPropertyChanged(nameof(HasSelectedTimingProblem));
        ReturnToStartCommand.NotifyCanExecuteChanged();
        if (value is null) { return; }
        if (!ShowTimingClassificationEditor || value.Bib != _classificationEditorBib)
        { LoadTimingClassificationEditor(value); }
        ObservationBibText = value.Bib.ToString(CultureInfo.InvariantCulture);
        CorrectedTimeText = value.Result.Hundredths is null ? "" : value.Time;
    }
    partial void OnSelectedTimingObservationChanged(TimingObservationRow? value)
    { if (value?.Review.Bib is { } bib) { ObservationBibText = bib.ToString(CultureInfo.InvariantCulture); } }

    private void NotifyTiming()
    {
        foreach (var name in new[] { nameof(IsTimingSimulator), nameof(CanRetryBackupClock), nameof(CanRetryHandClock), nameof(HasTimingRun), nameof(CanAddTimingCompetitor), nameof(TimingContext),
            nameof(TimingCaptureLabel), nameof(TimingDeviceHelp), nameof(WindowTitle), nameof(CanPrepareNextTimedRun), nameof(ShowTimingTotal), nameof(ShowStartGap), nameof(PrepareNextRunLabel) }) { OnPropertyChanged(name); }
    }

    [RelayCommand]
    private async Task RefreshTimingMenuAsync()
    {
        TimingMenu.Clear();
        await GuardAsync(async () =>
        {
            foreach (var c in Competitions)
            {
                var lists = await workspace.ReadStartListsAsync(c.Id);
                var runs = lists.Revisions.Select(x => x.Plan.RunNumber).Distinct().Order().ToArray();
                if (runs.Length > 0) { TimingMenu.Add(new(c, runs)); }
            }
        });
    }

    [RelayCommand]
    private async Task OpenTimingRunAsync(DrawDestination destination)
    {
        // Another run or competition leaves the one being timed.
        if ((TimingCompetition?.Id != destination.Competition.Id || _timingList?.Plan.RunNumber != destination.Run)
            && !await ConfirmLeavingTimingAsync()) { return; }
        _openingTimingRun = true;
        try { await GuardAsync(() => ShowTimingRunAsync(destination)); }
        finally { _openingTimingRun = false; }
        UpdateTimingListening();
        await TimingListeningTask;
    }

    internal const string DeviceMemoryWaitMessage = "The timing device is sending its memory (printing). The run changes when the printout has ended.";

    // Changing runs while timing is received keeps the device open. A run the running capture cannot continue into (for
    // example one with training times) is still opened; the view then says why nothing is received.
    private async Task SelectTimingRunAsync(TimingWorkspace timing, Guid listId)
    {
        try
        {
            var change = timing.SelectRunAsync(listId);
            var waits = !change.IsCompleted && timing.IsReceivingDeviceMemory;
            if (waits) { SetStatus(DeviceMemoryWaitMessage); }
            await change;
            if (waits && StatusMessage == DeviceMemoryWaitMessage) { SetStatus(""); }
        }
        // Input the source had received but not delivered keeps the run: stopping to change it anyway would lose its place.
        catch (Exception ex) when (ex is DomainValidationException or SeriesFileException && ex.InnerException is not TimingInputUndeliveredException
            && timing is { IsActive: true, Fault: null, Snapshot: { } snapshot } && RaceFlow.OnCourse(snapshot).Count == 0)
        {
            await StopTimingAsync();
            await timing.SelectRunAsync(listId);
        }
    }

    private async Task ShowTimingRunAsync(DrawDestination destination)
    {
        EnsureDeskClean();
        // Timing that was left a moment ago has stopped before the run is read again.
        await TimingListeningTask;
        var timing = workspace.Timing ?? throw new SeriesFileException("Timing is unavailable in this workspace.");
        var lists = await workspace.ReadStartListsAsync(destination.Competition.Id);
        var list = lists.Revisions.Where(x => x.Plan.RunNumber == destination.Run).MaxBy(x => x.Revision)
            ?? throw new DomainValidationException("Draw and save this run's start list first.");
        if (list.SourceNeedsRebuild && !list.HasCapture)
        { throw new DomainValidationException("The source start list changed. Recreate this run's start list in Start lists before opening Timing."); }
        var entering = !IsTimingSection;
        SwitchSection(WorkspaceSection.Timing);
        if (!IsTimingSection) { return; }
        if (entering && timing.IsActive && timing.ListId is not null && _timingList is not null)
        { await HoldTimingChannelsAsync(timing); }
        var changingRun = timing.ListId != list.Id;
        // The saved series, not the race list: the intermediate count can change in timing without a list reload.
        var currentCompetition = (CurrentSeries?.Competitions ?? Competitions).Single(x => x.Id == destination.Competition.Id);
        if (changingRun || !timing.IsActive) { await SelectTimingRunAsync(timing, list.Id); }
        else if (_timingList?.Plan.Competition.IntermediateCount != currentCompetition.Values.IntermediateCount)
        { await timing.RefreshIntermediateCountAsync(); }
        if (changingRun && timing.IsActive && workspace.Auxiliary is { } auxiliary
            && auxiliary.State(AuxiliaryTimingRole.B) is { IsActive: true, Live: true })
        { QueueLiveBackupRunSwitch(auxiliary, list.Id); }
        if (changingRun && timing.IsActive) { QueueLiveHandRunSwitches(); }
        if (changingRun)
        {
            TimestampSort = null;
            _timestampSnapshot = null;
            ShowTimingClassificationEditor = false;
            LoadTimingClassificationEditor(null);
            TimingReason = "";
        }
        TimingCompetition = currentCompetition;
        TimingRun = destination.Run;
        SetActiveRace(TimingCompetition, destination.Run, WorkspaceSection.Timing);
        _timingList = list with { Plan = list.Plan with { Competition = list.Plan.Competition with
            { IntermediateCount = TimingCompetition.Values.IntermediateCount } } };
        // Capture that stays open into another run gives that race the configured intermediates, as starting timing does,
        // so its intermediate impulses are timed rather than ignored.
        if (timing.IsActive && _timingConfigured)
        {
            try
            {
                var primary = new TimingRoleConfiguration(PrimaryTimingRoles.Select(x => x.ToAssignment()).ToArray());
                primary.Validate();
                await ApplyRaceIntermediatesAsync(timing, primary.Intermediates.Count);
            }
            catch (DomainValidationException ex) { SetTimingProblem(ex.Message); }
        }
        if (!timing.IsActive)
        {
            SelectedTimingRow = null; StartBibText = FinishBibText = "";
            if (!_timingConfigured && timing.LastCaptureGroup is { Count: > 0 } last)
            {
                // No saved preferences: rebuild the primary roles from this run's last capture session.
                // The replay path is not part of the saved session; keep the one already entered.
                var replayPath = TimingStartRole.ReplayPath;
                try { ApplyTimingConfiguration(TimingRoleConfiguration.FromCaptureOptions([.. last]), primary: true, backup: false); _timingConfigured = true; }
                catch (DomainValidationException) { /* Unknown saved source: keep the current editors. */ }
                if (TimingStartRole.ReplayPath.Length == 0) { TimingStartRole.ReplayPath = replayPath; }
            }
        }
        _previousTiming = null; _previousRuns = [];
        var previousRuns = new List<TimingSnapshot>();
        var later = list;
        while (later.Plan.SourceListId is { } previousId)
        {
            var previous = await workspace.ReadTimingAsync(previousId);
            var restored = TimingReplay.Restore(previous, new AlgeDecoderFactory());
            // A start list made without results (later runs ordered by start order) has no external results to show.
            if (!TimingReplay.HasSourceTiming(previous, new AlgeDecoderFactory()) && later.Plan.SourceResults.Count > 0)
            {
                // M4/external inputs remain the authoritative snapshot behind the start list made from them.
                var inputs = later.Plan.SourceResults;
                restored = restored with { Results = restored.Results.Select(row =>
                {
                    var input = inputs.Single(x => x.CompetitorId == row.CompetitorId);
                    return row with { Status = Enum.Parse<TimingStatus>(input.Status.ToString()), Hundredths = input.Hundredths,
                        Detail = $"External Run {previous.List.Plan.RunNumber} result saved with starting order" };
                }).ToArray() };
            }
            previousRuns.Add(restored);
            // The start gaps need every run back to Run 1. A damaged link (another race, not the run before) ends the walk.
            if (previous.List.Plan.RunNumber != later.Plan.RunNumber - 1 || previous.List.Plan.CompetitionId != later.Plan.CompetitionId) { break; }
            later = previous.List;
        }
        _previousTiming = previousRuns.FirstOrDefault();
        _previousRuns = previousRuns.Count == list.Plan.RunNumber - 1 && later.Plan.RunNumber == 1 ? previousRuns : [];
        _queueSnapshot = null;
        TimingDeviceDate = (timing.LastCaptureOptions?.DeviceDate ?? TimingCompetition.Values.Date).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await timing.FollowStartOrderAsync(FollowTimingOrder);
        // Reopening the same run keeps an open forerunner draft; another run starts from its saved forerunners.
        if (changingRun || !ShowForerunnerEditor) { ShowForerunnerEditor = false; await LoadTimingForerunnersAsync(); }
        else { await LoadTimingForerunnersAsync(keepEditorDraft: true); }
        _shownTiming = null;
        ConfigureTimingCheckpoints();
        if (entering || changingRun)
        { await HoldTimingChannelsAsync(timing); }
        RefreshTiming();
        ListTimingDevices();
        _timingTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(100), DispatcherPriority.Background, (_, _) => { RefreshTiming(); RetryTimingStart(); });
        _timingTimer.Start();
        NotifyTiming();
        SetStatus("Timing changes save automatically. Original device data and correction history are retained.");
    }

    // The race's intermediate count is not entered anywhere: it is the number of intermediates of the validated primary
    // timing configuration (Settings > Timing devices), saved to the race in the event file each time timing starts for
    // one of its runs, before capture opens, so results, reports and the file on another computer use it. A race that
    // already has timing input keeps its intermediates when fewer are configured, so splits already timed stay in its
    // results. The race is read with its revision, so a concurrent change is a conflict, never overwritten; a failure
    // stops timing from starting and the start is retried. Only the saved series snapshot is updated: unsaved editors stay.
    private string _timingIntermediatesNote = "";

    private async Task ApplyRaceIntermediatesAsync(TimingWorkspace timing, int configured)
    {
        if (TimingCompetition is not { } shown || _timingList is null) { return; }
        _timingIntermediatesNote = "";
        var series = await workspace.ReadAsync();
        var competition = series.Competitions.Single(x => x.Id == shown.Id);
        var saved = competition.Values.IntermediateCount;
        if (configured != saved)
        {
            if (configured < saved && (await workspace.ReadStartListsAsync(competition.Id)).Revisions.Any(x => x.HasCapture))
            { _timingIntermediatesNote = $" The race keeps {saved} intermediate(s): it has timing already, and fewer are configured in Settings."; }
            else
            {
                series = await workspace.SaveCompetitionAsync(competition.Id, competition.Values with { IntermediateCount = configured }, series.Revision, Command());
                competition = series.Competitions.Single(x => x.Id == shown.Id);
            }
        }
        // Only the competition the timing saved is taken over: a change another window made meanwhile stays unseen, so
        // a later save of this window's series values is still a conflict rather than silently overwriting it.
        if (CurrentSeries?.Id == series.Id)
        {
            workspace.Session.AdoptCompetition(competition);
            ShowSavedCompetition(competition);
        }
        TimingCompetition = competition;
        var current = competition.Values.IntermediateCount;
        if (current == _timingList.Plan.Competition.IntermediateCount) { return; }
        if (timing.ListId == _timingList.Id) { await timing.RefreshIntermediateCountAsync(); }
        _timingList = _timingList with { Plan = _timingList.Plan with { Competition = _timingList.Plan.Competition with { IntermediateCount = current } } };
    }

    // The competition lists hold immutable records: Results, the timing report and PDF Factory select from them and
    // compare with the saved race, so the race timing saved replaces its old record. The competition editor keeps its
    // fields (a selection change while presenting does not reload them).
    private void ShowSavedCompetition(CompetitionDetails saved)
    {
        var presenting = IsChangingCompetitionPresentation;
        IsChangingCompetitionPresentation = true;
        try
        {
            var selected = SelectedCompetition?.Id == saved.Id;
            for (var i = 0; i < Competitions.Count; i++) { if (Competitions[i].Id == saved.Id) { Competitions[i] = saved; } }
            for (var i = 0; i < FisCompetitions.Count; i++) { if (FisCompetitions[i].Id == saved.Id) { FisCompetitions[i] = saved; } }
            if (selected) { SelectedCompetition = saved; }
        }
        finally { IsChangingCompetitionPresentation = presenting; }
    }

    // ALGE Results history is read from when this run's capture first started (so triggers during an interruption are
    // recovered; duplicates are recognized), otherwise from now. This is an absolute instant, not a clock setting.
    private DateTimeOffset AlgeReceiveFrom(TimingWorkspace timing) =>
        timing.LastCaptureGroup.Select(x => x.FromUtc).OfType<DateTimeOffset>().DefaultIfEmpty(Clock.GetUtcNow()).Min();

    public async Task<bool> StopTimingForCloseAsync()
    {
        var closed = await StopAllForCloseAsync();
        // The window stays open: what its view receives starts again.
        if (!closed) { UpdateTimingListening(); }
        return closed;
    }

    private async Task<bool> StopAllForCloseAsync()
    {
        if (!await FlushTimingReportAsync()) { return false; }
        await EndTimingListeningAsync();
        await EndBackupClockForCloseAsync();
        await EndHandClocksForCloseAsync();
        if (workspace.Auxiliary is { IsActive: true } auxiliary)
        {
            var stopped = false;
            await GuardAsync(async () => { await auxiliary.StopAllAsync(); stopped = true; });
            if (!stopped) { return false; }
        }
        if (workspace.Timing?.IsActive != true) { return true; }
        await StopTimingAsync();
        return workspace.Timing?.IsActive != true;
    }

    [RelayCommand] private void RetryTimingStorage() { workspace.Timing?.RetryStorage(); RefreshTiming(); }
    [RelayCommand]
    private async Task ArmStartAsync()
    {
        await GuardAsync(async () =>
        {
            if (workspace.Timing is not { } timing) { return; }
            var text = string.IsNullOrWhiteSpace(StartBibText) ? SelectedTimingRow?.Bib.ToString(CultureInfo.InvariantCulture) ?? "" : StartBibText;
            await timing.ArmAsync(ReadBib(text), timing.ArmedFinish); StartBibText = ""; RefreshTiming();
        });
    }
    [RelayCommand]
    private async Task ArmFinishAsync()
    {
        await GuardAsync(async () =>
        {
            if (workspace.Timing is not { } timing) { return; }
            var text = string.IsNullOrWhiteSpace(FinishBibText) ? SelectedTimingRow?.Bib.ToString(CultureInfo.InvariantCulture) ?? "" : FinishBibText;
            await timing.ArmAsync(timing.ArmedStart, ReadBib(text)); FinishBibText = ""; RefreshTiming();
        });
    }
    [RelayCommand] private async Task ClearArmedBibsAsync()
    { if (workspace.Timing is { } timing) { await timing.ArmAsync(null, null); RefreshTiming(); } }

    [RelayCommand]
    private async Task SimulatePulseAsync(string channel)
    {
        await GuardAsync(async () =>
        {
            var options = workspace.Timing?.ActiveCaptureOptions.FirstOrDefault(x => x.Device == TimingSourceTypes.SimulatorLabel);
            if (_simulator is null || !IsTimingConnected || options is null)
            { throw new DomainValidationException("Connect the simulator first."); }
            var ticks = SimulationTicks();
            int position;
            if (channel == "start") { position = 0; }
            else if (channel == "finish") { position = 1; }
            else if (channel.StartsWith("intermediate:", StringComparison.Ordinal)
                && int.TryParse(channel.AsSpan("intermediate:".Length), out var checkpoint) && checkpoint >= 1 && checkpoint <= TimingCheckpoints.Count)
            { position = checkpoint + 1; }
            else { throw new DomainValidationException("Choose a valid simulator timing position."); }
            // Pulses use the physical channel the connected simulator session maps to this role.
            var physical = options.Channel(position)
                ?? throw new DomainValidationException("This timing role is not assigned to the simulator in Settings.");
            await _simulator.PulseAsync(physical, ticks);
        });
    }

    [RelayCommand]
    private async Task ChangeObservationAsync(string action)
    {
        await GuardAsync(async () =>
        {
            if (SelectedTimingObservation is not { } selected || workspace.Timing is not { } timing) { return; }
            var bib = action == "assign" ? ReadBib(ObservationBibText) : null;
            var reason = TimingReason.Trim();
            if (reason.Length == 0 && selected.State == "Unassigned" && action == "assign") { reason = "Bib identified by operator"; }
            await timing.CorrectAsync(new(DecisionKind.Assignment, selected.Key, Bib: bib, Ignored: action == "ignore"), Command(), reason);
            RefreshTiming();
        });
    }

    [RelayCommand]
    private async Task ClassifyTimingAsync(string status)
    {
        await GuardAsync(async () =>
        {
            var bibs = SelectedTimingBibs.Count > 0 ? SelectedTimingBibs
                : SelectedTimingRow is { } row ? [row.Bib] : [];
            if (bibs.Count > 0) { await ApplyTimingStatusAsync(bibs, status); }
        });
    }

    private async Task ApplyTimingStatusAsync(IReadOnlyList<int> bibs, string status)
    {
        if (workspace.Timing is not { } timing) { return; }
        TimingStatus? classification = status switch
        {
            "DNS" => TimingStatus.DNS, "DNF" => TimingStatus.DNF,
            "DSQ" => TimingStatus.DSQ, "NPS" => TimingStatus.NPS,
            "Clear" => null,
            _ => throw new DomainValidationException("Choose DNS, DNF, DSQ, NPS or clear status.")
        };
        var reason = string.IsNullOrWhiteSpace(TimingReason)
            ? classification is null ? "Operator cleared classification" : "Operator marked " + status
            : TimingReason;
        await timing.CorrectStatusesAsync(bibs, classification, Command(), reason);
        RefreshTiming();
    }

    [RelayCommand]
    private async Task SaveTimingClassificationAsync()
    {
        await GuardAsync(async () =>
        {
            if (SelectedTimingRow is not { } row || workspace.Timing is not { } timing)
            { throw new DomainValidationException("Select a competitor in this run."); }
            if (SelectedTimingBibs.Count > 1)
            { throw new DomainValidationException("The classification editor changes one competitor. Select a single competitor, or use the DNS/DNF/DSQ/NPS actions for several."); }
            TimingStatus? status = TimingClassification == "Clear" ? null
                : TimingClassifications.Contains(TimingClassification) ? Enum.Parse<TimingStatus>(TimingClassification)
                : throw new DomainValidationException("Choose DSQ, DNF, DNS, NPS or Clear.");
            DisqualificationDetails? dsq = null;
            if (status == TimingStatus.DSQ)
            {
                int? gate = null;
                if (!string.IsNullOrWhiteSpace(TimingDsqGate))
                {
                    if (!int.TryParse(TimingDsqGate.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed))
                    { throw new DomainValidationException("Enter a whole gate number or leave it empty."); }
                    gate = parsed;
                }
                dsq = new(gate, TimingDsqReason.Trim(), TimingDsqJudge.Trim());
                dsq.Validate();
            }
            var reason = string.IsNullOrWhiteSpace(TimingReason)
                ? status is null ? "Operator cleared classification" : "Operator reviewed " + status
                : TimingReason.Trim();
            await timing.CorrectStatusesAsync([row.Bib], status, Command(), reason, disqualification: dsq);
            RefreshTiming();
            SetStatus($"Bib {row.Bib}: classification saved with correction history.");
        });
    }

    [RelayCommand]
    private async Task CorrectTimingTimeAsync()
    {
        await GuardAsync(async () =>
        {
            if (SelectedTimingRow is not { } row || workspace.Timing is not { } timing) { return; }
            long? time = string.IsNullOrWhiteSpace(CorrectedTimeText) ? null : RunResultInput.ParseTime(CorrectedTimeText);
            await timing.CorrectAsync(new(DecisionKind.Time, CompetitorId: row.Result.CompetitorId, Hundredths: time), Command(), TimingReason);
            RefreshTiming();
        });
    }

    [RelayCommand]
    private async Task UndoTimingChangeAsync()
    {
        await GuardAsync(async () =>
        {
            if (SelectedTimingHistory is not { } change || workspace.Timing is not { } timing) { return; }
            await timing.UndoAsync(change.Id, Command(), string.IsNullOrWhiteSpace(TimingReason) ? "Undo selected change" : TimingReason);
            RefreshTiming();
        });
    }

    [RelayCommand]
    private async Task PrepareNextTimedRunAsync()
    {
        if (CanPrepareNextTimedRun && TimingCompetition is { } c) { await OpenDrawRunAsync(new(c, TimingRun + 1)); }
    }

    private static int? ReadBib(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) { return null; }
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var bib) || bib is < 1 or > 99999)
        { throw new DomainValidationException("Enter a valid bib number."); }
        return bib;
    }

    internal bool IsRefreshingTimingUi { get; private set; }
    public void RefreshTiming()
    {
        var refreshing = IsRefreshingTimingUi;
        IsRefreshingTimingUi = true;
        try { RefreshTimingCore(); }
        finally { RefreshRunningTimes(); RefreshTimestamps(); RefreshBackupMonitor(); RefreshHandTimes(); RefreshTimingRoleSignals(); IsRefreshingTimingUi = refreshing; if (!refreshing) { OnPropertyChanged(nameof(IsRefreshingTimingUi)); } }
    }

    private void RefreshTimingCore()
    {
        var timing = workspace.Timing;
        IsTimingConnected = timing is { IsActive: true, IsStopping: false };
        if (!IsTimingDevicesOpen || timing?.IsActive == true) { TimingConnection = timing?.Connection ?? "Not receiving"; }
        TimingDeviceClock = timing?.IsActive == true && timing.LiveDeviceTicks is { } ticks
            ? TimingTime.FormatTimeOfDay(ticks)[..8] : "--:--:--";
        StartInputOn = timing?.IsHeld(0) != true;
        FinishInputOn = timing?.IsHeld(1) != true;
        var heldCount = timing is { IsActive: true }
            ? Enumerable.Range(0, TimingCheckpoints.Count + 2).Count(timing.IsHeld) : 0;
        TimingHoldSummary = heldCount == 0 ? "" : heldCount == TimingCheckpoints.Count + 2
            ? "HOLD · all positions" : $"HOLD · {heldCount} position(s)";
        TimingAlarm = timing?.Fault ?? (timing?.Pending >= 512 ? "CAPTURE BACKLOG: input is waiting for storage. Do not close this file; check the local disk." : "");
        TimingClockWarning = timing?.DeviceClockDifference is { } clocks && clocks.Difference > TimeSpan.FromSeconds(2)
            ? $"Device clocks differ by {TimingTime.Format(clocks.Difference.Ticks / TimingTime.TicksPerHundredth)}: {clocks.Ahead} is ahead of {clocks.Behind}. Synchronize the devices; elapsed times between them would be wrong."
            : "";
        ArmedBibs = $"Start {timing?.ArmedStart?.ToString(CultureInfo.InvariantCulture) ?? "—"}  /  Finish {timing?.ArmedFinish?.ToString(CultureInfo.InvariantCulture) ?? "—"}";
        OnPropertyChanged(nameof(TimingCaptureLabel));
        RefreshRaceQueues();
        ShowDeviceMemoryProgress(timing);
        var snapshot = timing?.Snapshot;
        if (snapshot is null || ReferenceEquals(snapshot, _shownTiming)) { return; }
        var newlyShownRun = _shownTiming?.ListId != snapshot.ListId;
        // Tell the operator once, when it happens, what a device's printed memory held.
        var memoryNotice = snapshot.Observations.LastOrDefault(x => x.Observation.Memory == DeviceMemoryRole.Notice)?.Observation;
        if (memoryNotice is not null && !newlyShownRun && memoryNotice.Key != _shownMemoryNotice) { SetStatus(memoryNotice.Message); }
        _shownMemoryNotice = memoryNotice?.Key;
        _shownTiming = snapshot;
        var selectedBib = SelectedTimingRow?.Bib;
        var selectedObservation = SelectedTimingObservation?.Key;
        var selectedHistory = SelectedTimingHistory?.Id;
        // Forerunners follow the competitors so they can be selected, classified (DNS/DNF) and dragged like them.
        SyncTimingRows(TimingRows, TimingEngine.Combined(snapshot, TotalsPrevious)
            .Select(row => new TimingGridRow(row.Result, row.Total, row.Rank))
            .Concat(snapshot.Forerunners.Select(x => new TimingGridRow(x, null, null))).ToArray());
        var editingTime = CorrectedTimeText;
        var editingBib = ObservationBibText;
        // Keep the operator's competitor. Only a newly shown run selects its first row; a background refresh never
        // invents a selection that a keyboard shortcut would then act on.
        SelectedTimingRow = TimingRows.FirstOrDefault(x => x.Bib == selectedBib) ?? (newlyShownRun ? TimingRows.FirstOrDefault() : null);
        if (SelectedTimingRow?.Bib == selectedBib) { CorrectedTimeText = editingTime; ObservationBibText = editingBib; }
        TimingObservations.Clear();
        foreach (var observation in snapshot.Observations.Where(x => ShowAllTimingObservations || x.State is "Unassigned" or "Review").Reverse().Take(500))
        { TimingObservations.Add(new(observation)); }
        SelectedTimingObservation = TimingObservations.FirstOrDefault(x => x.Key == selectedObservation);
        TimingHistory.Clear();
        foreach (var audit in snapshot.Audit.Reverse().Take(500))
        {
            var bib = audit.After.Bib ?? audit.Before.Bib;
            var athlete = snapshot.Results.FirstOrDefault(x => x.CompetitorId == audit.After.CompetitorId || x.Bib == bib);
            var identity = athlete is null ? "Observation" : $"{athlete.Entry.Entrant.Athlete.FederationCode} {athlete.Name} · Bib {athlete.Bib}";
            TimingHistory.Add(new(audit.Id, audit.At.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                $"{identity} · {audit.After.Kind}: {Describe(audit.Before)} → {Describe(audit.After)}", audit.Operator, audit.Reason));
        }
        SelectedTimingHistory = TimingHistory.FirstOrDefault(x => x.Id == selectedHistory);
        var prefix = timing!.IsSimulation ? "TRAINING / REPLAY · " : "";
        TimingSummary = $"{prefix}{snapshot.Results.Count} starters · {snapshot.Results.Count(x => x.Status == TimingStatus.OnCourse)} on course · "
            + $"{snapshot.Results.Count(x => x.Status == TimingStatus.Finished)} finished"
            + (snapshot.Complete ? " · Run complete" : "");
        NotifyTiming();
        RefreshRaceQueues();
    }

    internal const string DeviceMemoryMessage = "The timing device is sending its memory (printing). Impulses given now can arrive only when the printout ends.";

    // A long printout shows nothing in the grids. Say what is going on; what the listing held is told when it ends.
    private void ShowDeviceMemoryProgress(TimingWorkspace? timing)
    {
        if (timing?.IsReceivingDeviceMemory != true)
        {
            if (_memorySince is not null && StatusMessage == DeviceMemoryMessage) { SetStatus(""); }
            _memorySince = null;
            return;
        }
        // A single record sent again is over within a moment. The message is set once, so it never hides a later one.
        var now = Environment.TickCount64;
        _memorySince ??= now;
        if (_memorySince != long.MaxValue && now - _memorySince > 1500)
        {
            _memorySince = long.MaxValue;
            if (StatusMessage != DeviceMemoryWaitMessage) { SetStatus(DeviceMemoryMessage); }
        }
    }

    private static string Describe(TimingDecision value) => value.Kind switch
    {
        DecisionKind.Assignment => value.Ignored ? "Ignored" : value.Bib?.ToString(CultureInfo.InvariantCulture) ?? "Unassigned",
        DecisionKind.Status => value.Status is null ? "Use recorded times" : value.Status
            + (value.Disqualification is { } dsq ? string.Concat(
                dsq.Gate is { } gate ? $" · Gate {gate}" : "",
                dsq.Reason.Length > 0 ? " · " + dsq.Reason : "",
                dsq.Judge.Length > 0 ? " · Judge " + dsq.Judge : "") : ""),
        DecisionKind.StartOrder => value.StartOrder ?? "Draw order",
        DecisionKind.ManualTime => value.Timestamp is { } entry ? entry.Source switch
            {
                ManualTimeSource.DeviceRecord => $"System A {TimingPositionLabel(entry.Channel)} {TimingTime.FormatTimeOfDay(entry.DeviceTicks)} (device record{(entry.SourceReference is { } reference ? ": " + reference : "")})",
                ManualTimeSource.Eet when entry.Eet is { } eet => $"EET {TimingPositionLabel(entry.Channel)} {TimingTime.FormatTimeOfDay(entry.DeviceTicks)}"
                    + $" = backup {TimingTime.FormatTimeOfDay(eet.BackupTimeOfDay, eet.BackupPrecision)} − correction ({TimingTime.FormatSignedSeconds(eet.CorrectionTicks, eet.CorrectionPrecision)})"
                    + $" from {eet.Pairs.Count} pairs (bibs {string.Join(", ", eet.Pairs.Select(x => x.Bib))})"
                    + (eet.Exclusions.Count > 0 ? "; left out " + string.Join(", ", eet.Exclusions.Select(x => $"{x.Bib}: {x.Reason}")) : ""),
                _ => $"Manual {TimingPositionLabel(entry.Channel)} {TimingTime.FormatTimeOfDay(entry.DeviceTicks)}"
                    + (entry.SourceReference is { } note ? $" ({note})" : "")
            } : "No manual time",
        _ => value.Hundredths is null ? "Use recorded times" : TimingTime.Format(value.Hundredths)
    };

    private static void SyncTimingRows(ObservableCollection<TimingGridRow> target, TimingGridRow[] rows)
    {
        // Replace only changed rows. Clearing the entire grid on every impulse loses scroll/focus state.
        while (target.Count > rows.Length) { target.RemoveAt(target.Count - 1); }
        for (var i = 0; i < rows.Length; i++)
        {
            if (i == target.Count) { target.Add(rows[i]); }
            else if (target[i].Total != rows[i].Total || target[i].TotalRank != rows[i].TotalRank
                || target[i].Category != rows[i].Category || target[i].DisplayRank != rows[i].DisplayRank || target[i].IsLatestFinish != rows[i].IsLatestFinish
                || target[i].PreviousRunRank != rows[i].PreviousRunRank || !target[i].IntermediateRanks.SequenceEqual(rows[i].IntermediateRanks)
                || target[i].PreviousRunGap != rows[i].PreviousRunGap || target[i].RunRank != rows[i].RunRank
                || target[i].RunGap != rows[i].RunGap || target[i].TotalGap != rows[i].TotalGap || target[i].StartGap != rows[i].StartGap || target[i].ShowGaps != rows[i].ShowGaps
                || !target[i].Result.Splits.SequenceEqual(rows[i].Result.Splits)
                || target[i].Result != (rows[i].Result with { Splits = target[i].Result.Splits }))
            { target[i] = rows[i]; }
        }
    }

    private void ResetTimingUi()
    {
        ResetBackupMonitor(); ResetBackupClock(); ResetHandClocks();
        ResetReportUi();
        _timingDragWorkspace = Guid.NewGuid(); _timestampSnapshot = null; TimestampSort = null; TimestampRows.Clear();
        _timingTimer?.Stop(); _timingList = null; _shownTiming = null; _previousTiming = null; _previousRuns = [];
        TimingCompetition = null; TimingRows.Clear(); TimingObservations.Clear(); TimingHistory.Clear();
        TimingCheckpoints.Clear(); ShowTimingCorrection = false;
        SelectedTimingRow = null; SelectedTimingObservation = null; SelectedTimingHistory = null;
        SelectedTimingBibs = [];
        ShowTimingClassificationEditor = false; LoadTimingClassificationEditor(null);
        StartBibText = FinishBibText = TimingReason = CorrectedTimeText = "";
        IsTimingConnected = false; SetTimingProblem(""); ForgetAlgeSessionPasswords(); RefreshRaceQueues(); NotifyTiming();
    }

    private void DisposeTimingUi() { ResetBackupMonitor(); DisposeLiveTiming(); DisposeTimingListening(); _timingTimer?.Stop(); _simulationClockTimer?.Stop(); _timingHttp.Dispose(); }
}
