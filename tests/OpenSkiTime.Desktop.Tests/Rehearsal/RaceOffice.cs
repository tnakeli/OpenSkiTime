using System.Globalization;
using System.Text;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Tests.FullRace;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>An invented racer. Points are for the discipline of the race; a club racer may have no code.</summary>
internal sealed record Racer(string? Code, string Surname, string FirstName, int BirthYear, Gender Gender, string Nation, string Club, decimal? Points)
{
    public string Key => KeyOf(new(Surname, FirstName, BirthYear, Code, Nation, Club, Gender));
    public static string KeyOf(CompetitorValues x) => x.FederationCode ?? x.Surname + " " + x.FirstName;

    public static Racer From(SyntheticAthlete x) => new(x.Code, x.Surname, x.FirstName, x.BirthYear, Gender.Female, x.Nation, x.Club, x.SlalomPoints);
}

/// <summary>
/// Decides what happens in a rehearsed race and writes down every step that was done. The draw is random, so the steps
/// of a run are chosen after its start list is known.
/// </summary>
internal sealed class RaceOffice(DesktopRaceDriver driver)
{
    public List<RaceStep> Steps { get; } = [];
    public DesktopRaceDriver Driver => driver;
    /// <summary>Sets the clock for a step, in a race that does not happen at the present time.</summary>
    public Action<RaceStep>? BeforeStep { get; init; }
    /// <summary>The office also tries what the application may refuse.</summary>
    public bool TriesAnything { get; set; }

    public async Task DoAsync(RaceStep step, bool refused = false)
    {
        var error = await TryAsync(step);
        if (error is not null != refused && !TriesAnything) { throw new InvalidOperationException($"Step {Steps.Count} {step}: {error ?? "was expected to be refused"}"); }
    }

    /// <summary>Does a step and returns why the application refused it, or null.</summary>
    public async Task<string?> TryAsync(RaceStep step)
    {
        BeforeStep?.Invoke(step);
        var done = await driver.PerformAsync(step);
        Steps.Add(done);
        return DesktopRaceDriver.Refusal(done);
    }

    public static readonly DateOnly RaceDay = new(2026, 12, 12);

    /// <summary>An event with one FIS race for women, its entries and points, ready for the draw.</summary>
    public async Task PrepareFisRaceAsync(string label, string name, Discipline discipline, int runs, IReadOnlyList<Racer> racers, bool xml = true)
    {
        // The list was downloaded before the event: the application reads a downloaded list when it opens its first event.
        await DoAsync(new StorePointsList(PointsList(discipline, racers)));
        await DoAsync(new CreateEvent(new("Synthetic Alpine Cup 2026", "Synthetic Fell", "Synthetic Ski Club", RaceDay, RaceDay, "FIN", "2026/27")));
        var course = discipline == Discipline.Downhill ? (Start: 1000, Finish: 500, Length: 1900) : (Start: 520, Finish: 330, Length: 640);
        await DoAsync(new AddCompetition(new(name, label, RaceDay, discipline, RaceType.Fis, runs, 0, "9123", "Synthetic Fell", course.Start, course.Finish,
            course.Start - course.Finish, "99999/12/26", new(2027, "Synthetic Fell", "FIN", "FIS", "W", new("SYNTHDELEGATE", "Tanja", "SWE", "9001")), course.Length)));
        await DoAsync(new PasteEntries(Table(label, racers)));
        await DoAsync(new UpdatePoints());
        if (!xml) { return; }
        FisPerson Person(string last) => new("Synthetic", last, "FIN");
        await DoAsync(new SetRaceInformation(label, "FIS", new Dictionary<string, FisPerson>
        {
            ["ChiefRace"] = Person("RACECHIEF"), ["Referee"] = Person("REFEREE"), ["ChiefCourse"] = Person("COURSECHIEF"),
            ["StartReferee"] = Person("STARTREFEREE"), ["FinishReferee"] = Person("FINISHREFEREE"), ["ChiefTiming"] = Person("TIMINGCHIEF")
        }, Enumerable.Range(1, runs).Select(run => new CourseOfRun(discipline == Discipline.Downhill ? 32 : 54, discipline == Discipline.Downhill ? 31 : 52,
            run == 1 ? "10:00" : "13:00", Person("SETTER" + (run == 1 ? "A" : "B")))).ToArray()));
    }

    public static string Table(string label, IReadOnlyList<Racer> racers)
    {
        var text = new StringBuilder("Code\tSurname\tFirst name\tYear\tGender\tNation\tClub\t" + label + "\n");
        foreach (var x in racers)
        { text.Append(CultureInfo.InvariantCulture, $"{x.Code}\t{x.Surname}\t{x.FirstName}\t{x.BirthYear}\t{(x.Gender == Gender.Female ? "Women" : "Men")}\t{x.Nation}\t{x.Club}\tX\n"); }
        return text.ToString();
    }

