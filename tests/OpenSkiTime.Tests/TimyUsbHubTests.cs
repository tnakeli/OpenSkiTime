using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Timing;
using OpenSkiTime.TimyUsbHost;
using Xunit;

namespace OpenSkiTime.Tests;

// ALGE's library opens every connected Timy, so one host process serves all Timy USB sources of the application. These
// tests replace the host process with a scripted one; IDs are synthetic Windows instance IDs.
public sealed class TimyUsbHubTests : IDisposable
{
    private const string TimyA = @"USB\VID_0C4A&PID_0889\SYNTHETIC&0&11";
    private const string TimyB = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&13";
    private readonly string _library = Path.Combine(Path.GetTempPath(), "openskitime-timy-hub", Guid.NewGuid().ToString("N"));
    private readonly List<FakeHost> _hosts = [];

    public TimyUsbHubTests()
    {
        Directory.CreateDirectory(_library);
        // A placeholder, not ALGE's library: the scripted host never loads it.
        File.WriteAllText(Path.Combine(_library, "AlgeTimyUsb.dll"), "placeholder");
    }

    public void Dispose() => Directory.Delete(_library, recursive: true);

    private TimyUsbHubs Hubs(Func<FakeHost, Task>? stop = null, Action<FakeHost>? started = null, TimeProvider? time = null, int backlog = TimyUsbHubs.DefaultBacklog,
        TimeSpan? joinTimeout = null, TimeSpan? livenessInterval = null)
        => new(_ =>
        {
            var host = new FakeHost(stop);
            started?.Invoke(host);
            lock (_hosts) { _hosts.Add(host); }
            return host;
        }, time, backlog, joinTimeout, livenessInterval ?? TimeSpan.FromHours(1));

