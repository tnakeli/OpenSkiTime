using System.Diagnostics;
using OpenSkiTime.Persistence;
using Xunit;
using static OpenSkiTime.Tests.BackupFixture;

namespace OpenSkiTime.Tests;

// Measures how long a durable capture acknowledgement takes with and without online backups running. The numbers are
// reported, not bounded: an online backup reads the same disk, so some cost is expected and the operator reviews it.
[Collection<IsolatedDatabaseTests>]
public sealed class SeriesBackupLatencyTests(ITestOutputHelper output) : IDisposable
{
    private readonly BackupFolder _folder = new();
    public void Dispose() => _folder.Dispose();

    private sealed record Sample(double MedianMs, double P95Ms, double MaxMs, double MeanMs);

    private static Sample Summarize(List<double> milliseconds)
    {
        var sorted = milliseconds.Order().ToArray();
        return new(sorted[sorted.Length / 2], sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1], sorted[^1], sorted.Average());
    }

    [Fact]
    public async Task CaptureAcknowledgementLatencyWithConcurrentOnlineBackupsAgainstNoBackupBaseline()
    {
        const int packets = 300;
        var path = _folder.PathFor("race.ost");
        var list = await SeedAsync(path, 4);
        var (session, store, capture) = await BeginCaptureAsync(path, list.Id);
        await using var sessionScope = session;
        await using var captureScope = new EndCaptureOnDispose(store, capture);

        // The acknowledgement is the return of AppendRawAsync: the packet is committed to disk before it returns.
        async Task<List<double>> AppendAsync(int first)
        {
            var samples = new List<double>(packets);
            for (var i = 0; i < packets; i++)
            {
                var packet = TimingRulesTests.Packet(capture, first + i, $"0001* C0 12:00:{i % 60:00}.0000\r");
                var started = Stopwatch.GetTimestamp();
                await store.AppendRawAsync(packet);
                samples.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            }
            return samples;
        }

        await AppendAsync(1); // warm-up, not reported
        var baseline = await Within(AppendAsync(1 + packets));

        await using var service = new SeriesBackupService(path, new SeriesBackupOptions { DestinationDirectory = _folder.Backups });
        using var stop = new CancellationTokenSource();
        var completed = 0;
        var backupMilliseconds = new List<double>();
        // Backup intervals (Stopwatch timestamps) are recorded to prove that backup I/O overlapped the measured writes.
        var intervals = new List<(long Start, long End)>();
        var firstBackupRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backups = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                var started = Stopwatch.GetTimestamp();
                var request = service.RequestBackupAsync(CancellationToken.None);
                firstBackupRunning.TrySetResult();
                await request;
                var ended = Stopwatch.GetTimestamp();
                lock (backupMilliseconds) { backupMilliseconds.Add(Stopwatch.GetElapsedTime(started, ended).TotalMilliseconds); intervals.Add((started, ended)); }
                Interlocked.Increment(ref completed);
            }
        }, CancellationToken.None);
        List<double> withBackups;
        var acknowledgementStart = 0L;
        var acknowledgementEnd = 0L;
        try
        {
            await Within(firstBackupRunning.Task); // a backup is in flight before the first measured write
            acknowledgementStart = Stopwatch.GetTimestamp();
            withBackups = await Within(AppendAsync(1 + 2 * packets));
            acknowledgementEnd = Stopwatch.GetTimestamp();
        }
        finally { await stop.CancelAsync(); }
        await Within(backups); // surfaces a failed backup instead of hiding it

        var before = Summarize(baseline);
        var during = Summarize(withBackups);
        output.WriteLine($"Capture acknowledgement latency over {packets} packets (ms): ");
        output.WriteLine($"  no backup      : median {before.MedianMs:F2}, mean {before.MeanMs:F2}, p95 {before.P95Ms:F2}, max {before.MaxMs:F2}");
        output.WriteLine($"  online backups : median {during.MedianMs:F2}, mean {during.MeanMs:F2}, p95 {during.P95Ms:F2}, max {during.MaxMs:F2}");
        output.WriteLine($"  change         : median {during.MedianMs - before.MedianMs:+0.00;-0.00} ms, p95 {during.P95Ms - before.P95Ms:+0.00;-0.00} ms, max {during.MaxMs - before.MaxMs:+0.00;-0.00} ms");
        lock (backupMilliseconds)
        {
            output.WriteLine($"  backups completed meanwhile: {completed}, median backup duration {(backupMilliseconds.Count == 0 ? double.NaN : backupMilliseconds.Order().ElementAt(backupMilliseconds.Count / 2)):F0} ms");
        }

        // Only facts are asserted: every acknowledged packet is in the file, and backups really ran during the measurement.
        Assert.Equal(3 * packets, (await store.ReadTimingAsync(list.Id)).Packets.Count);
        Assert.True(completed > 0, "No backup completed while the packets were written, so nothing was compared.");
        // The backup case is only a comparison when backup I/O really overlapped the measured acknowledgements.
        bool overlapped;
        lock (backupMilliseconds) { overlapped = intervals.Any(x => x.Start < acknowledgementEnd && x.End > acknowledgementStart); }
        Assert.True(overlapped, "No backup ran during the measured writes.");
    }
}
