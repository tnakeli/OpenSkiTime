namespace OpenSkiTime.Application;

[Flags]
public enum SessionScope
{
    None = 0, Series = 1, Desk = 2, Lists = 4, Timing = 8, Reports = 16, Live = 32, Audit = 64, Selection = 128,
    Pdf = 256,
    All = Series | Desk | Lists | Timing | Reports | Live | Audit | Selection | Pdf
}

public readonly record struct SessionChanged(long Sequence, SessionScope Scopes);

/// <summary>
/// A view asks for everything since the sequence it last displayed. Only the last sequence per scope is needed,
/// however far behind the view is. No callback into the UI, queue allocation or I/O on the capture path.
/// </summary>
public sealed class SessionChanges
{
    private readonly object _gate = new();
    private readonly long[] _last = new long[System.Numerics.BitOperations.Log2((uint)SessionScope.All) + 1];
    private long _sequence;

    public SessionChanged Since(long sequence)
    {
        lock (_gate)
        {
            var scopes = sequence > _sequence ? SessionScope.All : SessionScope.None;
            for (var i = 0; i < _last.Length; i++)
            {
                if (_last[i] > sequence) { scopes |= (SessionScope)(1 << i); }
            }
            return new(_sequence, scopes);
        }
    }

    public void Publish(SessionScope scopes)
    {
        lock (_gate)
        {
            _sequence++;
            for (var i = 0; i < _last.Length; i++)
            {
                if (((int)scopes & (1 << i)) != 0) { _last[i] = _sequence; }
            }
        }
    }

    public static SessionScope Affected(RaceChange kind) => SessionScope.Audit | (kind switch
    {
        RaceChange.Competitors or RaceChange.EntryImport or RaceChange.CategoryRules =>
            SessionScope.Desk | SessionScope.Lists | SessionScope.Reports,
        RaceChange.StartList or RaceChange.RunStart or RaceChange.LateEntry or RaceChange.TrainingSetAside =>
            SessionScope.Desk | SessionScope.Lists | SessionScope.Timing | SessionScope.Reports | SessionScope.Live,
        RaceChange.TimingDecision => SessionScope.Timing | SessionScope.Reports | SessionScope.Live,
        RaceChange.TimingReport or RaceChange.ResultApproval => SessionScope.Reports,
        RaceChange.Announcement or RaceChange.LiveLedger => SessionScope.Live,
        RaceChange.PdfSettings or RaceChange.CustomPdfContent => SessionScope.Reports | SessionScope.Live | SessionScope.Pdf,
        _ => SessionScope.All
    });
}

/// <summary>One observer belongs to the open file. An outside writer need not change its series revision.</summary>
public interface ISessionChangeSource
{
    void Attach(SessionChanges changes);
    Task CheckDataVersionAsync(CancellationToken ct);
}

public sealed partial class SeriesWorkspace
{
    public async Task<SessionChanged> ChangesSinceAsync(long sequence, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (_session is ISessionChangeSource source) { await source.CheckDataVersionAsync(ct); }
            return Session.Changes.Since(sequence);
        }
        finally { _gate.Release(); }
    }
}
