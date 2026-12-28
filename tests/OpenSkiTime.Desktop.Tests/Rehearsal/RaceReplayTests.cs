using Avalonia.Headless.XUnit;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Runs the recorded races again through the desktop application, with the times, draw seeds and racer identities they were
/// recorded with. The operator must be told the same things after every step, and the race must have the same outcome.
/// </summary>
[Trait("Shard", "2")]
public sealed class RaceReplayTests
{
    public const string FolderVariable = "OPENSKITIME_WRITE_RACE_REFERENCES";
    public static TheoryData<string> Recordings => new(RaceRecording.Names());

    [AvaloniaTheory]
    [MemberData(nameof(Recordings))]
    public async Task ARecordedRaceHasTheSameOutcomeWhenItIsRunAgain(string name)
    {
        var folder = Environment.GetEnvironmentVariable(FolderVariable);
        var (now, _) = await RaceReplay.RunAsync(RaceRecording.Read(name), fixedReference: string.IsNullOrEmpty(folder));
        // A new reference is a decision of a person: it is written to the given folder and never into the repository.
        if (folder is { Length: > 0 } target) { now.Write(target); return; }
        if (RaceReplay.Differences(now) is { Length: > 0 } differences) { Assert.Fail(differences); }
    }
}
