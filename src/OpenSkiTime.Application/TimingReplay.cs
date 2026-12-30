using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

public sealed record TimingReplayUnit(IReadOnlyList<CaptureSession> Sessions, IReadOnlyList<(CaptureSession Session, RawTimingPacket Packet)> Packets);

public static class TimingReplay
{
    // Session ownership is explicit: an open connection owned by the caller is not
    // an interrupted capture. Without that context, preserve recovery diagnostics.
    public static TimingSnapshot Restore(TimingReplayData data, ITimingDecoderFactory factory, IReadOnlySet<Guid>? activeSessionIds = null,
        IReadOnlyList<TimingForerunner>? forerunners = null)
        => Restore(data, factory, new ClockContinuity(), new DeviceMemory(data?.Windows), activeSessionIds, forerunners);

    internal static TimingSnapshot Restore(TimingReplayData data, ITimingDecoderFactory factory, ClockContinuity continuity, DeviceMemory memory,
        IReadOnlySet<Guid>? activeSessionIds = null, IReadOnlyList<TimingForerunner>? forerunners = null)
    {
        ArgumentNullException.ThrowIfNull(data); ArgumentNullException.ThrowIfNull(factory);
        var observations = new List<TimingObservation>();
        foreach (var unit in Units(data.Sessions, data.Packets))
        {
            var decoders = new StreamDecoders();
            foreach (var session in unit.Sessions) { session.Options.Validate(); }
            foreach (var (session, packet) in unit.Packets)
            {
                var superseded = new List<TimingObservation>();
                var decoder = decoders.For(factory, session, packet, superseded);
                observations.AddRange(memory.Apply(session, packet.ReceivedAt, superseded).Where(DeviceMemory.IsKept));
                // Device heartbeats (information) are read for clock continuity only, a listed device memory for impulses that were not received.
                observations.AddRange(memory.Apply(session, packet.ReceivedAt, continuity.Apply(session, packet,
                    Decode(decoder, packet, includeInformation: session.Options.ContinuesClock || session.Options.RecognizesDeviceMemory))).Where(DeviceMemory.IsKept));
            }
            foreach (var completed in decoders.Complete())
            {
                var session = unit.Sessions.Single(x => x.Id == completed.SessionId);
                observations.AddRange(memory.Apply(session, session.StoppedAt ?? session.StartedAt, [completed]).Where(DeviceMemory.IsKept));
            }
            foreach (var session in unit.Sessions.Where(x => !x.CleanStop && activeSessionIds?.Contains(x.Id) != true))
            {
                continuity.Interrupted(session);
                observations.Add(new($"{session.Id:N}:interrupted", session.Id, 0, session.Options.Endpoint,
                    $"interrupted:{session.Id:N}", ObservationKind.Invalid, null, null, 0, null, false, "",
                    "Capture ended unexpectedly. Recover missing impulses from device memory/backup and review before continuing."));
            }
        }
        return TimingEngine.Replay(data.List, observations, data.Audit, 0, 1, forerunners ?? data.Forerunners);
    }

    // Consecutive sessions of one multi-device capture (same clock group) replay as one unit, merged in receive order
    // while each session keeps its own sequence order. Every other session replays alone, exactly as before.
    public static IReadOnlyList<TimingReplayUnit> Units(IReadOnlyList<CaptureSession> sessions, IReadOnlyList<RawTimingPacket> packets)
    {
        ArgumentNullException.ThrowIfNull(sessions); ArgumentNullException.ThrowIfNull(packets);
        var bySession = packets.GroupBy(x => x.SessionId).ToDictionary(x => x.Key, x => x.OrderBy(p => p.Sequence).ToArray());
        var units = new List<TimingReplayUnit>();
        for (var i = 0; i < sessions.Count;)
        {
            var unit = new List<CaptureSession> { sessions[i] };
            var group = sessions[i].Options.ClockGroup;
            while (group is not null && i + unit.Count < sessions.Count && sessions[i + unit.Count].Options.ClockGroup == group)
            { unit.Add(sessions[i + unit.Count]); }
            i += unit.Count;
            var queues = unit.Select(x => bySession.GetValueOrDefault(x.Id) ?? []).ToArray();
            var positions = new int[unit.Count];
            var ordered = new List<(CaptureSession, RawTimingPacket)>(queues.Sum(x => x.Length));
            while (true)
            {
                var next = -1;
                for (var s = 0; s < unit.Count; s++)
                {
                    if (positions[s] < queues[s].Length
                        && (next < 0 || queues[s][positions[s]].ReceivedAt < queues[next][positions[next]].ReceivedAt)) { next = s; }
                }
                if (next < 0) { break; }
                ordered.Add((unit[next], queues[next][positions[next]++]));
            }
            units.Add(new(unit, ordered));
        }
        return units;
    }

