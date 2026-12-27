using System.Buffers.Binary;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Gives the application the times, draw seeds and racer identities of a recorded race, so that running its steps again
/// makes the same race. The draw sorts racers without a federation code by their identity, so those are needed too.
/// </summary>
internal sealed class RecordedEnvironment
{
    private readonly RaceRecording _recording;
    private readonly StepClock _clock = new();
    private readonly Queue<string> _seeds = [];
    private readonly Queue<Guid> _racers = [];
    private readonly object _gate = new();
    private Dictionary<(string Surname, string FirstName), Guid> _recordedRacers = [];
    private Dictionary<(string Competition, int Run, int Revision), StartListPlan> _recordedLists = [];
    private int _number;

    private RecordedEnvironment(RaceRecording recording)
    {
        _recording = recording;
        Environment = new(_clock, NewId, NewSeed, DesktopRaceDriver.Operator);
    }

    public RaceEnvironment Environment { get; }

    public static async Task<RecordedEnvironment> ReadAsync(RaceRecording recording)
    {
        var result = new RecordedEnvironment(recording);
        await RaceRecording.WithCopyAsync(recording.EventFile, async workspace =>
        {
            result._recordedRacers = (await workspace.ReadCompetitorDeskAsync()).Competitors.ToDictionary(x => (x.Values.Surname, x.Values.FirstName), x => x.Id);
            foreach (var competition in (await workspace.ReadAsync()).Competitions)
            {
                foreach (var list in (await workspace.ReadStartListsAsync(competition.Id)).Revisions)
                { result._recordedLists[(competition.Values.ShortLabel, list.Plan.RunNumber, list.Revision)] = list.Plan; }
            }
            return true;
        });
        return result;
    }

    /// <summary>Prepares what the application will ask for during the step.</summary>
    public async Task BeforeAsync(RaceStep step, SeriesWorkspace workspace)
    {
        _clock.Now = step.Clock ?? throw new InvalidOperationException($"The recording {_recording.Name} does not say when a step was done.");
        lock (_gate) { _seeds.Clear(); _racers.Clear(); }
        switch (step)
        {
            case PasteEntries paste:
                foreach (var row in paste.Table.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1).Select(x => x.Split('\t'))) { Racer(row[1], row[2]); }
                break;
            case AddLateEntry late: Racer(late.Surname, late.FirstName); break;
            case Draw draw: await SeedsAsync(workspace, draw.Competition, draw.Run, null); break;
            case ArrangeBlocks blocks: await SeedsAsync(workspace, blocks.Competition, blocks.Run, null); break;
            case DrawBlockAgain again: await SeedsAsync(workspace, again.Competition, again.Run, again.Classes); break;
        }
    }

    /// <summary>A step that asked for fewer identities than expected made other racers than the recorded ones.</summary>
    public void After(RaceStep step)
    {
        lock (_gate)
        { if (_racers.Count > 0) { throw new InvalidOperationException($"{step.GetType().Name} asked for {_racers.Count} racer identities less than when it was recorded."); } }
    }

    private void Racer(string surname, string firstName) { lock (_gate) { _racers.Enqueue(_recordedRacers[(surname, firstName)]); } }

    // The next revision of the start list in the recording has the seeds that this step used.
    private async Task SeedsAsync(SeriesWorkspace workspace, string competition, int run, string? onlyBlock)
    {
        var id = (await workspace.ReadAsync()).Competitions.Single(x => x.Values.ShortLabel == competition).Id;
        var revision = 1 + (await workspace.ReadStartListsAsync(id)).Revisions.Where(x => x.Plan.RunNumber == run).Select(x => x.Revision).DefaultIfEmpty().Max();
        if (!_recordedLists.TryGetValue((competition, run, revision), out var plan)) { return; }
        lock (_gate)
        {
            if (plan.Setup is not { } setup) { _seeds.Enqueue(plan.Seed); return; }
            foreach (var block in setup.Blocks.Where(x => onlyBlock is null || string.Join(" + ", x.Classes) == onlyBlock)) { _seeds.Enqueue(block.Seed); }
        }
    }

    private string NewSeed()
    { lock (_gate) { return _seeds.TryDequeue(out var seed) ? seed : throw new InvalidOperationException("The application drew where it did not draw when the race was recorded."); } }

    private Guid NewId()
    {
        lock (_gate)
        {
            if (_racers.TryDequeue(out var racer)) { return racer; }
            // Every other identity is only a name. A rising number gives the same ones every time.
            Span<byte> bytes = stackalloc byte[16];
            BinaryPrimitives.WriteInt32BigEndian(bytes[12..], ++_number);
            bytes[0] = 0x05;
            return new(bytes, bigEndian: true);
        }
    }

    // The clock stands still during a step, so nothing depends on how fast the test runs.
    private sealed class StepClock : TimeProvider
    {
        private long _ticks = DateTimeOffset.UnixEpoch.UtcTicks;
        public DateTimeOffset Now { set => Volatile.Write(ref _ticks, value.UtcTicks); }
        public override DateTimeOffset GetUtcNow() => new(Volatile.Read(ref _ticks), TimeSpan.Zero);
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Volatile.Read(ref _ticks);
        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }
}
