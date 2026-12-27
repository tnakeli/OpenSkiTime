using System.Text;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>Races recorded with a released application must keep their outcome in every later version.</summary>
public sealed class RaceBaselineTests
{
    public static TheoryData<string> Recordings => new(RaceRecording.Names());

    [Theory]
    [MemberData(nameof(Recordings))]
    public async Task ARecordedRaceKeepsItsOutcomeWhenItIsCalculatedAgain(string name)
    {
        var recording = RaceRecording.Read(name);
        await RaceRecording.WithCopyAsync(recording.EventFile, async workspace =>
        {
            var check = await RaceRecalculation.CheckAsync(workspace);
            Assert.Empty(check.Differences);
            Assert.True(check.StartLists > 0 && check.Runs > 0 && check.Times > 0, "The recording holds no timed race.");
            Assert.Equal(recording.Outcome, await RaceOutcome.ReadAsync(workspace));
            // The outcome leaves out the software version of the results XML. A saved file must keep that too.
            var saved = RaceRecording.ApprovedXml(recording.EventFile);
            var read = new Dictionary<Guid, byte[]>();
            foreach (var competition in (await workspace.ReadAsync()).Competitions)
            { foreach (var approved in await workspace.ReadApprovedResultsAsync(competition.Id)) { read.Add(approved.Id, approved.Xml); } }
            Assert.Equal(saved.OrderBy(x => x.Key), read.OrderBy(x => x.Key));
            return true;
        });
    }

    [Theory]
    [MemberData(nameof(Recordings))]
    public void ARecordingTellsNothingAboutTheComputerItWasMadeOn(string name)
    {
        var recording = RaceRecording.Read(name);
        Assert.NotEmpty(recording.Script.Steps);
        var texts = new[] { recording.Outcome, System.Text.Json.JsonSerializer.Serialize(recording.Script, RaceRecording.Json),
            Encoding.UTF8.GetString(recording.EventFile), Encoding.Unicode.GetString(recording.EventFile) };
        foreach (var text in texts)
        {
            Assert.DoesNotContain(@":\", text, StringComparison.Ordinal);
            Assert.DoesNotContain("/home/", text, StringComparison.Ordinal);
        }
        // The application names the Windows account as the operator of a draw. The recorder replaces it.
        Assert.Equal(["Race Secretary"], RaceRecording.Operators(recording.EventFile));
    }

    [Fact]
    public void EveryReferenceRaceIsRecorded()
    {
        Assert.Equal(["club-blocks", "fis-slalom", "hundred-racers", "input-out-of-order", "interrupted-capture", "late-entry",
            "missing-finish-eet", "printed-memory", "raw-input", "redraw-and-moves", "run-change-clocks", "seventeen-racers", "speed-race", "training", "wrong-assignment"], RaceRecording.Names());
    }
}
