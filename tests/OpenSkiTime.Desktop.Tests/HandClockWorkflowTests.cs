using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless.XUnit;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task HandClocksAreRecordedWithTimingShownReadOnlyAndFillTheTimingReport()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-hand-clocks", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var clock = new SimulatorTestClock(new DateTimeOffset(2026, 9, 27, 10, 0, 0, TimeSpan.Zero));
            var (workspace, vm) = await CreateTimingRunAsync(root, clock);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 850 };
            window.Show();
            try
            {
                var view = window.FindControl<TimingView>("TimingWorkspace")!;
                UseSimulatorTiming(vm);
                Assert.False(vm.TimingSettings.HasHandClockRoles);
                await vm.TimingSettings.AddHandClockCommand.ExecuteAsync("start");
                await vm.TimingSettings.AddHandClockCommand.ExecuteAsync("finish");
                Assert.Equal([TimingRole.HandStart, TimingRole.HandFinish], vm.TimingSettings.HandTimingRoles.Select(x => x.Role));
                Assert.False(vm.TimingSettings.CanAddHandStart || vm.TimingSettings.CanAddHandFinish);
                foreach (var hand in vm.TimingSettings.HandTimingRoles) { hand.Source = TimingSourceTypes.SimulatorLabel; }
                vm.TimingSettings.HandTimingRoles[0].Channel = 3; vm.TimingSettings.HandTimingRoles[1].Channel = 5;
                Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
                Assert.Equal("Hand · starts with timing", vm.Timing.HandClockStatusText);
                window.UpdateLayout();
                Assert.True(view.FindControl<StackPanel>("SimulatorHandButtons")!.IsEffectivelyVisible);
                Assert.False(VisibleButton(window, "Test hand start").IsEffectivelyEnabled); // hand clocks connect with timing

                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                await vm.Timing.HandClockTask;
                Assert.True(workspace.Auxiliary!.State(AuxiliaryTimingRole.HandStart) is { IsActive: true, Live: true }, vm.Timing.HandClockStatusText);
                Assert.True(workspace.Auxiliary.State(AuxiliaryTimingRole.HandFinish) is { IsActive: true, Live: true }, vm.Timing.HandClockStatusText);
                vm.Timing.RefreshTiming();
                Assert.Equal("Hand · Start 0 times · Finish 0 times", vm.Timing.HandClockStatusText);
                Assert.False(vm.Timing.HasHandClockProblem);
                window.UpdateLayout();
                Assert.True(VisibleButton(window, "Test hand start").IsEffectivelyEnabled);

                // A: one competitor starts and finishes. Hand clocks: start and finish a fraction later, and one stray press.
                var bib = vm.Timing.TimingRows[0].Bib;
                await PulseStartAsync(vm, workspace, bib, "10:20:00.0000000");
                vm.Timing.SimulationTime = "10:20:00.1800000";
                Click(window, "Test hand start"); await vm.Timing.SimulateHandPulseCommand.ExecutionTask!;
                await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish");
                if (workspace.Timing!.IsHeld(1)) { await vm.Timing.ToggleTimingChannelCommand.ExecuteAsync("finish"); }
                await workspace.Timing.ArmAsync(null, bib);
                vm.Timing.SimulationTime = "10:21:00.5000000";
                await vm.Timing.SimulatePulseCommand.ExecuteAsync("finish");
                await WaitTimingAsync(vm, () => vm.Timing.TimingRows.Single(x => x.Bib == bib).Status == "Finished");
                vm.Timing.SimulationTime = "10:21:00.7000000";
                await vm.Timing.SimulateHandPulseCommand.ExecuteAsync("finish");
                vm.Timing.SimulationTime = "10:30:00.0000000";
                await vm.Timing.SimulateHandPulseCommand.ExecuteAsync("finish");
                // Decoded right after each packet is saved.
                await WaitTimingAsync(vm, () => vm.Timing.HandClockStatusText == "Hand · Start 1 time · Finish 2 times");
                Assert.Equal(2, workspace.Timing.Snapshot!.Observations.Count); // hand times never enter A timing
                Assert.Equal("Hand · Start 1 time · Finish 2 times", vm.Timing.HandClockStatusText);

                // Timing view: the hand times are checked against A, read-only.
                Assert.True(vm.Timing.CanShowHandTimes);
                var toggle = view.FindControl<ToggleButton>("ShowHandTimesButton")!;
                Assert.True(toggle.IsEffectivelyEnabled);
                toggle.IsChecked = true;
                // Earlier sessions of the run are read from the file first.
                await WaitTimingAsync(vm, () => vm.Timing.HandTimingRows.Count >= 3);
                window.UpdateLayout();
                Assert.True(view.FindControl<Border>("HandTimesPanel")!.IsEffectivelyVisible);
                var b = bib.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(
                [
                    new HandTimingDisplayRow("—", "Finish", "—", "10:30:00.0000000", "—", "No A time within 2 s"),
                    new HandTimingDisplayRow(b, "Finish", "10:21:00.5000000", "10:21:00.7000000", "+0.20", "OK"),
                    new HandTimingDisplayRow(b, "Start", "10:20:00.0000000", "10:20:00.1800000", "+0.18", "OK"),
                ], vm.Timing.HandTimingRows.Where(x => x.Hand != "—" || x.Bib == b));
                Assert.Contains("3 hand time(s)", vm.Timing.HandTimesLabel, StringComparison.Ordinal);
                vm.Timing.ToggleHandTimesCommand.Execute(null);
                Assert.False(vm.Timing.ShowHandTimes);

                await vm.Timing.StopTimingAsync();
                await vm.Timing.HandClockTask;
                Assert.False(workspace.Auxiliary.State(AuxiliaryTimingRole.HandStart).IsActive);
                Assert.False(workspace.Auxiliary.State(AuxiliaryTimingRole.HandFinish).IsActive);
                var stored = await workspace.ReadAuxiliaryTimingAsync(workspace.Timing.ListId!.Value);
                Assert.Equal([AuxiliaryTimingRole.HandStart, AuxiliaryTimingRole.HandFinish], stored.Sessions.Select(x => x.Role).Order());
                Assert.Equal(3, stored.Packets.Count);

                // The timing report fills the hand times of its samples from the recorded hand clocks.
                var competition = vm.Timing.TimingCompetition!;
                await vm.TimingReport.ShowTimingReportCommand.ExecuteAsync(null);
                if (vm.TimingReport.ReportCompetition?.Id != competition.Id) { await vm.TimingReport.SelectReportCompetitionAsync(competition); }
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                var row = vm.TimingReport.ReportEvidence.Single(x => x.Bib == bib);
                Assert.Equal("10:20:00.1800000", row.HandStart);
                Assert.Equal("10:21:00.7000000", row.HandFinish);
                Assert.Empty(row.BStart);

                // Saved, then the simulator run is set aside as training: real timing continues on a new start list, where
                // the saved training hand times are not restored (the saved report revision keeps them).
                vm.TimingReport.ReportReviewed = true;
                Assert.True(await vm.TimingReport.FlushTimingReportAsync(), vm.Window.StatusMessage);
                Assert.Equal(2, (await workspace.ReadTimingReportAsync(competition.Id))!.Values.Associations.Count(x => x.Role != TimingReportImageRole.B));
                var training = workspace.Timing.ListId!.Value;
                await workspace.SetTrainingAsideAsync(training, (await workspace.ReadAsync()).Revision, "Operator", clock.GetUtcNow());
                await vm.TimingReport.LoadTimingReportCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
                row = vm.TimingReport.ReportEvidence.Single(x => x.Bib == bib);
                Assert.Empty(row.HandStart);
                Assert.Empty(row.HandFinish);
                Assert.False(vm.TimingReport.ReportReviewed);
                Assert.Equal(2, (await workspace.ReadTimingReportAsync(competition.Id))!.Values.Associations.Count(x => x.Role != TimingReportImageRole.B));
                Assert.Equal(3, (await workspace.ReadAuxiliaryTimingAsync(training)).Packets.Count); // raw hand input stays
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public async Task AHandClockOnTheDeviceOfAnotherRoleIsNotSavedAndNeverStarted()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-hand-shared", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var (workspace, vm) = await CreateTimingRunAsync(root);
            await using var ownedWorkspace = workspace;
            using var ownedVm = vm;
            vm.TimingSettings.TimingStartRole.Source = TimingSourceTypes.Mt1SerialLabel;
            vm.TimingSettings.TimingStartRole.Port = "COM3";
            await vm.TimingSettings.AddHandClockCommand.ExecuteAsync("finish");
            var hand = Assert.Single(vm.TimingSettings.HandTimingRoles);
            hand.Source = TimingSourceTypes.Mt1SerialLabel; hand.Port = "COM3";
            Assert.False(vm.Timing.SaveTimingSettings());
            Assert.Contains("own device", vm.Timing.TimingSettingsStatus, StringComparison.Ordinal);
            hand.Port = "COM4";
            Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
            await vm.TimingSettings.RemoveHandClockCommand.ExecuteAsync("finish");
            Assert.Empty(vm.TimingSettings.HandTimingRoles);
            Assert.True(vm.TimingSettings.CanAddHandFinish);
            Assert.Equal("Hand · not configured", vm.Timing.HandClockStatusText);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
