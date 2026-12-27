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
    [InlineData("Worker", "shutdown")]
    [InlineData("Worker", "stop")]
    [InlineData("RadioWorker", "shutdown")]
    [InlineData("RadioWorker", "stop")]
    public async Task WorkerEndsNormallyWhenThePipeClosesRightAfterACommand(string worker, string command)
    {
        // Whether the worker is writing when the pipe closes is a matter of milliseconds, so it is tried several times.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var name = "OpenSkiTime-live-" + Guid.NewGuid().ToString("N");
            var start = new ProcessStartInfo(ProcessFixture.Host) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (var argument in new[] { ProcessFixture.Artifact(worker), "--pipe", name }) { start.ArgumentList.Add(argument); }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            Process process;
            await using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
            {
                process = Process.Start(start)!;
                await pipe.WaitForConnectionAsync(timeout.Token);
                var line = $"{{\"command\":\"{command}\"}}\n";
                await pipe.WriteAsync(Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(line, 1 + attempt * 4))), timeout.Token);
            }
            using (process)
            {
                var error = await process.StandardError.ReadToEndAsync(timeout.Token);
                await process.WaitForExitAsync(timeout.Token);
                Assert.True(process.ExitCode == 0, $"Attempt {attempt}: exit code {process.ExitCode}. {error}");
            }
        }
    }
}
