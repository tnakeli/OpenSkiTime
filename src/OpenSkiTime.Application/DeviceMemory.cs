using System.Globalization;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Application;

// What a run does with the stored records of a device that listed its memory (the decoder tells them from new impulses).
// A record the computer already received changes nothing. One that it never received, although the device recorded it
// during this run, is offered as an unassigned impulse: the operator decides, it is never assigned automatically. Every
// other record (earlier runs, other days) is left out. The raw input keeps the whole listing.
// The memory is listed in the order it was recorded, so what follows a record received in this run is newer than it, on
// the same device clock. The decision depends only on stored packets and session times, so a replay reproduces it.
internal sealed class DeviceMemory(IReadOnlyList<RunWindow>? windows = null)
{
    private static readonly long s_recent = TimeSpan.FromSeconds(60).Ticks;
    // How far the receive time of an impulse may be from its place on the device's present clock when that clock ran on.
    private static readonly long s_ranOn = TimeSpan.FromSeconds(1).Ticks;
    private const string UncertainClock = ":memory";

    private sealed class Device
    {
        // With the time each was received; null for one that was found in the memory.
        public readonly Dictionary<(int Number, int Channel, long TimeOfDay), (TimingObservation Impulse, DateTimeOffset? At)> Received = [];
        public readonly HashSet<(int Channel, long TimeOfDay)> Times = [];
        // The clock of its latest input, as ClockContinuity decided it.
        public string? ClockId;
        // The listing being received.
        public long? Began;
        public int Records, Known, Offered;
        // Timing was opened in the middle of the listing: the instants of its records are unknown.
        public bool Unplaced;
        // The latest listed record that this run received: its clock is the clock of the records that follow.
        public TimingObservation? Anchor;
        public long Latest;
        // A listed record was received just when the present clock says it was recorded: the clock ran on since then.
        public bool RanOn;
        // Before the first received record: records whose numbers run on without a gap, and records of the last minute.
        public readonly List<TimingObservation> Consecutive = [], Recent = [];
    }

    private readonly Dictionary<string, Device> _devices = new(StringComparer.Ordinal);
    // When each session of this run began, in order. A session is known once it delivered something, live and in a replay alike.
    private readonly List<DateTimeOffset> _sessions = [];

    /// <summary>Information only passes on for the running clock; the run keeps everything else and the operator's notice.</summary>
    public static bool IsKept(TimingObservation observation) => observation.Kind != ObservationKind.Information || observation.Memory == DeviceMemoryRole.Notice;

    public IReadOnlyList<TimingObservation> Apply(CaptureSession session, DateTimeOffset receivedAt, IReadOnlyList<TimingObservation> observations)
    {
        if (!_sessions.Contains(session.StartedAt)) { _sessions.Add(session.StartedAt); }
        if (observations.Count == 0) { return observations; }
        var result = new List<TimingObservation>(observations.Count);
        foreach (var observation in observations)
        {
            var key = $"{session.Options.Device}|{session.Options.Endpoint}|{observation.Source}";
            if (observation.Memory is null)
            {
                if (observation is { Kind: ObservationKind.Impulse or ObservationKind.Information, ClockId.Length: > 0 }) { For(key).ClockId = observation.ClockId; }
                if (observation is { Kind: ObservationKind.Impulse, PhysicalChannel: not null, DeviceTicks: not null }) { Remember(For(key), observation, receivedAt); }
                result.Add(observation);
                continue;
            }
            var device = For(key);
            if (observation.Memory == DeviceMemoryRole.End) { result.AddRange(End(session, device, observation)); }
            else { result.AddRange(Offer(device, Record(session, receivedAt, device, observation))); }
        }
        return result;
    }

    private Device For(string key)
    {
        if (!_devices.TryGetValue(key, out var device)) { _devices.Add(key, device = new()); }
        return device;
    }

    private static int Number(TimingObservation x) => x.RecordNumber ?? x.SuggestedBib ?? 0;
    private static long TimeOfDay(TimingObservation x) => x.DeviceTicks!.Value % TimeSpan.TicksPerDay;

    private static void Remember(Device device, TimingObservation impulse, DateTimeOffset? at)
    {
        device.Received.TryAdd((Number(impulse), impulse.PhysicalChannel!.Value, TimeOfDay(impulse)), (impulse, at));
        device.Times.Add((impulse.PhysicalChannel.Value, TimeOfDay(impulse)));
    }

