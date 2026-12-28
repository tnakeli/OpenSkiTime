using OpenSkiTime.Domain;

namespace OpenSkiTime.Application;

/// <summary>One run of a competition.</summary>
public sealed record RunSelection(Guid CompetitionId, int RunNumber);

/// <summary>
/// The state of the open event file that everybody who works with it shares: the views, timing and Live. It belongs to
/// <see cref="SeriesWorkspace"/>, which owns the open file and keeps the state here in step with what it saves.
/// Safe to read from any thread; every value is replaced as a whole.
/// </summary>
public sealed class RaceSession
{
    private readonly object _change = new();
    private readonly string _accountName;
    private SeriesDetails? _series;
    private RunSelection? _viewed;
    private long _generation;
    private SeriesAliases _aliases = new();

    /// <summary>One set per opening, shared by local clients of this window. Never stored in the event file.</summary>
    public SeriesAliases Aliases => Volatile.Read(ref _aliases);
    private Guid? _published;
    private string _operatorText;
    private volatile bool _timingVisible;
    public SessionChanges Changes { get; } = new();
    public OpenEdits Edits { get; } = new();
    public bool TimingVisible { get => _timingVisible; set => _timingVisible = value; }

    internal RaceSession(string accountName)
    {
        _accountName = accountName;
        _operatorText = accountName;
    }

    /// <summary>Changes on every open and close, also when the same file is opened again. Zero: nothing was opened yet.</summary>
    public long Generation => Interlocked.Read(ref _generation);

    /// <summary>
    /// The series as this application last read or saved it, or null when no file is open. Its revision is the one a save
    /// is checked against: a change made by another window stays unseen here, so the next save is a conflict.
    /// </summary>
    public SeriesDetails? Series => Volatile.Read(ref _series);

    /// <summary>The run the operator is looking at. Opening or closing a file forgets it.</summary>
    public RunSelection? Viewed => Volatile.Read(ref _viewed);

    /// <summary>
    /// The run that received times belong to, or null when timing is not started. It stays until timing is stopped, also
    /// when a device has gone silent or ended.
    /// </summary>
    public RunSelection? Armed => Timing is { IsActive: true } timing && timing.ReadProjection() is { } projection
        ? new(projection.List.Plan.CompetitionId, projection.List.Plan.RunNumber) : null;

    internal TimingWorkspace? Timing { get; set; }

    /// <summary>
    /// The competition given to Live during this opening of the file, or null. Reopening ends that publication.
    /// </summary>
    public Guid? Published
    {
        // Live moves on a moment after the file does: a competition of the previous file is not one of this file.
        get { lock (_change) { return _series?.Competitions.Any(x => x.Id == _published) == true ? _published : null; } }
        set
        {
            lock (_change)
            {
                if (_published == value) { return; }
                _published = value;
                Changes.Publish(SessionScope.Live);
            }
        }
    }

    /// <summary>
    /// Who is working at this computer, saved with every change. The operator types the name in the timing settings;
    /// until then, and when the field is empty, it is the name of the signed-in Windows user.
    /// </summary>
    public string Operator => OperatorText is var typed && string.IsNullOrWhiteSpace(typed) ? _accountName : typed.Trim();

    /// <summary>The operator name exactly as typed.</summary>
    public string OperatorText
    {
        get => Volatile.Read(ref _operatorText);
        set => Volatile.Write(ref _operatorText, value ?? string.Empty);
    }

    public void View(RunSelection? run)
    {
        if (Interlocked.Exchange(ref _viewed, run) != run) { Changes.Publish(SessionScope.Selection); }
    }

    /// <summary>
    /// Takes over series data that was just read, with everything another window changed in it. Data older than what is
    /// already known, which a save can overtake on its way here, changes nothing.
    /// </summary>
    public void Adopt(SeriesDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        lock (_change)
        {
            if (_series is { } known && known.Id == details.Id && known.Revision <= details.Revision) { Volatile.Write(ref _series, details); }
        }
    }

    /// <summary>Takes over only the revision, after reading data that belongs to it.</summary>
    public void AdoptRevision(long revision)
    {
        lock (_change)
        { if (_series is { } known && known.Revision < revision) { Volatile.Write(ref _series, known with { Revision = revision }); } }
    }

    /// <summary>Takes over one competition; the known revision and the rest of the series stay as they were.</summary>
    public void AdoptCompetition(CompetitionDetails competition)
    {
        ArgumentNullException.ThrowIfNull(competition);
        lock (_change)
        {
            if (_series is { } known)
            {
                Volatile.Write(ref _series, known with
                { Competitions = known.Competitions.Select(x => x.Id == competition.Id ? competition : x).ToArray() });
            }
        }
    }

    internal void Opened(SeriesDetails details)
    {
        lock (_change) { _generation++; Volatile.Write(ref _aliases, new()); _published = null; Volatile.Write(ref _series, details); Volatile.Write(ref _viewed, null); }
        Changes.Publish(SessionScope.All);
    }

    internal void Closed()
    {
        lock (_change) { _generation++; Volatile.Write(ref _aliases, new()); _published = null; Volatile.Write(ref _series, null); Volatile.Write(ref _viewed, null); }
        Changes.Publish(SessionScope.All);
    }

    /// <summary>
    /// A change based on <paramref name="basedOn"/> was saved. The known series moves forward only when it was at that
    /// revision: otherwise it has not seen what somebody else saved in between.
    /// </summary>
    internal void Saved(long basedOn, long revision, SeriesDetails? details = null)
    {
        lock (_change)
        {
            if (_series is { } known && known.Revision == basedOn)
            { Volatile.Write(ref _series, details ?? known with { Revision = revision }); }
        }
    }
}