    internal static IReadOnlyList<TimingObservation> Decode(ITimingDecoder decoder, RawTimingPacket packet, bool includeInformation = false)
    {
        try { return decoder.Feed(packet).Where(x => includeInformation || x.Kind != ObservationKind.Information).ToArray(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return [new($"{packet.SessionId:N}:{packet.Sequence}:decoder-error", packet.SessionId, packet.Sequence, packet.Source,
                $"{packet.SessionId:N}:{packet.Sequence}:decoder-error", ObservationKind.Invalid, null, null, 0, null, false, "",
                "Device decoder failed; original bytes retained. Review this input before using results.")];
        }
    }

    // Whether results of a run may be certified or sent to FIS: no training input, and not only decisions in a run that no
    // real device was ever used for.
    public static bool UsesTraining(TimingReplayData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return HasTrainingInput(data) || (data.Audit.Count > 0 && data.Sessions.Count > 0 && data.Sessions.All(x => x.Options.Simulation));
    }

    // Training input of a run: anything a simulator, replay file or test import delivered. A session that was only opened
    // is not input.
    public static bool HasTrainingInput(TimingReplayData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        return HasTrainingInput(data.Sessions, Delivered(data));
    }

    internal static bool HasTrainingInput(IReadOnlyList<CaptureSession> sessions, Func<CaptureSession, bool> delivered)
        => sessions.Any(x => x.Options.Simulation && delivered(x));

    // Real timing of a run: an impulse from a real device, or a decision that does not belong to training use.
    public static bool HasRealInput(TimingReplayData data, ITimingDecoderFactory? factory)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.Sessions.Any(s => !s.Options.Simulation && HasImpulses(s, data.Packets.Where(p => p.SessionId == s.Id), factory))
            || data.Audit.Any(a => !InTraining(data.Sessions, a, Delivered(data)));
    }

    private static Func<CaptureSession, bool> Delivered(TimingReplayData data)
        => s => data.Packets.Any(p => p.SessionId == s.Id && p.Protocol != TransportStatus);

    // A decision belongs to the source that was last in use when it was saved, also after that source was closed or
    // interrupted. A simulator that delivered nothing was never in use. Every decision is either training or real.
    private static bool InTraining(IReadOnlyList<CaptureSession> sessions, TimingAudit audit, Func<CaptureSession, bool> delivered)
        => sessions.Where(s => s.StartedAt <= audit.At && (!s.Options.Simulation || delivered(s)))
            .MaxBy(s => s.StartedAt)?.Options.Simulation == true;

