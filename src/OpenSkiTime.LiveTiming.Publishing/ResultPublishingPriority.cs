namespace OpenSkiTime.LiveTiming.Publishing;

// Coordinate clients in the same process by server, including session creation and replacement.
internal static class ResultPublishingPriority
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<Uri, EndpointActivity> Activity = new();

    private sealed class EndpointActivity
    {
        public int Publications;
        public HashSet<TaskCompletionSource> Uploads { get; } = [];
    }

    public static bool IsActive(Uri endpoint)
    {
        lock (Gate) { return Activity.GetValueOrDefault(endpoint)?.Publications > 0; }
    }

    public static IDisposable Begin(Uri endpoint)
    {
        lock (Gate)
        {
            var activity = GetOrCreate(endpoint);
            activity.Publications++;
            foreach (var upload in activity.Uploads) { upload.TrySetResult(); }
            return new Publication(endpoint, activity);
        }
    }

    public static async Task WaitForPublicationAsync(Uri endpoint, CancellationToken ct)
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        EndpointActivity activity;
        lock (Gate)
        {
            activity = GetOrCreate(endpoint);
            if (activity.Publications > 0) { return; }
            activity.Uploads.Add(started);
        }
        try { await started.Task.WaitAsync(ct); }
        finally
        {
            lock (Gate)
            {
                activity.Uploads.Remove(started);
                RemoveIfIdle(endpoint, activity);
            }
        }
    }

    // Called with Gate held.
    private static EndpointActivity GetOrCreate(Uri endpoint)
    {
        if (!Activity.TryGetValue(endpoint, out var activity)) { Activity.Add(endpoint, activity = new()); }
        return activity;
    }

    private static void RemoveIfIdle(Uri endpoint, EndpointActivity activity)
    {
        if (activity.Publications == 0 && activity.Uploads.Count == 0) { Activity.Remove(endpoint); }
    }

    private sealed class Publication(Uri endpoint, EndpointActivity activity) : IDisposable
    {
        public void Dispose()
        {
            lock (Gate)
            {
                activity.Publications--;
                RemoveIfIdle(endpoint, activity);
            }
        }
    }
}
