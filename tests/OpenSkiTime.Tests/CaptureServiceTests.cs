using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class CaptureServiceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("openskitime-capture-service-");
    public void Dispose() => _root.Delete(true);

    private static CaptureSettings WithSupportingClocks()
    {
        var simulator = new TimingConnection(TimingSourceType.Simulator);
        return new(new TimingRoleConfiguration([
            new(TimingRole.Start, simulator, 0), new(TimingRole.Finish, simulator, 1),
            new(TimingRole.BackupStart, simulator, 0), new(TimingRole.BackupFinish, simulator, 1),
            new(TimingRole.HandStart, simulator, 0), new(TimingRole.HandFinish, simulator, 1)]));
    }

    [Fact]
    public async Task HidingTimingDuringTheFirstHandConnectionClearsBothPendingRoles()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root.FullName, "hidden.ost"), 1);
        var service = new CaptureService(workspace, TimeProvider.System, (_, role) =>
        {
            if (role == AuxiliaryTimingRole.HandStart) { workspace.Session.TimingVisible = false; }
            return new SimulatorTimingSource();
        });
        workspace.Session.TimingVisible = true;
        await service.OpenRunAsync(list, true, true);
        try
        {
            Assert.True((await service.StartAsync(list.Id, TimingRulesTests.Date, WithSupportingClocks(), true)).Started);
            await service.HandClockTask;
            Assert.False(workspace.Session.TimingVisible);
            Assert.False(service.HandClockConnecting(AuxiliaryTimingRole.HandStart));
            Assert.False(service.HandClockConnecting(AuxiliaryTimingRole.HandFinish));
            Assert.False(workspace.Auxiliary!.State(AuxiliaryTimingRole.HandFinish).IsActive);
            Assert.DoesNotContain((await workspace.ReadAuxiliaryTimingAsync(list.Id)).Sessions,
                x => x.Role is AuxiliaryTimingRole.HandStart or AuxiliaryTimingRole.HandFinish);
        }
        finally { await service.StopForCloseAsync(); }
    }

    [Fact]
    public async Task CloseDrainsSupportingClocksBeforeTheSameServiceOpensAnotherFile()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var service = new CaptureService(workspace, TimeProvider.System, (_, _) => new SimulatorTimingSource());
        var closed = 0;
        service.HandClosed += _ => Interlocked.Increment(ref closed);
        for (var eventNumber = 1; eventNumber <= 2; eventNumber++)
        {
            var path = Path.Combine(_root.FullName, $"series-{eventNumber}.ost");
            var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
            workspace.Session.TimingVisible = true;
            await service.OpenRunAsync(list, true, true);
            Assert.True((await service.StartAsync(list.Id, TimingRulesTests.Date, WithSupportingClocks(), true)).Started);
            await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
            Assert.All(Enum.GetValues<AuxiliaryTimingRole>(), role => Assert.True(workspace.Auxiliary!.State(role).IsActive));
            await service.StopForCloseAsync();
            Assert.True(service.HandClockTask.IsCompletedSuccessfully);
            Assert.True(service.BackupClockTask.IsCompletedSuccessfully);
            Assert.Equal(eventNumber * 2, Volatile.Read(ref closed));
            Assert.False(workspace.Auxiliary!.IsActive);
            var saved = await workspace.ReadAuxiliaryTimingAsync(list.Id);
            Assert.Equal(3, saved.Sessions.Count);
            Assert.All(saved.Sessions, x => Assert.True(x.Capture.CleanStop));
        }
    }

    private sealed class DelayedSwitch : ITimingSource, IOrderedTimingSource
    {
        public SimulatorTimingSource Source { get; } = new();
        public TaskCompletionSource Waiting { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
            => Source.ReceiveAsync(receive, status, ct);
        public Task DeliverReceivedAsync(CancellationToken ct)
        {
            Waiting.TrySetResult();
            return Release.Task.WaitAsync(ct);
        }
        public ValueTask DisposeAsync() => Source.DisposeAsync();
    }

    [Fact]
    public async Task DelayedSupportingClocksFollowTheLastSelectionWhenTheOperatorReturnsToTheFirstRun()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root.FullName, "rapid.ost"), 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var plan = FisStartOrder.SecondRun(first,
            first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var sources = Enum.GetValues<AuxiliaryTimingRole>().ToDictionary(role => role, _ => new DelayedSwitch());
        var service = new CaptureService(workspace, TimeProvider.System,
            (_, role) => role is { } support ? sources[support] : new SimulatorTimingSource());
        workspace.Session.TimingVisible = true;
        await service.OpenRunFromClientAsync(first, true, true);
        try
        {
            Assert.True((await service.StartAsync(first.Id, TimingRulesTests.Date, WithSupportingClocks(), true)).Started);
            await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
            await service.OpenRunFromClientAsync(second, false, true);
            await Task.WhenAll(sources.Values.Select(source => source.Waiting.Task)).WaitAsync(TimeSpan.FromSeconds(5));
            var roles = Enum.GetValues<CaptureRole>().Where(x => x != CaptureRole.A).ToArray();
            Assert.All(roles, role =>
            {
                var state = service.RoleStatus(role);
                Assert.True(state.SwitchPending);
                Assert.Equal(first.Id, state.ActualRun);
                Assert.Equal(second.Id, state.DesiredRun);
            });

            await service.OpenRunFromClientAsync(first, false, true);
            foreach (var source in sources.Values) { source.Release.TrySetResult(); }
            await TimingStorageTests.UntilAsync(() => roles.All(role => !service.RoleStatus(role).SwitchPending));
            Assert.All(roles, role =>
            {
                var state = service.RoleStatus(role);
                Assert.Equal(first.Id, state.DesiredRun);
                Assert.Equal(first.Id, state.ActualRun);
                Assert.True(state.Receiving);
                Assert.False(state.Fault);
            });
            foreach (var (role, source) in sources)
            {
                await source.Source.PulseAndSaveAsync(role == AuxiliaryTimingRole.HandFinish ? 1 : 0,
                    TimeSpan.FromHours(11).Ticks, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            foreach (var source in sources.Values) { source.Release.TrySetResult(); }
            await service.StopForCloseAsync();
        }
        Assert.Equal(3, (await workspace.ReadAuxiliaryTimingAsync(first.Id)).Packets.Count);
        Assert.Empty((await workspace.ReadAuxiliaryTimingAsync(second.Id)).Packets);
    }

    private sealed class SlowHandClock : ITimingSource
    {
        private readonly SimulatorTimingSource _device = new();
        public TaskCompletionSource Closing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
            => _device.ReceiveAsync(receive, status, ct);
        public async ValueTask DisposeAsync()
        {
            Closing.TrySetResult();
            await Release.Task;
            await _device.DisposeAsync();
        }
    }

    [Fact]
    public async Task ADetachedHandClockDrainIsJoinedOnFileCloseEvenAfterAHasStopped()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root.FullName, "slow.ost"), 1);
        var slow = new SlowHandClock();
        var service = new CaptureService(workspace, TimeProvider.System, (_, role) =>
            role == AuxiliaryTimingRole.HandStart ? slow : new SimulatorTimingSource());
        workspace.Session.TimingVisible = true;
        await service.OpenRunAsync(list, true, true);
        Task close;
        try
        {
            Assert.True((await service.StartAsync(list.Id, TimingRulesTests.Date, WithSupportingClocks(), true)).Started);
            await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
            await service.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await slow.Closing.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.False(service.Connected);
            Assert.False(service.HandClockTask.IsCompleted);
            close = service.StopForCloseAsync();
            Assert.False(close.IsCompleted);
        }
        finally { slow.Release.TrySetResult(); }
        await close.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(service.HandClockTask.IsCompletedSuccessfully);
        Assert.True(service.BackupClockTask.IsCompletedSuccessfully);
        Assert.False(workspace.Auxiliary!.IsActive);
    }

    [Theory]
    [InlineData(CaptureRole.B, AuxiliaryTimingRole.B)]
    [InlineData(CaptureRole.HandFinish, AuxiliaryTimingRole.HandFinish)]
    public async Task RetryDrainsUnsavedSupportingClockAfterPrimaryDisconnect(CaptureRole role, AuxiliaryTimingRole supporting)
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var path = Path.Combine(_root.FullName, "storage.ost");
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        var source = new SimulatorTimingSource();
        var opened = 0;
        var service = new CaptureService(workspace, TimeProvider.System, (_, device) =>
        {
            Interlocked.Increment(ref opened);
            return device == supporting ? source : new SimulatorTimingSource();
        });
        workspace.Session.TimingVisible = true;
        await service.OpenRunAsync(list, true, true);
        Assert.True((await service.StartAsync(list.Id, TimingRulesTests.Date, WithSupportingClocks(), true)).Started);
        await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
        await using var sql = new SqliteConnection($"Data Source={path};Pooling=False");
        await sql.OpenAsync();
        using var command = sql.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailStorage BEFORE INSERT ON AuxiliaryRawPackets BEGIN SELECT RAISE(ABORT, 'Injected'); END;";
        await command.ExecuteNonQueryAsync();
        try
        {
            await source.PulseAsync(1, TimeSpan.FromHours(11).Ticks);
            await TimingStorageTests.UntilAsync(() => service.RoleStatus(role).StorageFault);
            Assert.Equal(1, service.RoleStatus(role).Pending);
            await Assert.ThrowsAsync<TimingBlockedException>(() => service.StopFromClientAsync());
            Assert.True(service.Connected);
            await service.StopAsync();
            await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
            Assert.False(workspace.Timing!.IsActive);
            Assert.True(service.RoleStatus(role).Stopping);
            Assert.Equal("retryStorage", service.RoleStatus(role).Recovery);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER FailStorage";
            await command.ExecuteNonQueryAsync();
            await service.RetryStorageAsync(role);
        }
        Assert.Equal(4, opened);
        Assert.False(workspace.Auxiliary!.IsActive);
        Assert.Equal("disconnected", service.RoleStatus(role).State);
        var saved = await workspace.ReadAuxiliaryTimingAsync(list.Id);
        var device = Assert.Single(saved.Sessions, x => x.Role == supporting);
        Assert.True(device.Capture.CleanStop);
        Assert.Equal(device.Capture.Id, Assert.Single(saved.Packets).SessionId);
    }

    [Theory]
    [InlineData(true, null, false)]
    [InlineData(false, null, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task LeavingAfterAFailedPrimaryReconnectDrainsTheRemainingClocks(bool restart, bool? switchFromClient, bool failDrain)
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root.FullName, "failed-primary.ost"), 1);
        await workspace.MarkRunStartedAsync(list.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var plan = FisStartOrder.SecondRun(list,
            list.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(list.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var settings = WithSupportingClocks();
        var opened = false;
        var service = new CaptureService(workspace, TimeProvider.System, (_, role) =>
        {
            if (role is not null) { return new SimulatorTimingSource(); }
            if (opened) { throw new IOException("Primary device unplugged"); }
            opened = true;
            return restart ? new SimulatorTimingSource() : new EndedSource();
        });
        workspace.Session.TimingVisible = true;
        await service.OpenRunFromClientAsync(list, true, true);
        Assert.True((await service.StartAsync(list.Id, TimingRulesTests.Date, settings, true)).Started);
        await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
        await TimingStorageTests.UntilAsync(() => service.RoleStatus(CaptureRole.A).Receiving == restart);
        await Assert.ThrowsAsync<IOException>(() => service.ReconnectFromClientAsync(CaptureRole.A, restart, settings, TimingRulesTests.Date, true));
        Assert.False(workspace.Timing!.IsActive);
        Assert.True(service.HasLiveClocks);
        if (failDrain)
        {
            // If one of the remaining clocks cannot close its journal, Run 1 must stay selected.
            await using var sql = new SqliteConnection($"Data Source={workspace.FilePath};Pooling=False");
            await sql.OpenAsync();
            using var command = sql.CreateCommand();
            command.CommandText = "CREATE TRIGGER FailEnd BEFORE UPDATE OF CleanStop ON AuxiliaryCaptures BEGIN SELECT RAISE(ABORT, 'Injected'); END;";
            await command.ExecuteNonQueryAsync();
            try
            {
                if (switchFromClient == true) { await Assert.ThrowsAsync<TimingBlockedException>(() => service.OpenRunFromClientAsync(second, false, true)); }
                else { await Assert.ThrowsAsync<SeriesFileException>(() => service.OpenRunAsync(second, false, true)); }
                Assert.Equal(list.Id, workspace.Timing.ListId);
                Assert.True(service.HasLiveClocks);
            }
            finally
            {
                command.CommandText = "DROP TRIGGER FailEnd";
                await command.ExecuteNonQueryAsync();
                foreach (var role in new[] { CaptureRole.B, CaptureRole.HandStart, CaptureRole.HandFinish })
                { await service.RetryStorageAsync(role); }
            }
        }
        if (switchFromClient is { } client)
        {
            if (client) { await service.OpenRunFromClientAsync(second, false, true); }
            else { await service.OpenRunAsync(second, false, true); }
            Assert.Equal(second.Id, workspace.Timing.ListId);
            await Assert.ThrowsAsync<IOException>(() => service.StartAsync(second.Id, TimingRulesTests.Date, settings, true));
        }
        else
        {
            workspace.Session.TimingVisible = false;
            await service.StopAsync();
            await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
        }
        Assert.False(service.HasLiveClocks);
        Assert.False(workspace.Auxiliary!.IsActive);
        var sessions = (await workspace.ReadAuxiliaryTimingAsync(list.Id)).Sessions;
        Assert.Equal(3, sessions.Count);
        Assert.All(sessions, session => Assert.True(session.Capture.CleanStop));
    }

    [Theory]
    [InlineData(CaptureRole.B, AuxiliaryTimingRole.B)]
    [InlineData(CaptureRole.HandStart, AuxiliaryTimingRole.HandStart)]
    [InlineData(CaptureRole.HandFinish, AuxiliaryTimingRole.HandFinish)]
    public async Task AClockWhoseRestartFailedDuringDrainCanReconnectAfterStorageRetry(CaptureRole role, AuxiliaryTimingRole clock)
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var path = Path.Combine(_root.FullName, "restart.ost");
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        var settings = WithSupportingClocks();
        var primary = new SimulatorTimingSource();
        var service = new CaptureService(workspace, TimeProvider.System, (_, device) =>
            device is null ? primary : new SimulatorTimingSource());
        workspace.Session.TimingVisible = true;
        await service.OpenRunFromClientAsync(list, true, true);
        Assert.True((await service.StartAsync(list.Id, TimingRulesTests.Date, settings, true)).Started);
        await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
        var auxiliary = workspace.Auxiliary!;
        var original = Enum.GetValues<AuxiliaryTimingRole>().ToDictionary(x => x, x => auxiliary.State(x).SessionId);
        Task Connect(bool restart) => service.ReconnectFromClientAsync(role, restart, settings, TimingRulesTests.Date, true);
        await using var sql = new SqliteConnection($"Data Source={path};Pooling=False");
        await sql.OpenAsync();
        using var command = sql.CreateCommand();
        command.CommandText = "CREATE TRIGGER FailEnd BEFORE UPDATE OF CleanStop ON AuxiliaryCaptures BEGIN SELECT RAISE(ABORT, 'Injected'); END;";
        await command.ExecuteNonQueryAsync();
        try
        {
            await Assert.ThrowsAsync<SeriesFileException>(() => Connect(true));
            Assert.Equal("retryStorage", service.RoleStatus(role).Recovery);
        }
        finally
        {
            command.CommandText = "DROP TRIGGER FailEnd";
            await command.ExecuteNonQueryAsync();
            await service.RetryStorageAsync(role);
        }
        Assert.False(auxiliary.State(clock).IsActive);
        Assert.Equal("reconnect", service.RoleStatus(role).Recovery);
        await workspace.Timing!.ExpectAsync(0, null);
        await primary.PulseAsync(0, TimeSpan.FromHours(11).Ticks);
        await TimingStorageTests.UntilAsync(() => service.OnCourse == 1);
        await Connect(false);
        Assert.True(service.RoleStatus(role).Receiving);
        Assert.Null(service.RoleStatus(role).Recovery);
        Assert.NotEqual(original[clock], auxiliary.State(clock).SessionId);
        foreach (var other in original.Keys.Where(x => x != clock)) { Assert.Equal(original[other], auxiliary.State(other).SessionId); }
        Assert.Equal(1, service.OnCourse);
        await service.StopForCloseAsync();
        var sessions = (await workspace.ReadAuxiliaryTimingAsync(list.Id)).Sessions;
        Assert.Equal(4, sessions.Count);
        Assert.All(sessions, session => Assert.True(session.Capture.CleanStop));
    }

    [Fact]
    public async Task ReconnectingAnEndedHandDoesNotRestartItsPartnerAndRestartUsesTheOnCourseGuard()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root.FullName, "roles.ost"), 1);
        var settings = WithSupportingClocks();
        var primary = new SimulatorTimingSource();
        var ended = new EndedSource();
        var first = true;
        var service = new CaptureService(workspace, TimeProvider.System, (_, role) =>
        {
            if (role is null) { return primary; }
            if (role == AuxiliaryTimingRole.HandStart && first) { first = false; return ended; }
            return new SimulatorTimingSource();
        });
        workspace.Session.TimingVisible = true;
        await service.OpenRunFromClientAsync(list, true, true);
        Assert.True((await service.StartAsync(list.Id, TimingRulesTests.Date, settings, true)).Started);
        await Task.WhenAll(service.BackupClockTask, service.HandClockTask);
        await TimingStorageTests.UntilAsync(() => service.RoleStatus(CaptureRole.HandStart).Ended);
        var old = workspace.Auxiliary!.State(AuxiliaryTimingRole.HandStart).SessionId;
        var partner = workspace.Auxiliary.State(AuxiliaryTimingRole.HandFinish).SessionId;
        var backup = workspace.Auxiliary.State(AuxiliaryTimingRole.B).SessionId;
        Assert.NotNull(partner);
        Assert.NotNull(backup);
        Assert.Equal("reconnect", service.RoleStatus(CaptureRole.HandStart).Recovery);
        await workspace.Timing!.ExpectAsync(0, null);
        await primary.PulseAsync(0, TimeSpan.FromHours(11).Ticks);
        await TimingStorageTests.UntilAsync(() => service.OnCourse == 1);
        Task Connect(CaptureRole role, bool restart) => service.ReconnectFromClientAsync(role, restart, settings, TimingRulesTests.Date, true);
        await Connect(CaptureRole.HandStart, false);
        var revised = workspace.Auxiliary.State(AuxiliaryTimingRole.HandStart).SessionId;
        Assert.NotEqual(old, revised);
        foreach (var role in Enum.GetValues<CaptureRole>())
        {
            var status = service.RoleStatus(role);
            Assert.Equal("receiving", status.State);
            Assert.Equal(list.Id, status.DesiredRun);
            Assert.Equal(list.Id, status.ActualRun);
            await Assert.ThrowsAsync<TimingBlockedException>(() => Connect(role, false));
            await Assert.ThrowsAsync<TimingBlockedException>(() => Connect(role, true));
            await service.RetryStorageAsync(role);
        }
        Assert.Equal(revised, workspace.Auxiliary.State(AuxiliaryTimingRole.HandStart).SessionId);
        await workspace.Timing.ExpectAsync(1, null);
        await primary.PulseAsync(1, TimeSpan.FromHours(11).Ticks + TimeSpan.TicksPerMinute);
        await TimingStorageTests.UntilAsync(() => service.OnCourse == 0);
        await Connect(CaptureRole.HandStart, true);
        Assert.NotEqual(revised, workspace.Auxiliary.State(AuxiliaryTimingRole.HandStart).SessionId);
        Assert.Equal(partner, workspace.Auxiliary.State(AuxiliaryTimingRole.HandFinish).SessionId);
        Assert.Equal(backup, workspace.Auxiliary.State(AuxiliaryTimingRole.B).SessionId);
        await service.StopFromClientAsync();
        Assert.All(Enum.GetValues<CaptureRole>(), role => Assert.Equal("disconnected", service.RoleStatus(role).State));
    }

    private sealed class EndedSource : ITimingSource
    {
        public Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
            => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task OnlyTheVisibleSelectedRunStartsAndEveryStartIsOnHold()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root.FullName, "event.ost"), 2);
        var timing = workspace.Timing!;
        var sources = new List<SimulatorTimingSource>();
        var service = new CaptureService(workspace, TimeProvider.System, (_, _) =>
        {
            var device = new SimulatorTimingSource();
            sources.Add(device);
            return device;
        });
        var simulator = new TimingConnection(TimingSourceType.Simulator);
        var settings = new TimingRoleConfiguration([new(TimingRole.Start, simulator, 0), new(TimingRole.Finish, simulator, 1),
            new(TimingRole.Intermediate(1), simulator, 2)]);
        Task<CaptureStart> Start(Guid id) => service.StartAsync(id, TimingRulesTests.Date, new(settings), true);
        await Assert.ThrowsAsync<DomainValidationException>(() => service.OpenRunAsync(list, true, true));
        workspace.Session.TimingVisible = true;
        Assert.True(await service.OpenRunAsync(list, true, true));
        await Assert.ThrowsAsync<SeriesConflictException>(() => Start(Guid.NewGuid()));
        workspace.Session.TimingVisible = false;
        await Assert.ThrowsAsync<DomainValidationException>(() => Start(list.Id));
        Assert.Empty(sources);

        workspace.Session.TimingVisible = true;
        Assert.True((await Start(list.Id)).Started);
        Assert.All(Enumerable.Range(0, 3), channel => Assert.True(timing.IsHeld(channel)));
        var source = Assert.Single(sources);
        await source.PulseAsync(0, TimeSpan.FromHours(12).Ticks);
        await TimingStorageTests.UntilAsync(() => timing.Snapshot!.Observations.Count == 1);
        Assert.Equal(0, service.OnCourse);
        await service.TogglePositionAsync(0);
        Assert.False(timing.IsHeld(0));
        Assert.False((await Start(list.Id)).Started);
        Assert.False(timing.IsHeld(0));
        await source.PulseAsync(0, TimeSpan.FromHours(13).Ticks);
        await TimingStorageTests.UntilAsync(() => service.OnCourse == 1);
        Assert.Equal(1, await service.StopAsync());
        Assert.False(service.Connected);
        Assert.True((await Start(list.Id)).Started);
        Assert.Equal(2, sources.Count);
        Assert.All(Enumerable.Range(0, 3), channel => Assert.True(timing.IsHeld(channel)));
        await service.StopForCloseAsync();
        var saved = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(2, saved.Packets.Count);
        Assert.All(saved.Sessions, x => Assert.True(x.CleanStop));
    }
}
