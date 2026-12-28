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
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        await BenchUntilAsync(vm, () => device.Open == 1);
        await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("start");
        await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
        var bib = vm.Timing.TimingRows[0].Bib;
        await TimyRunsAsync(device);
        var start = $" {bib:0000}* C0 {TimyClock()} 00\r";
        await device.SendAsync(start);
        await BenchUntilAsync(vm, () => vm.Timing.TimingRows.Single(x => x.Bib == bib).Status == "On course");
        var missing = $" {bib:0000}* C1 {TimyClock()} 00\r";
        await device.SendAsync($" 0007* C1 {TimyClock(TimeSpan.FromHours(3))} 00\r");
        await BenchUntilAsync(vm, () => vm.Window.StatusMessage == TimingViewModel.DeviceMemoryMessage);
        foreach (var line in new[] { start, missing, "  ALGE-TIMING\r" }) { await device.SendAsync(line); }
        await BenchUntilAsync(vm, () => vm.Timing.TimestampRows.Count == 2 && vm.Window.StatusMessage.StartsWith("The device sent", StringComparison.Ordinal));
        Assert.StartsWith("The device sent its memory (3 records). Stored records are not used as new impulses. 1 impulse of this run had not been received: review in", vm.Window.StatusMessage, StringComparison.Ordinal);
        Assert.False(vm.Window.IsError);
        // Not even its own bib number makes it a finish by itself.
        Assert.Equal("On course", vm.Timing.TimingRows.Single(x => x.Bib == bib).Status);
        var row = vm.Timing.TimestampRows.Single(x => x.Bib is null);
        Assert.Equal("Unassigned impulse · from device memory", row.Name);
        Assert.Contains("found in its memory", row.Cells.Single(x => x is not null)!.Hint, StringComparison.Ordinal);
        // The message is shown once, not with every later refresh.
        vm.Window.SetStatus("Something else");
        await device.SendAsync($" 0008 C3 {TimyClock()} 00\r");
        await BenchUntilAsync(vm, () => vm.Timing.TimestampRows.Count == 3);
        Assert.Equal("Something else", vm.Window.StatusMessage);
        vm.Timing.ShowAllTimingObservations = true;
        vm.Timing.RefreshTiming();
        Assert.All(vm.Timing.TimingRows.Where(x => x.Bib != bib), x => Assert.Equal("Ready", x.Status));
    });

    [AvaloniaFact]
    public async Task ChangingTheRunDuringAPrintoutSaysWhatItWaitsFor() => await InTimingListeningRunAsync(async (workspace, vm, device) =>
    {
        var competition = vm.Timing.TimingCompetition!;
        var first = (await workspace.ReadStartListsAsync(competition.Id)).Revisions.Single();
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", DateTimeOffset.UtcNow);
        var plan = FisStartOrder.SecondRun(first, first.Plan.Entries.Select((x, i) => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000 + i)).ToArray());
        await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2", DateTimeOffset.UtcNow, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))));
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
        await BenchUntilAsync(vm, () => device.Open == 1);
        await TimyRunsAsync(device);
        await device.SendAsync($" 0007 C1 {TimyClock(TimeSpan.FromHours(3))} 00\r");
        await BenchUntilAsync(vm, () => workspace.Timing!.IsReceivingDeviceMemory);
        var change = vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 2));
        await BenchUntilAsync(vm, () => vm.Window.StatusMessage == TimingViewModel.DeviceMemoryWaitMessage);
        await device.SendAsync($" 0008 C1 {TimyClock(TimeSpan.FromHours(2))} 00\r");
        await Task.Delay(100);
        Assert.False(change.IsCompleted);
        await device.SendAsync("  ALGE-TIMING\r");
        await change.WaitAsync(TimeSpan.FromSeconds(10));
        Dispatcher.UIThread.RunJobs();
        Assert.Equal((2, false), (vm.Timing.TimingRun, vm.Window.IsError));
        Assert.NotEqual(TimingViewModel.DeviceMemoryWaitMessage, vm.Window.StatusMessage);
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        Assert.Equal(1, device.Opened); // the device stayed open
        Assert.Empty(vm.Timing.TimestampRows);
    });
}
