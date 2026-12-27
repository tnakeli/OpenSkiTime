using System.Globalization;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // The time of day a Timy shows when its clock follows the computer's.
    private static string TimyClock(TimeSpan before = default) => (DateTime.Now - before).ToString("HH:mm:ss.ffff", CultureInfo.InvariantCulture);
    private static async Task TimyRunsAsync(BenchTimy device)
    { for (var i = 0; i < 2; i++) { await device.SendAsync(TimyClock()[..10] + "\r"); } }

    [AvaloniaFact]
    public async Task APrintedDeviceMemoryIsExplainedAndAMissingImpulseIsShownForReview() => await InTimingListeningRunAsync(async (_, vm, device) =>
    {
        vm.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.TimingCompetition!, 1));
        await BenchUntilAsync(vm, () => device.Open == 1);
        await vm.ToggleTimingChannelCommand.ExecuteAsync("start");
        await vm.ToggleTimingChannelCommand.ExecuteAsync("finish");
        var bib = vm.TimingRows[0].Bib;
        await TimyRunsAsync(device);
        var start = $" {bib:0000}* C0 {TimyClock(TimeSpan.FromSeconds(40))} 00\r";
        await device.SendAsync(start);
        await BenchUntilAsync(vm, () => vm.TimingRows.Single(x => x.Bib == bib).Status == "On course");
        var missing = $" {bib:0000}* C1 {TimyClock(TimeSpan.FromSeconds(10))} 00\r";
        await device.SendAsync($" 0007* C1 {TimyClock(TimeSpan.FromHours(3))} 00\r");
        await BenchUntilAsync(vm, () => vm.StatusMessage == MainViewModel.DeviceMemoryMessage);
        foreach (var line in new[] { start, missing, "  ALGE-TIMING\r" }) { await device.SendAsync(line); }
        await BenchUntilAsync(vm, () => vm.TimestampRows.Count == 2 && vm.StatusMessage.StartsWith("The device sent", StringComparison.Ordinal));
        Assert.StartsWith("The device sent its memory (3 records). Stored records are not used as new impulses. 1 impulse of this run had not been received: review in", vm.StatusMessage, StringComparison.Ordinal);
        Assert.False(vm.IsError);
        // Not even its own bib number makes it a finish by itself.
        Assert.Equal("On course", vm.TimingRows.Single(x => x.Bib == bib).Status);
        var row = vm.TimestampRows.Single(x => x.Bib is null);
        Assert.Equal("Unassigned impulse · from device memory", row.Name);
        Assert.Contains("found in its memory", row.Cells.Single(x => x is not null)!.Hint, StringComparison.Ordinal);
        // The message is shown once, not with every later refresh.
        vm.SetStatus("Something else");
        await device.SendAsync($" 0008 C3 {TimyClock()} 00\r");
        await BenchUntilAsync(vm, () => vm.TimestampRows.Count == 3);
        Assert.Equal("Something else", vm.StatusMessage);
        vm.ShowAllTimingObservations = true;
        vm.RefreshTiming();
        Assert.All(vm.TimingRows.Where(x => x.Bib != bib), x => Assert.Equal("Ready", x.Status));
    });

    [AvaloniaFact]
    public async Task ChangingTheRunDuringAPrintoutSaysWhatItWaitsFor() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        var competition = vm.TimingCompetition!;
        var first = (await workspace.ReadStartListsAsync(competition.Id)).Revisions.Single();
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", DateTimeOffset.UtcNow);
        var plan = FisStartOrder.SecondRun(first, first.Plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000 + i)).ToArray());
        await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2", DateTimeOffset.UtcNow, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))));
        vm.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
        await BenchUntilAsync(vm, () => device.Open == 1);
        await TimyRunsAsync(device);
        await device.SendAsync($" 0007 C1 {TimyClock(TimeSpan.FromHours(3))} 00\r");
        await BenchUntilAsync(vm, () => workspace.Timing!.IsReceivingDeviceMemory);
        var change = vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
        await BenchUntilAsync(vm, () => vm.StatusMessage == MainViewModel.DeviceMemoryWaitMessage);
        await device.SendAsync($" 0008 C1 {TimyClock(TimeSpan.FromHours(2))} 00\r");
        await Task.Delay(100);
        Assert.False(change.IsCompleted);
        await device.SendAsync("  ALGE-TIMING\r");
        await change.WaitAsync(TimeSpan.FromSeconds(10));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((2, false), (vm.TimingRun, vm.IsError));
        Assert.NotEqual(MainViewModel.DeviceMemoryWaitMessage, vm.StatusMessage);
        Assert.True(vm.IsTimingConnected, vm.TimingProblem);
        Assert.Equal(1, device.Opened); // the device stayed open
        Assert.Empty(vm.TimestampRows);
    });
}
