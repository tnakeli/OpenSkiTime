using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

// A partially edited auxiliary row can be missing a source. Keep its error separate from the
// valid assignments so it never blocks the primary clock or another independent device.
public sealed record CaptureSettings(TimingRoleConfiguration Configuration)
{
    public bool SavedCredentialsOnly { get; init; }
    public IReadOnlyDictionary<TimingRole, string> Errors { get; init; } = new Dictionary<TimingRole, string>();
}

public sealed record CaptureStart(bool Started, string Problem = "", bool CanSetAside = false,
    TimeSpan? RetryAfter = null, string IntermediateNote = "");

/// <summary>
/// Coordinates the capture of the visible run. The owner calls the service on its session context.
/// Device readers and the journal have their own queues. No device or storage gate is held while
/// notifying the owner, and a switch of a supporting clock never delays the primary clock.
/// </summary>
public sealed partial class CaptureService(SeriesWorkspace workspace, TimeProvider clock,
    Func<TimingCaptureSource, AuxiliaryTimingRole?, ITimingSource> openSource)
{
    // The owner serializes requests, but detached auxiliary continuations can also run on
    // worker threads. Keep generation checks and their status updates together. Never call
    // devices, the journal or event handlers while holding this lock.
    private readonly Lock _clockStatus = new();
    private readonly Dictionary<AuxiliaryTimingRole, Task> _runSwitches = [];

    private static readonly TimeSpan s_releaseDelay = TimeSpan.FromMilliseconds(500);
    public static TimeSpan RetryDelay { get; } = TimeSpan.FromSeconds(5);
    public bool Connected => workspace.Timing is { IsActive: true, IsStopping: false };
    // A failed reconnection of A can leave the other live readers protecting the run.
    public bool HasLiveClocks => workspace.Timing?.IsActive == true || workspace.Auxiliary is { } support &&
        Enum.GetValues<AuxiliaryTimingRole>().Any(role => support.State(role) is { IsActive: true, Live: true });
    public int OnCourse => workspace.Timing?.Snapshot is { } snapshot ? RaceFlow.OnCourse(snapshot).Count : 0;
    public event Action<CompetitionDetails>? CompetitionUpdated;
    public event Action<bool>? WaitingForMemory;

    private TimingWorkspace VisibleTiming()
    {
        if (!workspace.Session.TimingVisible || workspace.Timing is not { } timing)
        { throw new DomainValidationException("Open a timing run first."); }
        return timing;
    }

    private void CheckRun(TimingWorkspace timing, Guid listId)
    {
        if (!ReferenceEquals(VisibleTiming(), timing) || timing.ListId != listId)
        { throw new SeriesConflictException(); }
    }

    private static TimingRoleConfiguration Primary(TimingRoleConfiguration settings)
    {
        // An incomplete B Clock or hand clock never prevents A from starting.
        var primary = new TimingRoleConfiguration(settings.Assignments.Where(x => x.Role.IsPrimary).ToArray());
        primary.Validate();
        return primary;
    }

    public Task<CaptureStart> StartAsync(Guid listId, DateOnly date, CaptureSettings settings, bool followOrder)
        => StartPrimaryAsync(listId, date, settings, followOrder, startSupportingClocks: true);

    private async Task<CaptureStart> StartPrimaryAsync(Guid listId, DateOnly date, CaptureSettings settings,
        bool followOrder, bool startSupportingClocks)
    {
        if (_primaryConnecting) { return new(false, "Timing is connecting."); }
        _primaryConnecting = true;
        try { return await ConnectPrimaryAsync(listId, date, settings, followOrder, startSupportingClocks); }
        finally { _primaryConnecting = false; }
    }

    private async Task<CaptureStart> ConnectPrimaryAsync(Guid listId, DateOnly date, CaptureSettings settings,
        bool followOrder, bool startSupportingClocks)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var timing = VisibleTiming();
        CheckRun(timing, listId);
        if (timing.IsStopping)
        {
            try { await StopAsync(); }
            catch (SeriesFileException) when (timing.IsStopping)
            { return new(false, "Earlier times are still being saved. Timing starts again when they are.", RetryAfter: RetryDelay); }
            CheckRun(timing, listId);
        }
        if (timing.IsActive) { return new(false); }
        var primary = Primary(settings.Configuration);
        var note = await ApplyRaceIntermediatesAsync(timing, listId, primary.Intermediates.Count);
        CheckRun(timing, listId);
        // Recover ALGE Results readings since the first session of this run, including during an interruption.
        var since = timing.LastCaptureGroup.Select(x => x.FromUtc).OfType<DateTimeOffset>().DefaultIfEmpty(clock.GetUtcNow()).Min();
        var capture = primary.PrimaryCapture(date, since, workspace.Environment.NewId().ToString("N"));
        if (timing.HasTrainingInput && !capture.Any(x => x.Options.Simulation))
        { return new(false, "This run has training times. Real timing is not received until they are set aside.", CanSetAside: true); }
        if (!_backupClockTask.IsCompleted && capture.Any(a => _backupDevices.Any(b => SameLocalTimingEndpoint(a.Options, b))))
        { return new(false, "The device was used by the B Clock and is being released. Timing starts in a moment.", RetryAfter: s_releaseDelay); }
        if (!_handClockTask.IsCompleted && capture.Any(a => _handDevices.Any(h => SameLocalTimingEndpoint(a.Options, h))))
        { return new(false, "The device was used by a hand clock and is being released. Timing starts in a moment.", RetryAfter: s_releaseDelay); }
        try { foreach (var device in capture) { ValidateAuthoritativeTimingEndpoint(device.Options); } }
        catch (DomainValidationException ex) { return new(false, ex.Message, RetryAfter: RetryDelay); }
        var inputs = new List<TimingSourceInput>();
        try
        {
            foreach (var device in capture)
            {
                inputs.Add(new(openSource(device with { SavedCredentialsOnly = settings.SavedCredentialsOnly }, null), device.Options with
                { ContinuesClock = true, LateReadingsWait = true, RecognizesDeviceMemory = device.Connection.SendsMemoryWhenPrinting }));
            }
            await timing.FollowStartOrderAsync(followOrder);
            await timing.HoldAllAsync();
            CheckRun(timing, listId);
            await timing.StartAsync(inputs, workspace.Session.Operator);
        }
        catch
        {
            if (!timing.IsActive) { foreach (var input in inputs) { await input.Source.DisposeAsync(); } }
            throw;
        }
        // Opening the journal is asynchronous. A view change during that write must not leave
        // live readers in a hidden view, or start any of the supporting clocks.
        if (!workspace.Session.TimingVisible || !ReferenceEquals(workspace.Timing, timing) || timing.ListId != listId)
        {
            if (timing.IsActive) { await timing.StopAsync(); }
            return new(false);
        }
        if (startSupportingClocks)
        {
            StartBackupClock(settings, date, since);
            StartHandClocks(settings, date, since);
        }
        return new(true, IntermediateNote: note);
    }

    public async Task<int> StopAsync()
    {
        if (!HasLiveClocks) { return 0; }
        var onCourse = OnCourse;
        RequestAuxiliaryStops();
        try { if (workspace.Timing is { IsActive: true } timing) { await timing.StopAsync(); } }
        finally
        {
            // Even when A is waiting for storage, no other role may keep recording the run we left.
            RequestAuxiliaryStops();
            StopBackupClock();
            StopHandClocks();
        }
        return onCourse;
    }

    public async Task StopForCloseAsync()
    {
        lock (_clockStatus)
        {
            _backupClockGeneration++; _handClockGeneration++;
            _backupClockConnecting = false; _handClockConnecting.Clear();
        }
        try { await Task.WhenAll(_backupClockTask, _handClockTask); }
        catch (Exception ex) when (ex is not OutOfMemoryException) { /* StopAllAsync retries any incomplete drain. */ }
        if (workspace.Auxiliary is { IsActive: true } auxiliary) { await auxiliary.StopAllAsync(); }
        // A run change waiting for a fragmented device message is released by stopping the
        // source. Await it only here, after the drain, and before the owner can replace the file.
        Task[] switches;
        lock (_clockStatus) { switches = [.. _runSwitches.Values]; }
        await Task.WhenAll(switches);
        if (workspace.Timing?.IsActive != true) { return; }
        try { await StopAsync(); }
        finally { await Task.WhenAll(_backupClockTask, _handClockTask); }
    }

    // Reserve the next slot before starting a switch, including one requested by a late
    // device connection. A different role never has to wait for this device's barrier.
    private void QueueRunSwitch(AuxiliaryTimingRole role, Func<Task> change)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? previous;
        lock (_clockStatus)
        {
            previous = _runSwitches.GetValueOrDefault(role);
            _runSwitches[role] = done.Task;
        }
        _ = SwitchAsync();

        async Task SwitchAsync()
        {
            try
            {
                if (previous is not null) { await previous; }
                await change();
            }
            finally { done.TrySetResult(); }
        }
    }

    public void RetryStorage() => workspace.Timing?.RetryStorage();

    public void ReleaseBackupMonitor(TimingSignalMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        AddBackupDevices(monitor.Options);
        _backupClockTask = ReleaseAsync(_backupClockTask, monitor);
    }

    public void ReleaseHandMonitor(TimingSignalMonitor monitor)
    {
        ArgumentNullException.ThrowIfNull(monitor);
        AddHandDevices(monitor.Options);
        _handClockTask = ReleaseAsync(_handClockTask, monitor);
    }

    private static async Task ReleaseAsync(Task previous, TimingSignalMonitor monitor)
    {
        try { await previous; } catch (Exception ex) when (ex is not OutOfMemoryException) { /* already reported */ }
        await monitor.DisposeAsync();
    }

    private void ValidateAuthoritativeTimingEndpoint(CaptureOptions options)
    {
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var role in Enum.GetValues<AuxiliaryTimingRole>())
        {
            var state = auxiliary.State(role);
            if (state.IsActive && state.AllOptions.Any(active => SameLocalTimingEndpoint(options, active)))
            { throw new DomainValidationException($"The selected device is already connected as {role}. Choose a different physical device with its own port or device ID."); }
        }
    }

    private void ValidateAuxiliaryTimingEndpoint(CaptureOptions options, AuxiliaryTimingRole role)
    {
        if (workspace.Timing is { IsActive: true } timing && timing.ActiveCaptureOptions.Any(activeA => SameLocalTimingEndpoint(options, activeA)))
        { throw new DomainValidationException("The selected device is already connected as A. Choose a different physical device with its own port or device ID."); }
        if (workspace.Auxiliary is not { } auxiliary) { return; }
        foreach (var other in Enum.GetValues<AuxiliaryTimingRole>().Where(x => x != role))
        {
            var state = auxiliary.State(other);
            // The hand clocks may share a device. Only a COM port cannot be opened twice.
            var shares = role != AuxiliaryTimingRole.B && other != AuxiliaryTimingRole.B && !IsSerial(options);
            if (!shares && state.IsActive && state.AllOptions.Any(active => SameLocalTimingEndpoint(options, active)))
            { throw new DomainValidationException($"The selected device is already connected as {other}. Disconnect that role before reusing its device."); }
        }
    }
}
