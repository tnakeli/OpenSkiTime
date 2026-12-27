using System.IO.Pipes;
using System.Text.Json;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class LiveLedgerPipeTests
{
    [Fact]
    public async Task IncompleteRequestReleasesPipeForAnotherPublisher()
    {
        // The ledger pipe is the desktop's Windows named pipe. Elsewhere .NET maps it to a Unix
        // domain socket, which resets the stalled client's connection when the server drops it.
        Assert.SkipUnless(OperatingSystem.IsWindows(), "The ledger pipe semantics tested here are Windows named pipes.");
        var folder = Directory.CreateTempSubdirectory("openskitime-ledger-pipe-");
        try
        {
            var file = Path.Combine(folder.FullName, "Synthetic.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 12, 1);
            var series = await workspace.CreateAsync(file, new("Synthetic series", "Slope", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Synthetic SL", "SL", date, Discipline.Slalom, RaceType.Club, 1, 0), series.Revision);
            var competition = Assert.Single(series.Competitions);

            // A real publisher waits 5 s for the pipe (UpdateLedgerAsync in the worker), so a stalled client must be dropped
            // well before that. The limits below are longer, because the test may run on a loaded machine.
            Assert.True(LiveLedgerPipe.IoTimeout <= TimeSpan.FromSeconds(3));
            using var server = new LiveLedgerPipe(workspace, file);
            server.Start();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var stalled = ConnectClient(server.Name);
            await stalled.ConnectAsync(5000, timeout.Token);
            await stalled.WriteAsync("{"u8.ToArray(), timeout.Token);

            using var publisher = ConnectClient(server.Name);
            await publisher.ConnectAsync(20000, timeout.Token);
            var request = new LivePublicationRequest(competition.Id, Guid.NewGuid(), true, LivePublicationAction.ReservePreDraw);
            using var reply = new StreamReader(publisher, leaveOpen: true);
            var line = JsonSerializer.SerializeToUtf8Bytes(request, LiveJson.Options);
            await publisher.WriteAsync(line, timeout.Token);
            await publisher.WriteAsync("\r\n"u8.ToArray(), timeout.Token);
            var json = await reply.ReadLineAsync(timeout.Token);
            Assert.NotNull(json);
            Assert.Equal(new LivePublicationState(1, false, null), JsonSerializer.Deserialize<LivePublicationReply>(json, LiveJson.Options)?.State);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static NamedPipeClientStream ConnectClient(string name) =>
        new(".", name, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
}
