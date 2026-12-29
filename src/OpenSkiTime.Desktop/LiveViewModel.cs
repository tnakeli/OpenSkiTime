using System.Collections.ObjectModel;
using System.Diagnostics.CodeAnalysis;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.LiveTiming.Client;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Desktop;

public sealed partial class LiveViewModel(DesktopViewModels views, SeriesWorkspace workspace)
    : WorkspaceViewModel(views), IDisposable
{
    internal ObservableCollection<LiveTimingChannel>? CreatedLiveChannels { get; private set; }
    public ObservableCollection<LiveTimingChannel> LiveChannels => CreatedLiveChannels ??= [
        new(this, "Local", PublisherKind.Local), new(this, "Cloud", PublisherKind.Cloud), new(this, "FIS", PublisherKind.FisHttps)];
    [ObservableProperty] private string _liveCloudEndpoint = "https://live.openskiti.me";
    [ObservableProperty] private string _liveLocalEndpoint = "http://localhost:5078";
    [ObservableProperty] private string _liveFisHttpsEndpoint = "https://livedata.fis-ski.com/al/";
    [ObservableProperty] private string _liveFisTcpHost = "livedata.fis-ski.com";
    [ObservableProperty] private int _liveFisTcpPort = 1550;
    [ObservableProperty] private string _liveFisPassword = "";
    [ObservableProperty] private bool _liveFisUseTcp;
    [ObservableProperty] private string _liveTimeZone = TimeZoneInfo.Local.Id;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasLiveTimingError))] private string _liveTimingError = "";
    public bool HasLiveTimingError => !string.IsNullOrEmpty(LiveTimingError);
    private readonly SemaphoreSlim _liveControlGate = new(1,1);
    internal bool LiveControlBusy => _liveControlGate.CurrentCount == 0;
    private DispatcherTimer? _liveTimer;
    internal Action<string>? LaunchLivePanel { get; set; }
    // What the panel was given last. It outlives the open file for a moment: the change of it is what moves or stops the channels.
    private Guid? _livePanelCompetition;
    private AiControl.LiveDestinationGuard? _liveDestination;
    internal Guid? LiveCompetitionId { get => _livePanelCompetition; set => workspace.Session.Published = _livePanelCompetition = value; }
    private LiveSnapshot? _liveSnapshot;
    private LivePreDraw? _livePreDraw;
    internal CompetitionDetails? PreDrawCompetition { get; private set; }
    private bool _publishEntries;
    private LiveLedgerPipe? _liveLedger;
    private string? _liveLedgerFile;
    private TimingSnapshot? _liveObservedTiming;
    private StartListRevision[] _liveLists = [];
    private long _liveVersion;
    internal bool LiveDisposed { get; private set; }
    internal ControlPanelProcess? LivePanel { get; private set; }
    private long _liveGeneration;
    private bool _stagingLive;
    // A race switch whose new race could not be projected is tried again from this time on.
    private DateTimeOffset _liveSwitchRetryAt;
    public int? LiveControlPanelProcessId => LivePanel?.ProcessId;
    private LiveConnectionSettings LiveSettings() => new(LiveLocalEndpoint, LiveCloudEndpoint, LiveFisHttpsEndpoint,
        LiveFisTcpHost, LiveFisTcpPort, LiveFisPassword, LiveFisUseTcp, LiveTimeZone);

    [RelayCommand]
    private async Task OpenLiveTimingAsync()
    {
        await RunLiveControlAsync(async () =>
        {
            LiveSnapshot? fresh = null;
            if (Views.Timing.TimingCompetition is not null && Views.Timing.TimingList is not null && workspace.Timing?.Snapshot is not null)
            {
                await BuildLiveSnapshotAsync();
                fresh = _liveSnapshot;
            }
            var existing = LivePanel?.IsConnected == true;
            await EnsureLivePanelAsync();
            if (!existing) { return; }
            // Only a deliberate reopen with a newly checked run can restore the FIS destination.
            var state = await LivePanel!.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Activate,
                fresh is null ? null : LiveCompetitionId, fresh, LedgerPipe: _liveLedger?.Name));
            if (!state.ReviewChanged) { ApplyLivePanelState(state); }
        });
    }
    [RelayCommand]
    private async Task OpenCompetitionLiveTimingAsync()
    {
        await RunLiveControlAsync(async () =>
        {
            var race = Views.Competitions.SelectedCompetition ?? throw new LiveValidationException("Select a competition.");
            var path = workspace.FilePath;
            var lists = await Task.Run(() => workspace.ReadStartListsAsync(race.Id));
            if (path != workspace.FilePath) { throw new LiveValidationException("The selected live competition changed."); }
            if (lists.Revisions.Any(x => x.Plan.RunNumber == 1 && x.Plan.Entries.Count > 0))
            { throw new LiveValidationException("This competition has a start list. Open Timing to publish the run."); }

            await BuildPreDrawAsync(race, EntriesVisible(race.Id));
            var existing = LivePanel?.IsConnected == true;
            await EnsureLivePanelAsync();
            if (existing) { await LivePanel!.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Activate)); }
        });
    }

    private void EnsureLiveLedger()
    {
        var path = workspace.FilePath ?? throw new LiveValidationException("Open an event series first.");
        if (_liveLedgerFile == path && _liveLedger is not null) { return; }
        var ledger = new LiveLedgerPipe(workspace, path);
        ledger.Start();
        _liveLedger?.Dispose();
        _liveLedger = ledger;
        _liveLedgerFile = path;
    }

    private async Task WithLiveDestinationAsync(Guid competition, Func<Task> project)
    {
        if (workspace.FilePath is null) { throw new LiveValidationException("Open an event series first."); }
        if (LivePanel is not null && _liveGeneration != workspace.Session.Generation)
        { await EndPanelAsync(); }
        AiControl.LiveDestinationGuard? preparing = null;
        try
        {
            // Hold the old destination until the new snapshot is ready, including on a failed race switch.
            preparing = AiControl.LiveDestinationGuard.Publish(workspace, competition);
            await project();
            _liveDestination?.Dispose();
            _liveDestination = preparing;
            preparing = null;
        }
        catch (AiControl.ControlException)
        { throw new LiveValidationException("Cannot secure the Live destination. Check the event folder and try again."); }
        finally { preparing?.Dispose(); }
    }

    private bool EntriesVisible(Guid race) => LivePanel?.IsConnected == true && _liveGeneration == workspace.Session.Generation &&
        PreDrawCompetition?.Id == race && _publishEntries;

    private Task BuildPreDrawAsync(CompetitionDetails race, bool publish, bool offer = true) =>
        WithLiveDestinationAsync(race.Id, () => ProjectPreDrawAsync(race, publish, offer));

    private async Task<(CompetitionDetails Race, LivePreDraw State)> ReadPreDrawAsync(CompetitionDetails race, bool publish, bool requirePreDraw = false)
    {
        var generation = workspace.Session.Generation;
        var path = workspace.FilePath ?? throw new LiveValidationException("Open an event series first.");
        var view = await Task.Run(() => workspace.ReadOverviewAsync());
        if (requirePreDraw && view.Runs.Any(x => x.CompetitionId == race.Id && x.Number == 1))
        { throw new LiveValidationException("The first run was drawn. Open it in Timing."); }
        var series = view.Series;
        var savedRace = series.Competitions.FirstOrDefault(c => c.Id == race.Id)
            ?? throw new LiveValidationException("The selected live competition no longer exists.");
        if (LiveDestination.Changes(race.Values, savedRace.Values))
        { throw new LiveValidationException("The competition changed. Review the updated competition before starting Live."); }
        var entries = Array.Empty<LivePreDrawEntry>();
        if (publish)
        {
            var desk = view.Desk;
            var participating = desk.Participations.Where(p => p.CompetitionId == race.Id && p.Participates)
                .Select(p => p.CompetitorId).ToHashSet();
            entries = desk.Competitors.Where(c => participating.Contains(c.Id)).Select(c =>
                new LivePreDrawEntry(c.Id.ToString("N"), c.Values.Surname, c.Values.FirstName, c.Values.Nation ?? "",
                    c.Values.Club ?? "", c.Values.FederationCode ?? "")).ToArray();
        }
        var posts = await Task.Run(() => workspace.ReadAnnouncementsAsync(race.Id));
        if (LiveDisposed || path != workspace.FilePath || generation != workspace.Session.Generation)
        { throw new LiveValidationException("The selected live competition changed."); }

        var c = savedRace.Values;
        var competition = new LiveCompetition(c.Name, c.Calendar?.Location ?? series.Values.Location ?? "",
            DisciplineCode(c.Discipline), c.Date, c.RaceType == RaceType.Fis, c.FisCode ?? "",
            c.Calendar?.Gender switch { "L" or "W" => "L", "M" => "M", _ => "A" }, c.Calendar?.Category ?? "", c.IntermediateCount,
            c.CourseName ?? "", c.RunCount);
        var state = new LivePreDraw(_liveVersion + 1, competition, entries, Views.Window.Clock.GetUtcNow(), publish)
        { Announcements = ToLiveAnnouncements(posts) };
        state.Validate();
        return (savedRace, state);
    }

    private async Task ProjectPreDrawAsync(CompetitionDetails race, bool publish, bool offer)
    {
        var (savedRace, state) = await ReadPreDrawAsync(race, publish);
        AdoptPreDraw(savedRace, state, offer);
    }

    private void AdoptPreDraw(CompetitionDetails savedRace, LivePreDraw state, bool offer)
    {
        EnsureLiveLedger();
        _liveVersion = state.Version;
        _publishEntries = state.EntriesPublished;
        PreDrawCompetition = savedRace;
        _livePreDraw = state; _liveSnapshot = null; _liveObservedTiming = null; LiveCompetitionId = savedRace.Id;
        if (offer) { LivePanel?.OfferPreDraw(savedRace.Id, state, _liveLedger!.Name); }
        UpdateAnnouncementAvailability();
    }

    private async Task EndPanelAsync()
    {
        var previous = LivePanel;
        LivePanel = null;
        _liveSnapshot = null; _livePreDraw = null; PreDrawCompetition = null; _publishEntries = false;
        _liveLedger?.Dispose();
        _liveLedger = null;
        LiveCompetitionId = null;
        ReleaseLiveDestination();
        if (previous is not null) { await previous.DisposeAsync(); }
    }

    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Read-only live projection requests cannot crash timing capture.")]
    private async Task EnsureLivePanelAsync(bool offer = true)
    {
        if (LivePanel?.IsConnected == true) { return; }
        if (LivePanel is not null) { await LivePanel.DisposeAsync(); }
        foreach (var channel in LiveChannels) { channel.Update(new(channel.Kind, new(PublisherState.Stopped), null)); }
        Views.Control.LivePanelStatus = null;
        _liveGeneration = workspace.Session.Generation;
        var panel = LivePanel = new ControlPanelProcess(LaunchLivePanel) { SeriesId = workspace.Session.Series?.Id };
        Views.PdfFactory.ResetLiveOffer();
        panel.PrepareSnapshot = settings =>
        {
            var completion = new TaskCompletionSource<ControlPanelInput>(TaskCreationOptions.RunContinuationsAsynchronously);
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    await _liveControlGate.WaitAsync();
                    try
                    {
                        if (LivePanel != panel || _liveGeneration != workspace.Session.Generation || LiveDisposed ||
                            settings.ForCompetition is { } requested && requested != LiveCompetitionId)
                        { throw new LiveValidationException("The selected live competition changed."); }
                        _ = TimeZoneInfo.FindSystemTimeZoneById(settings.TimeZone);
                        LiveTimeZone = settings.TimeZone;
                        if (PreDrawCompetition is { } beforeDraw) { await BuildPreDrawAsync(beforeDraw, settings.EntriesPublished, offer: false); }
                        else { await BuildLiveSnapshotAsync(); }
                        LiveLocalEndpoint = settings.LocalEndpoint; LiveCloudEndpoint = settings.CloudEndpoint;
                        LiveFisHttpsEndpoint = settings.FisHttpsEndpoint; LiveFisTcpHost = settings.FisTcpHost;
                        LiveFisTcpPort = settings.FisTcpPort; LiveFisUseTcp = settings.FisUseTcp; LiveFisPassword = settings.FisPassword;
                        completion.TrySetResult(new(Guid.Empty, ControlPanelAction.State, LiveCompetitionId, _liveSnapshot, PreDraw: _livePreDraw, LedgerPipe: _liveLedger?.Name));
                    }
                    finally { _liveControlGate.Release(); }
                }
                catch (Exception)
                { completion.TrySetResult(new(Guid.Empty, ControlPanelAction.State, PreparationError: "Select a saved timing run and check the race time zone.")); }
            });
            return completion.Task;
        };
        var suffix = OperatingSystem.IsWindows() ? ".exe" : "";
        var path = Path.Combine(AppContext.BaseDirectory, "LiveTiming", "ControlPanel", "OpenSkiTime.LiveTiming.ControlPanel" + suffix);
        await LivePanel.StartAsync(path, LiveSettings());
        if (offer && LiveCompetitionId is { } id)
        {
            if (_liveSnapshot is { } snapshot) { LivePanel.Offer(id, snapshot, _liveLedger?.Name); }
            else if (_livePreDraw is { } preDraw) { LivePanel.OfferPreDraw(id, preDraw, _liveLedger!.Name); }
        }
        _liveTimer ??= new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, DesktopFailures.TimerTick(PollLiveTiming));
        _liveTimer.Start();
    }
    internal Task StartLiveChannelAsync(LiveTimingChannel channel) => RunLiveControlAsync(async () =>
    {
        if (PreDrawCompetition is { } race) { await BuildPreDrawAsync(race, _publishEntries); }
        else { await BuildLiveSnapshotAsync(); }
        await EnsureLivePanelAsync();
        var result = await LivePanel!.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Start, LiveCompetitionId, _liveSnapshot, channel.Kind, LiveSettings(), PreDraw: _livePreDraw, LedgerPipe: _liveLedger?.Name));
        ApplyLivePanelState(result);
    });
    internal Task ControlLiveChannelAsync(LiveTimingChannel channel, string command) => RunLiveControlAsync(async () =>
    {
        if (LivePanel?.IsConnected != true) { throw new IOException("Live timing panel is closed."); }
        if (command == "refresh")
        {
            if (PreDrawCompetition is { } race) { await BuildPreDrawAsync(race, _publishEntries, offer: false); }
            else { await BuildLiveSnapshotAsync(); }
        }
        var action = command switch
        {
            "stop" => ControlPanelAction.Stop, "refresh" => ControlPanelAction.Refresh,
            "delete" => ControlPanelAction.Delete, "delete-all" => ControlPanelAction.DeleteAll,
            _ => throw new LiveValidationException("Unknown live command.")
        };
        ApplyLivePanelState(await LivePanel.RequestAsync(new(Guid.NewGuid(), action, LiveCompetitionId, _liveSnapshot, channel.Kind,
            PreDraw: _livePreDraw, LedgerPipe: _liveLedger?.Name)));
    });
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Live timing cannot interrupt authoritative timing capture.")]
    private async Task RunLiveControlAsync(Func<Task> action)
    {
        await _liveControlGate.WaitAsync();
        try
        {
            if (LiveDisposed) { return; }
            if (LivePanel is not null && _liveGeneration != workspace.Session.Generation) { await EndPanelAsync(); }
            LiveTimingError = "";
            await action();
        }
        catch (LiveValidationException ex) { LiveTimingError = ex.Message; }
        catch (Exception) { LiveTimingError = "Live timing control failed. Reopen the panel and check the selected run, time zone and installed components. Timing capture continues."; }
        finally
        {
            if (LivePanel?.IsConnected != true) { ReleaseLiveDestination(); }
            _liveControlGate.Release();
        }
    }
    // The latest projection offered to the control panel; tests read it to check what live timing publishes.
    internal LiveSnapshot? PublishedLiveSnapshot => _liveSnapshot;
    internal Task BuildLiveSnapshotAsync() => Views.Timing.TimingCompetition is { } race
        ? WithLiveDestinationAsync(race.Id, () => ProjectLiveSnapshotAsync(race))
        : throw new LiveValidationException("Choose a timing competition.");

    private sealed record LiveProjection(LiveSnapshot State, StartListRevision[] Lists, TimingSnapshot Observed);

    private async Task ProjectLiveSnapshotAsync(CompetitionDetails race)
    {
        EnsureLiveLedger();
        AdoptLiveSnapshot(race.Id, await ReadLiveSnapshotAsync(race, LiveTimeZone));
    }

    private async Task<LiveProjection> ReadLiveSnapshotAsync(CompetitionDetails race, string timeZone)
    {
        var generation = workspace.Session.Generation;
        var saved = (await workspace.ReadRaceIndexAsync()).Competitions.FirstOrDefault(x => x.Id == race.Id);
        if (saved is null || LiveDestination.Changes(race.Values, saved.Values))
        { throw new LiveValidationException("The competition changed. Reopen the timing run before starting Live."); }
        var listId = Views.Timing.TimingList?.Id ?? throw new LiveValidationException("Choose a saved timing run.");
        var timing = workspace.Timing ?? throw new LiveValidationException("Timing state unavailable.");
        var lists = await workspace.ReadStartListsAsync(race.Id);
        var (activeList, current) = timing.ReadProjection() ?? throw new LiveValidationException("Timing snapshot unavailable.");
        if (activeList.Id != listId) { throw new LiveValidationException("Timing selection changed. Start live timing for the selected race."); }
        var selected = lists.Revisions.GroupBy(x => x.Plan.RunNumber).Select(g => g.OrderByDescending(x => x.Revision).First())
            .Where(x => x.Plan.RunNumber != activeList.Plan.RunNumber).Append(activeList).OrderBy(x => x.Plan.RunNumber).ToArray();
        var runs = new List<LiveRun>(); var zone = TimeZoneInfo.FindSystemTimeZoneById(timeZone);
        // Other runs are replayed with their saved forerunners, so their progress stays published.
        var information = await Views.Timing.ReadRaceInformationForAsync(race);
        foreach (var list in selected)
        {
            var data = await workspace.ReadTimingAsync(list.Id);
            var forerunners = (information.Runs.FirstOrDefault(x => x.Number == list.Plan.RunNumber)?.Forerunners ?? []).Select(x => x.ForTiming()).ToArray();
            var snapshot = list.Id == current.ListId ? current : TimingReplay.Restore(data, new AlgeDecoderFactory(), forerunners: forerunners);
            if (!TimingReplay.HasInput(data, snapshot) && activeList.Plan.SourceListId == list.Id && activeList.Plan.SourceResults.Count > 0)
            {
                snapshot = snapshot with { Results = snapshot.Results.Select(r =>
                {
                    var source = activeList.Plan.SourceResults.FirstOrDefault(x => x.CompetitorId == r.CompetitorId);
                    return source is null ? r : r with { Status = Enum.Parse<TimingStatus>(source.Status.ToString()), Hundredths = source.Hundredths };
                }).ToArray() };
            }
            runs.Add(LiveSnapshotMapper.MapRun(list, snapshot, zone, Views.Window.Clock.GetUtcNow()));
        }
        var announcements = await Task.Run(() => workspace.ReadAnnouncementsAsync(race.Id));
        if (Views.Timing.TimingCompetition?.Id != race.Id || Views.Timing.TimingList?.Id != activeList.Id || LiveDisposed || generation != workspace.Session.Generation)
        { throw new LiveValidationException("Timing selection changed. Start live timing for the selected race."); }
        var competitors = LiveSnapshotMapper.Competitors(selected);
        var state = new LiveSnapshot(++_liveVersion, LiveCompetitionInfo(race, activeList),
            competitors, activeList.Plan.RunNumber, LiveSnapshotMapper.WithTotals(runs, competitors), Views.Window.Clock.GetUtcNow())
        { Announcements = ToLiveAnnouncements(announcements) };
        state.Validate();
        return new(state, selected, current);
    }

    private void AdoptLiveSnapshot(Guid competition, LiveProjection projection)
    {
        _liveSnapshot = projection.State; _liveLists = projection.Lists; _liveObservedTiming = projection.Observed;
        PreDrawCompetition = null; _livePreDraw = null;
        LiveCompetitionId = competition; LivePanel?.Offer(competition, projection.State, _liveLedger?.Name);
    }
    // Rebuilt on every update: competition settings such as the intermediate count can change while live timing runs.
    private LiveCompetition LiveCompetitionInfo(CompetitionDetails race, StartListRevision activeList)
    {
        var c = race.Values;
        return new(c.Name, c.Calendar?.Location ?? Views.Series.CurrentSeries?.Values.Location ?? "", DisciplineCode(c.Discipline),
            c.Date, c.RaceType == RaceType.Fis, c.FisCode ?? "", activeList.Plan.Gender switch { Gender.Female => "L", Gender.Male => "M", _ => "A" }, c.Calendar?.Category ?? "FIS", c.IntermediateCount, c.CourseName ?? "", c.RunCount);
    }
    private void ApplyLivePanelState(ControlPanelOutput state, bool updateError = true)
    {
        Views.Control.LivePanelStatus = new(_liveGeneration, new()
        {
            Live = state.Review,
            Channels = state.Channels.Select(x => new AiControl.LiveChannelStatus(x.Kind.ToString(), x.Health.State.ToString(),
                ClientControl.PublicLink(x.Health.PublicUrl), x.Health.Error is not null)).ToArray()
        });
        foreach (var channel in LiveChannels)
        {
            var health = state.Channels.FirstOrDefault(x => x.Kind == channel.Kind);
            if (health is not null) { channel.Update(health); }
        }
        UpdateAnnouncementAvailability();
        if (updateError) { LiveTimingError = state.Error; }
        Views.PdfFactory.UpdatePdfLiveStatuses(state);
        HandlePanelAnnouncementRequests(state.AnnouncementRequests);
    }
    [SuppressMessage("Design", "CA1031:Do not catch general exception types", Justification = "Optional state projection cannot interrupt capture.")]
    internal void PollLiveTiming()
    {
        if (LivePanel is null || LiveDisposed) { return; }
        try
        {
            if (_liveGeneration != workspace.Session.Generation)
            {
                if (!LiveControlBusy) { _ = DesktopFailures.ObserveAsync(RunLiveControlAsync(EndPanelAsync)); }
                return;
            }
            if (_stagingLive) { return; }
            ApplyLivePanelState(LivePanel.State, LivePanel.IsConnected);
            if (!LivePanel.IsConnected)
            {
                if (!LiveControlBusy) { ReleaseLiveDestination(); }
                return;
            }
            if (PreDrawCompetition is { } preDraw)
            {
                if (_liveLedgerFile != workspace.FilePath)
                {
                    PreDrawCompetition = null; _livePreDraw = null;
                }
                else
                {
                    if (Views.Timing.TimingCompetition?.Id == preDraw.Id && workspace.Timing?.ReadProjection() is { } next
                        && next.List.Id == Views.Timing.TimingList?.Id && next.Snapshot.StartOrder.Count > 0 && !LiveControlBusy)
                    { _ = DesktopFailures.ObserveAsync(RunLiveControlAsync(BuildLiveSnapshotAsync)); }
                    // Documents are shared before the draw too: series PDFs, competition PDFs and generated entry lists.
                    Views.PdfFactory.OfferLivePdfsWhenDue(preDraw.Id, workspace.Timing, null);
                    return;
                }
            }
            if (LiveCompetitionId != Views.Timing.TimingCompetition?.Id)
            {
                if (LiveControlBusy || DateTimeOffset.UtcNow < _liveSwitchRetryAt) { return; }
                LiveCompetitionId = Views.Timing.TimingCompetition?.Id; _liveSnapshot = null;
                LivePanel.ClearSnapshot();
                Views.PdfFactory.ResetLiveOffer();
                // Another race in Timing: the panel moves its running channels to it. Only closing the series stops them.
                _ = DesktopFailures.ObserveAsync(RunLiveControlAsync(async () =>
                {
                    if (LivePanel?.IsConnected != true) { return; }
                    if (Views.Timing.TimingCompetition is not null && Views.Timing.TimingList is not null && workspace.Timing?.Snapshot is not null)
                    {
                        try { await BuildLiveSnapshotAsync(); }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            // The new race cannot be published: the previous race's feed must not stay on in its place. The
                            // channels stop and the projection is tried again; the operator starts them for the new race.
                            await LivePanel.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Reset));
                            ReleaseLiveDestination();
                            LiveCompetitionId = null; _liveSwitchRetryAt = DateTimeOffset.UtcNow.AddSeconds(5);
                            throw new LiveValidationException("Live timing stopped with the race change: the new race cannot be published yet."
                                + (ex is LiveValidationException ? " " + ex.Message : "") + " Timing capture continues.");
                        }
                    }
                    else if (Views.Timing.TimingCompetition is null)
                    {
                        await LivePanel.RequestAsync(new(Guid.NewGuid(), ControlPanelAction.Reset));
                        ReleaseLiveDestination();
                    }
                }));
                return;
            }
            var projection = workspace.Timing?.ReadProjection();
            if (LiveCompetitionId is { } competition) { Views.PdfFactory.OfferLivePdfsWhenDue(competition, workspace.Timing, projection?.Snapshot); }
            if (projection is not { } observed || ReferenceEquals(observed.Snapshot, _liveObservedTiming)
                || _liveSnapshot is null || observed.List.Id != Views.Timing.TimingList?.Id) { return; }
            var (list, current) = observed;
            var lists = _liveLists.Where(x => x.Plan.RunNumber != list.Plan.RunNumber).Append(list).ToArray();
            var run = LiveSnapshotMapper.MapRun(list, current, TimeZoneInfo.FindSystemTimeZoneById(LiveTimeZone), Views.Window.Clock.GetUtcNow());
            var liveCompetitors = LiveSnapshotMapper.Competitors(lists);
            var updated = _liveSnapshot with { Version = ++_liveVersion, CurrentRun = Views.Timing.TimingRun,
                Competition = Views.Timing.TimingCompetition is { } race ? LiveCompetitionInfo(race, list) : _liveSnapshot.Competition,
                Competitors = liveCompetitors,
                Runs = LiveSnapshotMapper.WithTotals(_liveSnapshot.Runs.Where(x => x.Number != run.Number).Append(run), liveCompetitors), UpdatedAt = Views.Window.Clock.GetUtcNow() };
            updated.Validate();
            LivePanel.Offer(LiveCompetitionId!.Value, updated);
            _liveSnapshot = updated; _liveLists = lists; _liveObservedTiming = current;
            LiveTimingError = LivePanel.State.Error;
        }
        catch (LiveValidationException ex) { LiveTimingError = $"Live timing state could not update: {ex.Message} Timing capture continues."; }
        catch (Exception) { LiveTimingError = "Live timing state could not update. Reopen the panel and check race settings. Timing capture continues."; }
    }
    private void ReleaseLiveDestination()
    {
        Views.Control.LivePanelStatus = null;
        _liveDestination?.Dispose();
        _liveDestination = null;
        workspace.Session.Published = null;
    }

    public void Dispose()
    {
        LiveDisposed = true; _liveTimer?.Stop(); _liveLedger?.Dispose();
        // Waits briefly (off the UI thread's context) so the panel can stop the race radio and save its final spend
        // before the desktop's exit closes the job that owns the live timing processes.
        if (LivePanel is { } panel) { Task.Run(() => panel.DisposeAsync().AsTask()).Wait(TimeSpan.FromSeconds(10)); }
        ReleaseLiveDestination();
    }
    private static string DisciplineCode(Discipline value) => value switch
    { Discipline.Slalom => "SL", Discipline.GiantSlalom => "GS", Discipline.SuperG => "SG", Discipline.Downhill => "DH", Discipline.AlpineCombined => "SC", _ => "Other" };
    internal static async Task CopyLiveUrlAsync(string url)
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
            && TopLevel.GetTopLevel(desktop.MainWindow!)?.Clipboard is { } clipboard)
        { await clipboard.SetTextAsync(url); }
    }
}
