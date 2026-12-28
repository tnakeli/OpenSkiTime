using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : ITimingStore
{
    private FileStream? _captureLease;
    // Replaced atomically under _captureOwnership; device writer threads read it without locking.
    private volatile ImmutableHashSet<Guid> _activeCaptureIds = [];
    private readonly OrderedGate _captureOwnership = new(GateLevel.CaptureOwnership);
    // A run change keeps its pre-allocated next sessions until the caller has them. A retry after an uncertain commit
    // (saved, then a failure reported) returns that exact boundary instead of stranding the capture.
    private sealed record CaptureSwitch(Guid ListId, Guid[] Next, DateTimeOffset At);
    private readonly Dictionary<string, CaptureSwitch> _captureSwitches = new(StringComparer.Ordinal);

    // One process owns the file lease, while A and independent auxiliary sessions own their own lifetimes.
    // FileShare.None: on Unix .NET maps only None to an exclusive flock (anything else is a shared lock that
    // never conflicts with the shared idle-write check below). On Windows it matches the former FileShare.Read,
    // because every opener of the lock file requests write access.
    private void EnsureCaptureLease()
    {
        if (_captureLease is not null) { return; }
        try { _captureLease = new(FilePath + ".capture.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) { throw new SeriesFileException("Another instance is capturing this event file.", ex); }
    }

    private void ReleaseCaptureLeaseIfIdle()
    {
        if (_activeCaptureIds.Count != 0 || !_auxiliaryCaptureIds.IsEmpty) { return; }
        _captureLease?.Dispose(); _captureLease = null;
    }

    // Every change of the file enters here first (CapturePermissions). The returned lease, when there is one, keeps other
    // windows from starting a capture until the change is saved.
    private FileStream? EnterChange(RaceChange change) => CapturePermissions.Rule(change) switch
    {
        CaptureRule.Always => null,
        CaptureRule.CapturingWindow when _captureLease is not null => null,
        _ => AcquireIdleWriteLease()
    };

    private FileStream AcquireIdleWriteLease()
    {
        if (_captureLease is not null) { throw new SeriesFileException("Timing is receiving. Leave the Timing view before changing registration or competition data."); }
        try
        {
            return new FileStream(FilePath + ".capture.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        }
        catch (IOException ex) { throw new SeriesFileException("Another instance is capturing timing in this event file. Use that instance.", ex); }
    }

    public async Task<TimingReplayData> ReadTimingAsync(Guid listId, CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(transaction, ct);
            return await ReadTimingAsync(db, listId, ct);
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        { throw new SeriesFileException("Timing data could not be read. Preserve this file and check storage.", ex); }
    }

    // Reads through the caller's context and transaction, so a write transaction validates against the very snapshot it
    // mutates (including its own uncommitted changes) instead of a second connection's independent snapshot. Every
    // query is AsNoTracking: rows the outer transaction tracks and mutates are never overwritten or conflicted.
    internal static async Task<TimingReplayData> ReadTimingAsync(SeriesDbContext db, Guid listId, CancellationToken ct)
    {
        var row = await db.StartLists.AsNoTracking().SingleOrDefaultAsync(x => x.Id == listId, ct)
            ?? throw new DomainValidationException("Draw and save a start list before timing this run.");
        var list = await ReadListAsync(db, row, ct);
        // The draw preserves its original competition snapshot. Timing positions are
        // operational configuration and may be edited after the draw, so use the
        // current count when replaying or continuing this run.
        var currentIntermediateCount = await db.Competitions.AsNoTracking()
            .Where(x => x.Id == list.Plan.CompetitionId).Select(x => x.IntermediateCount).SingleAsync(ct);
        list = list with { Plan = list.Plan with
        { Competition = list.Plan.Competition with { IntermediateCount = currentIntermediateCount } } };
        var sessions = (await db.Captures.AsNoTracking().Where(x => x.ListId == listId).ToArrayAsync(ct))
            .OrderBy(x => x.StartedAt).ThenBy(x => x.Id).Select(ToCapture).ToArray();
        var ids = sessions.Select(x => x.Id).ToArray();
        var raw = await db.RawPackets.AsNoTracking().Where(x => ids.Contains(x.SessionId)).ToArrayAsync(ct);
        var audit = await db.TimingAudit.AsNoTracking().Where(x => x.ListId == listId).OrderBy(x => x.Id).ToArrayAsync(ct);
        var forerunners = await SavedForerunnersAsync(db, list.Plan.CompetitionId, list.Plan.RunNumber, ct);
        var windows = await db.Captures.AsNoTracking().Select(x => new { x.ListId, x.StartedAt, x.StoppedAt }).ToArrayAsync(ct);
        return new(list, sessions, raw.Select(x => new RawTimingPacket(x.SessionId, x.Sequence, x.ReceivedAt,
            x.Protocol, x.Source, x.Stream, x.Bytes)).ToArray(), audit.Select(ToAudit).ToArray(), forerunners)
        { Windows = RunWindows.From(windows.Select(x => (x.ListId, x.StartedAt, x.StoppedAt))) };
    }

    public async Task<CaptureSession> BeginCaptureAsync(Guid listId, CaptureOptions options, string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => (await BeginCaptureCoreAsync(listId, [options], operatorName, at, [], ct))[0];

    public async Task<CaptureSession> SwitchCaptureAsync(Guid previousSessionId, Guid listId, CaptureOptions options, string operatorName, DateTimeOffset at, CancellationToken ct = default)
    {
        RequireCaptureOwner(previousSessionId);
        return (await BeginCaptureCoreAsync(listId, [options], operatorName, at, [previousSessionId], ct))[0];
    }

    // Several device connections of one A capture begin, and later switch runs, in one transaction: either every
    // session exists in the run or none does.
    public Task<IReadOnlyList<CaptureSession>> BeginCaptureGroupAsync(Guid listId, IReadOnlyList<CaptureOptions> options,
        string operatorName, DateTimeOffset at, CancellationToken ct = default)
        => BeginCaptureCoreAsync(listId, options, operatorName, at, [], ct);

    public Task<IReadOnlyList<CaptureSession>> SwitchCaptureGroupAsync(IReadOnlyList<Guid> previousSessionIds, Guid listId,
        IReadOnlyList<CaptureOptions> options, string operatorName, DateTimeOffset at, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(previousSessionIds);
        return BeginCaptureCoreAsync(listId, options, operatorName, at, previousSessionIds, ct);
    }

    private async Task<IReadOnlyList<CaptureSession>> BeginCaptureCoreAsync(Guid listId, IReadOnlyList<CaptureOptions> requested, string operatorName,
        DateTimeOffset at, IReadOnlyList<Guid> previousSessionIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(requested);
        if (requested.Count == 0) { throw new DomainValidationException("Choose at least one timing device."); }
        foreach (var item in requested) { ArgumentNullException.ThrowIfNull(item); item.Validate(); }
        if (requested.Select(x => x.Simulation).Distinct().Count() > 1)
        { throw new DomainValidationException("Simulation/replay and real timing cannot be mixed in one run. Use a separate test event file."); }
        if (requested.Count > 1 && (requested.Any(x => x.ClockGroup is null) || requested.Select(x => x.ClockGroup).Distinct().Count() != 1))
        { throw new DomainValidationException("Several timing devices must share one synchronized clock group."); }
        if (string.IsNullOrWhiteSpace(operatorName)) { throw new DomainValidationException("An operator identity is required."); }
        var options = requested.Select(x => x with { Operator = operatorName.Trim() }).ToArray();
        await _captureOwnership.WaitAsync(ct);
        var switchKey = string.Join(",", previousSessionIds.Order());
        var newAttempt = false;
        try
        {
            if (previousSessionIds.Count == 0 && _activeCaptureIds.Count != 0)
            { throw new SeriesFileException("Timing is already receiving in this event file."); }
            CaptureSwitch? attempt = null;
            if (previousSessionIds.Count > 0 && !_captureSwitches.TryGetValue(switchKey, out attempt))
            {
                foreach (var previousOwner in previousSessionIds) { RequireCaptureOwner(previousOwner); }
                attempt = new(listId, options.Select(_ => _environment.NewId()).ToArray(), at);
                _captureSwitches.Add(switchKey, attempt); newAttempt = true;
            }
            else if (attempt is not null)
            {
                if (attempt.ListId != listId || attempt.Next.Length != options.Length)
                { throw new DomainValidationException("Resolve the pending run change before choosing another run."); }
                if (!previousSessionIds.All(_activeCaptureIds.Contains) && !attempt.Next.All(_activeCaptureIds.Contains))
                { throw new SeriesFileException("Only the active capture owner can change the run of these device sessions."); }
            }
            EnsureCaptureLease();
            var captures = await WriteAsync(async db =>
            {
                var listRow = await db.StartLists.SingleOrDefaultAsync(x => x.Id == listId, ct)
                    ?? throw new DomainValidationException("Select a saved start list.");
                if (await db.StartLists.AnyAsync(x => x.RunId == listRow.RunId && x.Revision > listRow.Revision, ct))
                { throw new DomainValidationException("A newer starting order exists. Select the latest start list."); }
                var list = await ReadListAsync(db, listRow, ct);
                if (attempt is not null && previousSessionIds.Count > 0)
                {
                    var previousRows = await db.Captures.Where(x => previousSessionIds.Contains(x.Id)).ToArrayAsync(ct);
                    if (previousRows.Length == previousSessionIds.Count && previousRows.All(x => x.CleanStop))
                    {
                        // The run change committed before its result reached the caller: return that exact boundary.
                        var committed = await db.Captures.Where(x => attempt.Next.Contains(x.Id)).ToArrayAsync(ct);
                        if (committed.Length != attempt.Next.Length || committed.Any(x => x.ListId != listId || x.CleanStop))
                        { throw new SeriesFileException("The previous run ended without the expected next sessions. Preserve the series for review."); }
                        return attempt.Next.Select(id => ToCapture(committed.Single(x => x.Id == id))).ToArray();
                    }
                }
                var old = await db.Captures.Where(x => x.ListId == listId).ToArrayAsync(ct);
                // Only received input decides the kind of a run; a session opened with the wrong source leaves no trace in it.
                var recorded = old.Length == 0 && !options[0].Simulation ? null : await ReadTimingAsync(db, listId, ct);
                var training = recorded is not null && TimingReplay.HasTrainingInput(recorded);
                if (!options[0].Simulation && training)
                { throw new DomainValidationException("This run has training times (simulator, replay or test import). Set them aside to use real timing."); }
                // A run that is training already goes on as training, whatever was decided in it before.
                if (options[0].Simulation && !training && TimingReplay.HasRealInput(recorded!, inputDecoders))
                { throw new DomainValidationException("This run has real times or decisions. Simulator and replay are off for this run."); }
                // Validate a list until actual timing began (a started run, genuine impulses or a non-queue decision). From
                // then on refusing to continue (for example after a later Run 1 correction) would strand the run; the start
                // list view still reports a changed source. An open or empty session and a pre-start queue move are not
                // timing, so they cannot bypass the check.
                if (!await HasActualTimingAsync(db, listId, ct))
                {
                    if (await HasStaleLateSourceAsync(db, list, ct))
                    { throw new DomainValidationException("The source start list changed. Recreate this run's start list before starting capture."); }
                    await ValidateStartPlanAsync(db, list.Plan, ct);
                    await ValidateTimingSourceAsync(db, list.Plan, listRow.SourceTimingVersion, ct);
                }
                var startedAt = attempt?.At ?? at;
                foreach (var previousId in previousSessionIds)
                {
                    var previous = await db.Captures.SingleAsync(x => x.Id == previousId, ct);
                    previous.StoppedAt = startedAt; previous.CleanStop = true;
                }
                var rows = options.Select((x, i) => new CaptureRow { Id = attempt?.Next[i] ?? _environment.NewId(), ListId = listId,
                    OptionsJson = JsonSerializer.Serialize(x), StartedAt = startedAt }).ToArray();
                db.Captures.AddRange(rows);
                return rows.Select(ToCapture).ToArray();
            }, ct);
            _activeCaptureIds = _activeCaptureIds.Except(previousSessionIds).Union(captures.Select(x => x.Id));
            return captures;
        }
        catch (DomainValidationException)
        {
            // Nothing was committed: a corrected request may choose another run.
            if (newAttempt) { _captureSwitches.Remove(switchKey); }
            ReleaseCaptureLeaseIfIdle();
            throw;
        }
        catch
        {
            ReleaseCaptureLeaseIfIdle();
            throw;
        }
        finally { _captureOwnership.Release(); }
    }

    private async Task<bool> HasPhysicalImpulsesAsync(SeriesDbContext db, CaptureSession session, CancellationToken ct)
    {
        var packets = await db.RawPackets.AsNoTracking().Where(x => x.SessionId == session.Id).OrderBy(x => x.Sequence).ToArrayAsync(ct);
        return TimingReplay.HasPhysicalImpulses(session, packets.Select(x => new RawTimingPacket(x.SessionId, x.Sequence, x.ReceivedAt,
            x.Protocol, x.Source, x.Stream, x.Bytes)), inputDecoders);
    }

    // A run whose starting order can no longer change: started, being captured now, or holding timing input. A pre-start
    // queue move (DecisionKind.StartOrder) is an order decision on this list, not timing: with queueMovesLock false it
    // does not count, so the list can still be redrawn. A malformed packet or heartbeat without a decoded impulse is not
    // timing either, as for capture start (HasActualTimingAsync). A redraw saves a new revision, so the raw input and any
    // training times stay unchanged on the revision that holds them.
    private async Task<bool> HasTimingInputAsync(SeriesDbContext db, Guid listId, CancellationToken ct, bool queueMovesLock = true)
    {
        if (await db.StartLists.AnyAsync(x => x.Id == listId && x.StartedAt != null, ct)
            || await HasAuditAsync(db, listId, queueMovesLock, ct)) { return true; }
        foreach (var row in await db.Captures.AsNoTracking().Where(x => x.ListId == listId).ToArrayAsync(ct))
        {
            if (_activeCaptureIds.Contains(row.Id) || await HasPhysicalImpulsesAsync(db, ToCapture(row), ct)) { return true; }
        }
        return false;
    }

    // Actual timing began: a started run, genuine impulses or a decision other than a queue move. An empty session, open
    // or closed, and queue moves do not count.
    private async Task<bool> HasActualTimingAsync(SeriesDbContext db, Guid listId, CancellationToken ct)
    {
        if (await db.StartLists.AnyAsync(x => x.Id == listId && x.StartedAt != null, ct)
            || await HasAuditAsync(db, listId, queueMovesCount: false, ct)) { return true; }
        foreach (var row in await db.Captures.AsNoTracking().Where(x => x.ListId == listId).ToArrayAsync(ct))
        {
            if (await HasPhysicalImpulsesAsync(db, ToCapture(row), ct)) { return true; }
        }
        return false;
    }

    private static async Task<bool> HasAuditAsync(SeriesDbContext db, Guid listId, bool queueMovesCount, CancellationToken ct)
    {
        if (queueMovesCount) { return await db.TimingAudit.AnyAsync(x => x.ListId == listId, ct); }
        foreach (var row in await db.TimingAudit.AsNoTracking().Where(x => x.ListId == listId).ToArrayAsync(ct))
        {
            if (ToAudit(row).After.Kind != DecisionKind.StartOrder) { return true; }
        }
        return false;
    }

    public async Task SetTrainingAsideAsync(Guid listId, long expectedRevision, CommandContext context, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(context.Operator)) { throw new DomainValidationException("An operator identity is required."); }
        await WriteDeskAsync(RaceChange.TrainingSetAside, context, async (db, _) =>
        {
            var row = await db.StartLists.AsNoTracking().SingleOrDefaultAsync(x => x.Id == listId, ct)
                ?? throw new DomainValidationException("Select a saved start list.");
            if (await db.StartLists.AnyAsync(x => x.RunId == row.RunId && x.Revision > row.Revision, ct))
            { throw new DomainValidationException("A newer starting order exists. Select the latest start list."); }
            var run = await db.Runs.AsNoTracking().SingleAsync(x => x.Id == row.RunId, ct);
            db.About(run.CompetitionId, run.Number);
            if (await db.Runs.AnyAsync(x => x.CompetitionId == run.CompetitionId && x.Gender == run.Gender && x.Number > run.Number, ct))
            { throw new DomainValidationException($"Run {run.Number + 1} was prepared from these training times. Use a separate event file for real timing."); }
            var sessions = (await db.Captures.AsNoTracking().Where(x => x.ListId == listId).ToArrayAsync(ct)).Select(ToCapture).ToArray();
            if (!sessions.Any(x => x.Options.Simulation)) { throw new DomainValidationException("This run has no training times."); }
            if (sessions.Any(x => _activeCaptureIds.Contains(x.Id))) { throw new DomainValidationException("Leave the Timing view before setting training times aside."); }
            if (TimingReplay.HasRealInput(await ReadTimingAsync(db, listId, ct), inputDecoders))
            { throw new DomainValidationException("This run has real times or decisions. They cannot be set aside."); }
            var next = new StartListRow { Id = _environment.NewId(), RunId = row.RunId, Revision = row.Revision + 1, CreatedAt = context.At, ApprovedAt = row.ApprovedAt,
                Operator = context.Operator.Trim(), Reason = $"Real timing: training times set aside with revision {row.Revision}",
                PlanJson = row.PlanJson, SourceTimingVersion = row.SourceTimingVersion };
            db.StartLists.Add(next);
            foreach (var entry in await db.StartListEntries.AsNoTracking().Where(x => x.ListId == listId).ToArrayAsync(ct))
            {
                db.StartListEntries.Add(new StartListEntryRow { ListId = next.Id, Position = entry.Position, Bib = entry.Bib,
                    CompetitorId = entry.CompetitorId, EntryJson = entry.EntryJson });
            }
            return true;
        }, expectedRevision, ct);
    }

    public Task AppendRawAsync(RawTimingPacket packet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        RequireCaptureOwner(packet.SessionId);
        return WriteAsync(async db =>
        {
            var session = await db.Captures.SingleOrDefaultAsync(x => x.Id == packet.SessionId, ct)
                ?? throw new SeriesFileException("Capture session is missing.");
            if (session.CleanStop) { throw new SeriesFileException("This capture session has already ended."); }
            var existing = await db.RawPackets.FindAsync([packet.SessionId, packet.Sequence], ct);
            if (existing is not null)
            {
                if (existing.ReceivedAt != packet.ReceivedAt || existing.Protocol != packet.Protocol || existing.Source != packet.Source
                    || existing.Stream != packet.Stream || !existing.Bytes.AsSpan().SequenceEqual(packet.Bytes))
                { throw new SeriesFileException("A raw timing sequence cannot be replaced."); }
                return true;
            }
            var last = await db.RawPackets.Where(x => x.SessionId == packet.SessionId).MaxAsync(x => (long?)x.Sequence, ct) ?? 0;
            if (packet.Sequence != last + 1) { throw new SeriesFileException("Raw timing packet sequence has a gap."); }
            db.RawPackets.Add(new() { SessionId = packet.SessionId, Sequence = packet.Sequence, ReceivedAt = packet.ReceivedAt,
                Protocol = packet.Protocol, Source = packet.Source, Stream = packet.Stream, Bytes = packet.Bytes.ToArray() });
            return true;
        }, ct);
    }

    public async Task EndCaptureAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default)
    {
        await _captureOwnership.WaitAsync(ct);
        try
        {
            RequireCaptureOwner(sessionId);
            await WriteAsync(async db =>
            {
                var session = await db.Captures.SingleAsync(x => x.Id == sessionId, ct);
                session.StoppedAt = at; session.CleanStop = true;
                return true;
            }, ct);
            _activeCaptureIds = _activeCaptureIds.Remove(sessionId);
            ReleaseCaptureLeaseIfIdle();
        }
        finally { _captureOwnership.Release(); }
    }

    public async Task<TimingAudit> AppendTimingAuditAsync(Guid listId, long expectedVersion, TimingDecision before,
        TimingDecision after, string operatorName, string reason, DateTimeOffset at, CommandContext? context, long? reversesId = null,
        bool startsRun = false, CancellationToken ct = default)
        => (await AppendTimingAuditBatchAsync(listId, expectedVersion, [new(before, after, reversesId)], operatorName,
            reason, at, context, startsRun, ct))[0];

    public async Task<IReadOnlyList<TimingAudit>> AppendTimingAuditBatchAsync(Guid listId, long expectedVersion,
        IReadOnlyList<TimingAuditChange> edits, string operatorName, string reason, DateTimeOffset at, CommandContext? context,
        bool startsRun = false, CancellationToken ct = default)
    {
        async Task<List<TimingAuditRow>> AddAsync(SeriesDbContext db)
        {
            if (context?.Timing is { } stamp)
            {
                if (context.Target is not { } target || stamp.ListId != listId || stamp.AuditVersion != expectedVersion ||
                    !await db.Series.AnyAsync(s => s.Id == target.SeriesId && s.Revision == stamp.SeriesRevision, ct) ||
                    stamp.SupportingSessions is { } count && await db.AuxiliaryCaptures.CountAsync(x => x.ListId == listId, ct) != count ||
                    stamp.SupportingPackets is { } packets && await (from raw in db.AuxiliaryRawPackets
                        join capture in db.AuxiliaryCaptures on raw.SessionId equals capture.Id
                        where capture.ListId == listId select raw.Sequence).CountAsync(ct) != packets ||
                    !await (from list in db.StartLists join run in db.Runs on list.RunId equals run.Id
                            where list.Id == listId && run.CompetitionId == target.CompetitionId && run.Number == target.Run
                            && !db.StartLists.Any(x => x.RunId == run.Id && x.Revision > list.Revision)
                            select list.Id).AnyAsync(ct))
                { throw new SeriesConflictException(); }
            }
            return await AddTimingAuditRowsAsync(db, listId, expectedVersion, edits, operatorName, reason, at, startsRun, ct);
        }
        if (context is not null) { return (await ChangeAsync(RaceChange.TimingDecision, context, AddAsync, ct)).Select(ToAudit).ToArray(); }
        // An impulse was assigned to a competitor automatically: the decision is saved, but nobody asked for a change. A person's
        // decision must never lose who asked for it, and a time that a person entered is assigned by a person.
        if (edits is not [{ ReversesId: null, Before: { Bib: null, Ignored: false }, After: { Kind: DecisionKind.Assignment, Bib: not null, Ignored: false, ObservationKey: { } key } }]
            || key.StartsWith(ManualTimestamp.KeyPrefix, StringComparison.Ordinal))
        { throw new ArgumentNullException(nameof(context), "Only the automatic assignment of an impulse is saved without who asked for it."); }
        using var idleLease = EnterChange(RaceChange.TimingDecision);
        return (await WriteAsync(AddAsync, ct)).Select(ToAudit).ToArray();
    }

    private static void ValidateAuditBatch(IReadOnlyList<TimingAuditChange> edits, string operatorName, string reason)
    {
        if (string.IsNullOrWhiteSpace(operatorName) || string.IsNullOrWhiteSpace(reason))
        { throw new DomainValidationException("Enter an operator and a reason for the timing change."); }
        if (edits.Count == 0 || edits.Select(x => TimingEngine.DecisionKey(x.After)).Distinct().Count() != edits.Count)
        { throw new DomainValidationException("A timing operation must change each target at most once."); }
        if (edits.Any(x => x.BatchId == Guid.Empty))
        { throw new DomainValidationException("A timing audit batch identifier must be non-empty when supplied."); }
    }

    // Validates and stages audit rows in the caller's transaction; the timing report approval commits them together with a draft
    // revision and an approval. Nothing is saved here: a failure leaves the caller to roll its transaction back.
    private async Task<List<TimingAuditRow>> AddTimingAuditRowsAsync(SeriesDbContext db, Guid listId, long expectedVersion,
        IReadOnlyList<TimingAuditChange> edits, string operatorName, string reason, DateTimeOffset at, bool startsRun, CancellationToken ct)
    {
        ValidateAuditBatch(edits, operatorName, reason);
        {
            var version = await db.TimingAudit.Where(x => x.ListId == listId).MaxAsync(x => (long?)x.Id, ct) ?? 0;
            if (version != expectedVersion) { throw new SeriesConflictException(); }
            var changes = (await db.TimingAudit.Where(x => x.ListId == listId).OrderBy(x => x.Id).ToArrayAsync(ct)).Select(ToAudit).ToArray();
            var list = await db.StartLists.SingleAsync(x => x.Id == listId, ct);
            var revision = await ReadListAsync(db, list, ct);
            // Before actual timing, an audit entry (a queue move too) needs a start order that still fits its source.
            if (!await HasActualTimingAsync(db, listId, ct))
            {
                if (await HasStaleLateSourceAsync(db, revision, ct))
                { throw new DomainValidationException("The source start list changed. Recreate this run's start list before making timing changes."); }
                await ValidateTimingSourceAsync(db, revision.Plan, list.SourceTimingVersion, ct);
            }
            var entries = revision.Plan.Entries;
            var run = await db.Runs.AsNoTracking().SingleAsync(x => x.Id == list.RunId, ct);
            db.About(run.CompetitionId, run.Number);
            HashSet<int>? forerunnerKeys = null;
            // Forerunners are not in the start list: they must be saved for this run in the race information.
            async Task<bool> IsSavedForerunnerAsync(int key)
                => (forerunnerKeys ??= await SavedForerunnerKeysAsync(db, run.CompetitionId, run.Number, ct)).Contains(key);
            var results = new List<TimingAuditRow>();
            foreach (var edit in edits)
            {
                var (before, after, reversesId) = edit;
                if (TimingEngine.DecisionKey(before) != TimingEngine.DecisionKey(after)) { throw new DomainValidationException("The correction targets must match."); }
                if (TimingEngine.CurrentDecision(after, changes) != before) { throw new SeriesConflictException(); }
                if (reversesId is { } undoId && !changes.Any(x => x.Id == undoId && x.After == before && x.Before == after))
                { throw new DomainValidationException("The undo must reverse a recorded change in this run."); }
                TimingEngine.ValidateDecisionShape(after);
                if (after.Kind == DecisionKind.Assignment)
                {
                    // A manual time is original operator input recorded by an earlier ManualTime decision in this run
                    // (or earlier in this batch); every other observation is device input in this run's raw journal.
                    var exists = ManualTimestamp.IsKey(after.ObservationKey)
                        ? TimingEngine.CurrentDecision(new(DecisionKind.ManualTime, after.ObservationKey), changes).Timestamp is not null
                        : await ReferencesRunInputAsync(db, listId, after.ObservationKey!, ct);
                    if (!exists) { throw new DomainValidationException("The observation must reference original data in this run."); }
                    if (after.Bib is { } bib && (TimingForerunner.IsKey(bib) ? !await IsSavedForerunnerAsync(bib) : !entries.Any(x => x.Bib == bib)))
                    { throw new DomainValidationException("Unknown bib."); }
                }
                else if (after.Kind == DecisionKind.ManualTime)
                {
                    if (after.Timestamp?.ReferenceKey is { } reference && !await ReferencesRunInputAsync(db, listId, reference, ct))
                    { throw new DomainValidationException("The manual time must reference device input in this run."); }
                    // EET reference times are original System A impulses of this run.
                    foreach (var pair in after.Timestamp?.Eet?.Pairs ?? [])
                    {
                        if (!await ReferencesRunInputAsync(db, listId, pair.AKey, ct))
                        { throw new DomainValidationException("The EET reference times must be device input in this run."); }
                    }
                }
                else if (after.Kind == DecisionKind.StartOrder)
                {
                    if (after.StartOrder is { } order)
                    {
                        var bibs = reversesId is null ? TimingEngine.ParseStartOrder(order)
                            : TimingEngine.OperatedStartOrder(revision.Plan, order);
                        if (!bibs.Order().SequenceEqual(entries.Select(x => x.Bib).Order()))
                        { throw new DomainValidationException("The start order must include every starter exactly once."); }
                    }
                }
                else if (after.CompetitorId is { } id && TimingForerunner.KeyOfId(id) is { } key)
                {
                    if (!await IsSavedForerunnerAsync(key)) { throw new DomainValidationException("Unknown starter."); }
                }
                else if (!entries.Any(x => x.Entrant.CompetitorId == after.CompetitorId))
                { throw new DomainValidationException("Unknown starter."); }
                var result = new TimingAuditRow { ListId = listId, At = at, Operator = operatorName.Trim(), Reason = reason.Trim(),
                    BeforeJson = JsonSerializer.Serialize(before), AfterJson = SerializeTimingDecision(after, edit.BatchId), ReversesId = reversesId };
                db.TimingAudit.Add(result);
                results.Add(result);
                changes = [.. changes, new(0, listId, at, operatorName.Trim(), reason.Trim(), before, after, reversesId)];
            }
            if (startsRun && list.StartedAt is null)
            {
                list.StartedAt = at;
                list.StartedBy = operatorName.Trim();
                // Like every other timing decision this leaves the series revision alone: the views that edit the series
                // stay current, and the started run is protected by its own lock (HasTimingInputAsync).
            }
            return results;
        }
    }

    private static async Task<bool> ReferencesRunInputAsync(SeriesDbContext db, Guid listId, string key, CancellationToken ct)
    {
        var parts = key.Split(':');
        return parts.Length >= 2 && Guid.TryParseExact(parts[0], "N", out var captureId)
            && await db.Captures.AnyAsync(x => x.Id == captureId && x.ListId == listId, ct)
            && (parts[1] == "interrupted" || (long.TryParse(parts[1], out var seq)
                && await db.RawPackets.AnyAsync(x => x.SessionId == captureId && x.Sequence == seq, ct)));
    }

    private void RequireCaptureOwner(Guid sessionId)
    {
        if (_captureLease is null || !_activeCaptureIds.Contains(sessionId))
        { throw new SeriesFileException("Only the active capture owner can append or close this device session."); }
    }

    private static CaptureSession ToCapture(CaptureRow row) => new(row.Id, row.ListId,
        StoredJson.Read<CaptureOptions>(row.OptionsJson, "capture settings"), row.StartedAt, row.StoppedAt, row.CleanStop);
    // Keep grouping in the existing journal payload, separate from the decision used by replay.
    private static string SerializeTimingDecision(TimingDecision decision, Guid? batchId)
    {
        if (batchId is null) { return JsonSerializer.Serialize(decision); }
        var json = JsonSerializer.SerializeToNode(decision)!.AsObject();
        json[nameof(TimingAudit.BatchId)] = JsonValue.Create(batchId.Value);
        return json.ToJsonString();
    }

    private static TimingAudit ToAudit(TimingAuditRow row)
    {
        var after = StoredJson.Read<TimingDecision>(row.AfterJson, "timing audit decision");
        using var json = JsonDocument.Parse(row.AfterJson);
        Guid? batchId = null;
        if (json.RootElement.TryGetProperty(nameof(TimingAudit.BatchId), out var batch))
        {
            if (batch.ValueKind != JsonValueKind.String || !batch.TryGetGuid(out var id) || id == Guid.Empty)
            { throw new SeriesFileException("The timing audit batch identifier is unreadable. Restore a verified backup."); }
            batchId = id;
        }
        return new(row.Id, row.ListId, row.At, row.Operator, row.Reason,
            StoredJson.Read<TimingDecision>(row.BeforeJson, "timing audit decision"), after, row.ReversesId) { BatchId = batchId };
    }
}