    // Timing input that a run's starting order depends on: a recorded decision, or an impulse from any channel.
    // Opening the Timing view, device heartbeats and connection notices are not.
    public static bool HasInput(TimingReplayData data, ITimingDecoderFactory? factory)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.Audit.Count > 0 || data.Sessions.Any(s => HasImpulses(s, data.Packets.Where(p => p.SessionId == s.Id), factory));
    }

    // Whether a run holds actual timing that later runs take their results from: an impulse from any channel, or a decision
    // other than a pre-start queue move (also without any capture session, for results entered by corrections). An empty
    // session and queue-only activity are not timing, so pasted results stay in charge there. Shared by store and desktop.
    public static bool HasSourceTiming(TimingReplayData data, ITimingDecoderFactory? factory)
    {
        ArgumentNullException.ThrowIfNull(data);
        return data.Audit.Any(a => a.After.Kind != DecisionKind.StartOrder)
            || data.Sessions.Any(s => HasPhysicalImpulses(s, data.Packets.Where(p => p.SessionId == s.Id), factory));
    }

    // Same test for reports, where the messages have already been decoded.
    internal static bool HasSourceTiming(TimingReplayData data, TimingSnapshot snapshot)
    {
        if (data.Audit.Any(a => a.After.Kind != DecisionKind.StartOrder)) { return true; }
        var prior = data.Packets.Where(x => TimingProtocols.IsPriorRun(x.Protocol)).Select(x => (x.SessionId, x.Sequence)).ToHashSet();
        return snapshot.Observations.Any(x => IsPhysicalImpulse(x.Observation)
            && !prior.Contains((x.Observation.SessionId, x.Observation.ContentSequence ?? x.Observation.PacketSequence)));
    }

    // Ski-Alp-Pro impulses carry no physical channel yet, so the observation kind counts as well.
    private static bool IsPhysicalImpulse(TimingObservation observation)
        => observation.Memory is null && (observation.PhysicalChannel is not null || observation.Kind == ObservationKind.Impulse);

    public static bool HasInput(TimingReplayData data, TimingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(data); ArgumentNullException.ThrowIfNull(snapshot);
        // An impulse received while the previous run was still active (marked prior) is no input of this run unless an
        // operator assigned it, which is audited.
        var prior = data.Packets.Where(x => TimingProtocols.IsPriorRun(x.Protocol)).Select(x => (x.SessionId, x.Sequence)).ToHashSet();
        return data.Audit.Count > 0 || HasTrainingInput(data) || snapshot.Observations.Any(x => x.Observation is { PhysicalChannel: not null, Memory: null }
            && !prior.Contains((x.Observation.SessionId, x.Observation.ContentSequence ?? x.Observation.PacketSequence)));
    }

    // Training separation and the redraw lock count every delivered device message of a simulator or replay session, also a
    // malformed one. Without a decoder every device message counts, which only ever protects more than necessary.
    public static bool HasImpulses(CaptureSession session, IEnumerable<RawTimingPacket> packets, ITimingDecoderFactory? factory)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(packets);
        return session.Options.Simulation ? packets.Any(x => x.Protocol != TransportStatus) : HasPhysicalImpulses(session, packets, factory);
    }

    /// <summary>
    /// Whether a session holds at least one decoded physical impulse. Unlike <see cref="HasImpulses"/>, which counts every delivered packet
    /// for training separation, a simulator or replay session is decoded too, so a malformed packet preserved as raw input does not count as timing. Without a
    /// decoder every device message counts, which only ever protects more than necessary.
    /// </summary>
    public static bool HasPhysicalImpulses(CaptureSession session, IEnumerable<RawTimingPacket> packets, ITimingDecoderFactory? factory)
    {
        ArgumentNullException.ThrowIfNull(session); ArgumentNullException.ThrowIfNull(packets);
        var device = packets.Where(x => x.Protocol != TransportStatus).OrderBy(x => x.Sequence).ToArray();
        // Input received while the previous run was still active (marked prior) is no timing of this run: a line that
        // begins in it never counts, unless an operator assigned it (which is audited).
        var prior = device.Where(x => TimingProtocols.IsPriorRun(x.Protocol)).Select(x => x.Sequence).ToHashSet();
        if (factory is null) { return device.Any(x => !prior.Contains(x.Sequence)); }
        var decoders = new StreamDecoders();
        var superseded = new List<TimingObservation>();
        return device.Any(x => Decode(decoders.For(factory, session, x, superseded), x)
            .Any(o => IsPhysicalImpulse(o) && !prior.Contains(o.ContentSequence ?? o.PacketSequence)));
    }

    internal const string TransportStatus = "transport-status";

    public static string InputVersion(TimingReplayData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        // Every result assignment/change is audited. Heartbeats and unassigned gate noise
        // must not invalidate Run 2 while the device remains connected.
        return "results/v2:audit=" + (data.Audit.Count == 0 ? 0 : data.Audit[^1].Id).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public static bool InputVersionMatches(string? saved, string current)
    {
        ArgumentNullException.ThrowIfNull(current);
        // Older lists included raw packet counts/session closure before the audit suffix.
        return saved == current || (saved is not null && current.StartsWith("results/v2:audit=", StringComparison.Ordinal) && !saved.StartsWith("results/", StringComparison.Ordinal)
            && saved.EndsWith(current["results/v2".Length..], StringComparison.Ordinal));
    }

    /// <summary>
    /// Whether a saved version names a real audit position of the run: the trailing <c>audit=N</c> of the current and the
    /// older formats must parse and must not be newer than the run's latest audit entry.
    /// </summary>
    public static bool InputVersionPlausible(string? saved, string current)
    {
        ArgumentNullException.ThrowIfNull(current);
        return AuditPosition(saved) is { } was && AuditPosition(current) is { } now && was <= now;
    }

    /// <summary>
    /// The timing of a run as it stood at a saved audit version: the audit entries up to that position replayed over the
    /// same input. Binds a saved version to the results recorded with it, so a version cannot vouch for other results.
    /// Null when the version names no audit position.
    /// </summary>
    public static TimingReplayData? AtVersion(TimingReplayData data, string? version)
    {
        ArgumentNullException.ThrowIfNull(data);
        return AuditPosition(version) is { } position ? data with { Audit = data.Audit.Where(x => x.Id <= position).ToArray() } : null;
    }

    private static long? AuditPosition(string? version)
    {
        const string marker = "audit=";
        var at = version?.LastIndexOf(marker, StringComparison.Ordinal) ?? -1;
        return at >= 0 && long.TryParse(version![(at + marker.Length)..], System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var id) ? id : null;
    }
}
