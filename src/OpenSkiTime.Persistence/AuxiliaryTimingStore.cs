using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Persistence;

internal sealed partial class SqliteSeriesFileSession : IAuxiliaryTimingStore
{
    private readonly ConcurrentDictionary<Guid, AuxiliaryTimingRole> _auxiliaryCaptureIds = new();
    // Several sessions may serve one role only when they belong to the same multi-device capture (clock group).
    private readonly ConcurrentDictionary<Guid, string?> _auxiliaryCaptureGroups = new();
    private readonly HashSet<Guid> _closedAuxiliaryIds = [];
    private sealed record AuxiliarySwitch(Guid[] Previous, Guid[] Next, Guid ListId, DateTimeOffset At);
    private readonly Dictionary<Guid, AuxiliarySwitch> _auxiliarySwitches = [];

    public async Task<AuxiliaryTimingData> ReadAuxiliaryTimingAsync(Guid listId, CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            await using var transaction = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
            await db.Database.UseTransactionAsync(transaction, ct);
            return await ReadAuxiliaryTimingAsync(db, listId, ct);
        }
        catch (Exception ex) when (ex is SqliteException or JsonException or IOException or UnauthorizedAccessException)
        { throw new SeriesFileException("Auxiliary evidence could not be read. Preserve this file and check storage.", ex); }
    }

    // Reads through the caller's context and transaction (same snapshot, no second connection). AsNoTracking only.
    internal static async Task<AuxiliaryTimingData> ReadAuxiliaryTimingAsync(SeriesDbContext db, Guid listId, CancellationToken ct)
    {
        if (!await db.StartLists.AsNoTracking().AnyAsync(x => x.Id == listId, ct))
        { throw new DomainValidationException("Select a saved start list for auxiliary evidence."); }
        var sessions = (await db.AuxiliaryCaptures.AsNoTracking().Where(x => x.ListId == listId).ToArrayAsync(ct))
            .OrderBy(x => x.StartedAt).ThenBy(x => x.Id).Select(ToAuxiliaryCapture).ToArray();
        var ids = sessions.Select(x => x.Capture.Id).ToArray();
        var packets = await db.AuxiliaryRawPackets.AsNoTracking().Where(x => ids.Contains(x.SessionId)).ToArrayAsync(ct);
        return new(listId, sessions, packets.Select(x => new RawTimingPacket(x.SessionId, x.Sequence,
            x.ReceivedAt, x.Protocol, x.Source, x.Stream, x.Bytes)).ToArray()) { Windows = await ReadRunWindowsAsync(db, ct) };
    }

    public async Task<IReadOnlyList<RunWindow>> ReadRunWindowsAsync(CancellationToken ct = default)
    {
        CheckOpen();
        try
        {
            await using var db = await SqliteSeriesFileStore.NewContextAsync(FilePath, SqliteOpenMode.ReadWrite, ct);
            return await ReadRunWindowsAsync(db, ct);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        { throw new SeriesFileException("Auxiliary evidence could not be read. Preserve this file and check storage.", ex); }
    }

    // Session metadata only: every A session and every live supporting-clock session of the series.
    private static async Task<IReadOnlyList<RunWindow>> ReadRunWindowsAsync(SeriesDbContext db, CancellationToken ct)
    {
        var primary = await db.Captures.AsNoTracking().Select(x => new { x.ListId, x.StartedAt, x.StoppedAt }).ToArrayAsync(ct);
        var auxiliary = await db.AuxiliaryCaptures.AsNoTracking().Where(x => x.Live).Select(x => new { x.ListId, x.StartedAt, x.StoppedAt }).ToArrayAsync(ct);
        return RunWindows.From(primary.Concat(auxiliary).Select(x => (x.ListId, x.StartedAt, x.StoppedAt)));
    }

    public async Task<AuxiliaryCaptureSession> BeginAuxiliaryCaptureAsync(Guid listId, AuxiliaryTimingRole role,
        CaptureOptions options, string operatorName, DateTimeOffset at, bool live, CancellationToken ct = default)
    {
        AuxiliaryTimingValidation.Validate(role, options);
        if (string.IsNullOrWhiteSpace(operatorName)) { throw new DomainValidationException("An operator identity is required."); }
        options = options with { Operator = operatorName.Trim() };
        await _captureOwnership.WaitAsync(ct);
        try
        {
            var sameRole = _auxiliaryCaptureIds.Where(x => x.Value == role).Select(x => x.Key).ToArray();
            if (sameRole.Length != 0 && (options.ClockGroup is null
                || sameRole.Any(id => _auxiliaryCaptureGroups.GetValueOrDefault(id) != options.ClockGroup)))
            { throw new DomainValidationException("An auxiliary source is already connected for this role."); }
            EnsureCaptureLease();
            var result = await WriteAsync(async db =>
            {
                var list = await db.StartLists.SingleOrDefaultAsync(x => x.Id == listId, ct)
                    ?? throw new DomainValidationException("Select a saved start list for auxiliary evidence.");
                if (await db.StartLists.AnyAsync(x => x.RunId == list.RunId && x.Revision > list.Revision, ct))
                { throw new DomainValidationException("Choose the latest start-list revision for auxiliary capture."); }
                var row = new AuxiliaryCaptureRow { Id = _environment.NewId(), ListId = listId, Role = role, Live = live,
                    OptionsJson = JsonSerializer.Serialize(options), StartedAt = at };
                db.AuxiliaryCaptures.Add(row);
                return ToAuxiliaryCapture(row);
            }, ct);
            _auxiliaryCaptureIds.TryAdd(result.Capture.Id, role);
            _auxiliaryCaptureGroups[result.Capture.Id] = options.ClockGroup;
            return result;
        }
        catch { ReleaseCaptureLeaseIfIdle(); throw; }
        finally { _captureOwnership.Release(); }
    }

    public Task AppendAuxiliaryRawAsync(RawTimingPacket packet, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(packet);
        RequireAuxiliaryOwner(packet.SessionId);
        return WriteAsync(async db =>
        {
            var session = await db.AuxiliaryCaptures.SingleOrDefaultAsync(x => x.Id == packet.SessionId, ct)
                ?? throw new SeriesFileException("Auxiliary capture session is missing.");
            if (session.CleanStop) { throw new SeriesFileException("This auxiliary capture session has already ended."); }
            var existing = await db.AuxiliaryRawPackets.FindAsync([packet.SessionId, packet.Sequence], ct);
            if (existing is not null)
            {
                if (existing.ReceivedAt != packet.ReceivedAt || existing.Protocol != packet.Protocol
                    || existing.Source != packet.Source || existing.Stream != packet.Stream
                    || !existing.Bytes.AsSpan().SequenceEqual(packet.Bytes))
                { throw new SeriesFileException("An original auxiliary packet cannot be replaced."); }
                return true;
            }
            var last = await db.AuxiliaryRawPackets.Where(x => x.SessionId == packet.SessionId)
                .MaxAsync(x => (long?)x.Sequence, ct) ?? 0;
            if (packet.Sequence != last + 1) { throw new SeriesFileException("Auxiliary packet sequence has a gap."); }
            db.AuxiliaryRawPackets.Add(new() { SessionId = packet.SessionId, Sequence = packet.Sequence,
                ReceivedAt = packet.ReceivedAt, Protocol = packet.Protocol, Source = packet.Source,
                Stream = packet.Stream, Bytes = packet.Bytes.ToArray() });
            return true;
        }, ct);
    }

    public async Task<AuxiliaryCaptureSession> SwitchAuxiliaryCaptureAsync(Guid sessionId, Guid listId,
        DateTimeOffset at, CancellationToken ct = default)
        => (await SwitchAuxiliaryCaptureGroupAsync([sessionId], listId, at, ct))[0];

    public async Task<IReadOnlyList<AuxiliaryCaptureSession>> SwitchAuxiliaryCaptureGroupAsync(
        IReadOnlyList<Guid> previousSessionIds, Guid listId, DateTimeOffset at, CancellationToken ct = default)
    {
        var ids = previousSessionIds.ToArray();
        if (ids.Length == 0 || ids.Distinct().Count() != ids.Length)
        { throw new DomainValidationException("Supply every device of the auxiliary clock once."); }
        await _captureOwnership.WaitAsync(ct);
        try
        {
            // Reserve the same successor IDs across both a rollback and a lost acknowledgement.
            var attempt = _auxiliarySwitches.GetValueOrDefault(ids[0]);
            if (attempt is not null && (attempt.ListId != listId || !ids.SequenceEqual(attempt.Previous)))
            { throw new DomainValidationException("Resolve the pending auxiliary run change before choosing another run."); }
            var owned = attempt is not null && !_auxiliaryCaptureIds.ContainsKey(ids[0]) ? attempt.Next : ids;
            foreach (var id in owned) { RequireAuxiliaryOwner(id); }
            var role = _auxiliaryCaptureIds[owned[0]];
            if (!_auxiliaryCaptureIds.Where(x => x.Value == role).Select(x => x.Key).ToHashSet().SetEquals(owned)
                || ids.Any(id => _auxiliarySwitches.GetValueOrDefault(id) != attempt))
            { throw new DomainValidationException("Switch the whole auxiliary clock together."); }

            var change = attempt ?? new AuxiliarySwitch(ids, ids.Select(_ => _environment.NewId()).ToArray(), listId, at);
            foreach (var id in ids) { _auxiliarySwitches[id] = change; }
            AuxiliaryCaptureSession[] next;
            try { next = await WriteAsync(db => SwitchAuxiliaryGroupAsync(db, change, role, ct), ct); }
            catch (DomainValidationException)
            {
                foreach (var id in ids) { _auxiliarySwitches.Remove(id); }
                throw;
            }
            if (owned == ids)
            {
                for (var i = 0; i < ids.Length; i++)
                {
                    _auxiliaryCaptureIds.TryRemove(ids[i], out _);
                    _auxiliaryCaptureGroups.TryRemove(ids[i], out var group);
                    _auxiliaryCaptureIds[change.Next[i]] = role;
                    _auxiliaryCaptureGroups[change.Next[i]] = group;
                    _closedAuxiliaryIds.Add(ids[i]);
                }
            }
            return next;
        }
        finally { _captureOwnership.Release(); }
    }

    private static async Task<AuxiliaryCaptureSession[]> SwitchAuxiliaryGroupAsync(SeriesDbContext db,
        AuxiliarySwitch change, AuxiliaryTimingRole role, CancellationToken ct)
    {
        var rows = await db.AuxiliaryCaptures.Where(x => change.Previous.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
        if (rows.Count != change.Previous.Length || rows.Values.Any(x => x.Role != role) ||
            rows.Values.Select(x => x.ListId).Distinct().Count() != 1)
        { throw new SeriesFileException("The auxiliary clock sessions do not match. Preserve the series for review."); }
        var previous = change.Previous.Select(id => rows[id]).ToArray();
        if (previous.Any(x => !x.Live)) { throw new DomainValidationException("Temporary imports remain in their selected run."); }
        if (previous.Any(x => x.CleanStop))
        {
            var committed = await db.AuxiliaryCaptures.Where(x => change.Next.Contains(x.Id)).ToDictionaryAsync(x => x.Id, ct);
            if (previous.Any(x => !x.CleanStop || x.StoppedAt != change.At) ||
                previous.Where((x, i) => !committed.TryGetValue(change.Next[i], out var row) || !row.Live || row.CleanStop ||
                    row.StartedAt != change.At || row.ListId != change.ListId || row.Role != role || row.OptionsJson != x.OptionsJson).Any())
            { throw new SeriesFileException("The auxiliary run ended without the expected next sessions. Preserve the series for review."); }
            return change.Next.Select(id => ToAuxiliaryCapture(committed[id])).ToArray();
        }
        var list = await db.StartLists.SingleOrDefaultAsync(x => x.Id == change.ListId, ct)
            ?? throw new DomainValidationException("Select a saved start list for auxiliary capture.");
        if (await db.StartLists.AnyAsync(x => x.RunId == list.RunId && x.Revision > list.Revision, ct))
        { throw new DomainValidationException("Choose the latest start-list revision for auxiliary capture."); }
        var next = previous.Select((x, i) => new AuxiliaryCaptureRow { Id = change.Next[i], ListId = change.ListId,
            Role = role, Live = true, OptionsJson = x.OptionsJson, StartedAt = change.At }).ToArray();
        foreach (var row in previous) { row.StoppedAt = change.At; row.CleanStop = true; }
        db.AuxiliaryCaptures.AddRange(next);
        return next.Select(ToAuxiliaryCapture).ToArray();
    }

    public async Task EndAuxiliaryCaptureAsync(Guid sessionId, DateTimeOffset at, CancellationToken ct = default)
    {
        await _captureOwnership.WaitAsync(ct);
        try
        {
            // A retry after a caller observed an uncertain commit must not reacquire or release another owner's lease.
            if (_closedAuxiliaryIds.Contains(sessionId)) { return; }
            RequireAuxiliaryOwner(sessionId);
            await WriteAsync(async db =>
            {
                var row = await db.AuxiliaryCaptures.SingleAsync(x => x.Id == sessionId, ct);
                row.StoppedAt ??= at; row.CleanStop = true;
                return true;
            }, ct);
            _auxiliaryCaptureIds.TryRemove(sessionId, out _);
            _auxiliaryCaptureGroups.TryRemove(sessionId, out _);
            _closedAuxiliaryIds.Add(sessionId);
            ReleaseCaptureLeaseIfIdle();
        }
        finally { _captureOwnership.Release(); }
    }

    private void RequireAuxiliaryOwner(Guid sessionId)
    {
        if (_captureLease is null || !_auxiliaryCaptureIds.ContainsKey(sessionId))
        { throw new SeriesFileException("Only this auxiliary capture's owner can append or close its session."); }
    }
    private static AuxiliaryCaptureSession ToAuxiliaryCapture(AuxiliaryCaptureRow row) => new(
        new(row.Id, row.ListId, StoredJson.Read<CaptureOptions>(row.OptionsJson, "auxiliary capture settings"), row.StartedAt, row.StoppedAt, row.CleanStop),
        row.Role, row.Live);
}
