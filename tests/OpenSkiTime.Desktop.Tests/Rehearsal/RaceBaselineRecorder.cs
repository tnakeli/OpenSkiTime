using System.Globalization;
using System.Reflection;
using Avalonia.Headless.XUnit;
using Microsoft.Data.Sqlite;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Runs the reference races through the desktop application and writes them down. It works only when a folder is given in
/// OPENSKITIME_RECORD_BASELINE: a recording is a decision of a person, never a part of a normal test run.
/// </summary>
public sealed class RaceBaselineRecorder
{
    public const string FolderVariable = "OPENSKITIME_RECORD_BASELINE";
    public static TheoryData<string> Races => new(ReferenceRaces.All.Keys);

    [AvaloniaTheory]
    [MemberData(nameof(Races))]
    public async Task RecordAReferenceRace(string name)
    {
        if (Environment.GetEnvironmentVariable(FolderVariable) is not { Length: > 0 } target) { Assert.Skip($"Set {FolderVariable} to record the reference races."); return; }
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var race = ReferenceRaces.All[name];
        Directory.CreateDirectory(target);
        var folder = Directory.CreateTempSubdirectory("openskitime-record-").FullName;
        try
        {
            await using var driver = new DesktopRaceDriver(folder);
            var office = new RaceOffice(driver);
            try { await race.RunAsync(office); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await File.WriteAllTextAsync(Path.Combine(target, name + ".failed.txt"), ex + "\n\n"
                    + string.Join("\n", office.Steps.Select(x => System.Text.Json.JsonSerializer.Serialize(x, RaceRecording.Json).ReplaceLineEndings(" "))));
                throw;
            }
            await driver.CloseAsync();
            Assert.False(File.Exists(driver.EventFile + "-wal"), "The event file is not complete without its write-ahead log.");
            NameTheDrawOperator(driver.EventFile);
            var file = await File.ReadAllBytesAsync(driver.EventFile);
            var application = typeof(OpenSkiTime.Desktop.DesktopViewModels).Assembly;
            var recordedWith = "OpenSkiTime " + application.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
            var outcome = await RaceRecording.WithCopyAsync(file, async workspace =>
            {
                Assert.Empty((await RaceRecalculation.CheckAsync(workspace)).Differences);
                return await RaceOutcome.ReadAsync(workspace);
            });
            Assert.Equal([DesktopRaceDriver.Operator], RaceRecording.Operators(file));
            new RaceRecording(name, new(name, race.Purpose, recordedWith, office.Steps), outcome, file).Write(target);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    // The application takes the operator of a draw from the Windows account. A recording gets the neutral operator of its
    // other steps instead; nothing else in the event file is changed.
    private static void NameTheDrawOperator(string path)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ConnectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "UPDATE StartLists SET Operator = $operator WHERE Operator = $account; VACUUM;";
        command.Parameters.AddWithValue("$operator", DesktopRaceDriver.Operator);
        command.Parameters.AddWithValue("$account", Environment.UserName);
        command.ExecuteNonQuery();
    }
}