    // The records to offer now that this one was listed.
    private TimingObservation[] Record(CaptureSession session, DateTimeOffset receivedAt, Device device, TimingObservation record)
    {
        device.Began ??= receivedAt.UtcTicks;
        device.Records++;
        device.Unplaced |= record.SourceInstantTicks is null;
        var ticks = record.DeviceTicks!.Value;
        if (device.Received.TryGetValue((Number(record), record.PhysicalChannel!.Value, TimeOfDay(record)), out var received))
        {
            // The records right before it, numbered up to it without a gap, belong to the same device session, so also to this
            // run once it had begun.
            var began = _sessions.Min().UtcTicks;
            if (!Continues(device, record)) { device.Consecutive.Clear(); }
            var before = device.Consecutive.Where(x => x.SourceInstantTicks >= began && x.DeviceTicks <= ticks && Belongs(session, x)).ToArray();
            device.Known++; device.Anchor = received.Impulse; device.Latest = ticks;
            device.RanOn |= received.At is { } at && record.SourceInstantTicks is { } instant && Math.Abs(at.UtcTicks - instant) <= s_ranOn;
            device.Consecutive.Clear(); device.Recent.Clear();
            return before;
        }
        // The same time under another number: a bib changed on the device. The impulse itself was received.
        if (device.Times.Contains((record.PhysicalChannel.Value, TimeOfDay(record)))) { device.Known++; return []; }
        if (device.Anchor is not null && device.Latest - ticks > s_recent) { device.Anchor = null; } // the device clock was set back in between
        if (device.Anchor is not null)
        {
            device.Latest = Math.Max(device.Latest, ticks);
            return Belongs(session, record) ? [record] : [];
        }
        if (!Continues(device, record)) { device.Consecutive.Clear(); }
        if (record.RecordNumber is not null) { device.Consecutive.Add(record); }
        if (record.SourceInstantTicks >= device.Began - s_recent && record.SourceInstantTicks <= receivedAt.UtcTicks + s_recent) { device.Recent.Add(record); }
        else { device.Recent.Clear(); }
        return [];
    }

    // Whether the record has the next number after the ones kept. A bib number entered on the device says nothing about that.
    private static bool Continues(Device device, TimingObservation record)
        => device.Consecutive.Count == 0 || record.RecordNumber is { } number && number == device.Consecutive[^1].RecordNumber + 1;

    // A record made while another run was being timed is that run's, unless a session of this run had begun after it.
    private bool Belongs(CaptureSession session, TimingObservation record)
    {
        if (record.SourceInstantTicks is not { } instant) { return false; }
        var own = _sessions.Where(x => x.UtcTicks <= instant).Select(x => (long?)x.UtcTicks).Max() ?? long.MinValue;
        return windows?.Any(w => w.ListId != session.ListId && w.From.UtcTicks > own && w.From.UtcTicks <= instant
            && (w.To is not { } to || instant < to.UtcTicks)) != true;
    }

    private static IEnumerable<TimingObservation> Offer(Device device, TimingObservation[] records)
    {
        foreach (var record in records)
        {
            // A time deleted or typed on the device is no impulse, and a channel without a role has no place in the run.
            if (record.Memory == DeviceMemoryRole.WithdrawnRecord || record.Channel is null or >= 100) { continue; }
            var clock = device.Anchor;
            // The device clock did not verifiably run on since the anchor (it was set, or stood still). Whether this was
            // recorded before or after that is unknown, so it gets a clock of its own: an elapsed time with it needs review.
            var uncertain = clock is not null && !device.RanOn && !clock.ClockId.EndsWith(UncertainClock, StringComparison.Ordinal);
            var recovered = record with
            {
                Kind = ObservationKind.Impulse, Memory = DeviceMemoryRole.Recovered, SourceInstantTicks = null,
                DeviceTicks = clock is null ? record.DeviceTicks : clock.DeviceTicks + Nearest(TimeOfDay(record) - TimeOfDay(clock)),
                ClockId = uncertain ? clock!.ClockId + UncertainClock : clock?.ClockId ?? device.ClockId ?? record.ClockId,
                Message = "Not received when the device recorded it, found in its memory: " + record.Message
            };
            device.Offered++;
            Remember(device, recovered, null);
            yield return recovered;
        }
    }

    private IEnumerable<TimingObservation> End(CaptureSession session, Device device, TimingObservation end)
    {
        // No listed record was received in this run: only what was recorded around the listing itself can be this run's.
        var recent = device.Anchor is null ? device.Recent.Where(x => Belongs(session, x)).ToArray() : [];
        foreach (var record in Offer(device, recent)) { yield return record; }
        // One impulse sent again is no listing worth a message; one that this run does not know is.
        if (device.Records > 1 || device.Records > device.Known)
        {
            yield return end with { Memory = DeviceMemoryRole.Notice, Message = Describe(device) };
        }
        device.Began = null; device.Unplaced = false; device.Records = device.Known = device.Offered = 0; device.Anchor = null; device.Latest = 0; device.RanOn = false;
        device.Consecutive.Clear(); device.Recent.Clear();
    }

    private static string Describe(Device device)
    {
        string Text(int count, string one, string many) => count == 1 ? "1 " + one : $"{count.ToString("N0", CultureInfo.InvariantCulture)} {many}";
        var other = device.Records - device.Known - device.Offered;
        return $"The device sent its memory ({Text(device.Records, "record", "records")}). Stored records are not used as new impulses. "
            + (device.Offered > 0 ? $"{Text(device.Offered, "impulse", "impulses")} of this run had not been received: review in the unassigned impulses."
                : device.Unplaced ? "Timing was opened during the printout, so it was not checked for missing impulses: print again to check."
                : "No missing impulse of this run was found.")
            + (other > 0 ? $" {Text(other, "record", "records")} left out (another run or day, or deleted on the device)." : "");
    }

    private static long Nearest(long difference)
    {
        var within = (difference % TimeSpan.TicksPerDay + TimeSpan.TicksPerDay) % TimeSpan.TicksPerDay;
        return within > TimeSpan.TicksPerDay / 2 ? within - TimeSpan.TicksPerDay : within;
    }
}
