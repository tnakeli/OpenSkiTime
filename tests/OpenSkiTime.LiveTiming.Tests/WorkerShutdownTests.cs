using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using Xunit;

namespace OpenSkiTime.LiveTiming.Tests;

// OpenSkiTime closes the pipe when it exits and does not wait for the worker's last words. That is a normal end.
[Collection("Live timing processes")]
public sealed class WorkerShutdownTests
{
    [Theory]
    [InlineData("Worker", "shutdown", false)]
    [InlineData("Worker", "stop", false)]
    // The worker is answering when the pipe closes, and has more commands waiting than it takes in before that.
    [InlineData("Worker", "stop", true)]
    [InlineData("RadioWorker", "shutdown", false)]
    [InlineData("RadioWorker", "stop", false)]
    [InlineData("RadioWorker", "stop", true)]
    public async Task WorkerEndsNormallyWhenThePipeClosesRightAfterACommand(string worker, string command, bool busy)
    {
        var name = "OpenSkiTime-live-" + Guid.NewGuid().ToString("N");
        var start = new ProcessStartInfo(ProcessFixture.Host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        foreach (var argument in new[] { ProcessFixture.Artifact(worker), "--pipe", name }) { start.ArgumentList.Add(argument); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        await using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        using var process = Process.Start(start)!;
        try
        {
            await pipe.WaitForConnectionAsync(timeout.Token);
            // Forty commands still fit in one read of the worker, so this write does not wait for its answers.
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat($"{{\"command\":\"{command}\"}}\n", busy ? 40 : 1))), timeout.Token);
            if (busy) { while (await ReadByteAsync(pipe, timeout.Token) != '\n') { } }
            await pipe.DisposeAsync();
            var error = await process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            Assert.True(process.ExitCode == 0, $"Exit code {process.ExitCode}. {error}");
        }
        finally { if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); } }
    }

    private static async Task<int> ReadByteAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[1];
        await stream.ReadExactlyAsync(buffer, ct);
        return buffer[0];
    }
}