    [Fact]
    public async Task PrimaryAndBClockOnTwoTimysShareOneHostAndReceiveOnlyTheirOwnTimy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        // Status names a Timy as the Settings list does.
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library,
            describe: id => id == TimyA ? "Timy · port 11, hub 2" : TimyUsbIds.FallbackLabel(id)));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB.ToLowerInvariant(), _library)); // Windows IDs are case-insensitive
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyB, "Connected"); host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r")); host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.1236 00\r"));
        host.Emit("T", TimyA, Chunk(" 0002 C1 10:00:31.0000 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 2); await b.UntilAsync(() => b.Texts.Count == 1);
        await a.StopAsync(); await b.StopAsync();

        Assert.Equal([" 0001 C0 10:00:00.1234 00\r", " 0002 C1 10:00:31.0000 00\r"], a.Texts);
        Assert.Equal([" 0001 C0 10:00:00.1236 00\r"], b.Texts);
        Assert.All(a.Packets, x => Assert.Equal("Timy:" + TimyA, x.Source));
        Assert.All(b.Packets, x => Assert.Equal("Timy:" + TimyB, x.Source));
        Assert.Contains("Connected · Timy · port 11, hub 2", a.Statuses);
        Assert.Contains(a.Statuses, x => x.StartsWith("Timy SYNTHETIC&0&13 detected; waiting for Timy · port 11, hub 2", StringComparison.Ordinal));
        await EventuallyAsync(() => host.Stopped); // after the last source left
        Assert.Single(_hosts);
    }

    // Hand Start and Hand Finish may be two channels of one Timy, each with a capture of its own.
    [Fact]
    public async Task TwoSourcesOfOneTimyBothReceiveAllItsInput()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 1); await b.UntilAsync(() => b.Texts.Count == 1);
        await a.StopAsync(); // the other one keeps receiving
        host.Emit("T", TimyA, Chunk(" 0002 C1 10:00:31.0000 00\r"));
        await b.UntilAsync(() => b.Texts.Count == 2); await b.StopAsync();
        Assert.Equal([" 0001 C0 10:00:00.1234 00\r"], a.Texts);
        Assert.Equal([" 0001 C0 10:00:00.1234 00\r", " 0002 C1 10:00:31.0000 00\r"], b.Texts);
        await EventuallyAsync(() => host.Stopped);
    }

    [Fact]
    public async Task ASourceJoiningLaterSeesTheTimysAlreadyConnected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy SYNTHETIC&0&11"));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library));
        await b.UntilAsync(() => b.Statuses.Contains("Connected · Timy SYNTHETIC&0&13"));
        host.Emit("T", TimyB, Chunk(" 0001 C1 10:00:01.0000 00\r"));
        await b.UntilAsync(() => b.Texts.Count == 1);
        await b.StopAsync();
        Assert.False(host.Stopped); // primary timing still receives
        host.Emit("T", TimyA, Chunk(" 0002 C0 10:00:02.0000 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 1);
        await a.StopAsync();
        await EventuallyAsync(() => host.Stopped);
        Assert.DoesNotContain(a.Packets, x => x.Source != "Timy:" + TimyA);
    }

    [Fact]
    public async Task StoppingDeliversEverythingTheHostReceivedBeforeTheStop()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy SYNTHETIC&0&11"));
        // Input still on its way when capture stops is written before the host answers the flush.
        host.BeforeFlush = () => host.Emit("T", TimyA, Chunk(" 0003 C1 10:00:05.0000 00\r"));
        await a.StopAsync();
        Assert.Equal([" 0003 C1 10:00:05.0000 00\r"], a.Texts);
        Assert.DoesNotContain(a.Packets, x => x.Protocol == "transport-status");
    }

    [Fact]
    public async Task AHostThatDoesNotConfirmTheLastInputLeavesANoticeForReview()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library, flushTimeout: TimeSpan.FromMilliseconds(50)));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.AnswerFlush = false;
        host.Emit("C", TimyA, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy SYNTHETIC&0&11"));
        await a.StopAsync();
        var notice = Assert.Single(a.Packets, x => x.Protocol == "transport-status");
        Assert.Equal("shutdown", notice.Stream);
        Assert.Contains("device memory", Encoding.UTF8.GetString(notice.Bytes), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewHostStartsOnlyAfterThePreviousOneHasReleasedTheTimys()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hubs = Hubs(_ => release.Task);
        using var first = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await first.StartedAsync();
        var stopping = first.StopAsync();
        await EventuallyAsync(() => _hosts[0].StopRequested);
        using var second = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.Single(_hosts); // the first host is still exiting and holds the devices
        Assert.False(stopping.IsCompleted); // the last source returns only after its host has released the Timys
        release.SetResult();
        await stopping;
        await second.StartedAsync();
        Assert.Equal(2, _hosts.Count);
        await second.StopAsync();
    }

    [Fact]
    public async Task AHostFailureReachesEverySource()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library));
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("E", "", "Timy USB host failed (FileLoadException).");
        host.End();
        Assert.Contains("FileLoadException", (await Assert.ThrowsAsync<IOException>(() => a.Task)).Message, StringComparison.Ordinal);
        Assert.Contains("FileLoadException", (await Assert.ThrowsAsync<IOException>(() => b.Task)).Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InputTheHostSendsRightAwayReachesTheFirstSource()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        // The host's first lines are already waiting when the shared host starts; none may pass before the first source joins.
        for (var i = 0; i < 200; i++)
        {
            var hubs = Hubs(started: host => { host.Emit("C", TimyA, "Connected"); host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r")); });
            using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
            await a.UntilAsync(() => a.Texts.Count == 1);
            await a.StopAsync();
        }
    }

    [Fact]
    public async Task SlowStorageNeverLosesInputQueuedBeforeTheStop()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        var first = true;
        // The first impulse takes far longer to store than the host takes to answer the stop.
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library, flushTimeout: TimeSpan.FromMilliseconds(50)),
            async packet => { if (packet.Protocol.StartsWith("alge-timy-sdk/v1", StringComparison.Ordinal) && first) { first = false; await Task.Delay(400); } });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r")); host.Emit("T", TimyA, Chunk(" 0002 C1 10:00:31.0000 00\r"));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        await a.StopAsync();
        Assert.Equal([" 0001 C0 10:00:00.1234 00\r", " 0002 C1 10:00:31.0000 00\r"], a.Texts);
        Assert.DoesNotContain(a.Packets, x => x.Protocol == "transport-status");
    }

    [Fact]
    public async Task InputAfterTheStopIsNotPartOfTheStoppedCaptureEvenWhileStorageIsBusy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        var storing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library),
            async packet => { if (packet.Protocol.StartsWith("alge-timy-sdk/v1", StringComparison.Ordinal)) { storing.TrySetResult(); await release.Task; } });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnFlush = _ => answered.TrySetResult();
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        await storing.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        a.Cancel(); // capture stops while the first impulse is still being stored
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        host.Emit("T", TimyA, Chunk(" 0002 C1 10:00:31.0000 00\r")); // after the stop
        release.SetResult();
        await a.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal([" 0001 C0 10:00:00.1234 00\r"], a.Texts);
    }

    [Fact]
    public async Task AHostThatEndsBeforeConfirmingTheStopLeavesANoticeForReview()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.AnswerFlush = false;
        host.OnFlush = _ => host.End(); // the helper's output closes after FLUSH, without the answer
        host.Emit("C", TimyA, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy SYNTHETIC&0&11"));
        await a.StopAsync();
        var notice = Assert.Single(a.Packets, x => x.Protocol == "transport-status");
        Assert.Equal("shutdown", notice.Stream);
    }

    [Fact]
    public async Task ImpulsesKeepTheInstantTheHostDeliveredThem()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var time = new SteppedTime();
        var hubs = Hubs(time: time);
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library), async _ => { time.Advance(TimeSpan.FromSeconds(1)); await Task.Yield(); });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        var read = time.GetUtcNow();
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 1);
        await a.StopAsync();
        // Storage took a second; the packet keeps the instant the host line was read.
        Assert.Equal(read, Assert.Single(a.Packets, x => x.Protocol == "alge-timy-sdk/v1").ReceivedAt);
    }

    [Fact]
    public async Task ABacklogBeyondTheBufferFailsOnlyThatSourceAndNeverSilently()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(backlog: 8);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library),
            async packet => { if (packet.Protocol.StartsWith("alge-timy-sdk/v1", StringComparison.Ordinal)) { await release.Task; } }); // B's storage has stalled
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected");
        for (var i = 0; i < 20; i++)
        {
            host.Emit("T", TimyB, Chunk($" {i:0000} C0 10:00:00.0000 00\r")); host.Emit("T", TimyA, Chunk($" {i:0000} C1 10:00:00.0000 00\r"));
            await a.UntilAsync(() => a.Texts.Count == i + 1); // primary timing is not held up by the B Clock
        }
        release.SetResult();
        var failure = await Assert.ThrowsAsync<IOException>(() => b.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("buffer", failure.Message, StringComparison.Ordinal);
        Assert.NotEmpty(b.Texts); // what was buffered is still delivered before the failure
        await a.StopAsync();
    }

    [Fact]
    public void ImpulsesCarryTheInstantTheHelperReceivedThemNotWhenTheLineWasRead()
    {
        var helper = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);
        var read = helper.AddSeconds(5); // the line waited in the output pipe
        var line = TimyHostLine.Parse("T\t" + TimyA + "\t" + helper.UtcTicks + "\tQUJD", read)!;
        Assert.Equal((TimyA, "QUJD", helper), (line.Id, line.Text, line.ReceivedAt));
        Assert.Equal(helper, TimyHostLine.Parse("C\t" + TimyA + "\t" + helper.UtcTicks + "\tConnected", read)!.ReceivedAt);
        Assert.Equal("Connected", TimyHostLine.Parse("C\t" + TimyA + "\t" + helper.UtcTicks + "\tConnected", read)!.Text);
        // Without a helper instant (status, flush answer, an older helper) the read instant counts.
        Assert.Equal(read, TimyHostLine.Parse("T\t" + TimyA + "\tQUJD", read)!.ReceivedAt);
        Assert.Equal(("1 2", read), TimyHostLine.Parse("F\t\t1 2", read) is { } f ? (f.Text, f.ReceivedAt) : default);
    }

    [Fact]
    public async Task AStoppingSourceWithAFullBufferDoesNotTakeDownTheOtherTimys()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(backlog: 4);
        var storing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library, flushTimeout: TimeSpan.FromMilliseconds(200)),
            async packet => { if (packet.Protocol.StartsWith("alge-timy-sdk/v1", StringComparison.Ordinal)) { storing.TrySetResult(); await release.Task; } });
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected");
        host.Emit("T", TimyB, Chunk(" 0000 C0 10:00:00.0000 00\r"));
        await storing.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        for (var i = 1; i <= 4; i++) { host.Emit("T", TimyB, Chunk($" {i:0000} C0 10:00:00.0000 00\r")); } // B's buffer is now full
        await Task.Delay(100, TestContext.Current.CancellationToken);
        b.Cancel(); // the stop answer arrives while B's buffer is full
        await Task.Delay(400, TestContext.Current.CancellationToken); // past B's answer timeout
        release.SetResult();
        await b.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(5, b.Texts.Count);
        Assert.DoesNotContain(b.Packets, x => x.Protocol == "transport-status"); // the helper did confirm
        host.Emit("T", TimyA, Chunk(" 0001 C1 10:00:31.0000 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 1); // primary timing keeps its helper
        Assert.False(a.Task.IsCompleted);
        Assert.Single(_hosts);
        await a.StopAsync();
    }

    [Fact]
    public async Task AnOldLibraryOrAnOldSavedChoiceIsExplainedNotBlamedOnTheUsbPort()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        using var b = new Receiver(new TimyUsbSource(hubs, "1", _library));
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", "1", "Connected"); // a library without instance IDs numbers its connections
        host.Emit("T", "1", Chunk(" 0001 C0 10:00:00.1234 00\r"));
        await a.UntilAsync(() => a.Statuses.Any(x => x.Contains("does not report USB ports", StringComparison.Ordinal)));
        host.Emit("C", TimyB, "Connected");
        await b.UntilAsync(() => b.Statuses.Any(x => x.Contains("old connection number", StringComparison.Ordinal)));
        await a.StopAsync(); await b.StopAsync();
        // A connection number names no device: even when it matches, it never receives (it may be another Timy).
        Assert.Empty(b.Texts);
        Assert.DoesNotContain(b.Statuses, x => x.StartsWith("Connected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AnotherSourcesStopAnswerTakesNoRoomInAFullBuffer()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(backlog: 4);
        var storing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library),
            async packet => { if (packet.Protocol.StartsWith("alge-timy-sdk/v1", StringComparison.Ordinal)) { storing.TrySetResult(); await release.Task; } });
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library));
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected");
        host.Emit("T", TimyA, Chunk(" 0000 C0 10:00:00.0000 00\r"));
        await storing.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        for (var i = 1; i <= 4; i++) { host.Emit("T", TimyA, Chunk($" {i:0000} C0 10:00:00.0000 00\r")); } // A's buffer is full
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await b.StopAsync(); // B's stop answer passes A by
        release.SetResult();
        await a.UntilAsync(() => a.Texts.Count == 5);
        Assert.False(a.Task.IsCompleted);
        await a.StopAsync();
    }

    [Fact]
    public async Task ASourceJoiningLaterStartsAtItsPlaceInTheHelperOutputNotByClock()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy SYNTHETIC&0&11"));
        var future = DateTimeOffset.UtcNow.AddHours(1).UtcTicks; // a clock that later moves back: no effect
        host.Emit("T", TimyB, future + "\t" + Chunk(" 0001 C0 09:00:00.0000 00\r")); // already in the helper's output
        host.Emit("T", TimyB, future + "\t" + Chunk(" c 0001 C0 09:00:")); // a line (a correction) still going on
        host.Emit("D", TimyA, "Disconnected"); host.Emit("C", TimyA, "Connected"); // A's reconnect before the join
        using var report = new Receiver(new TimyUsbSource(hubs, TimyB, _library));
        using var other = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await report.StartedAsync(); await other.StartedAsync();
        // The rest of that line and, in the same USB packet, a new impulse; then another.
        host.Emit("T", TimyB, DateTimeOffset.UtcNow.AddHours(-1).UtcTicks + "\t" + Chunk("02.1234 00\r 0002 C0 10:00:00.0000 00\r"));
        host.Emit("T", TimyB, Chunk(" 0003 C0 10:00:01.0000 00\r"));
        await report.UntilAsync(() => report.Texts.Count == 2);
        await report.StopAsync(); await other.StopAsync(); await a.StopAsync();
        // Nothing from before the join; the SDK envelopes are kept unchanged and marked as joined mid-line.
        var packets = report.Packets.Where(x => x.Protocol != "transport-status").ToArray();
        // Only until the joined line has ended at a line end: then plain input, so a new decoder (after a run change)
        // never takes a later complete line for the rest of one.
        Assert.Equal([AlgeDecoderFactory.TimySdkJoinedMidLine, "alge-timy-sdk/v1"], packets.Select(x => x.Protocol));
        var session = TimingRulesTests.Session(TimingRulesTests.List());
        // One decoder for the stream, as capture and replay key it.
        var decoder = new AlgeDecoderFactory().Create(session, TimingProtocols.DecoderProtocol(packets[0].Protocol), packets[0].Source, packets[0].Stream);
        var observations = packets.Select((x, i) => new RawTimingPacket(session.Id, i + 1, x.ReceivedAt!.Value, x.Protocol, x.Source, x.Stream, x.Bytes))
            .SelectMany(decoder.Feed).ToArray();
        // The remainder of the correction line is kept for review, never an impulse; the new impulses are timed.
        Assert.Equal([ObservationKind.Invalid, ObservationKind.Impulse, ObservationKind.Impulse], observations.Select(x => x.Kind));
        Assert.Equal(["10:00:00.0000000", "10:00:01.0000000"], observations.Skip(1).Select(x => TimingTime.FormatTimeOfDay(x.DeviceTicks)));
        // A disconnect from before the join is no interruption of the later capture.
        Assert.DoesNotContain(other.Packets, x => x.Protocol == "transport-status");
        Assert.Contains("Connected · Timy SYNTHETIC&0&11", other.Statuses);
    }

    [Fact]
    public async Task AHelperThatDoesNotMarkALaterJoinIsReplacedForEverySource()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(joinTimeout: TimeSpan.FromMilliseconds(100));
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.AnswerFlush = false; // hung
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library));
        // Neither waits silently: both fail with an interruption, and their live retry starts a new helper.
        Assert.Contains("stopped responding", (await Assert.ThrowsAsync<IOException>(() => b.Task.WaitAsync(TimeSpan.FromSeconds(10)))).Message, StringComparison.Ordinal);
        Assert.Contains("stopped responding", (await Assert.ThrowsAsync<IOException>(() => a.Task.WaitAsync(TimeSpan.FromSeconds(10)))).Message, StringComparison.Ordinal);
        await EventuallyAsync(() => host.Stopped);
    }

    [Fact]
    public async Task ALaterSourceJoinsTheRunningHelperWhateverLibraryFolderItResolves()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var other = Path.Combine(_library, "preferred");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "AlgeTimyUsb.dll"), "synthetic");
        // Downloaded and not yet unblocked: checked only when a helper starts, so it does not stop a source joining.
        File.WriteAllText(Path.Combine(other, "AlgeTimyUsb.dll") + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, other)); // a library added meanwhile
        await b.StartedAsync();
        var host = Assert.Single(_hosts); // the helper that holds the Timys serves both
        host.Emit("C", TimyB, "Connected");
        host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.0000 00\r"));
        await b.UntilAsync(() => b.Texts.Count == 1);
        Assert.DoesNotContain(b.Statuses, x => x.Contains("Windows blocks", StringComparison.Ordinal));
        await b.StopAsync(); await a.StopAsync();
    }

    [Fact]
    public async Task AnotherTimyReconnectingDoesNotOverflowAFullBuffer()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(backlog: 4);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library), async packet =>
        {
            if (packet.Protocol.StartsWith("alge-timy-sdk/v1", StringComparison.Ordinal)) { stalled.TrySetResult(); await release.Task; } // A's storage has stalled
        });
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library));
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected");
        await a.UntilAsync(() => a.Statuses.Any(x => x.StartsWith("Connected", StringComparison.Ordinal))); // A's own connection is no longer waiting
        // One impulse is with storage, three wait: one slot of A's backlog is left.
        for (var i = 0; i < 4; i++) { host.Emit("T", TimyA, Chunk($" {i:0000} C0 10:00:00.0000 00\r")); }
        await stalled.Task.WaitAsync(TimeSpan.FromSeconds(10));
        // The B Clock Timy is unplugged and plugged in again, many times, while A's buffer is full.
        for (var i = 0; i < 10; i++)
        {
            host.Emit("D", TimyB, "Disconnected"); host.Emit("C", TimyB, "Connected");
            await b.UntilAsync(() => b.Statuses.Count(x => x.StartsWith("Connected", StringComparison.Ordinal)) == i + 2);
        }
        host.Emit("T", TimyB, Chunk(" 0001 C1 10:00:01.0000 00\r"));
        await b.UntilAsync(() => b.Texts.Count == 1);
        host.Emit("T", TimyA, Chunk(" 0004 C0 10:00:00.0000 00\r")); // the last slot is still A's
        release.SetResult();
        await a.UntilAsync(() => a.Texts.Count == 5);
        Assert.False(a.Task.IsCompleted); // primary capture is still receiving
        await a.StopAsync(); await b.StopAsync();
    }

    [Fact]
    public async Task AHelperThatHangsWhileTimysAreQuietIsDetected()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(livenessInterval: TimeSpan.FromMilliseconds(100));
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        await Task.Delay(400, TestContext.Current.CancellationToken);
        Assert.False(a.Task.IsCompleted); // a quiet Timy: the helper answers, nothing happens
        host.AnswerFlush = false; // the helper hangs without exiting
        Assert.Contains("stopped responding", (await Assert.ThrowsAsync<IOException>(() => a.Task.WaitAsync(TimeSpan.FromSeconds(10)))).Message, StringComparison.Ordinal);
        await EventuallyAsync(() => host.Stopped);
    }

    [Fact]
    public async Task DeliveringReceivedInputWaitsForEverythingTheHelperHadReceived()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        var source = new TimyUsbSource(hubs, TimyA, _library);
        using var a = new Receiver(source, async packet => { if (packet.Protocol.StartsWith("alge-timy", StringComparison.Ordinal)) { await Task.Delay(150); } });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.0000 00\r"));
        host.Emit("T", TimyA, Chunk(" 0002 C1 10:00:31.0000 00\r"));
        await source.DeliverReceivedAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(2, a.Texts.Count);
        await a.StopAsync();
    }

    [Fact]
    public async Task DeliveringReceivedInputAfterTheHelperEndedWaitsForTheLinesAlreadyHere()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        var source = new TimyUsbSource(hubs, TimyA, _library);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(source, async packet => { if (packet.Protocol.StartsWith("alge-timy", StringComparison.Ordinal)) { await release.Task; } });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.0000 00\r"));
        host.Emit("T", TimyA, Chunk(" 0002 C1 10:00:31.0000 00\r"));
        host.End(); // the helper exits while both lines wait for storage
        await EventuallyAsync(() => host.Stopped);
        var delivered = source.DeliverReceivedAsync(TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(delivered.IsCompleted); // not before the lines already received are passed on
        release.SetResult();
        // The helper ended without answering: the lines are passed on, and the run change fails rather than going on as if
        // the input were whole.
        await Assert.ThrowsAsync<IOException>(() => delivered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        Assert.Equal(2, a.Texts.Count);
        await Assert.ThrowsAsync<IOException>(() => a.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task DeliveringReceivedInputWithAFullBufferIsNoOverflow()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(backlog: 4);
        var source = new TimyUsbSource(hubs, TimyA, _library);
        var storing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(source, async packet => { if (packet.Protocol.StartsWith("alge-timy", StringComparison.Ordinal)) { storing.TrySetResult(); await release.Task; } });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0000 C0 10:00:00.0000 00\r"));
        await storing.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        for (var i = 1; i <= 4; i++) { host.Emit("T", TimyA, Chunk($" {i:0000} C0 10:00:00.0000 00\r")); } // the backlog is full
        await Task.Delay(100, TestContext.Current.CancellationToken);
        var delivered = source.DeliverReceivedAsync(TestContext.Current.CancellationToken);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        release.SetResult();
        await delivered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(5, a.Texts.Count);
        Assert.False(a.Task.IsCompleted); // the barrier answer did not overflow the buffer
        await a.StopAsync();
    }

    [Fact]
    public void ARejectedSdkChunkEndsAJoinedLineForFramingAsTheDecoderDoes()
    {
        var invalid = Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"sdkBytes\":\"\",\"sdkTextUtf8\":\"" + Convert.ToBase64String(Encoding.UTF8.GetBytes("\u00e4 12:00\n")) + "\"}"));
        Assert.True(TimyUsbIds.EndsLine(invalid));
        Assert.False(TimyUsbIds.EndsInsideLine(invalid));
        var session = TimingRulesTests.Session(TimingRulesTests.List());
        var decoder = new AlgeDecoderFactory().Create(session, "alge-timy-sdk/v1", "Timy:1", "1");
        RawTimingPacket Packet(long sequence, string protocol, string capture) =>
            new(session.Id, sequence, TimingRulesTests.At, protocol, "Timy:1", "1", Convert.FromBase64String(capture));
        var observations = new[]
        {
            Packet(1, AlgeDecoderFactory.TimySdkJoinedMidLine, Chunk("02.12")), // the rest of a line begun before the join
            Packet(2, AlgeDecoderFactory.TimySdkJoinedMidLine, invalid), // rejected: the decoder ends the line here
            Packet(3, "alge-timy-sdk/v1", Chunk(" 0002 C0 10:00:00.0000 00\r")),
        }.SelectMany(decoder.Feed).ToArray();
        Assert.Equal(ObservationKind.Impulse, observations[^1].Kind); // the next valid impulse is timed
    }

    [Fact]
    public async Task AnImpulseBehindAWaitingBarrierAnswerTakesTheLastSlot()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(backlog: 4);
        var source = new TimyUsbSource(hubs, TimyA, _library);
        var storing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(source, async packet => { if (packet.Protocol.StartsWith("alge-timy", StringComparison.Ordinal)) { storing.TrySetResult(); await release.Task; } });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0000 C0 10:00:00.0000 00\r"));
        await storing.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        for (var i = 1; i <= 3; i++) { host.Emit("T", TimyA, Chunk($" {i:0000} C0 10:00:00.0000 00\r")); } // one slot is left
        var delivered = source.DeliverReceivedAsync(TestContext.Current.CancellationToken); // a run change: its answer waits in the queue
        await Task.Delay(100, TestContext.Current.CancellationToken);
        host.Emit("T", TimyA, Chunk(" 0004 C0 10:00:00.0000 00\r")); // the last slot is this impulse's
        await Task.Delay(100, TestContext.Current.CancellationToken);
        release.SetResult();
        await delivered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await a.UntilAsync(() => a.Texts.Count == 5);
        Assert.False(a.Task.IsCompleted);
        await a.StopAsync();
    }

    [Fact]
    public async Task ARunChangeWaitingWhenTheHelperFailsFailsAndTheInterruptionIsRecordedFirst()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        var source = new TimyUsbSource(hubs, TimyA, _library, retry: true, retryDelay: TimeSpan.FromHours(1));
        var storing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(source, async packet => { if (packet.Protocol.StartsWith("alge-timy", StringComparison.Ordinal)) { storing.TrySetResult(); await release.Task; } });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.0000 00\r"));
        await storing.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        host.AnswerFlush = false; // the helper fails before it answers
        var delivered = source.DeliverReceivedAsync(TestContext.Current.CancellationToken); // a run change waits for the helper
        host.Emit("T", TimyA, Chunk(" 0002 C0 10:00:01.0000 00\r"));
        host.Emit("E", "", "Timy USB host failed (synthetic).");
        host.End();
        await Task.Delay(100, TestContext.Current.CancellationToken);
        release.SetResult();
        // The change fails rather than overtaking the interruption: everything received first, then the record.
        await Assert.ThrowsAsync<IOException>(() => delivered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        await a.UntilAsync(() => a.Packets.Any(x => x.Stream == "failure"));
        Assert.Equal(2, a.Texts.Count);
        Assert.Equal("failure", a.Packets[^1].Stream);
        // Once the interruption is recorded, a run change no longer waits for this source.
        await source.DeliverReceivedAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        a.Cancel();
    }

    [Fact]
    public async Task ABarrierRequestedAfterAnInterruptionFailsWithIt()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        var subscription = await hubs.JoinAsync(_library, TimyA, TestContext.Current.CancellationToken);
        subscription.ReleaseBarriers(new IOException("interrupted (synthetic)"));
        subscription.ReleaseBarriers(); // the source's final cleanup does not turn it into success
        await Assert.ThrowsAsync<IOException>(() => subscription.RequestBarrier());
        await subscription.DisposeAsync();
    }

    [Fact]
    public async Task AutomaticSelectionBuffersOnlyTheChosenTimy()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs(backlog: 8);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var a = new Receiver(new TimyUsbSource(hubs, "", _library), async packet => { if (packet.Protocol.StartsWith("alge-timy-sdk/v1", StringComparison.Ordinal)) { await release.Task; } });
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected"); // automatic: Timy A, the first
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        for (var i = 0; i < 40; i++) { host.Emit("T", TimyB, Chunk($" {i:0000} C0 10:00:01.0000 00\r")); } // a burst from the other Timy
        host.Emit("T", TimyA, Chunk(" 0002 C1 10:00:31.0000 00\r"));
        await Task.Delay(100, TestContext.Current.CancellationToken);
        release.SetResult();
        await a.UntilAsync(() => a.Texts.Count == 2);
        await a.StopAsync();
        Assert.Equal([" 0001 C0 10:00:00.1234 00\r", " 0002 C1 10:00:31.0000 00\r"], a.Texts);
    }

    [Fact]
    public async Task AHelperThatStopsRespondingIsReplacedForEverySource()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        using var b = new Receiver(new TimyUsbSource(hubs, TimyB, _library, flushTimeout: TimeSpan.FromMilliseconds(50)));
        await a.StartedAsync(); await b.StartedAsync();
        var host = Assert.Single(_hosts);
        host.AnswerFlush = false; // hung
        await b.StopAsync();
        Assert.Contains(b.Packets, x => x.Stream == "shutdown");
        // Primary timing does not stay attached to the hung helper: it fails, and its live retry starts a new one.
        Assert.Contains("stopped responding", (await Assert.ThrowsAsync<IOException>(() => a.Task.WaitAsync(TimeSpan.FromSeconds(10)))).Message, StringComparison.Ordinal);
        await EventuallyAsync(() => host.Stopped);
        using var again = new Receiver(new TimyUsbSource(hubs, TimyA, _library));
        await again.StartedAsync();
        Assert.Equal(2, _hosts.Count);
        await again.StopAsync();
    }

    private sealed class SteppedTime : TimeProvider
    {
        private long _ticks = new DateTimeOffset(2026, 12, 13, 10, 0, 0, TimeSpan.Zero).UtcTicks;
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        public void Advance(TimeSpan by) => Interlocked.Add(ref _ticks, by.Ticks);
    }

    private const string SerialB = @"SN\TIMY3\9A848";

    [Fact]
    public async Task ATimyChosenBySerialNumberIsReceivedInAnyUsbPortFromItsFirstLine()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, SerialB, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("C", TimyB, "Connected");
        // Both send before they are named; only the chosen one's input counts, all of it and in order.
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.0000 00\r")); host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        host.Emit("N", TimyA, "123321");
        host.Emit("T", TimyB, Chunk("HW_SN: 00000009A848\r")); host.Emit("N", TimyB, "9A848");
        host.Emit("T", TimyA, Chunk(" 0002 C0 10:00:01.0000 00\r")); host.Emit("T", TimyB, Chunk(" 0002 C1 10:00:31.0000 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 3);
        Assert.Contains("Timy - HW_SN 123321 detected; waiting for Timy3 - HW_SN 9A848.", a.Statuses);
        Assert.Contains("Connected · Timy3 - HW_SN 9A848", a.Statuses);

        // The cable moves to another USB port: Windows gives the Timy another ID, and it is found again by its number.
        const string moved = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&21";
        host.Emit("D", TimyB, "Disconnected"); host.Emit("C", moved, "Connected");
        host.Emit("T", moved, Chunk(" 0003 C0 10:01:00.0000 00\r")); host.Emit("N", moved, "9A848");
        // Another Timy in the old port never takes its place.
        host.Emit("C", TimyB, "Connected"); host.Emit("N", TimyB, "777777"); host.Emit("T", TimyB, Chunk(" 0009 C0 10:01:01.0000 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 4);
        await a.StopAsync();
        Assert.Equal([" 0001 C0 10:00:00.1234 00\r", "HW_SN: 00000009A848\r", " 0002 C1 10:00:31.0000 00\r", " 0003 C0 10:01:00.0000 00\r"], a.Texts);
        Assert.All(a.Packets, x => Assert.Equal("Timy:" + SerialB, x.Source)); // one device in the journal, whatever its port
        Assert.Equal(["1", "1", "1", "disconnect", "2"], a.Packets.Select(x => x.Stream)); // and a new clock context after the interruption
    }

    [Fact]
    public async Task ATimyThatReportsItsNumberLateKeepsWhatItSentAndNeverCountsUntilThen()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, SerialB, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyB, "Connected"); host.Emit("N", TimyB, "");
        await a.UntilAsync(() => a.Statuses.Any(x => x.StartsWith("Timy SYNTHETIC&0&13 did not report its serial number; waiting for Timy3 - HW_SN 9A848.", StringComparison.Ordinal)));
        host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Empty(a.Texts);
        host.Emit("N", TimyB, "9A848");
        await a.UntilAsync(() => a.Texts.Count == 1);
        await a.StopAsync();
        Assert.Contains("Connected · Timy3 - HW_SN 9A848", a.Statuses);
    }

    [Fact]
    public async Task InputHeldTooLongForAnUnnamedTimyIsReportedAsIncomplete()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, SerialB, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyB, "Connected"); host.Emit("N", TimyB, "");
        for (var i = 0; i < TimyUsbSubscription.HeldLines + 1; i++) { host.Emit("T", TimyB, Chunk($" {i % 10000:0000} C0 10:00:00.1234 00\r")); }
        host.Emit("N", TimyB, "9A848");
        await a.UntilAsync(() => a.Texts.Count == TimyUsbSubscription.HeldLines);
        await a.StopAsync();
        Assert.Equal(" 0001 C0 10:00:00.1234 00\r", a.Texts[0]); // the oldest is the one left out
        Assert.Equal(("transport-status", "identification"), (a.Packets[0].Protocol, a.Packets[0].Stream));
        Assert.Equal(AlgeDecoderFactory.TimySdkJoinedMidLine, a.Packets[1].Protocol); // it may begin inside a line
    }

    [Fact]
    public async Task StoppingAndARunChangeWaitForATimyThatIsBeingAsked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        var source = new TimyUsbSource(hubs, SerialB, _library);
        using var a = new Receiver(source);
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        // Nothing sent, nothing to wait for: a Timy without a number, or none at all, never holds up a run change.
        host.Emit("C", TimyA, "Connected"); host.Emit("N", TimyA, ""); host.Emit("T", TimyA, Chunk("12:00:00.1\r"));
        host.Emit("C", TimyB, "Connected");
        await source.DeliverReceivedAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        var delivered = source.DeliverReceivedAsync(TestContext.Current.CancellationToken);
        a.Cancel();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(delivered.IsCompleted || a.Task.IsCompleted);
        host.Emit("N", TimyB, "9A848");
        await delivered.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await a.StopAsync();
        Assert.Equal([" 0001 C0 10:00:00.1234 00\r"], a.Texts);
        Assert.DoesNotContain(a.Packets, x => x.Stream == "shutdown");
    }

    [Fact]
    public async Task InputAfterAStopOrARunChangeStaysBehindItWhileATimyIsBeingAsked()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        foreach (var stop in new[] { true, false })
        {
            var hubs = Hubs();
            var source = new TimyUsbSource(hubs, SerialB, _library);
            var second = new TaskCompletionSource();
            using var a = new Receiver(source, async packet =>
            { if (Encoding.UTF8.GetString(packet.Bytes).Contains(Convert.ToBase64String(" 0002 C1 10:00:31.0000 00\r"u8), StringComparison.Ordinal)) { await second.Task; } });
            await a.StartedAsync();
            var host = _hosts[^1];
            host.Emit("C", TimyB, "Connected"); host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.1234 00\r"));
            // The next impulse and the Timy's number both come after the answer.
            host.AnswerFlush = false;
            host.OnFlush = token =>
            {
                host.OnFlush = null; host.AnswerFlush = true;
                host.Emit("F", "", token); host.Emit("T", TimyB, Chunk(" 0002 C1 10:00:31.0000 00\r")); host.Emit("N", TimyB, "9A848");
            };
            if (stop) { await a.StopAsync(); }
            else { await source.DeliverReceivedAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); }
            Assert.Equal([" 0001 C0 10:00:00.1234 00\r"], a.Texts);
            Assert.DoesNotContain(a.Packets, x => x.Stream == "shutdown");
            second.SetResult();
            if (stop) { continue; }
            await a.UntilAsync(() => a.Texts.Count == 2);
            await a.StopAsync();
        }
    }

    [Fact]
    public async Task AHelperThatEndsWhileATimyIsBeingAskedLeavesANoticeOfMissingInput()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, SerialB, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyB, "Connected"); host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        host.AnswerFlush = false;
        host.OnFlush = token => { host.OnFlush = null; host.Emit("F", "", token); host.End(); };
        await a.StopAsync();
        Assert.Equal("shutdown", Assert.Single(a.Packets).Stream);
    }

    [Fact]
    public async Task ASecondTimyWithTheChosenNumberIsReported()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, SerialB, _library));
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        const string twin = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&21";
        host.Emit("C", TimyB, "Connected"); host.Emit("N", TimyB, "9A848"); host.Emit("C", twin, "Connected"); host.Emit("N", twin, "9A848");
        await a.UntilAsync(() => a.Statuses.Any(x => x.StartsWith("Connected · Timy3 - HW_SN 9A848 · WARNING: another connected Timy reports the same number.", StringComparison.Ordinal)));
        host.Emit("T", twin, Chunk(" 0009 C0 10:00:00.0000 00\r")); host.Emit("T", TimyB, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 1);
        await a.StopAsync();
        Assert.Equal([" 0001 C0 10:00:00.1234 00\r"], a.Texts);
    }

    [Fact]
    public async Task SerialNumbersAreReadThroughTheRunningHelperWithoutDisturbingACapture()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var hubs = Hubs();
        using var a = new Receiver(new TimyUsbSource(hubs, "", _library)); // automatic selection learns the name of its Timy too
        await a.StartedAsync();
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected"); host.Emit("N", TimyA, "123321"); host.Emit("C", TimyB, "Connected");
        await a.UntilAsync(() => a.Statuses.Contains("Connected · Timy - HW_SN 123321"));
        var reading = TimyUsbSource.ReadTimysAsync([TimyA, TimyB], TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken, hubs, _library);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        host.Emit("N", TimyB, "9A848");
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(reading.IsCompleted); // the details of both follow
        host.Emit("I", TimyB, "180000321\tV24.C1"); host.Emit("I", TimyA, "\tV14.41");
        Assert.Equal(new Dictionary<string, TimyReport> { [TimyA] = new("123321", "", "V14.41"), [TimyB] = new("9A848", "180000321", "V24.C1") }, await reading);
        // A later reader gets what is known without new questions; a Timy that does not answer is left out.
        const string silent = @"USB\VID_0C4A&PID_0889\SYNTHETIC&0&15";
        host.Emit("C", silent, "Connected"); host.Emit("N", silent, "");
        Assert.Equal(2, (await TimyUsbSource.ReadTimysAsync([TimyA, TimyB, silent], TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken, hubs, _library)).Count);
        host.Emit("T", TimyA, Chunk(" 0001 C0 10:00:00.1234 00\r"));
        await a.UntilAsync(() => a.Texts.Count == 1);
        Assert.False(host.StopRequested);
        Assert.Equal("Timy:" + TimyA, a.Packets[0].Source);
        // A source that joins later and chooses by number finds the Timy already named.
        using var b = new Receiver(new TimyUsbSource(hubs, @"SN\TIMY\123321", _library));
        await b.UntilAsync(() => b.Statuses.Contains("Connected · Timy - HW_SN 123321"));
        await b.StopAsync(); await a.StopAsync();
        // Without a capture the helper runs only for the question; a Timy that cannot be opened ends it by time.
        Assert.Empty(await TimyUsbSource.ReadTimysAsync([TimyA], TimeSpan.FromMilliseconds(200), TestContext.Current.CancellationToken, hubs, _library));
        Assert.Equal(2, _hosts.Count);
        await EventuallyAsync(() => _hosts[1].Stopped);
    }

    [Fact]
    public void SelectionFollowsWindowsInstanceIdsAndNeverSwitchesAnExplicitTimy()
    {
        var explicitly = new TimyUsbSelection(TimyB.ToLowerInvariant());
        Assert.False(explicitly.Connect(TimyA));
        Assert.True(explicitly.Connect(TimyB));
        Assert.True(explicitly.Accepts(TimyB.ToLowerInvariant()));
        Assert.False(explicitly.Accepts(TimyA));
        var automatic = new TimyUsbSelection("");
        Assert.True(automatic.IsAutomatic);
        Assert.True(automatic.Connect(TimyA));
        Assert.False(automatic.Connect(TimyB));
    }

    [Fact]
    public void TheHostReportsTheWindowsInstanceIdOfTheTimy()
    {
        // ALGE's library keeps TimyUsbDevice.InstanceId internal; the host reads it, in upper case.
        Assert.Equal(TimyA, TimySdkEvent.DeviceId(new InstanceReceived()));
        Assert.Equal("1", TimySdkEvent.DeviceId(new TimyUsbContractTests.Received())); // an older library: its connection number
    }

    [Fact]
    public void ConnectedTimysAreNamedByTheirUsbPort()
    {
        Assert.Equal("Timy3 · port 13, hub 2", new TimyUsbDeviceInfo(TimyB, "Timy3 USB Device", "Port_#0013.Hub_#0002").Label);
        Assert.Equal("Timy · SYNTHETIC&0&11", new TimyUsbDeviceInfo(TimyA, "", "").Label);
        Assert.Equal("SYNTHETIC&0&11", TimyUsbIds.ShortLabel(TimyA));
        Assert.Equal("Timy SYNTHETIC&0&11", TimyUsbIds.FallbackLabel(TimyA));
        Assert.Equal("somewhere", TimyUsbIds.PortLabel("somewhere"));
        Assert.Equal(TimyA, TimyUsbIds.Normalize(" " + TimyA.ToLowerInvariant() + " "));
    }

    [Fact]
    public void ComPortsAreNamedByTheWindowsDeviceBehindThem()
    {
        Assert.Equal(("COM5", "USB Serial Port"), TimyUsbIds.SplitPortName("USB Serial Port (COM5)"));
        Assert.Equal(("COM12", "ALGE MT1"), TimyUsbIds.SplitPortName("ALGE MT1 (com12)"));
        Assert.Null(TimyUsbIds.SplitPortName("Printer Port (LPT1)"));
        Assert.Equal("COM5 · USB Serial Port", new SerialPortInfo("COM5", "USB Serial Port").Label);
        Assert.Equal("COM5", new SerialPortInfo("COM5", "").Label);
    }

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition()) { Assert.True(DateTime.UtcNow < deadline); await Task.Delay(5); }
    }

    private static byte[] MatchingSdk(string text) => TimySdkEvent.Capture(new { Text = text, Data = Encoding.ASCII.GetBytes(text) });

    [Fact]
    public void OnlyAnIntactSingleTimyDisplayIsDiagnostic()
    {
        const string time = "10:00:00.1  \r";
        Assert.Equal(new TimeOnly(10, 0, 0, 100), TimyUsbSource.DisplayTime(MatchingSdk(time)));
        Assert.Equal(new TimeOnly(10, 0, 0, 100), TimyUsbSource.DisplayTime(MatchingSdk("   " + time)));
        Assert.Equal(new TimeOnly(10, 0, 0, 100), TimyUsbSource.DisplayTime(MatchingSdk("  10:00:00.1   \r")));
        foreach (var other in new[] { "25:00:00.1  \r", "10:00:00.1  ", "10:00:00.10  \r", "10:00:00.1\r", "10:00:00.1  \r\n",
            "x" + time, time + time, " 0001 C0 " + time, "00:61:01.0  \r", "\0" + time })
        { Assert.Null(TimyUsbSource.DisplayTime(MatchingSdk(other))); }
        Assert.Equal(new TimeOnly(10, 0, 0, 100), TimyUsbSource.DisplayTime(MatchingSdk(time + "   ")));
        Assert.Null(TimyUsbSource.DisplayTime(MatchingSdk(time + "  x")));
        Assert.Null(TimyUsbSource.DisplayTime(Convert.FromBase64String(Chunk(time))));
        Assert.Null(TimyUsbSource.DisplayTime([.. MatchingSdk(time), 32]));
    }

    [Fact]
    public async Task UsbDisplayCheckpointsCumulativeDriftAndDoesNotAdvanceAgainWhenFlushed()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var time = new SteppedTime();
        var source = new TimyUsbSource(Hubs(time: time), TimyA, _library);
        await using var workspace = new SeriesWorkspace(new OpenSkiTime.Persistence.SqliteSeriesFileStore(), new AlgeDecoderFactory(),
            RaceEnvironment.System with { Clock = time });
        var list = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_library, "drift.ost"), 1);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.StartAsync(source, new("USB", "Test", TimingRulesTests.Date) { ContinuesClock = true, LateReadingsWait = true }, "Test");
        await EventuallyAsync(() => timing.Connection.Contains("Waiting", StringComparison.Ordinal));
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        async Task Send(string line, TimeSpan delay)
        {
            time.Advance(delay);
            host.Emit("T", TimyA, Convert.ToBase64String(MatchingSdk(line)));
            await source.DeliverReceivedAsync(TestContext.Current.CancellationToken);
            await EventuallyAsync(() => timing.Pending == 0);
        }
        var start = time.GetUtcNow();
        await Send(" 0041 C0 09:59:59.9000 00\r", TimeSpan.Zero);
        await Send("10:00:00.0  \r", TimeSpan.FromMilliseconds(100));
        await Send("10:00:00.1  \r", TimeSpan.FromMilliseconds(100));
        await Send("10:00:00.2  \r", TimeSpan.FromMilliseconds(300));
        // The last committed display (.1 at .2) trails receipt by 100 ms. The
        // deferred display (.2 at .5) trails by 300 ms. A numbered finish on
        // time fits the first reference only. Replaying a crash must not join them.
        var interrupted = await workspace.ReadTimingAsync(list.Id);
        var first = Assert.Single(interrupted.Sessions);
        Assert.True(first.Options.CheckInterruptedDisplay);
        var at = start.AddSeconds(30);
        var resumed = first with { Id = Guid.NewGuid(), StartedAt = at, CleanStop = true, StoppedAt = at.AddSeconds(1) };
        var finish = interrupted.Packets[^1] with { SessionId = resumed.Id, Sequence = 1, ReceivedAt = at,
            Bytes = MatchingSdk(" 0042 C1 10:00:30.0000 00\r") };
        string[] ReplayClocks(CaptureSession previous) => TimingReplay.Restore(interrupted with
        {
            Sessions = [previous, resumed], Packets = [.. interrupted.Packets, finish]
        }, new AlgeDecoderFactory()).Observations.Where(x => x.Observation.Kind == ObservationKind.Impulse)
            .Select(x => x.Observation.ClockId).ToArray();
        var clocks = ReplayClocks(first);
        Assert.Equal(2, clocks.Length);
        Assert.NotEqual(clocks[0], clocks[1]);
        // A delayed run switch marks the preceding USB input with +prior.
        // This affects assignment, but the display still establishes a clock reference.
        var normal = interrupted;
        interrupted = normal with { Packets = normal.Packets.Select(x =>
            x with { Protocol = x.Protocol + TimingProtocols.PriorRunSuffix }).ToArray() };
        var switched = ReplayClocks(first);
        Assert.Equal(2, switched.Length);
        Assert.NotEqual(switched[0], switched[1]);
        interrupted = normal;
        Assert.Single(ReplayClocks(first with { Options = first.Options with { CheckInterruptedDisplay = false } }).Distinct());
        Assert.Single(ReplayClocks(first with { CleanStop = true, StoppedAt = time.GetUtcNow() }).Distinct());
        await Send("10:00:00.3  \r", TimeSpan.FromMilliseconds(300));
        // A crash here must leave the .3 reference in the journal for a reconnect.
        var prefix = (await workspace.ReadTimingAsync(list.Id)).Packets;
        Assert.Equal(MatchingSdk("10:00:00.3  \r"), prefix[^1].Bytes);
        await Send("10:00:00.4  \r", TimeSpan.FromMilliseconds(100));
        Assert.Equal(prefix.Count, timing.SavedPackets);
        Assert.True(timing.LiveDeviceTicks >= TimingRulesTests.Date.ToDateTime(new TimeOnly(10, 0, 0, 400)).Ticks);
        await Send("OK\r", TimeSpan.FromHours(1));
        Assert.Equal(prefix.Count + 2, timing.SavedPackets);
        Assert.True(timing.LiveDeviceTicks < TimingRulesTests.Date.ToDateTime(new TimeOnly(10, 1)).Ticks);
        await timing.StopAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task UsbCaptureKeepsEvidenceWhileDisplayLoggingIsOptional(bool auxiliary, bool brokenLog)
    {
        Assert.SkipUnless(OperatingSystem.IsWindows() && Environment.Is64BitProcess, "Timy USB requires 64-bit Windows.");
        var time = new SteppedTime();
        var directory = Path.Combine(_library, "diagnostics");
        if (brokenLog) { File.WriteAllText(directory, "A file, not a directory"); }
        var log = new TimyDisplayLog(directory, time);
        var source = new TimyUsbSource(Hubs(time: time), TimyA, _library, displayLog: log);
        await using var workspace = new SeriesWorkspace(new OpenSkiTime.Persistence.SqliteSeriesFileStore(), new AlgeDecoderFactory(),
            RaceEnvironment.System with { Clock = time });
        var path = Path.Combine(_library, "clocks.ost");
        var list = await TimingStorageTests.SeedAsync(workspace, path, 1);
        var timing = workspace.Timing!;
        var clocks = workspace.Auxiliary!;
        await timing.SelectRunAsync(list.Id);
        var options = new CaptureOptions("USB", "Test", TimingRulesTests.Date) { RecognizesDeviceMemory = true };
        if (auxiliary) { await clocks.StartAsync(list.Id, AuxiliaryTimingRole.B, source, options, "Test"); }
        else { await timing.StartAsync(source, options, "Test"); }
        await EventuallyAsync(() => (auxiliary ? clocks.State(AuxiliaryTimingRole.B).Connection : timing.Connection)
            .Contains("Waiting", StringComparison.Ordinal));
        var host = Assert.Single(_hosts);
        host.Emit("C", TimyA, "Connected");
        var begin = time.GetUtcNow();
        var sent = new List<byte[]>();
        void Send(byte[] packet)
        {
            sent.Add(packet);
            host.Emit("T", TimyA, Convert.ToBase64String(packet));
        }
        for (var i = 0; i < 30; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(100));
            // The decoder needs intermediate hours even on a long quiet day after midnight.
            var reading = new TimeOnly(9, 59, 59).Add(TimeSpan.FromMilliseconds(i * 100));
            Send(MatchingSdk(FormattableString.Invariant($"{reading:HH:mm:ss.f}  \r") + (auxiliary ? "   " : "")));
            await source.DeliverReceivedAsync(TestContext.Current.CancellationToken);
        }
        if (!auxiliary)
        {
            var latest = TimingRulesTests.Date.ToDateTime(new TimeOnly(10, 0, 1, 900)).Ticks;
            await EventuallyAsync(() => timing.Pending == 0 && timing.LiveDeviceTicks >= latest);
        }
        long SavedCount() => auxiliary ? clocks.State(AuxiliaryTimingRole.B).SavedPackets : timing.SavedPackets;
        int PendingCount() => auxiliary ? clocks.State(AuxiliaryTimingRole.B).Pending : timing.Pending;
        await EventuallyAsync(() => PendingCount() == 0);
        Assert.Equal(5, SavedCount());
        // Hold the SQLite writer while the USB helper passes a real impulse through.
        // Neither the last clock anchor nor the impulse can be counted as saved yet.
        using (var db = new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var transaction = db.BeginTransaction(deferred: false);
            Send(MatchingSdk(" 0001 C0 10:00:02.9456 00\r"));
            await source.DeliverReceivedAsync(TestContext.Current.CancellationToken);
            await EventuallyAsync(() => PendingCount() == 2);
            Assert.Equal(5, SavedCount());
            transaction.Rollback();
        }
        Send(MatchingSdk(" 0001 C0 10:00:02.9456 00\r"));
        Send(MatchingSdk("bad\r"));
        Send(MatchingSdk(" 0002 C1 "));
        Send(MatchingSdk("10:00:03.0  \r"));
        Send(Convert.FromBase64String(Chunk("10:00:04.0  \r")));
        await source.DeliverReceivedAsync(TestContext.Current.CancellationToken);
        await EventuallyAsync(() => SavedCount() >= 12);
        if (auxiliary) { await clocks.StopAllAsync(); }
        else { await timing.StopAsync(); }
        await log.CompleteAsync();
        await workspace.CloseAsync();
        await workspace.OpenAsync(path);
        var saved = auxiliary ? (await workspace.Auxiliary!.ReadAsync(list.Id)).Packets : (await workspace.ReadTimingAsync(list.Id)).Packets;
        var expected = sent.Take(2).Concat(sent.Skip(9).Take(3)).Concat(sent.Skip(29)).ToArray();
        Assert.Equal(expected.Length, saved.Count);
        foreach (var (original, packet) in expected.Zip(saved.OrderBy(x => x.Sequence)))
        { Assert.Equal(original, packet.Bytes); }
        if (!auxiliary)
        {
            // Older files include every display. Replaying all the original packets
            // and the new compact stream must agree on every timing observation.
            var replay = await workspace.ReadTimingAsync(list.Id);
            var all = sent.Select((bytes, index) => saved[0] with
            {
                Sequence = index + 1, Bytes = bytes, ReceivedAt = begin.AddMilliseconds(100 * Math.Min(index + 1, 30))
            }).ToArray();
            static object[] Evidence(TimingReplayData data) => TimingReplay.Restore(data, new AlgeDecoderFactory()).Observations
                .Select(x => x.Observation).Select(x => (object)(x.Kind, x.Channel, x.DeviceTicks, x.Precision, x.ClockId, x.Message)).ToArray();
            var before = Evidence(replay with { Packets = all });
            Assert.NotEmpty(before);
            Assert.Equal(before, Evidence(replay));
        }
        var readings = TimyDisplayLog.Read(directory, begin, time.GetUtcNow(), time.GetUtcNow()).Text;
        if (brokenLog) { Assert.Empty(readings); }
        else
        {
            Assert.Equal(30, readings.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
            Assert.Contains("10:00:01.5", readings, StringComparison.Ordinal);
            Assert.DoesNotContain(TimyA, readings, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task DisplayRotationReservesSpaceForAnotherWindowsGrowingPart()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows file sharing.");
        var time = new SteppedTime();
        var now = time.GetUtcNow();
        string Part() => Path.Combine(_library, $"timy-{Guid.NewGuid():N}.log");
        using var writing = new FileStream(Part(), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        writing.SetLength(10);
        File.WriteAllBytes(Part(), new byte[60]);
        var log = new TimyDisplayLog(_library, time, maximumBytes: 512, partBytes: 256);
        for (var i = 0; i < 3; i++) { log.Record(now, new TimeOnly(10, 0, i), Guid.Empty); }
        await log.CompleteAsync();
        writing.SetLength(256);
        writing.Flush();
        Assert.Contains("10:00:02.0", TimyDisplayLog.Read(_library, now, now, now).Text, StringComparison.Ordinal);
        Assert.InRange(Directory.GetFiles(_library, "timy-*.log").Sum(x => new FileInfo(x).Length), 257, 512);
    }

    [Fact]
    public async Task LockedExpiredPartDoesNotStopRotationOrRemoveTheSizeLimit()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows file sharing.");
        var time = new SteppedTime();
        var now = time.GetUtcNow();
        var part = Path.Combine(_library, $"timy-{Guid.NewGuid():N}.log");
        File.WriteAllBytes(part, new byte[160]);
        File.SetLastWriteTimeUtc(part, now.AddDays(-16).UtcDateTime);
        using var held = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read);
        var log = new TimyDisplayLog(_library, time, maximumBytes: 512, partBytes: 256);
        for (var i = 0; i < 12; i++) { log.Record(now, new TimeOnly(10, 0, i), Guid.Empty); }
        await log.CompleteAsync();
        Assert.True(File.Exists(part));
        Assert.InRange(Directory.GetFiles(_library, "timy-*.log").Sum(x => new FileInfo(x).Length), 161, 512);
        Assert.Contains("10:00:11.0", TimyDisplayLog.Read(_library, now, now, now).Text, StringComparison.Ordinal);
        Assert.Empty(TimyDisplayLog.Read(_library, now, now, now.AddDays(15)).Text);
    }

    [Fact]
    public async Task DisplayLogPrunesOnlyItsOwnOldPartsAndHonoursTheWindowAndByteLimit()
    {
        var time = new SteppedTime();
        var now = time.GetUtcNow();
        string Part() => Path.Combine(_library, $"timy-{Guid.NewGuid():N}.log");
        var old = Part();
        File.WriteAllText(old, "expired");
        File.SetLastWriteTimeUtc(old, now.AddDays(-15).UtcDateTime);
        var other = Path.Combine(_library, "timy-other.log");
        File.WriteAllText(other, "unrelated");
        File.SetLastWriteTimeUtc(other, now.AddDays(-15).UtcDateTime);
        var log = new TimyDisplayLog(_library, time, maximumBytes: 512, partBytes: 256);
        for (var i = 0; i < 29; i++) { log.Record(now.AddSeconds(i), new TimeOnly(10, 0, i), Guid.Empty); }
        await log.CompleteAsync();
        Assert.False(File.Exists(old));
        Assert.True(File.Exists(other));
        Assert.InRange(Directory.GetFiles(_library, "timy-*.log").Where(x => x != other).Sum(x => new FileInfo(x).Length), 1, 512);
        File.WriteAllText(Part(), "untrusted text");
        using var locked = new FileStream(Part(), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        File.WriteAllText(Part(), new string('x', 1024 * 1024 + 1));
        var (preview, incomplete) = TimyDisplayLog.Read(_library, now.AddSeconds(27), now.AddSeconds(27), now);
        Assert.True(incomplete);
        Assert.Contains("10:00:27.0", preview, StringComparison.Ordinal);
        Assert.Single(preview.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private static string Chunk(string text) => Convert.ToBase64String(TimySdkEvent.Capture(new TimyUsbContractTests.Received { Text = text }));

    public sealed class InstanceDevice
    {
        [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1051:Do not declare visible instance fields",
            Justification = "Regression fixture must match ALGE's public-field SDK contract.")]
        public int Id = 7;
        internal string InstanceId { get; } = TimyA.ToLowerInvariant();
    }

    public sealed class InstanceReceived
    {
        public InstanceDevice Device { get; } = new();
    }

    // Collects what one capture source delivers, as the capture pipeline would.
    private sealed class Receiver : IDisposable
    {
        private readonly CancellationTokenSource _stop = new();
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _gate = new();
        public List<TransportPacket> Packets { get; } = [];
        public List<string> Statuses { get; } = [];
        public List<string> Texts { get; } = [];
        public Task Task { get; }

        // slow: what storage does before a packet counts as saved, for example waiting while its queue is full.
        private readonly Func<TransportPacket, Task>? _slow;

        public Receiver(ITimingSource source, Func<TransportPacket, Task>? slow = null)
        {
            _slow = slow;
            Task = source.ReceiveAsync(Receive, status => { lock (_gate) { Statuses.Add(status); } _started.TrySetResult(); }, _stop.Token);
        }

        public void Cancel() => _stop.Cancel();

        private async ValueTask Receive(TransportPacket packet)
        {
            if (_slow is not null) { await _slow(packet); }
            lock (_gate)
            {
                Packets.Add(packet);
                if (packet.Protocol.StartsWith("alge-timy-sdk/v1", StringComparison.Ordinal))
                {
                    using var json = JsonDocument.Parse(packet.Bytes);
                    Texts.Add(Encoding.UTF8.GetString(Convert.FromBase64String(json.RootElement.GetProperty("sdkTextUtf8").GetString()!)));
                }
            }
        }

        public void Dispose() => _stop.Dispose();

        public Task StartedAsync() => _started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        public async Task UntilAsync(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                lock (_gate) { if (condition()) { return; } }
                Assert.True(DateTime.UtcNow < deadline, "Timed out: " + string.Join(" | ", Statuses));
                await Task.Delay(5);
            }
        }

        public async Task StopAsync()
        {
            await _stop.CancelAsync();
            await Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
    }

    // Answers like TimyUsbHost: general status first, then whatever the test emits; FLUSH tokens are answered in order.
    private sealed class FakeHost : ITimyUsbHost
    {
        private readonly Channel<string> _output = Channel.CreateUnbounded<string>();
        private readonly Func<FakeHost, Task>? _stop;
        public bool Stopped { get; private set; }
        public bool StopRequested { get; private set; }
        public bool AnswerFlush { get; set; } = true;
        public Action? BeforeFlush { get; set; }
        public Action<string>? OnFlush { get; set; }

        public FakeHost(Func<FakeHost, Task>? stop)
        {
            _stop = stop;
            Emit("S", "", "Waiting for Timy USB - check cable and installed ALGE driver");
        }

        public void Emit(string kind, string id, string text) => _output.Writer.TryWrite(kind + "\t" + id + "\t" + text);
        public void End() => _output.Writer.TryComplete();

        public async Task<string?> ReadLineAsync() => await _output.Reader.WaitToReadAsync() && _output.Reader.TryRead(out var line) ? line : null;

        public void Send(string line)
        {
            if (!line.StartsWith("FLUSH ", StringComparison.Ordinal)) { return; }
            OnFlush?.Invoke(line[6..]);
            if (!AnswerFlush) { return; }
            BeforeFlush?.Invoke();
            Emit("F", "", line[6..]);
        }

        public async Task StopAsync()
        {
            StopRequested = true;
            if (_stop is not null) { await _stop(this); }
            Stopped = true;
            End();
        }

        public void Dispose() { }
    }
}