    private static SyntheticPointsList PointsList(Discipline discipline, IReadOnlyList<Racer> racers)
    {
        var (code, f, maximum) = discipline switch
        {
            Discipline.Slalom => ("SL", 730, 165), Discipline.GiantSlalom => ("GS", 1010, 220), Discipline.SuperG => ("SG", 1190, 270), _ => ("DH", 1250, 330)
        };
        return new(5, 2027, RaceDay.AddDays(-11), RaceDay.AddDays(-9), RaceDay.AddDays(4), "FIS", 23m, [new(code, "W", f, maximum)],
            racers.Where(x => x.Code is not null).Select(x => new ListedRacer(x.Code!, x.Surname, x.FirstName, x.BirthYear, "W", x.Nation, x.Club,
                x.Points is { } points ? new Dictionary<string, decimal> { [code] = points } : new Dictionary<string, decimal>())).ToArray());
    }

    public async Task<StartListRevision> StartListAsync(string competition, int run)
    {
        var id = (await driver.Workspace.ReadAsync()).Competitions.Single(x => x.Values.ShortLabel == competition).Id;
        return (await driver.Workspace.ReadStartListsAsync(id)).Revisions.Where(x => x.Plan.RunNumber == run).MaxBy(x => x.Revision)!;
    }

    // ---- Device lines

    private readonly Dictionary<string, int> _records = new(StringComparer.Ordinal);

    public string Line(string device, int channel, long ticks)
    {
        var record = _records[device] = _records.GetValueOrDefault(device) + 1;
        return string.Create(CultureInfo.InvariantCulture, $" {record:0000} C{channel}  {Clock(ticks)} 00\r");
    }

    public static string Clock(long ticks) => new DateTime(ticks).ToString("HH:mm:ss.ffff", CultureInfo.InvariantCulture);
    public static string Hundredths(long ticks) => new DateTime(ticks).ToString("HH:mm:ss.ff", CultureInfo.InvariantCulture);
    // An impulse reaches the computer a moment after it was given.
    public static string Arrival(long ticks) => new DateTime(ticks + TimeSpan.FromMilliseconds(45).Ticks).ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);

    public Task ImpulseAsync(int channel, long ticks, string device = ScriptedTimingDevices.TimingA) => SendAsync(ticks, [Line(device, channel, ticks)], device);
    public Task SendAsync(long ticks, IReadOnlyList<string> packets, string device = ScriptedTimingDevices.TimingA) => DoAsync(new DeviceSends(device, Arrival(ticks), packets));

    public async Task InputsOnAsync(int intermediates)
    {
        await DoAsync(new SetInput("start", true));
        await DoAsync(new SetInput("finish", true));
        for (var i = 1; i <= intermediates; i++) { await DoAsync(new SetInput("intermediate:" + i.ToString(CultureInfo.InvariantCulture), true)); }
    }
}

/// <summary>One racer's way down: the true times of day at the start, the intermediates and the finish.</summary>
internal sealed record Passage(StartListEntry Entry, long Start, long[] Splits, long Finish)
{
    public int Bib => Entry.Bib;
    public string Key => Racer.KeyOf(Entry.Entrant.Athlete);
    public long Net => Finish - Start;
}

/// <summary>
/// A run in which racers start at an interval and pass the timing positions in the order of time. What goes wrong is given
/// per racer; everything else happens normally. The expected results are worked out here, without the application.
/// </summary>
internal sealed class RehearsedRun(RaceOffice office, string competition, int run, int intermediates, decimal seconds, int intervalSeconds, int seed)
{
    private const long Grid = 1_000; // 0.0001 s, the resolution of the device
    private readonly Dictionary<string, long> _net = [];
    public long FirstStart { get; init; } = TimeSpan.FromHours(run == 1 ? 10 : 13).Ticks;
    public HashSet<string> DoNotStart { get; } = [];
    public HashSet<string> DoNotFinish { get; } = [];
    /// <summary>Replaces the impulse of a position ("start", "finish", "1"...) with something else.</summary>
    public Dictionary<(string Key, string Position), Func<Passage, Task>> Instead { get; } = [];
    public Dictionary<(string Key, string Position), Func<Passage, Task>> After { get; } = [];
    /// <summary>Results that differ from finish minus start, for example after a time read from a hand clock.</summary>
    public Dictionary<string, (TimingStatus Status, long? Hundredths)> Expected { get; } = [];
    public Func<int, long, Task>? AlsoAt { get; set; }
    /// <summary>Changes the order in which the racers of the start list start.</summary>
    public Func<StartListEntry[], StartListEntry[]>? StartsAs { get; set; }
    /// <summary>What happens on the course does not decide the results, because the office makes changes of its own.</summary>
    public bool ResultsAreOpen { get; init; }

    /// <summary>The second racer gets the same time in hundredths, but not in the ten-thousandths the device sends.</summary>
    public void Tie(string first, string second)
    {
        var hundredths = Net(first) / 100_000;
        _net[first] = hundredths * 100_000 + Grid;
        _net[second] = hundredths * 100_000 + 8 * Grid;
    }

