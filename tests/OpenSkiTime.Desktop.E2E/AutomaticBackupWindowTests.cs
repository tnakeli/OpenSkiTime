using System.Diagnostics;
using FlaUI.Core.Definitions;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Tests.FullRace;
using Xunit;

namespace OpenSkiTime.Desktop.E2E;

public sealed class AutomaticBackupWindowTests
{
    [DesktopE2EFact]
    public void BackupPreferencesSurviveRestartAndWindowClosePublishesCommittedSeries()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-automatic-backups-e2e", Guid.NewGuid().ToString("N"));
        var race = new SyntheticRace(raceDate: DateOnly.FromDateTime(DateTime.Now));
        var destination = Path.Combine(root, "race-office-backups");
        var source = Path.Combine(root, "Synthetic.ost");

        void Exit(DesktopApp app)
        {
            using var process = Process.GetProcessById(app.Window.Properties.ProcessId.Value);
            app.Window.Close();
            Assert.True(process.WaitForExit(8_000), "The application did not close within the time allowed for backups.");
        }

        string[] Copies() => Directory.Exists(destination)
            ? Directory.GetFiles(destination, "*.ost", SearchOption.AllDirectories) : [];

        try
        {
            using (var app = DesktopApp.Launch(root, local =>
                File.WriteAllBytes(Path.Combine(local, "fis-points-list.zip"), race.PointsListArchive())))
            {
                var office = new RaceOffice(app, race);
                office.Navigate("Settings");
                office.SelectTab("Backups");
                var enabled = app.ById("AutomaticBackupsEnabledCheckBox").Patterns.Toggle.Pattern;
                var folder = app.ById("AutomaticBackupFolderBox");
                Assert.Equal(ToggleState.On, enabled.ToggleState.Value);
                Assert.Equal(Path.Combine(app.LocalData, "Backups"), folder.Patterns.Value.Pattern.Value.Value);
                enabled.Toggle();
                app.SetText(folder, destination);
                app.Click("Save backup settings");
                app.ByName("Backup settings saved.");
                Exit(app);
            }

            using (var app = DesktopApp.Launch(root))
            {
                var office = new RaceOffice(app, race);
                office.Navigate("Settings");
                office.SelectTab("Backups");
                var enabled = app.ById("AutomaticBackupsEnabledCheckBox").Patterns.Toggle.Pattern;
                Assert.Equal(ToggleState.Off, enabled.ToggleState.Value);
                Assert.Equal(destination, app.ById("AutomaticBackupFolderBox").Patterns.Value.Pattern.Value.Value);
                enabled.Toggle();
                app.Click("Save backup settings");
                app.ByName("Backup settings saved.");

                office.CreateSeries(source);
                Assert.Equal("No automatic backup this session", app.ById("AutomaticBackupStatusText").Name);
                office.CreateCompetition();
                office.ImportCompetitors();
                office.DrawFirstRun();
                office.OpenRun("Timing", 1);
                office.ConnectSimulator();
                TimingTutorial.Impulse(app, "Test start", new TimeOnly(12, 0));
                app.WaitUntil(() => Scalar<long>(source, "SELECT count(*) FROM StartLists WHERE StartedAt IS NOT NULL") == 1,
                    "the simulator start is committed");
                office.OpenRun("Start lists", 2);
                app.WaitUntil(() => app.ById("AutomaticBackupStatusText").Name.StartsWith("Last backup ", StringComparison.Ordinal),
                    "last successful automatic backup after transitioning runs");
                Assert.Single(Copies());

                office.Navigate("Event series");
                app.SetText(app.Field("SERIES NAME *"), "Committed before close");
                app.Click("Save series");
                app.ByName("Event series saved.");
                Exit(app);
            }

            var copies = Copies();
            Assert.Equal(2, copies.Length);
            var restore = copies.OrderBy(path => path, StringComparer.Ordinal).Last();
            Assert.False(File.Exists(source + "-wal"));
            Assert.False(File.Exists(source + "-shm"));
            var portable = Path.Combine(root, "portable.ost");
            File.Copy(source, portable);
            Assert.Equal("Committed before close", Scalar<string>(portable, "SELECT Name FROM Series"));
            Assert.Equal("Committed before close", Scalar<string>(restore, "SELECT Name FROM Series"));
            Assert.False(File.Exists(restore + "-wal"));

            using var reopened = DesktopApp.Launch(root);
            var restoreOffice = new RaceOffice(reopened, race);
            restoreOffice.OpenSeries(restore);
            Assert.Equal("No automatic backup this session", reopened.ById("AutomaticBackupStatusText").Name);
            restoreOffice.FileMenu("Close file");
            reopened.WaitUntil(() => reopened.Window.FindFirstDescendant(reopened.By.ByAutomationId("AutomaticBackupStatusText"))
                is null or { IsOffscreen: true }, "backup status cleared after closing the series");
            Exit(reopened);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    private static T Scalar<T>(string file, string sql)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return Assert.IsType<T>(command.ExecuteScalar());
    }
}
