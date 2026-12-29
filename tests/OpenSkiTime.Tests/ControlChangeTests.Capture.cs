using System.Diagnostics;
using System.IO.Pipes;
using OpenSkiTime.AiControl;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Reporting;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

[Collection("Default Timy USB hub")]
public sealed partial class ControlChangeTests
{
    [Fact]
    public async Task CaptureKeepsEveryPacketDuringBackupPrintingAndConcurrentClients()
    {
        var simulator = new SimulatorTimingSource();
        await ExerciseCaptureAsync(simulator, simulator);
    }

    // Only on a dedicated test bench. The SDK and an attached Timy are never required by CI.
    [Fact]
    public async Task TimyBenchKeepsEveryPacketUnderLoad()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("OPENSKITIME_TIMY_BENCH") == "1",
            "Run on the USB bench as described in docs/timing-device-stress-test.md.");
        await ExerciseCaptureAsync(new TimyUsbSource(sdkDirectory: Environment.GetEnvironmentVariable("OPENSKITIME_TIMY_SDK")), null);
    }

    [Fact]
    public async Task TimyBenchSavesTheRunningClockUnderLoad()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("OPENSKITIME_TIMY_BENCH") == "clock",
            "Requires a USB Timy sending its time of day every second.");
        await ExerciseCaptureAsync(new TimyUsbSource(sdkDirectory: Environment.GetEnvironmentVariable("OPENSKITIME_TIMY_SDK")),
            null, runningClock: true);
    }

    private async Task ExerciseCaptureAsync(ITimingSource device, SimulatorTimingSource? simulator, bool runningClock = false)
    {
        _allow = true;
        var list = await TimingStorageTests.SeedAsync(_workspace, Path.Combine(_root.FullName, "load.ost"), 5);
        var race = new { competition = list.Plan.Competition.ShortLabel };
        var observed = new ObservedDevice(device);
        var service = new CaptureService(_workspace, TimeProvider.System, (_, _) => observed);
        var connection = new TimingConnection(simulator is null ? TimingSourceType.TimyUsb : TimingSourceType.Simulator);
        var settings = new TimingRoleConfiguration([new(TimingRole.Start, connection, 0), new(TimingRole.Finish, connection, 1)]);
        _workspace.Session.TimingVisible = true;
        await service.OpenRunAsync(list, true, true);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        var ct = limit.Token;
        const int pulses = 240;
        static bool Live(TimingObservation signal) => signal is
            { Kind: ObservationKind.Impulse, Memory: null, Channel: 0 or 1 };
        async Task FeedAsync()
        {
            if (simulator is null) { return; }
            for (var i = 0; i < pulses; i++)
            {
                await simulator.PulseAsync(i % 2, TimeSpan.FromHours(12).Ticks + i * TimeSpan.TicksPerSecond);
                await Task.Delay(2, ct);
            }
        }

        async Task PrintAsync()
        {
            var pdf = await new PdfReportSourceBuilder(new AlgeDecoderFactory()).BuildAsync(_workspace, list.Plan.CompetitionId, ct);
            var report = ReportCatalog.GetAvailableReports(pdf).Single(x => x.Type == PdfReportType.CompetitionEntries);
            var outcome = await new ReportGenerationService(new QuestPdfRenderer()).GenerateAsync(pdf, report,
                _ => Task.CompletedTask, TimingRulesTests.At);
            Assert.True(outcome.Success);
        }

        async Task ClientsAsync(int round)
        {
            // Leave a second client idle before the handshake.
            await using var slow = new NamedPipeClientStream(".", _host.Record.Pipe, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await slow.ConnectAsync(5000, ct);
            var read = Send("timing.state");
            await Change("competitions.save", new
            {
                request_id = Guid.NewGuid(), basis = await Basis("competitions.show", race),
                race.competition, course = $"Synthetic slope {round}"
            });
            // Both the edit and incoming impulses can invalidate a read. Never repeat the write.
            var result = await read;
            for (var attempt = 0; result.Error?.Code == ControlErrors.Conflict && attempt < 10; attempt++)
            {
                await Task.Delay(50, ct);
                result = await Send("timing.state");
            }
            if (simulator is not null && result.Error?.Code == ControlErrors.Conflict)
            {
                // Every retry can overlap the burst. Require a consistent read once the last
                // simulated impulse is visible, while the run is still active.
                await TimingStorageTests.UntilAsync(() => _workspace.Timing!.Snapshot!.Observations.Count == pulses);
                result = await Send("timing.state");
            }
            Assert.Null(result.Error);
            Assert.True(result.Result!.Value.GetProperty("context").GetProperty("active").GetBoolean());
        }

        try
        {
            Assert.True((await service.StartAsync(list.Id, TimingRulesTests.Date, new(settings), true)).Started);
            var started = Stopwatch.GetTimestamp();
            var feed = FeedAsync();
            for (var round = 1; ; round++)
            {
                var path = Path.Combine(_root.FullName, $"backup-{round}.ost");
                await Task.WhenAll(ClientsAsync(round), _workspace.BackupAsync(path, ct), PrintAsync());
                Assert.True(File.Exists(path));
                File.Delete(path);
                if (simulator is not null) { break; }
                if (runningClock ? Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(130)
                    : _workspace.Timing!.Snapshot!.Observations.Count(x => Live(x.Observation)) >= 30) { break; }
                await Task.Delay(1000, ct);
            }
            await feed;
        }
        finally
        {
            // A burst can take longer than one 15-second close attempt on a slow disk. Keep the
            // original capture open and retry only the close while durable writes are advancing.
            var timing = _workspace.Timing!;
            for (var attempt = 1; ; attempt++)
            {
                var before = timing.SavedPackets;
                try { await service.StopForCloseAsync(); break; }
                catch (SeriesFileException ex) when (attempt < 5 && !ct.IsCancellationRequested &&
                    timing.IsStopping && timing.Fault is null && timing.SavedPackets > before &&
                    ex.Message == "Received times are still being saved. Keep the file open.") { }
            }
        }

        Assert.False(_workspace.Timing!.IsActive);
        Assert.Equal(0, _workspace.Timing.Pending);
        var saved = await _workspace.ReadTimingAsync(list.Id);
        Assert.True(Assert.Single(saved.Sessions).CleanStop);
        var journal = new Queue<RawTimingPacket>(saved.Packets.OrderBy(x => x.Sequence));
        foreach (var before in observed.Packets)
        {
            if (journal.TryPeek(out var after) && before.Bytes.AsSpan().SequenceEqual(after.Bytes)
                && before.Protocol == after.Protocol && before.Source == after.Source && before.Stream == after.Stream)
            { journal.Dequeue(); }
            else { Assert.NotNull(before.TimyDisplay); }
        }
        Assert.Empty(journal);
        if (runningClock)
        {
            // Time-of-day messages are intentionally absent from the race result projection.
            // Check every incoming SDK event before redundant displays are separated.
            var factory = new AlgeDecoderFactory();
            var session = Assert.Single(saved.Sessions);
            var clocks = observed.Packets.Select((x, i) => new RawTimingPacket(session.Id, i + 1,
                    x.ReceivedAt!.Value, x.Protocol, x.Source, x.Stream, x.Bytes))
                .GroupBy(x => (x.Protocol, x.Source, x.Stream))
                .SelectMany(group =>
                {
                    var decoder = factory.Create(session, group.Key.Protocol, group.Key.Source, group.Key.Stream);
                    var decoded = group.SelectMany(decoder.Feed).ToList();
                    decoded.AddRange(decoder.Complete());
                    return decoded;
                })
                .Where(x => x.Kind == ObservationKind.Information && x.DeviceTicks.HasValue)
                .OrderBy(x => x.PacketSequence).Select(x => x.DeviceTicks!.Value).ToArray();
            Assert.True(session.Options.CheckInterruptedDisplay);
            Assert.True(saved.Packets.Count < observed.Packets.Count, "No steady USB display sequence was reduced.");
            Assert.True(clocks.Length >= 120, $"Only {clocks.Length} running clock readings received.");
            for (var i = 1; i < clocks.Length; i++)
            { Assert.Equal(TimeSpan.TicksPerSecond, clocks[i] - clocks[i - 1]); }
            return;
        }
        var impulses = TimingReplay.Restore(saved, new AlgeDecoderFactory()).Observations
            .Select(x => x.Observation).Where(Live).ToArray();
        if (simulator is not null)
        {
            Assert.Equal(pulses, impulses.Length);
            for (var index = 0; index < pulses; index++)
            {
                Assert.Equal(index % 2, impulses[index].Channel);
                Assert.Equal(TimingRulesTests.Date.ToDateTime(new(12, 0)).Ticks + index * TimeSpan.TicksPerSecond, impulses[index].DeviceTicks);
            }
        }
        else
        {
            Assert.True(impulses.Length >= 30);
            // A gap would mean that a signal recorded on the device never reached the SDK.
            var numbers = impulses.OrderBy(x => x.PacketSequence).Select(x => x.RecordNumber).ToArray();
            Assert.All(numbers, number => Assert.NotNull(number));
            for (var i = 1; i < numbers.Length; i++)
            { Assert.True(numbers[i] == numbers[i - 1] + 1 || (numbers[i - 1] == 9999 && numbers[i] is 0 or 1)); }
        }
    }

    private sealed class ObservedDevice(ITimingSource source) : ITimingSource, IOrderedTimingSource
    {
        public bool ProvidesTimyDisplays => source.ProvidesTimyDisplays;
        public List<TransportPacket> Packets { get; } = [];

        public Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct) =>
            source.ReceiveAsync(packet =>
            {
                Packets.Add(packet with { Bytes = packet.Bytes.ToArray() });
                return receive(packet);
            }, status, ct);

        public Task DeliverReceivedAsync(CancellationToken ct) => source is IOrderedTimingSource ordered
            ? ordered.DeliverReceivedAsync(ct) : Task.CompletedTask;

        public ValueTask DisposeAsync() => source.DisposeAsync();
    }
}
