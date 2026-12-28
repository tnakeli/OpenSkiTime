using System.Text;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    // ALGE Results accounts with their MT1 devices: every open connection of a device receives its triggers.
    private sealed class BenchAlge : IDisposable
    {
        private readonly Func<TimingConnection, ITimingSource?>? _previous = TimingSourceFactory.TestSource;
        private readonly List<Source> _open = [];
        public string Status { get; set; } = "Connected · ALGE Results realtime push";

        public BenchAlge() => TimingSourceFactory.TestSource = x => x.Source == TimingSourceType.AlgeResults ? new Source(this, x.AlgeDeviceId) : _previous?.Invoke(x);
        public void Dispose() => TimingSourceFactory.TestSource = _previous;
        public int Open(string device) { lock (_open) { return _open.Count(x => x.Device == device); } }

        public async Task PressAsync(string device, int channel, TimeOnly time)
        {
            var stamp = DateTime.UtcNow.Date.Add(time.ToTimeSpan()).Ticks - DateTime.UnixEpoch.Ticks;
            var body = Encoding.UTF8.GetBytes($$"""{"type":"ENTITY_ADD","dto":{"deviceId":"{{device}}","timestamp":{{stamp}},"timingChannel":"C{{channel}}","fallingEdge":true,"valid":true,"blocked":false,"type":"StartNumberTrigger","timeOffset":0} }""");
            Source[] open; lock (_open) { open = _open.Where(x => x.Device == device).ToArray(); }
            foreach (var source in open) { await source.Receive!(new("alge-results/v1", device, "push", body)); }
        }

        private sealed class Source(BenchAlge bench, string device) : ITimingSource
        {
            public string Device => device;
            public Func<TransportPacket, ValueTask>? Receive { get; private set; }
            public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
            {
                Receive = receive; status(bench.Status);
                lock (bench._open) { bench._open.Add(this); }
                try { await Task.Delay(Timeout.Infinite, ct); }
                finally { lock (bench._open) { bench._open.Remove(this); } }
            }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private const string Mt1Finish = "100000001";
    private const string Mt1Start = "100000002";

    private static void UseAlgeAccount(DesktopViewModels vm, TimingRoleEditor row)
    {
        row.Source = TimingSourceTypes.AlgeResultsLabel;
        row.AlgeUsername = "club@example.test";
        if (vm.TimingSettings.AlgeAccounts.Single().Devices.Count == 0)
        {
            vm.TimingSettings.AlgeAccounts[0].Devices.Add(new(Mt1Finish, "Finish", "MT1"));
            vm.TimingSettings.AlgeAccounts[0].Devices.Add(new(Mt1Start, "Start", "MT1"));
        }
        row.Channel = 8; row.Channel = 0; // any role edit refreshes the shared lists
    }

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task OneMt1ServesStartAndFinishAndAnotherBothHandClocks() => await InTimingListeningRunAsync(async (workspace, vm, _) =>
    {
        using var alge = new BenchAlge();
        await vm.TimingSettings.AddHandClockCommand.ExecuteAsync("start");
        await vm.TimingSettings.AddHandClockCommand.ExecuteAsync("finish");
        var (start, finish, handStart, handFinish) = (vm.TimingSettings.TimingStartRole, vm.TimingSettings.PrimaryTimingRoles[1], vm.TimingSettings.HandTimingRoles[0], vm.TimingSettings.HandTimingRoles[1]);
        foreach (var row in new[] { start, handStart, handFinish }) { UseAlgeAccount(vm, row); }
        handFinish.Channel = 1;
        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        await vm.Timing.TimingListeningTask;
        var window = new Window { Content = new ScrollViewer { Content = new SettingsView { DataContext = vm.Settings } }, Width = 1500, Height = 1100 };
        window.Show();
        try
        {
            SelectTimingSettingsTab(window);
            // Chosen once for Start, the MT1 also serves Finish. A choice for one hand clock never changes the other.
            Choose(start, Mt1Finish);
            Assert.True(finish.UsesLeaderConnection);
            Assert.Equal(Mt1Finish, finish.AlgeDeviceId);
            Assert.Equal(Mt1Finish, (List(finish).SelectedItem as AlgeResultsDevice)?.Id);
            Choose(handStart, Mt1Start);
            Assert.Equal("", handFinish.AlgeDeviceId);
            Choose(handFinish, Mt1Start);
            Assert.Equal((Mt1Finish, Mt1Finish, Mt1Start), (start.AlgeDeviceId, finish.AlgeDeviceId, handStart.AlgeDeviceId));
            Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);

            // Settings shows what both devices send, in every row.
            await BenchUntilAsync(vm, () => alge.Open(Mt1Finish) == 1 && alge.Open(Mt1Start) == 2);
            await alge.PressAsync(Mt1Finish, 0, new(10, 0, 0)); await alge.PressAsync(Mt1Start, 1, new(10, 0, 5));
            await BenchUntilAsync(vm, () => handFinish.SignalText.Length > 0 && handFinish.SignalText != "No signals yet" && start.SignalText.StartsWith('●'));
            Assert.Equal("●C0 10:00:00.00", start.SignalText); Assert.Equal("C0 10:00:00.00", finish.SignalText);
            Assert.Equal("C1 10:00:05.00", handStart.SignalText); Assert.Equal("●C1 10:00:05.00", handFinish.SignalText);
            Assert.All(vm.TimingSettings.PrimaryTimingRoles.Concat(vm.TimingSettings.HandTimingRoles), x => Assert.False(x.HasSignalProblem, x.SignalProblem));

            // Both hand clocks on one channel cannot be told apart: only their rows say so, and primary timing stays open.
            handFinish.Channel = 0;
            await BenchUntilAsync(vm, () => handStart.HasSignalProblem && handFinish.HasSignalProblem);
            Assert.All(vm.TimingSettings.HandTimingRoles, x => Assert.Equal("Not receiving · Hand Start and Hand Finish must use different channels on the same device.", x.SignalProblem));
            Assert.All(vm.TimingSettings.PrimaryTimingRoles, x => Assert.False(x.HasSignalProblem, x.SignalProblem));
            await BenchUntilAsync(vm, () => alge.Open(Mt1Finish) == 1 && alge.Open(Mt1Start) == 0);
            Assert.Contains("Hand: Not receiving · Hand Start and Hand Finish", vm.Timing.TimingConnection, StringComparison.Ordinal);
            window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
            Assert.Equal(2, window.GetVisualDescendants().OfType<TextBlock>().Count(x => x.Name == "RoleSignalProblem" && x.IsEffectivelyVisible));
            CaptureSettingsWindow(window, 1500, 1100, "timing-roles-hand-channel");
            handFinish.Channel = 1;
            Assert.True(vm.Timing.SaveTimingSettings(), vm.Timing.TimingSettingsStatus);
        }
        finally { window.Close(); }

        // Timing records each hand clock from its own channel of the shared MT1.
        await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(vm.Timing.TimingCompetition!, 1));
        await vm.Timing.TimingListeningTask;
        Assert.True(vm.Timing.IsTimingConnected, vm.Timing.TimingProblem);
        await vm.Timing.HandClockTask;
        await BenchUntilAsync(vm, () => alge.Open(Mt1Finish) == 1 && alge.Open(Mt1Start) == 2);
        await alge.PressAsync(Mt1Start, 0, new(11, 0, 0)); await alge.PressAsync(Mt1Start, 1, new(11, 1, 0)); await alge.PressAsync(Mt1Start, 1, new(11, 2, 0));
        await BenchUntilAsync(vm, () => vm.Timing.HandClockStatusText == "Hand · Start 1 time · Finish 2 times");
        Assert.False(vm.Timing.HasHandClockProblem, vm.Timing.HandClockStatusDetail);
        Assert.Empty(workspace.Timing!.Snapshot!.Observations); // hand times never enter A

        ComboBox List(TimingRoleEditor row) => window.GetVisualDescendants().OfType<ComboBox>().Single(x => ReferenceEquals(x.ItemsSource, row.AlgeDevices));
        void Choose(TimingRoleEditor row, string id) { ChooseInOpenList(window, List(row), row.AlgeDevices.Single(x => x.Id == id)); Assert.Equal(id, row.AlgeDeviceId); }
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task EachRowSaysWhyItsOwnDeviceIsNotReceived() => await InTimingListeningRunAsync(async (_, vm, device) =>
    {
        vm.TimingSettings.TimingStartRole.UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1";
        await vm.TimingSettings.AddHandClockCommand.ExecuteAsync("start");
        await vm.TimingSettings.AddHandClockCommand.ExecuteAsync("finish");
        var (handStart, handFinish) = (vm.TimingSettings.HandTimingRoles[0], vm.TimingSettings.HandTimingRoles[1]);
        handStart.Source = TimingSourceTypes.Mt1SerialLabel; // no COM port yet
        UseAlgeAccount(vm, handFinish);
        handFinish.AlgeDeviceId = Mt1Finish;
        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        await vm.Timing.TimingListeningTask;

        // Without a password nothing signs in, and the row says what is missing. The Timy is received all the time.
        await BenchUntilAsync(vm, () => device.Open == 1 && handStart.HasSignalProblem && handFinish.HasSignalProblem);
        Assert.Equal("Not receiving · Hand Start: choose the MT1 COM port.", handStart.SignalProblem);
        Assert.Equal("Not receiving · Enter the ALGE Results password for club@example.test.", handFinish.SignalProblem);
        await device.SendAsync(" 0001 C0 12:00:10.0000\r");
        await BenchUntilAsync(vm, () => vm.TimingSettings.TimingStartRole.SignalText == "●C0 12:00:10.00");
        Assert.False(vm.TimingSettings.TimingStartRole.HasSignalProblem);

        // One hand clock is received while the settings of the other are still incomplete.
        using (var alge = new BenchAlge())
        {
            vm.TimingSettings.AlgeAccounts.Single().RememberPassword = false;
            vm.TimingSettings.AlgeAccounts.Single().Password = "synthetic"; // opens the account
            await BenchUntilAsync(vm, () => alge.Open(Mt1Finish) == 1);
            await alge.PressAsync(Mt1Finish, 0, new(12, 0, 30));
            await BenchUntilAsync(vm, () => handFinish.SignalText == "●C0 12:00:30.00");
            Assert.False(handFinish.HasSignalProblem); Assert.True(handStart.HasSignalProblem);

            // An outage is shown in the row of the device it concerns.
            alge.Status = "ALGE Results rate limit · retrying in 90 seconds; history will be recovered";
            handFinish.AlgeDeviceId = Mt1Start;
            await BenchUntilAsync(vm, () => handFinish.SignalProblem == alge.Status);
            Assert.False(vm.TimingSettings.TimingStartRole.HasSignalProblem);

            // One connection may read several MT1s: a refused one is shown in its own row only.
            alge.Status = "Connected · ALGE Results realtime push · 100000001 C0 refused (-2011)";
            handFinish.AlgeDeviceId = Mt1Finish;
            await BenchUntilAsync(vm, () => handFinish.SignalProblem == alge.Status);
            alge.Status = "Connected · ALGE Results realtime push · 100000001 C0 refused (-2011) ";
            handFinish.AlgeDeviceId = Mt1Start;
            await BenchUntilAsync(vm, () => alge.Open(Mt1Start) == 1 && handFinish.SignalText == "No signals yet");
            Assert.False(handFinish.HasSignalProblem, handFinish.SignalProblem);
        }
    });

    [AvaloniaFact]
    [Trait("Shard", "2")]
    public async Task ARoleAddedToAnOpenDeviceShowsItsProblemToo() => await InTimingListeningRunAsync(async (_, vm, device) =>
    {
        using var alge = new BenchAlge { Status = "ALGE Results rate limit · retrying in 90 seconds; history will be recovered" };
        UseAlgeAccount(vm, vm.TimingSettings.TimingStartRole);
        vm.TimingSettings.TimingStartRole.AlgeDeviceId = Mt1Start;
        vm.Timing.ShowTimingDevicesCommand.Execute(null);
        await vm.Timing.TimingListeningTask;
        await BenchUntilAsync(vm, () => vm.TimingSettings.TimingStartRole.SignalProblem == alge.Status);
        vm.TimingSettings.AddTimingIntermediateCommand.Execute(null);
        var added = vm.TimingSettings.PrimaryTimingRoles.Single(x => x.Role.Kind == TimingRoleKind.Intermediate);
        Assert.Equal(Mt1Start, added.AlgeDeviceId);
        await BenchUntilAsync(vm, () => added.SignalProblem == alge.Status);
    });

    [Fact]
    [Trait("Shard", "2")]
    public void OnlyATimyOverUsbIsReadAsSendingItsMemory()
        => Assert.Equal([TimingSourceType.TimyUsb], Enum.GetValues<TimingSourceType>().Where(x => new TimingConnection(x).SendsMemoryWhenPrinting));

    [Fact]
    [Trait("Shard", "2")]
    public void SameAsStartIncludesTheMt1UntilAnotherIsChosen()
    {
        var start = new TimingRoleEditor(TimingRole.Start) { Channel = 0 };
        var finish = new TimingRoleEditor(TimingRole.Finish, start) { Channel = 1 };
        start.AlgeDeviceId = Mt1Start;
        Assert.Equal("", finish.AlgeDeviceId); // another source does not use it
        start.Source = TimingSourceTypes.AlgeResultsLabel; start.AlgeUsername = "club@example.test";
        Assert.Equal(Mt1Start, finish.AlgeDeviceId);
        start.AlgeDeviceId = Mt1Finish; // typed or chosen, also in steps
        Assert.Equal(Mt1Finish, finish.AlgeDeviceId);

        // Another MT1 of the same account stays chosen whatever Start uses.
        finish.AlgeDeviceId = "100000003";
        start.AlgeDeviceId = Mt1Start;
        Assert.Equal("100000003", finish.AlgeDeviceId);
        Assert.True(finish.UsesLeaderConnection);

        // A role added later has it from the beginning. A row with an account of its own never takes the device of Start.
        var split = new TimingRoleEditor(TimingRole.Intermediate(1), start);
        Assert.Equal(Mt1Start, split.AlgeDeviceId);
        split.UsesLeaderConnection = false; split.Source = TimingSourceTypes.AlgeResultsLabel; split.AlgeUsername = "other@example.test"; split.AlgeDeviceId = "";
        start.AlgeDeviceId = Mt1Finish; start.AlgeDeviceId = Mt1Start;
        Assert.Equal("", split.AlgeDeviceId);
        split.UsesLeaderConnection = true;
        Assert.Equal(Mt1Start, split.AlgeDeviceId);

        // Settings saved before a device was chosen for Finish.
        var saved = new TimingRoleEditor(TimingRole.Finish, start);
        saved.Load(new(TimingRole.Finish, start.ToConnection() with { AlgeDeviceId = "" }, 1));
        Assert.Equal(Mt1Start, saved.AlgeDeviceId);
        saved.Load(new(TimingRole.Finish, start.ToConnection() with { AlgeDeviceId = "100000003" }, 1));
        Assert.Equal("100000003", saved.AlgeDeviceId);
    }
}
