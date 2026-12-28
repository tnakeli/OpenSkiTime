using System.Diagnostics;
using System.Text;

namespace OpenSkiTime.Tests;

internal static class ControlProcess
{
    internal static Process Start(string directory, params string[] args)
    {
        var executable = Environment.GetEnvironmentVariable("OPENSKITIME_TEST_CLI");
        var start = new ProcessStartInfo(executable ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        if (executable is null) { start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "openskitime.dll")); }
        foreach (var arg in args) { start.ArgumentList.Add(arg); }
        start.Environment["OPENSKITIME_LOCAL_DATA"] = directory;
        return Process.Start(start)!;
    }
}
