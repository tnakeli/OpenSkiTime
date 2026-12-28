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
