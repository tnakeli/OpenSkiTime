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
