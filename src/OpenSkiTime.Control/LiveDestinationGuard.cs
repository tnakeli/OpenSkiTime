using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

/// <summary>
/// Until Live can approve a destination change, keep a shared handle from the first read through the
/// last offer. A client changing that destination must own the exclusive handle through commit.
/// The empty sidecar carries no state. OS handle lifetime also covers separate desktop processes.
/// </summary>
public sealed class LiveDestinationGuard : IDisposable
{
    private readonly List<FileStream> _handles = [];

    private LiveDestinationGuard(SeriesWorkspace workspace, IEnumerable<Guid> races, bool publishing)
    {
        var path = workspace.FilePath ?? throw new SeriesConflictException();
        try
        {
            foreach (var race in races)
            {
                if (!publishing && workspace.Session.Published == race) { throw Blocked(); }
                // Do not unlink on close. A second opener on Unix could then lock a different inode.
                _handles.Add(new FileStream($"{path}.{race:N}.live.lock", FileMode.OpenOrCreate,
                    FileAccess.ReadWrite, publishing ? FileShare.ReadWrite : FileShare.None));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ControlException)
        {
            Dispose();
            throw Blocked();
        }
    }

    private static ControlException Blocked() => new(ControlErrors.Blocked,
        "Cannot change a Live destination. Close the Live panel for this competition or check access to the event folder.");

    public static LiveDestinationGuard Publish(SeriesWorkspace workspace, Guid race)
    {
        ArgumentNullException.ThrowIfNull(workspace);
        return new(workspace, [race], true);
    }

    internal static PreparedChange Protect(SeriesWorkspace workspace, PreparedChange change, params Guid[] races)
    {
        if (races.Length == 0) { return change; }
        // Refuse before even asking for approval. The panel can also open while the card is visible.
        using var check = new LiveDestinationGuard(workspace, races, false);
        return change with
        {
            Save = async (context, token) =>
            {
                using var writing = new LiveDestinationGuard(workspace, races, false);
                if (workspace.Session.Generation != change.Target.Generation) { throw new SeriesConflictException(); }
                await change.Save(context, token);
            }
        };
    }

    public void Dispose()
    {
        foreach (var handle in _handles) { handle.Dispose(); }
        _handles.Clear();
    }
}
