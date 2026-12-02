using System.Runtime.CompilerServices;
using OpenSkiTime.Desktop;

namespace OpenSkiTime.Tests;

internal static class BackupTestIsolation
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        // Workflow tests that do not exercise backups should not read machine preferences or start parallel copies
        // of fixtures they move or delete. Backup tests use their own explicit preferences.
        var directory = Path.Combine(Path.GetTempPath(), "openskitime-headless", Guid.NewGuid().ToString("N"));
        var preferences = new AutomaticBackupPreferencesStore(directory);
        preferences.Save(preferences.Defaults with { Enabled = false });
        Environment.SetEnvironmentVariable(LocalDataDirectory.OverrideVariable, directory);
    }
}
