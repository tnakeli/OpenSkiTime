using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Sees every commit of every SQLite connection that this process opens from now on, however the application makes it. The
/// application is not changed for it: SQLite itself calls these functions.
/// </summary>
internal static class SqliteCommits
{
    /// <summary>Called just before a change of the file is saved, and just after it, before the application knows about it.</summary>
    internal delegate void Observer(string file, bool saved);

    private const int Ok = 0, StatementEnded = 2;
    private static readonly ConcurrentDictionary<nint, bool> s_saving = new();
    private static Observer? s_observer;

    // SQLite keeps the addresses of these for the life of the process.
    private static readonly OpenedCallback s_opened = Opened;
    private static readonly CommitCallback s_commit = Committing;
    private static readonly TraceCallback s_ended = Ended;

    public static void Watch(Observer? observer)
    {
        s_observer = observer;
        if (observer is not null && sqlite3_auto_extension(Marshal.GetFunctionPointerForDelegate(s_opened)) != Ok)
        { throw new InvalidOperationException("SQLite does not tell about new connections."); }
    }

    private static int Opened(nint database, nint error, nint functions)
    {
        // A connection can get the address of a closed one, whose last change is none of its own.
        s_saving.TryRemove(database, out _);
        _ = sqlite3_commit_hook(database, Marshal.GetFunctionPointerForDelegate(s_commit), database);
        return sqlite3_trace_v2(database, StatementEnded, Marshal.GetFunctionPointerForDelegate(s_ended), database);
    }

    private static int Committing(nint database)
    {
        s_saving[database] = true;
        s_observer?.Invoke(File(database), saved: false);
        return Ok;
    }

    private static int Ended(uint what, nint database, nint statement, nint nanoseconds)
    {
        if (s_saving.ContainsKey(database) && sqlite3_get_autocommit(database) != 0)
        {
            s_saving.TryRemove(database, out _);
            s_observer?.Invoke(File(database), saved: true);
        }
        return Ok;
    }

    private static string File(nint database) => Marshal.PtrToStringUTF8(sqlite3_db_filename(database, name: 0)) ?? "";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OpenedCallback(nint database, nint error, nint functions);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int CommitCallback(nint database);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int TraceCallback(uint what, nint database, nint statement, nint nanoseconds);

    private const string Library = "e_sqlite3";
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories | DllImportSearchPath.AssemblyDirectory)]
    private static extern int sqlite3_auto_extension(nint opened);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories | DllImportSearchPath.AssemblyDirectory)]
    private static extern nint sqlite3_commit_hook(nint database, nint callback, nint argument);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories | DllImportSearchPath.AssemblyDirectory)]
    private static extern int sqlite3_trace_v2(nint database, uint what, nint callback, nint argument);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories | DllImportSearchPath.AssemblyDirectory)]
    private static extern int sqlite3_get_autocommit(nint database);
    [DllImport(Library, CallingConvention = CallingConvention.Cdecl), DefaultDllImportSearchPaths(DllImportSearchPath.SafeDirectories | DllImportSearchPath.AssemblyDirectory)]
    private static extern nint sqlite3_db_filename(nint database, nint name);
}
