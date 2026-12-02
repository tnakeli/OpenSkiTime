using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace OpenSkiTime.LiveTiming.Server;

public sealed class SessionStore
{
    // Publisher is the name of the key that created the session; tokens issued before it was added carry none (legacy).
    private sealed record Claims(Guid SessionId, long Expires, string? Publisher = null);
    // Generation and Revision identify the state for viewer synchronization; both are set whenever State is.
    private sealed record Entry(DateTimeOffset Expires, LiveSnapshot? State, RadioRoom? Radio = null, string? Generation = null, long Revision = 0,
        string? Publisher = null, DocumentRoom? Documents = null, LivePreDraw? PreDraw = null, long PreDrawSequence = 0);
    // PDF documents of one session: the manifest the publisher declared and the verified bytes received so far. RAM-only and
    // removed with the session (delete, Delete All Data, expiry, restart); mutated only under the store lock.
    private sealed class DocumentRoom
    {
        public LiveDocumentInfo[] Manifest = [];
        public LiveDocumentInfo[] Listed = [];
        public string[]? KeepFileNames;
        public readonly Dictionary<string, byte[]> Bytes = [];
    }
    // Race radio of one session: worker health and a RAM-only ring of clips. Removed with the session (delete, Delete All
    // Data, expiry); nothing is written to disk. Mutated only under the store lock.
    private sealed class RadioRoom
    {
        public bool Enabled;
        public bool BudgetExhausted;
        public DateTimeOffset? Heartbeat;
        public long Sequence;
        public readonly List<StoredClip> Clips = [];
        // Background music: the operator's playlist and the tracks received so far. Kept while the radio is disabled, so
        // saving radio settings does not upload the music again; removed with the session or by a new playlist.
        public RadioMusicTrack[] Playlist = [];
        public readonly Dictionary<string, byte[]> Music = [];
        public RadioStatusReply Reply() => new(RadioMusic.PlaylistId(Playlist), Playlist.Where(x => !Music.ContainsKey(x.Id)).Select(x => x.Id).ToArray());
    }
    private sealed record StoredClip(RadioClipInfo Info, RacePhase[] Phases, RadioCondition[] Conditions, string ContentType, byte[] Audio);
    private readonly Dictionary<Guid, Entry> _sessions = [];
    // Deletion markers do not take session capacity; they stay until their token expires (see Create for the per-key bound).
    private readonly Dictionary<Guid, (DateTimeOffset Expires, string? Publisher)> _deleted = [];
    private readonly Lock _gate = new();
    private readonly byte[] _key;
    private readonly TimeProvider _time;
    private readonly int _capacity;
    private readonly int _perPublisher;
    private readonly int _markersPerPublisher;
    private readonly HashSet<string>? _publishers;
    private readonly TimeSpan _lifetime;
    private readonly long _radioBytes;
    private readonly long _musicBytes;
    private readonly long _documentBytes;
    // At most half of the server's connections may carry a PDF upload (a stored-document retry included), so result publishing always finds a free one.
    private readonly int _maxUploads;
    private readonly int _maxDownloads;
    private int _downloads;
    public SessionStore(IConfiguration config, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(config); ArgumentNullException.ThrowIfNull(time);
        _time = time;
        var key = config["LiveTiming:SigningKey"] ?? throw new InvalidOperationException("LiveTiming signing key is required (base64, at least 32 bytes).");
        _key = Convert.FromBase64String(key);
        if (_key.Length < 32) { throw new InvalidOperationException("LiveTiming signing key needs at least 32 bytes."); }
        _capacity = Math.Clamp(config.GetValue("LiveTiming:MaxSessions", 100), 1, 10000);
        // One publisher key holds at most this many live sessions, so no single key can take the whole server.
        _perPublisher = Math.Clamp(config.GetValue("LiveTiming:MaxSessionsPerPublisher", 25), 1, _capacity);
        _markersPerPublisher = _perPublisher * 4;
        // Tokens of a key removed from the configuration stop working; without configured keys (tests) every name is accepted.
        _publishers = config["LiveTiming:PublisherKeys"] is { } keys
            ? PublisherKeys.Parse(keys).Select(x => x.Name).ToHashSet(StringComparer.OrdinalIgnoreCase) : null;
        _lifetime = TimeSpan.FromDays(Math.Clamp(config.GetValue("LiveTiming:TokenDays", 14), 1, 14));
        _radioBytes = Math.Clamp(config.GetValue("LiveTiming:RadioMaxMegabytes", 64), 1, 1024) * 1024L * 1024L;
        _musicBytes = Math.Clamp(config.GetValue("LiveTiming:RadioMusicMaxMegabytes", 256), 0, 4096) * 1024L * 1024L;
        _documentBytes = Math.Clamp(config.GetValue("LiveTiming:DocumentMaxMegabytes", LiveDocuments.DefaultServerBytes / (1024 * 1024)), 1, 4096) * 1024L * 1024L;
        var maxConnections = LiveDocumentEndpoints.MaxConnections(config);
        _maxUploads = maxConnections / 2;
        // Keep the remaining connections available for results and other requests.
        _maxDownloads = maxConnections / 4;
    }
    public LiveSession Create(string publicBase, string publisher)
    {
        ArgumentNullException.ThrowIfNull(publicBase); ArgumentException.ThrowIfNullOrEmpty(publisher);
        lock (_gate)
        {
            Prune();
            // Markers are bounded per key by refusing new sessions, never by forgetting a revocation before its token expires.
            if (_sessions.Count >= _capacity || Owned(publisher) >= _perPublisher || Markers(publisher) >= _markersPerPublisher)
            { throw new LiveCapacityException(); }
            var id = Guid.NewGuid(); var expires = _time.GetUtcNow().Add(_lifetime);
            _sessions.Add(id, new(expires, null, Publisher: publisher));
            var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new Claims(id, expires.ToUnixTimeSeconds(), publisher)));
            var signature = Convert.ToBase64String(HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(payload)));
            return new(id, payload + "." + signature, expires, publicBase.TrimEnd('/') + "/r/" + id);
        }
    }
    /// <summary>
    /// The token's expiry and publisher when it is signed by this server, names this session, has not expired, belongs to a
    /// configured publisher key (a legacy token without a publisher is accepted until it expires) and the session was not deleted.
    /// </summary>
    public LiveGrant? Authorize(Guid id, string token)
    {
        ArgumentNullException.ThrowIfNull(token);
        try
        {
            var parts = token.Split('.');
            if (parts.Length != 2 || token.Length > 2048) { return null; }
            var signature = Convert.FromBase64String(parts[1]);
            if (!CryptographicOperations.FixedTimeEquals(signature, HMACSHA256.HashData(_key, Encoding.UTF8.GetBytes(parts[0])))) { return null; }
            var claims = JsonSerializer.Deserialize<Claims>(Convert.FromBase64String(parts[0]));
            if (claims is null || claims.SessionId != id || claims.Expires <= _time.GetUtcNow().ToUnixTimeSeconds()) { return null; }
            if (claims.Publisher is { } publisher && _publishers is not null && !_publishers.Contains(publisher)) { return null; }
            lock (_gate) { return _deleted.ContainsKey(id) ? null : new LiveGrant(DateTimeOffset.FromUnixTimeSeconds(claims.Expires), claims.Publisher); }
        }
        catch (Exception ex) when (ex is FormatException or JsonException or ArgumentOutOfRangeException) { return null; }
    }
    public LiveSnapshot? Read(Guid id)
    {
        lock (_gate) { Prune(); return _sessions.GetValueOrDefault(id)?.State; }
    }
    /// <summary>
    /// The session's state with its generation and revision, or its status without state: Deleted while a deletion marker
    /// exists in this server's RAM, otherwise Awaiting (created but unpublished, not restored after a restart, or unknown).
    /// </summary>
    public LiveSyncState Sync(Guid id)
    {
        lock (_gate)
        {
            Prune();
            if (_sessions.GetValueOrDefault(id) is { State: { } state, Generation: { } generation } entry)
            { return new(LiveSessionStatus.Live, generation, entry.Revision, state); }
            return new(_deleted.ContainsKey(id) ? LiveSessionStatus.Deleted : LiveSessionStatus.Awaiting, null, 0, null);
        }
    }
    public IReadOnlyList<LiveSessionSummary> List()
    {
        lock (_gate)
        {
            Prune();
            return _sessions.Where(x => x.Value.State is not null).Select(x => (Id: x.Key, State: x.Value.State!))
                .OrderByDescending(x => x.State.Competition.Date).ThenByDescending(x => x.State.UpdatedAt).ThenBy(x => x.Id)
                .Select(x => new LiveSessionSummary(x.Id, x.State.Competition.Name, x.State.Competition.Place, x.State.Competition.Discipline,
                    x.State.Competition.Date, x.State.Competition.Gender, x.State.Competition.Category, x.State.Competition.IsFis,
                    x.State.Competition.Codex, x.State.UpdatedAt, x.State.Paused)).ToArray();
        }
    }
    public string InstanceId { get; } = Guid.NewGuid().ToString("N");

    public LiveSyncStateV2 SyncV2(Guid id)
    {
        lock (_gate)
        {
            Prune();
            if (_sessions.GetValueOrDefault(id) is { PreDraw: { } preDraw } entry)
            { return new(LiveSessionStatusV2.PreDraw, entry.Generation, entry.Revision, null, preDraw); }

            var live = Sync(id);
            return new((LiveSessionStatusV2)live.Status, live.Generation, live.Revision, live.State);
        }
    }

    public IReadOnlyList<LiveSessionSummaryV2> ListV2()
    {
        lock (_gate)
        {
            Prune();
            return _sessions.Where(x => x.Value.State is not null || x.Value.PreDraw is not null)
                .Select(x =>
                {
                    var (id, entry) = x;
                    var competition = entry.State?.Competition ?? entry.PreDraw!.Competition;
                    return new LiveSessionSummaryV2(id, competition.Name, competition.Place, competition.Discipline,
                        competition.Date, competition.Gender, competition.Category, competition.IsFis, competition.Codex,
                        entry.State?.UpdatedAt ?? entry.PreDraw!.UpdatedAt, entry.State?.Paused ?? entry.PreDraw!.Paused,
                        entry.State is null ? LiveSessionStatusV2.PreDraw : LiveSessionStatusV2.Live);
                })
                .OrderByDescending(x => x.Date).ThenByDescending(x => x.UpdatedAt).ThenBy(x => x.SessionId).ToArray();
        }
    }

    public LiveSyncStateV2 ReplacePreDraw(Guid id, LiveGrant grant, LivePreDraw state, string instance, long sequence)
    {
        ArgumentNullException.ThrowIfNull(grant);
        ArgumentNullException.ThrowIfNull(state);
        lock (_gate)
        {
            if (instance != InstanceId) { throw new LiveConflictException(LivePreDraw.InstanceChanged); }
            Prune();
            if (_deleted.ContainsKey(id)) { throw new LiveValidationException("Session was deleted."); }
            var entry = _sessions.GetValueOrDefault(id);
            if (entry?.State is not null) { throw new LiveConflictException(LivePreDraw.AlreadyPublished); }
            if (sequence <= (entry?.PreDrawSequence ?? 0)) { throw new LiveConflictException(LivePreDraw.StaleWrite); }
            state.Validate();
            if (entry is null && (_sessions.Count >= _capacity || grant.Publisher is { } publisher && Owned(publisher) >= _perPublisher))
            { throw new LiveCapacityException(); }

            var generation = entry?.Generation ?? NewGeneration();
            var revision = (entry?.Revision ?? 0) + 1;
            _sessions[id] = (entry ?? new(grant.Expires, null, Publisher: grant.Publisher)) with
            { PreDraw = state, PreDrawSequence = sequence, Generation = generation, Revision = revision };
            return new(LiveSessionStatusV2.PreDraw, generation, revision, null, state);
        }
    }

    public LiveSyncStateV2? PausePreDraw(Guid id)
    {
        lock (_gate)
        {
            Prune();
            if (_sessions.GetValueOrDefault(id) is not { PreDraw: { } state } entry) { return null; }
            var next = state with { Paused = true };
            _sessions[id] = entry with { PreDraw = next, Revision = entry.Revision + 1 };
            return new(LiveSessionStatusV2.PreDraw, entry.Generation, entry.Revision + 1, null, next);
        }
    }

    private static string NewGeneration() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));

    public LiveChange Replace(Guid id, LiveGrant grant, LiveSnapshot state, string? transitionFrom = null)
    {
        ArgumentNullException.ThrowIfNull(grant); ArgumentNullException.ThrowIfNull(state);
        if (transitionFrom is null) { state.Validate(); }
        lock (_gate)
        {
            Prune();
            if (_deleted.ContainsKey(id)) { throw new LiveValidationException("Session was deleted."); }
            var existing = _sessions.GetValueOrDefault(id);
            if (transitionFrom is not null && (existing?.PreDraw is null || existing.Generation != transitionFrom))
            { throw new LiveConflictException(LivePreDraw.TransitionNotApplicable); }
            if (transitionFrom is not null) { state.Validate(); }
            if (existing?.PreDraw is not null && state.Runs.Single(run => run.Number == state.CurrentRun).StartOrder.Length == 0)
            { throw new LiveValidationException("A pre-draw transition requires a non-empty start order."); }

            // A session restored after a restart takes a slot again, within the same global and per-publisher limits as creation.
            if (!_sessions.ContainsKey(id) && (_sessions.Count >= _capacity || grant.Publisher is { } publisher && Owned(publisher) >= _perPublisher))
            { throw new LiveCapacityException(); }
            var expires = grant.Expires;
            // State created from nothing (first publish, or a restore after a server restart) starts a new generation.
            var change = existing is { State: { } before, Generation: { } generation }
                ? new LiveChange(generation, existing.Revision + 1, before, state)
                : new LiveChange(NewGeneration(), 1, null, state);
            // A full replacement keeps the session's radio, so a publisher resync never silences it.
            _sessions[id] = (existing ?? new(expires, null, Publisher: grant.Publisher))
                with { Expires = expires, State = state, PreDraw = null, Generation = change.Generation, Revision = change.Revision };
            return change;
        }
    }
    public LiveChange Apply(Guid id, LiveEvent update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_gate)
        {
            Prune();
            var entry = _sessions.GetValueOrDefault(id);
            var state = entry?.State ?? throw new LiveConflictException();
            if (!Enum.IsDefined(update.Kind) || update.Result is null) { throw new LiveValidationException("Invalid event."); }
            LiveSnapshot.ValidateResult(update.Result, state.Competition.IntermediateCount);
            var matches = update.Kind switch
            {
                LiveEventKind.DNS => update.Result.Status == LiveStatus.DNS,
                LiveEventKind.DNF => update.Result.Status == LiveStatus.DNF,
                LiveEventKind.DSQ => update.Result.Status == LiveStatus.DSQ,
                LiveEventKind.CompetitorStarted => update.Result.Status == LiveStatus.OnCourse,
                LiveEventKind.IntermediateTime => update.Result.Status == LiveStatus.OnCourse && update.Result.Splits.Length > 0,
                LiveEventKind.CompetitorFinished => update.Result.Status == LiveStatus.Finished,
                _ => true
            };
            if (!matches || update.At == default) { throw new LiveValidationException("Event kind and result do not match."); }
            if (update.Version != state.Version + 1) { throw new LiveConflictException(); }
            var run = state.Runs.FirstOrDefault(x => x.Number == update.Run);
            if (run is null || !run.StartOrder.Contains(update.Result.Bib)) { throw new LiveValidationException("Event racer is absent from start list."); }
            var results = run.Results.Where(x => x.Bib != update.Result.Bib).Append(update.Result).OrderBy(x => x.Bib).ToArray();
            var next = state with { Version = update.Version, UpdatedAt = update.At,
                Runs = state.Runs.Select(x => x.Number == run.Number ? x with { Results = results } : x).ToArray() };
            _sessions[id] = entry! with { State = next, Revision = entry.Revision + 1 };
            return new(entry.Generation!, entry.Revision + 1, state, next);
        }
    }
    /// <summary>Marks published state paused; null when the session has no state, which leaves nothing to pause or send.</summary>
    public LiveChange? Pause(Guid id)
    {
        lock (_gate)
        {
            Prune();
            var entry = _sessions.GetValueOrDefault(id);
            if (entry?.State is not { } state) { return null; }
            var next = state with { Paused = true };
            _sessions[id] = entry with { State = next, Revision = entry.Revision + 1 };
            return new(entry.Generation!, entry.Revision + 1, state, next);
        }
    }
    /// <summary>
    /// Removes the session and keeps a deletion marker until its token expires, so the token can never recreate it. Deleting
    /// frees the session's slot and never fails; a publisher holding its maximum of markers cannot create sessions (Create).
    /// </summary>
    public void Delete(Guid id, LiveGrant grant)
    {
        ArgumentNullException.ThrowIfNull(grant);
        lock (_gate)
        {
            Prune();
            _sessions.Remove(id);
            _deleted[id] = (grant.Expires, grant.Publisher);
        }
    }
    /// <summary>Worker heartbeat with the server's receive time. Disabling removes every clip at once.</summary>
    public RadioStatusReply RadioStatus(Guid id, RadioStatusUpdate update)
    {
        ArgumentNullException.ThrowIfNull(update);
        lock (_gate)
        {
            Prune();
            var room = Room(id);
            room.Enabled = update.Enabled; room.BudgetExhausted = update.BudgetExhausted; room.Heartbeat = _time.GetUtcNow();
            if (!update.Enabled) { room.Clips.Clear(); }
            return room.Reply();
        }
    }
    /// <summary>
    /// Replaces the session's music playlist after validating it completely. Tracks of the new playlist already received
    /// are kept; others are dropped. A playlist reserves nothing server-wide: the server-wide music limit counts received
    /// tracks (AddMusic), so declared tracks that never arrive cannot block other sessions.
    /// </summary>
    public RadioStatusReply SetMusic(Guid id, RadioMusicPlaylist playlist)
    {
        ArgumentNullException.ThrowIfNull(playlist);
        RadioMusic.Validate(playlist);
        lock (_gate)
        {
            Prune();
            var room = Room(id);
            // Per-session limits count declared sizes, so a kept track must be declared with its real size.
            if (playlist.Tracks.Any(x => room.Music.TryGetValue(x.Id, out var kept) && kept.Length != x.Bytes))
            { throw new LiveValidationException("Invalid radio music playlist."); }
            room.Playlist = playlist.Tracks;
            foreach (var stale in room.Music.Keys.Where(x => playlist.Tracks.All(t => t.Id != x)).ToArray()) { room.Music.Remove(stale); }
            return room.Reply();
        }
    }
    /// <summary>
    /// Stores one track of the current playlist; the bytes must be the MP3 the playlist declares. The server-wide music limit
    /// counts the tracks stored by every session and refuses a track that would exceed it (503).
    /// </summary>
    public RadioStatusReply AddMusic(Guid id, string trackId, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        lock (_gate)
        {
            Prune();
            var room = Room(id);
            if (room.Playlist.FirstOrDefault(x => x.Id == trackId) is not { } track) { throw new LiveConflictException(); }
            if (!RadioMusic.Matches(track, data)) { throw new LiveValidationException("Invalid radio music track."); }
            var stored = _sessions.Values.Sum(x => x.Radio?.Music.Where(m => x.Radio != room || m.Key != track.Id).Sum(m => (long)m.Value.Length) ?? 0);
            if (stored + data.Length > _musicBytes) { throw new LiveCapacityException(); }
            room.Music[track.Id] = data;
            return room.Reply();
        }
    }
    public byte[]? MusicAudio(Guid id, string trackId)
    {
        lock (_gate) { Prune(); return _sessions.GetValueOrDefault(id)?.Radio?.Music.GetValueOrDefault(trackId); }
    }
    /// <summary>
    /// Validates the complete clip before mutation, then appends it to the session ring. The oldest clips are evicted per
    /// session (count and bytes). Over the server-wide byte limit, the oldest clip of the session holding the most clip
    /// bytes goes first, so uploads cannot evict a session that holds less than the uploader. Repeated uploads of one clip
    /// are ignored.
    /// </summary>
    public void AddClip(Guid id, RadioClipUpload clip)
    {
        ArgumentNullException.ThrowIfNull(clip);
        var now = _time.GetUtcNow();
        RadioPlayback.Validate(clip, out var audio);
        lock (_gate)
        {
            Prune();
            var room = Room(id);
            // A disabled radio stays disabled: a late upload after the worker disabled this target is refused.
            if (!room.Enabled) { throw new LiveConflictException(); }
            if (room.Clips.Any(x => x.Info.ClipId == clip.ClipId)) { return; }
            room.Heartbeat = now; // An upload proves the worker is alive; the budget flag stays as last reported.
            room.Clips.Add(new(new(clip.ClipId, clip.BatchId, ++room.Sequence, clip.Line, clip.LineCount, clip.Host, clip.Priority, clip.Interruptible,
                now, now.AddSeconds(clip.LifetimeSeconds), clip.DurationMs), clip.Phases, clip.Conditions, clip.ContentType, audio));
            room.Clips.RemoveAll(x => x.Info.ExpiresAt <= now);
            while (room.Clips.Count > RadioPlayback.MaxClipsPerSession || room.Clips.Sum(x => (long)x.Audio.Length) > RadioPlayback.MaxSessionBytes)
            { room.Clips.RemoveAt(0); }
            while (_sessions.Values.Sum(x => x.Radio?.Clips.Sum(c => (long)c.Audio.Length) ?? 0) > _radioBytes)
            {
                // Within that session the clip received first goes first; lifetimes differ, so expiry would not identify it.
                var largest = _sessions.Values.Where(x => x.Radio?.Clips.Count > 0).Select(x => x.Radio!)
                    .MaxBy(x => x.Clips.Sum(c => (long)c.Audio.Length))!;
                largest.Clips.RemoveAt(0);
            }
        }
    }
    /// <summary>Whether the play control shows, and the clips still valid for the latest state, phase and time.</summary>
    public RadioAnnouncement Announce(Guid id)
    {
        lock (_gate)
        {
            Prune();
            var entry = _sessions.GetValueOrDefault(id);
            var now = _time.GetUtcNow();
            if (entry?.Radio is not { } room || entry.State is not { } state) { return new(false, [], now, []); }
            room.Clips.RemoveAll(x => x.Info.ExpiresAt <= now);
            var available = RadioPlayback.Available(room.Enabled, room.BudgetExhausted, room.Heartbeat, state, now);
            return new(available, available ? room.Clips.Where(x => RadioPlayback.Playable(state, now, x.Info.ExpiresAt, x.Phases, x.Conditions)).Select(x => x.Info).ToArray() : [], now,
                available ? room.Playlist.Where(x => room.Music.ContainsKey(x.Id)).Select(x => x.Id).ToArray() : []);
        }
    }
    public (byte[] Audio, string ContentType)? ClipAudio(Guid id, Guid clipId)
    {
        lock (_gate)
        {
            Prune();
            var entry = _sessions.GetValueOrDefault(id);
            var clip = entry?.Radio?.Clips.FirstOrDefault(x => x.Info.ClipId == clipId);
            // Served only while still true: a correction after the announcement makes the audio unavailable at once.
            return clip is null || entry!.State is not { } state || !RadioPlayback.Playable(state, _time.GetUtcNow(), clip.Info.ExpiresAt, clip.Phases, clip.Conditions)
                ? null : (clip.Audio, clip.ContentType);
        }
    }
    /// <summary>The server-wide limit for stored PDF documents, as reported to publishers.</summary>
    public LiveDocumentCapability DocumentCapability => LiveDocuments.Capability(_documentBytes);
    /// <summary>
    /// Declares the session's desired documents. An atomic selection retains published copies by filename until a verified
    /// replacement is ready; removed selections leave the listing immediately. A legacy manifest keeps only its listed IDs.
    /// The reply names missing bytes. Declaring a manifest reserves no server-wide memory.
    /// </summary>
    public LiveDocumentManifestReply SetDocuments(Guid id, LiveDocumentManifest manifest) => SetDocuments(id, manifest, out _);

    internal LiveDocumentManifestReply SetDocuments(Guid id, LiveDocumentManifest manifest, out bool listingChanged)
    {
        ArgumentNullException.ThrowIfNull(manifest); LiveDocuments.Validate(manifest);
        lock (_gate)
        {
            Prune();
            var room = DocumentsOf(id);
            var previous = room.Listed;
            // A kept document must be declared with its real size, because the per-session limits count declared sizes.
            if (manifest.Documents.Any(x => room.Bytes.TryGetValue(x.Id, out var kept) && kept.Length != x.Bytes)) { throw new LiveValidationException("Invalid live document manifest."); }
            if (manifest.KeepFileNames is { } keep)
            {
                var retained = room.Listed.Where(x => keep.Contains(x.FileName, StringComparer.Ordinal)).ToArray();
                var unchanged = retained.Where(old => manifest.Documents.All(next => next.FileName != old.FileName && next.Id != old.Id)).ToArray();
                if (manifest.Documents.Length + unchanged.Length > LiveDocuments.MaxDocuments
                    || manifest.Documents.Sum(x => (long)x.Bytes) + unchanged.Sum(x => (long)x.Bytes) > LiveDocuments.MaxSessionBytes)
                { throw new LiveValidationException("The selected and retained documents exceed the session limit."); }
                room.Listed = retained;
            }
            room.Manifest = [.. manifest.Documents];
            room.KeepFileNames = manifest.KeepFileNames;
            UpdateDocumentListing(room);
            listingChanged = !previous.SequenceEqual(room.Listed);
            return new([.. room.Manifest.Where(x => !room.Bytes.ContainsKey(x.Id)).Select(x => x.Id)]);
        }
    }
    /// <summary>The manifest entry an upload of this ID would have to match; null when the session has no such listed document.</summary>
    public LiveDocumentInfo? DocumentSlot(Guid id, string documentId)
    {
        lock (_gate) { Prune(); return _sessions.GetValueOrDefault(id)?.Documents?.Manifest.FirstOrDefault(x => x.Id == documentId); }
    }
    /// <summary>
    /// A reserved share of the server-wide document memory for one upload in flight; disposing releases it. Declared is the manifest
    /// entry the reservation was made for, and the only size the upload may use. AlreadyStored: the document is stored already, so
    /// no bytes are reserved, the body is only validated, and the upload still occupies one of the limited upload slots.
    /// </summary>
    public sealed class UploadReservation : IDisposable
    {
        private readonly SessionStore _store; private readonly (Guid, string) _key; private readonly long _bytes; private int _released;
        internal UploadReservation(SessionStore store, (Guid, string) key, LiveDocumentInfo declared, bool stored)
        { _store = store; _key = key; Declared = declared; AlreadyStored = stored; _bytes = stored ? 0 : declared.Bytes; }
        public LiveDocumentInfo Declared { get; }
        public bool AlreadyStored { get; }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) { lock (_store._gate) { _store._uploads.Remove(_key); _store._uploadBytes -= _bytes; } }
        }
    }
    // The exact bytes reserved for each upload in flight, so a manifest change cannot make a release or commit use another size.
    private readonly Dictionary<(Guid, string), long> _uploads = [];
    private long _uploadBytes;
    // Buffers held by running downloads. A removed document stays charged to the server-wide limit until its last download ends.
    private readonly Dictionary<byte[], int> _leases = new(ReferenceEqualityComparer.Instance);
    // Stored documents plus buffers that were removed but are still being sent. Called under the store lock.
    private long DocumentBytesInUse()
    {
        var stored = _sessions.Values.Sum(x => x.Documents?.Bytes.Values.Sum(b => (long)b.Length) ?? 0);
        if (_leases.Count == 0) { return stored; }
        var live = new HashSet<byte[]>(_sessions.Values.SelectMany(x => x.Documents is { } d ? d.Bytes.Values : Enumerable.Empty<byte[]>()), ReferenceEqualityComparer.Instance);
        return stored + _leases.Keys.Where(x => !live.Contains(x)).Sum(x => (long)x.Length);
    }
    /// <summary>
    /// Looks up the manifest entry and reserves exactly its byte count in one locked step, before the buffer is allocated or any byte is
    /// read: stored documents plus all uploads in flight never exceed the limit (503 otherwise, nothing evicted). 409 when the document
    /// is not listed or is already being uploaded (a retry of a stored document included). A stored document returns a reservation with
    /// AlreadyStored that reserves no bytes. Every reservation takes an upload slot (503 when all are taken), so uploads never use all connections.
    /// </summary>
    public UploadReservation ReserveUpload(Guid id, string documentId)
    {
        lock (_gate)
        {
            Prune();
            var room = _sessions.GetValueOrDefault(id)?.Documents;
            if (room?.Manifest.FirstOrDefault(x => x.Id == documentId) is not { } declared) { throw new LiveConflictException(); }
            if (_uploads.ContainsKey((id, documentId))) { throw new LiveConflictException(); }
            if (_uploads.Count >= _maxUploads) { throw new LiveCapacityException(); }
            if (room.Bytes.ContainsKey(documentId)) { _uploads[(id, documentId)] = 0; return new(this, (id, documentId), declared, true); }
            if (DocumentBytesInUse() + _uploadBytes + declared.Bytes > _documentBytes) { throw new LiveCapacityException(); }
            _uploads[(id, documentId)] = declared.Bytes; _uploadBytes += declared.Bytes;
            return new(this, (id, documentId), declared, false);
        }
    }
    /// <summary>
    /// Stores the bytes of a listed document after verifying size, <c>%PDF-</c> prefix and SHA-256 against the manifest; the
    /// hash is computed outside the lock. Over the server-wide limit the upload is refused (503) and no other session loses
    /// anything. A repeated upload of a stored document changes nothing. Uploads in flight of other documents keep their reservations.
    /// </summary>
    public bool AddDocument(Guid id, string documentId, byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var declared = DocumentSlot(id, documentId) ?? throw new LiveConflictException();
        if (!LiveDocuments.Matches(declared, data)) { throw new LiveValidationException("Invalid live document."); }
        lock (_gate)
        {
            Prune();
            // The manifest may have changed while the body was read: the bytes must still be the declared document.
            if (_sessions.GetValueOrDefault(id)?.Documents is not { } room || room.Manifest.All(x => x != declared)) { throw new LiveConflictException(); }
            if (room.Bytes.ContainsKey(documentId)) { return false; }
            // This upload's own reservation is part of _uploadBytes at the size that was reserved; other uploads in flight must still fit.
            var reserved = _uploads.GetValueOrDefault((id, documentId));
            if (reserved != 0 && reserved != data.Length) { throw new LiveConflictException(); }
            if (DocumentBytesInUse() + _uploadBytes - reserved + data.Length > _documentBytes) { throw new LiveCapacityException(); }
            var previous = room.Listed;
            room.Bytes[documentId] = data;
            UpdateDocumentListing(room);
            return !previous.SequenceEqual(room.Listed);
        }
    }
    private static void UpdateDocumentListing(DocumentRoom room)
    {
        if (room.KeepFileNames is not { } keep)
        {
            room.Listed = [.. room.Manifest.Where(x => room.Bytes.ContainsKey(x.Id))];
        }
        else
        {
            var listed = room.Listed.ToList();
            // Make room for growing slots by applying ready replacements which shrink the list first.
            var ready = room.Manifest.Where(x => room.Bytes.ContainsKey(x.Id))
                .OrderBy(x => x.Bytes - listed.Where(old => old.FileName == x.FileName || old.Id == x.Id).Sum(old => old.Bytes)).ToArray();
            foreach (var next in ready)
            {
                var other = listed.Where(old => old.FileName != next.FileName && old.Id != next.Id).ToList();
                if (other.Count >= LiveDocuments.MaxDocuments || other.Sum(x => (long)x.Bytes) + next.Bytes > LiveDocuments.MaxSessionBytes)
                { continue; }
                other.Add(next);
                listed = other;
            }
            room.Listed = [.. listed.OrderBy(x => Array.IndexOf(keep, x.FileName))];
        }
        foreach (var stale in room.Bytes.Keys.Where(id => room.Manifest.All(x => x.Id != id) && room.Listed.All(x => x.Id != id)).ToArray())
        {
            room.Bytes.Remove(stale);
        }
    }

    /// <summary>Whether the session's active manifest still lists this exact document and its bytes are stored; checked after a validated retry.</summary>
    public bool IsStored(Guid id, LiveDocumentInfo declared)
    {
        ArgumentNullException.ThrowIfNull(declared);
        lock (_gate)
        {
            Prune();
            return _sessions.GetValueOrDefault(id)?.Documents is { } room && room.Manifest.Any(x => x == declared) && room.Bytes.ContainsKey(declared.Id);
        }
    }
    /// <summary>The documents of the session that can be downloaded now, in manifest order.</summary>
    public LiveDocumentInfo[] Documents(Guid id)
    {
        lock (_gate)
        {
            Prune();
            return _sessions.GetValueOrDefault(id)?.Documents is { } room ? [.. room.Listed] : [];
        }
    }
    /// <summary>A document's metadata and bytes, only while the session's active manifest lists it and its bytes were received.</summary>
    public (LiveDocumentInfo Info, byte[] Bytes)? Document(Guid id, string documentId)
    {
        lock (_gate)
        {
            Prune();
            return _sessions.GetValueOrDefault(id)?.Documents is { } room && room.Listed.FirstOrDefault(x => x.Id == documentId) is { } info
                && room.Bytes.TryGetValue(documentId, out var bytes) ? (info, bytes) : null;
        }
    }
    /// <summary>
    /// Like Document, for a download: the buffer stays charged to the server-wide limit until the lease is disposed, even when the
    /// document is removed meanwhile. The caller must dispose the lease when the response ends or aborts.
    /// </summary>
    public (LiveDocumentInfo Info, byte[] Bytes, IDisposable Lease)? LeaseDocument(Guid id, string documentId)
    {
        lock (_gate)
        {
            if (Document(id, documentId) is not { } found) { return null; }
            if (_downloads >= _maxDownloads) { throw new LiveCapacityException(); }
            _downloads++;
            _leases[found.Bytes] = _leases.GetValueOrDefault(found.Bytes) + 1;
            return (found.Info, found.Bytes, new Lease(this, found.Bytes));
        }
    }
    private sealed class Lease(SessionStore store, byte[] bytes) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) { return; }
            lock (store._gate)
            {
                store._downloads--;
                if (store._leases.GetValueOrDefault(bytes) <= 1) { store._leases.Remove(bytes); } else { store._leases[bytes]--; }
            }
        }
    }
    /// <summary>Every live session, with or without published state.</summary>
    public IReadOnlyList<Guid> Sessions()
    {
        lock (_gate) { Prune(); return _sessions.Keys.ToArray(); }
    }
    public IReadOnlyList<Guid> RadioSessions()
    {
        lock (_gate) { Prune(); return _sessions.Where(x => x.Value.Radio is not null).Select(x => x.Key).ToArray(); }
    }
    // Radio needs published state; a session the publisher has not restored after a restart answers 409 until it has.
    private RadioRoom Room(Guid id)
    {
        if (_sessions.GetValueOrDefault(id) is not { State: not null } entry) { throw new LiveConflictException(); }
        if (entry.Radio is { } room) { return room; }
        room = new RadioRoom();
        _sessions[id] = entry with { Radio = room };
        return room;
    }
    // Documents, like radio, need published state; a session not restored after a restart answers 409 until it has.
    private DocumentRoom DocumentsOf(Guid id)
    {
        if (_sessions.GetValueOrDefault(id) is not { } entry || (entry.State is null && entry.PreDraw is null)) { throw new LiveConflictException(); }
        if (entry.Documents is { } room) { return room; }
        room = new DocumentRoom();
        _sessions[id] = entry with { Documents = room };
        return room;
    }
    // Publisher names compare like configured key names: case-insensitively.
    private static bool SamePublisher(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    private int Owned(string publisher) => _sessions.Values.Count(x => SamePublisher(x.Publisher, publisher));
    private int Markers(string publisher) => _deleted.Values.Count(x => SamePublisher(x.Publisher, publisher));
    private void Prune()
    {
        var now = _time.GetUtcNow();
        foreach (var id in _sessions.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray()) { _sessions.Remove(id); }
        foreach (var id in _deleted.Where(x => x.Value.Expires <= now).Select(x => x.Key).ToArray()) { _deleted.Remove(id); }
    }
}
/// <summary>What a valid session token grants: its expiry and the publisher key that created the session (null for a legacy token).</summary>
public sealed record LiveGrant(DateTimeOffset Expires, string? Publisher);
/// <summary>One accepted mutation: the new state, its generation and revision, and the state it replaced (null when new).</summary>
public sealed record LiveChange(string Generation, long Revision, LiveSnapshot? Before, LiveSnapshot State);
public sealed class LiveCapacityException : Exception;
public sealed class LiveConflictException(string message = "Full snapshot required.") : Exception(message);
