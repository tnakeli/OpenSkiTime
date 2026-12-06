using System.Diagnostics;
using OpenSkiTime.Devices;

namespace OpenSkiTime.Desktop;

/// <summary>The ALGE Timy USB driver: whether Windows has it, and the setup the installer ships to install it.</summary>
public interface IAlgeDriverSetup
{
    bool IsDriverInstalled { get; }
    /// <summary>The bundled driver setup, or null when this copy has none (portable and development copies).</summary>
    string? BundledSetupPath { get; }
    /// <summary>Runs the vendor setup until it ends; Windows asks for administrator rights. Throws when it cannot start or is refused.</summary>
    Task RunAsync(string setupPath);
}

public sealed class WindowsAlgeDriverSetup : IAlgeDriverSetup
{
    // The driver package ALGE's setup adds to the Windows driver store (driver 2.80.0.0: timyx64.inf). The folder name does
    // not depend on the Windows language and can be read without administrator rights.
    public bool IsDriverInstalled
    {
        get
        {
            var repository = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "System32", "DriverStore", "FileRepository");
            try { return Directory.Exists(repository) && Directory.EnumerateDirectories(repository, "timy*.inf_*").Any(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; } // unknown: never nag
        }
    }

    public string? BundledSetupPath
    {
        get
        {
            var folder = TimyUsbSource.BundledDirectory;
            return Directory.Exists(folder) ? Directory.EnumerateFiles(folder, "TimyUSB_Driver_Setup_*.exe").OrderDescending(StringComparer.Ordinal).FirstOrDefault() : null;
        }
    }

    public async Task RunAsync(string setupPath)
    {
        using var process = Process.Start(new ProcessStartInfo(setupPath) { UseShellExecute = true, Verb = "runas" })
            ?? throw new InvalidOperationException("The ALGE driver setup did not start.");
        await process.WaitForExitAsync();
    }
}
