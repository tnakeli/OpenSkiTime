#if NETFRAMEWORK
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
#endif
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;

namespace OpenSkiTime.Diagnostics;

// Also compiled into the isolated .NET Framework USB host. This path has no database, UI or network dependencies.
internal static class FailureReports
{
    internal const int MaximumBytes = 256 * 1024;
    private static readonly Stopwatch s_uptime = Stopwatch.StartNew();

    internal static string DirectoryPath => Path.Combine(Environment.GetEnvironmentVariable("OPENSKITIME_LOCAL_DATA")
        is { Length: > 0 } custom ? Path.GetFullPath(custom)
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OpenSkiTime"), "diagnostics");

    internal static void Install(string component, Action<Exception, string>? handler = null)
    {
        _ = s_uptime.Elapsed;
        void Report(Exception error, string origin)
        {
            if (handler != null) { handler(error, origin); }
            else { Save(component, origin, error, "", DateTimeOffset.Now); }
        }
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception error) { Report(error, "Unhandled exception"); }
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Report(e.Exception, "Unobserved task");
            e.SetObserved();
        };
    }

    internal static bool Save(string component, string origin, Exception? error, string context, DateTimeOffset now,
        string? directory = null, Guid? reportId = null)
    {
        try
        {
            directory ??= DirectoryPath;
            Directory.CreateDirectory(directory);
            if ((File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) { return false; }
            var assembly = Assembly.GetEntryAssembly() ?? typeof(FailureReports).Assembly;
            var text = new StringBuilder();
            text.AppendLine(now.ToString("O", CultureInfo.InvariantCulture));
            text.AppendLine(component + " · " + origin);
            text.AppendLine("Build " + assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
            text.AppendLine(FormattableString.Invariant($".NET {Environment.Version} · {Environment.OSVersion} · uptime {s_uptime.Elapsed:c}"));
            text.AppendLine(FormattableString.Invariant($"Thread {Environment.CurrentManagedThreadId}"));
            text.AppendLine(context);
            if (error != null) { AppendException(text, error, 0); }
            var bytes = Encoding.UTF8.GetBytes(text.ToString());
            var path = Path.Combine(directory, "failure-" + (reportId ?? Guid.NewGuid()).ToString("N") + ".txt");
            using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes, 0, Math.Min(bytes.Length, MaximumBytes));
                stream.Flush(true);
            }
            Prune(directory, now);
            return true;
        }
#pragma warning disable CA1031 // Last-resort reporting must never replace the original failure.
        catch (Exception) { return false; }
#pragma warning restore CA1031
    }

    private static void AppendException(StringBuilder text, Exception error, int depth)
    {
        if (depth > 32 || text.Length > MaximumBytes) { text.AppendLine("[truncated]"); return; }
        text.AppendLine(error.GetType().FullName + " (0x" + error.HResult.ToString("X8", CultureInfo.InvariantCulture) + ")");
        text.AppendLine("Message: " + SafeMessage(error));
        text.AppendLine(new StackTrace(error, false).ToString());
        if (error is AggregateException group)
        {
            foreach (var inner in group.InnerExceptions) { AppendException(text, inner, depth + 1); }
        }
        else if (error.InnerException != null) { AppendException(text, error.InnerException, depth + 1); }
    }

    // Arbitrary exception text can be a password, a race entry, a path or a server response.
    // Keep only known, parameter-free messages. Never call Exception.ToString() or record file names.
    private static string SafeMessage(Exception error)
    {
        if (error is ArgumentOutOfRangeException && error.Message.StartsWith("Index was out of range.", StringComparison.Ordinal))
        { return "Index was out of range."; }
        return error.Message switch
        {
            "Object reference not set to an instance of an object." or "Index was outside the bounds of the array."
            or "Sequence contains no elements" or "Sequence contains more than one element"
            or "Sequence contains no matching element" or "Sequence contains more than one matching element"
            or "Collection was modified; enumeration operation may not execute."
            or "Operation is not valid due to the current state of the object." => error.Message,
            _ => "[omitted for privacy]"
        };
    }

    internal static FileInfo[] Files(string directory)
    {
        if (!Directory.Exists(directory) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) { return []; }
        return new DirectoryInfo(directory).EnumerateFiles("failure-*.txt")
            .Where(file => file.Name.Length == 44 && Guid.TryParseExact(file.Name.Substring(8, 32), "N", out _)
                && (file.Attributes & FileAttributes.ReparsePoint) == 0)
            .OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
    }

    internal static void Prune(string directory, DateTimeOffset now)
    {
        try
        {
            long bytes = 0;
            var count = 0;
            foreach (var file in Files(directory))
            {
                if (file.LastWriteTimeUtc < now.UtcDateTime.AddDays(-14) || file.Length > MaximumBytes
                    || ++count > 100 || (bytes += file.Length) > 8 * 1024 * 1024)
                { file.Delete(); }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