    public void SetNet(string key, long ticks) => _net[key] = ticks;

    /// <summary>Net time of a racer: the base time and up to six percent more, the same every time for the same seed.</summary>
    public long Net(string key) => _net.TryGetValue(key, out var net) ? net
        : _net[key] = (long)(seconds * 10_000m * (1m + Spread(key, 0) * 0.06m)) * Grid;

    private decimal Spread(string key, int salt)
    {
        var hash = 14695981039346656037UL ^ (ulong)(seed * 7919 + run * 104729 + salt);
        foreach (var c in key) { hash = unchecked((hash ^ c) * 1099511628211UL); }
        hash ^= hash >> 29;
        return hash % 10_000 / 10_000m;
    }

    public Passage Plan(StartListEntry entry, int slot)
    {
        var key = Racer.KeyOf(entry.Entrant.Athlete);
        var start = FirstStart + slot * TimeSpan.FromSeconds(intervalSeconds).Ticks + (long)(Spread(key, 1) * 20_000m) * Grid;
        var net = Net(key);
        var splits = Enumerable.Range(1, intermediates).Select(i => start + (long)(net / Grid * (i / (intermediates + 1m) + Spread(key, 1 + i) * 0.02m)) * Grid).ToArray();
        return new(entry, start, splits, start + net);
    }

    public async Task GoAsync(bool open = true)
    {
        if (open)
        {
            await office.DoAsync(new OpenTiming(competition, run));
            await office.InputsOnAsync(intermediates);
        }
        var known = new HashSet<string>();
        while (true)
        {
            // A racer added during the run starts after everyone who was on the list when it began.
            var entries = (await office.StartListAsync(competition, run)).Plan.Entries.OrderBy(x => x.Position)
                .Where(x => !known.Contains(Racer.KeyOf(x.Entrant.Athlete))).ToArray();
            if (entries.Length == 0) { break; }
            if (StartsAs is not null) { entries = StartsAs(entries); }
            var racers = entries.Select((x, i) => Plan(x, known.Count + i)).ToArray();
            known.UnionWith(racers.Select(x => x.Key));
            foreach (var (at, racer, position) in racers.SelectMany(Events).OrderBy(x => x.At)) { await PassAsync(at, racer, position); }
        }
        await CheckAsync();
    }

    private IEnumerable<(long At, Passage Racer, string Position)> Events(Passage racer)
    {
        yield return (racer.Start, racer, "start");
        if (DoNotStart.Contains(racer.Key)) { yield break; }
        var last = DoNotFinish.Contains(racer.Key) ? intermediates / 2 : intermediates;
        for (var n = 1; n <= last; n++) { yield return (racer.Splits[n - 1], racer, n.ToString(CultureInfo.InvariantCulture)); }
        yield return (racer.Finish, racer, "finish");
    }

    private async Task PassAsync(long at, Passage racer, string position)
    {
        if (Instead.TryGetValue((racer.Key, position), out var instead)) { await instead(racer); }
        else if (position == "start" && DoNotStart.Contains(racer.Key)) { await office.DoAsync(new NextDoesNotStart(racer.Bib)); }
        else if (position == "finish" && DoNotFinish.Contains(racer.Key)) { await office.DoAsync(new Classify([racer.Bib], "DNF")); }
        else
        {
            var channel = Channel(position);
            await office.ImpulseAsync(channel, at);
            if (AlsoAt is not null) { await AlsoAt(channel, at); }
        }
        if (After.TryGetValue((racer.Key, position), out var after)) { await after(racer); }
    }

    public static int Channel(string position) => position switch { "start" => 0, "finish" => 1, _ => int.Parse(position, CultureInfo.InvariantCulture) + 1 };

    /// <summary>Compares the run with the results worked out from what happened on the course.</summary>
    public async Task CheckAsync()
    {
        if (ResultsAreOpen) { return; }
        var list = await office.StartListAsync(competition, run);
        var timing = TimingReplay.Restore(await office.Driver.Workspace.ReadTimingAsync(list.Id), new AlgeDecoderFactory());
        var expected = list.Plan.Entries.ToDictionary(x => x.Bib, x =>
        {
            var key = Racer.KeyOf(x.Entrant.Athlete);
            return Expected.TryGetValue(key, out var known) ? known : DoNotStart.Contains(key) ? (TimingStatus.DNS, null)
                : DoNotFinish.Contains(key) ? (TimingStatus.DNF, null) : (TimingStatus.Finished, (long?)(Net(key) / 100_000));
        });
        var wrong = timing.Results.Where(x => (x.Status, x.Hundredths) != expected[x.Bib])
            .Select(x => $"bib {x.Bib} {x.Status} {x.Hundredths}, expected {expected[x.Bib]}").ToArray();
        if (wrong.Length > 0 || timing.Results.Count != expected.Count) { throw new InvalidOperationException($"Run {run} of {competition}: {string.Join("; ", wrong)}"); }
    }
}
