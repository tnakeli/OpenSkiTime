using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// A race made from a number: the same number gives the same race. In a calm race the usual troubles happen and the results
/// are known from what happened on the course. In a wild one the office also does whatever comes to mind, and only the rules
/// that hold in every race are checked. See docs/race-rehearsal.md.
/// </summary>
internal sealed class RandomRace
{
    private const string Label = "RND";
    private readonly RaceOffice _office;
    private readonly Random _random;
    private readonly int _seed;
    private readonly bool _wild;
    private readonly double _trouble;
    private int _run;
    private int _intermediates;
    private bool _late;

    private RandomRace(RaceOffice office, int seed)
    {
        (_office, _seed, _random) = (office, seed, new(seed));
        _wild = seed % 2 != 0;
        _trouble = _random.Next(1, 7) * 0.05;
    }

    /// <summary>Runs the race and returns it as a recording.</summary>
    public static async Task<RaceRecording> RunAsync(int seed)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var folder = Directory.CreateTempSubdirectory("openskitime-random-").FullName;
        try
        {
            var world = new SeededEnvironment(seed);
            await using var driver = new DesktopRaceDriver(folder, world.Environment);
            var race = new RandomRace(new RaceOffice(driver) { BeforeStep = world.Before }, seed);
            try { await race.GoAsync(); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { throw new RandomRaceException(seed, string.Join("\n", race._office.Steps.Select(x => JsonSerializer.Serialize(x, RaceRecording.Json).ReplaceLineEndings(" "))), ex); }
            await driver.CloseAsync();
            var file = await File.ReadAllBytesAsync(driver.EventFile);
            CheckJournal(file, race._office.Steps);
            var outcome = await RaceRecording.WithCopyAsync(file, async workspace =>
            {
                if ((await RaceRecalculation.CheckAsync(workspace)).Differences is { Count: > 0 } wrong) { throw new RaceDiffersException("Calculated again:\n" + string.Join("\n", wrong)); }
                return await RaceOutcome.ReadAsync(workspace);
            });
            return new(Name(seed), new(Name(seed), race._wild ? "Random race in which the office does whatever comes to mind" : "Random race with the usual troubles",
                "OpenSkiTime " + ProductInfo.Version, race._office.Steps), outcome, file);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    public static string Name(int seed) => "random-" + seed.ToString(CultureInfo.InvariantCulture);

    private bool Chance(double probability) => _random.NextDouble() < probability;
    private T Pick<T>(IReadOnlyList<T> from) => from[_random.Next(from.Count)];
    private T[] Shuffled<T>(IEnumerable<T> from) => [.. from.Select(x => (x, _random.Next())).OrderBy(x => x.Item2).Select(x => x.x)];

    private async Task GoAsync()
    {
        var fis = Chance(0.6);
        var discipline = Pick([Discipline.Slalom, Discipline.GiantSlalom, Discipline.SuperG, Discipline.Downhill]);
        var runs = discipline is not (Discipline.Slalom or Discipline.GiantSlalom) ? 1 : fis ? 2 : _random.Next(1, 3);
        if (fis)
        {
            await _office.PrepareFisRaceAsync(Label, "Synthetic Random Race", discipline, runs, ReferenceRaces.Women(Shuffled(Enumerable.Range(0, 100))[.._random.Next(4, 14)]));
            await PrepareFisListAsync();
        }
        else
        {
            await ReferenceRaces.PrepareClubRaceAsync(_office, Label, discipline, runs, ReferenceRaces.ClubRacers(_random.Next(2, 5), 2018, 2016, 2014));
            if (Chance(0.4)) { await _office.DoAsync(new Draw(Label, 1)); } else { await ArrangeAsync(1); }
        }

        _intermediates = _random.Next(0, 4);
        var clocks = Chance(0.3);
        var hands = clocks && Chance(0.5);
        await _office.DoAsync(new ChooseDevices(false, Enumerable.Range(2, _intermediates).ToArray(), clocks, hands, hands));
        // From here on a refusal is a part of the race.
        _office.TriesAnything = _wild;
        for (_run = 1; _run <= runs; _run++)
        {
            if (_run > 1)
            {
                if (_wild) { await CompleteAsync(_run - 1); }
                if (fis || Chance(0.4)) { if (await _office.TryAsync(new Draw(Label, _run)) is { } refused) { if (_wild) { return; } throw new InvalidOperationException(refused); } }
                else { await ArrangeAsync(_run); }
                if (await _office.StartListAsync(Label, _run) is null) { return; }
            }
            await TimeAsync(clocks, hands);
        }
        if (_wild) { await CompleteAsync(runs); }
        if (fis && await _office.TryAsync(new SaveResultsXml(Label)) is { } notSaved && !_wild && !notSaved.Contains("At least five started and five classified racers", StringComparison.Ordinal))
        { throw new InvalidOperationException(notSaved); }
    }

    // ---- Start lists

    private async Task PrepareFisListAsync()
    {
        for (var i = Chance(0.25) ? 2 : 1; i > 0; i--) { await _office.DoAsync(new Draw(Label, 1)); }
        if (Chance(0.3))
        {
            var entries = (await _office.StartListAsync(Label, 1)).Plan.Entries;
            var racer = Pick(entries);
            var to = _random.Next(1, entries.Count + 1);
            if (to != racer.Position) { await _office.DoAsync(new MoveInStartList(Label, 1, racer.Bib, to, "Late to the start inspection", "Jury decision 1")); }
        }
        if (Chance(0.25)) { await _office.DoAsync(new AssignBibs(Label, _random.Next(1, 40), Pick(["", "43", "41-42, 45"]))); }
    }

    private async Task ArrangeAsync(int run)
    {
        var classes = Shuffled(["U10", "U12", "U14"]);
        await _office.DoAsync(new ArrangeBlocks(Label, run, classes.Select((x, i) => new BlockChoice(x, Pick(["Draw all", "By points"]),
            Pick(["Reverse start order", "Reverse results", "Same order"]), Text(_random.Next(1, 6)), Pick(["Start last", "Do not start"]),
            run > 1 || i == 0 ? "" : Text(20 * i + 1))).ToArray()));
        if (run == 1 && Chance(0.3)) { await _office.DoAsync(new DrawBlockAgain(Label, run, Pick(classes))); }
    }

    /// <summary>Every racer without a result did not finish, so that the race can go on.</summary>
    private async Task CompleteAsync(int run)
    {
        var list = await _office.StartListAsync(Label, run);
        var open = (await SnapshotAsync(list.Id)).Results.Where(x => x.Status is not (TimingStatus.Finished or TimingStatus.DNS or TimingStatus.DNF or TimingStatus.DSQ or TimingStatus.NPS)).Select(x => x.Bib).ToArray();
        if (open.Length > 0) { await _office.DoAsync(new Classify(open, "DNF")); }
    }

    // ---- A run

    private async Task TimeAsync(bool clocks, bool hands)
    {
        var seconds = _random.Next(38, 100) + 0.1m * _random.Next(10);
        var run = new RehearsedRun(_office, Label, _run, _intermediates, seconds, _random.Next(25, 70), _seed) { ResultsAreOpen = _wild };
        if (clocks) { ReferenceRaces.WithClocks(_office, run, hands); }
        var racers = (await _office.StartListAsync(Label, _run)).Plan.Entries.Select(x => Racer.KeyOf(x.Entrant.Athlete)).ToArray();
        foreach (var key in racers.Where(_ => Chance(_trouble))) { Trouble(run, key, racers); }
        if (_wild)
        {
            foreach (var key in racers)
            {
                foreach (var position in (string[])["start", .. Enumerable.Range(1, _intermediates).Select(Text), "finish"])
                {
                    if (!Chance(_trouble)) { continue; }
                    var usual = run.After.GetValueOrDefault((key, position));
                    run.After[(key, position)] = async x => { if (usual is not null) { await usual(x); } await WhateverAsync(x); };
                }
            }
        }
        await run.GoAsync();
    }

    // What can happen to a racer without making the result uncertain.
    private void Trouble(RehearsedRun run, string key, string[] racers)
    {
        switch (_random.Next(11))
        {
            case 0: run.DoNotStart.Add(key); break;
            case 1: run.DoNotFinish.Add(key); break;
            case 2: ReferenceRaces.HandTimedFinish(_office, run, key); break;
            case 3: ReferenceRaces.FalseFinish(_office, run, key); break;
            case 4 when Pick(racers) is var other && other != key: run.Tie(other, key); break;
            case 5:
                var gate = _random.Next(1, 40);
                run.After[(key, "finish")] = x => _office.DoAsync(new Disqualify(x.Bib, gate, "Straddled gate " + Text(gate), "Synthetic Judge"));
                run.Expected[key] = (TimingStatus.DSQ, null);
                break;
            case 6: run.After[(key, "finish")] = async x => { await _office.DoAsync(new Classify([x.Bib], Pick(["DNF", "DNS", "NPS"]))); await UndoneAsync(); }; break;
            case 7 when _intermediates > 0: run.Instead[(key, Text(_random.Next(1, _intermediates + 1)))] = _ => Task.CompletedTask; break;
            case 8:
                run.Instead[(key, "finish")] = async x =>
                {
                    var line = _office.Line("A", 1, x.Finish);
                    var cut = _random.Next(1, line.Length - 1);
                    await _office.SendAsync(x.Finish, [line[..cut], line[cut..]]);
                };
                break;
            case 9:
                run.Instead[(key, "finish")] = async x =>
                {
                    var line = _office.Line("A", 1, x.Finish);
                    await _office.SendAsync(x.Finish, [line, line]);
                };
                break;
            case 10: run.After[(key, "start")] = x => _office.ImpulseAsync(8, x.Start + 10_000_000); break;
        }
    }

    // ---- Whatever comes to mind

    private async Task WhateverAsync(Passage x)
    {
        for (var i = _random.Next(1, 4); i > 0; i--) { await WhateverOnceAsync(x); }
    }

    private async Task WhateverOnceAsync(Passage x)
    {
        var bibs = (await _office.StartListAsync(Label, _run)).Plan.Entries.Select(e => e.Bib).ToArray();
        var times = _office.Driver.Times();
        var positions = (string[])["start", "finish", .. Enumerable.Range(1, _intermediates).Select(i => "intermediate:" + Text(i))];
        switch (_random.Next(18))
        {
            case 0: await DecideAsync(new Classify([Pick(bibs)], Pick(["DNS", "DNF", "NPS", "Clear"])), single: true); break;
            case 1: await DecideAsync(new Classify(Shuffled(bibs)[..Math.Min(3, bibs.Length)], Pick(["DNS", "DNF", "Clear"]))); break;
            case 2: await DecideAsync(new Disqualify(Pick(bibs), _random.Next(1, 50), "Missed a gate", "Synthetic Judge"), single: true); break;
            case 3 or 4: await DecideAsync(new ExpectNext(Pick(positions), Pick(bibs))); break;
            case 5 or 6 when times.Count > 0:
                var assigned = Pick(times);
                await DecideAsync(new AssignTime(assigned.Position, assigned.Time, Pick(bibs)));
                break;
            case 7 when times.Count > 0:
                var ignored = Pick(times);
                await DecideAsync(new IgnoreTime(ignored.Position, ignored.Time, "Somebody touched the wand"));
                break;
            case 8: await DecideAsync(new ReturnToStart(Pick(bibs))); break;
            case 9: await DecideAsync(new MoveInQueue(Pick(bibs), Pick(bibs))); break;
            case 10: await DecideAsync(new UndoLast()); break;
            case 11: await DecideAsync(new SetInput(Pick(positions), Chance(0.7))); break;
            case 12:
                var position = Pick(positions);
                var typed = RaceOffice.Hundredths((x.Start + _random.NextInt64(0, 1_200_000_000)) / 100_000 * 100_000);
                if (await DecideAsync(new EnterTime(position, typed)) is null && _office.Driver.Times().Any(t => t.Position == position && t.Time.StartsWith(typed, StringComparison.Ordinal)))
                { await DecideAsync(new AssignTime(position, typed, Pick(bibs))); }
                break;
            case 13: await DecideAsync(new NextDoesNotStart(Pick(bibs))); break;
            case 14: await _office.SendAsync(x.Start, [Pick([" 00#7 C2  1x:0?:33.1\r", "\r", "c" + _office.Line("A", 1, x.Start)[1..], _office.Line("A", _random.Next(9), x.Start + _random.Next(1, 90_000) * 1_000L)])]); break;
            case 15: await AwayAsync(new LeaveTiming()); break;
            case 16 when Chance(0.4): await AwayAsync(Pick<RaceStep>([new ReopenEvent(), new PowerFailure()])); break;
            case 17 when !_late && Chance(0.3):
                _late = true;
                await DecideAsync(new AddLateEntry("LATECOMER", "Synthia", 2004, "990999", "FIN", "Female", "Entry was left out by mistake", "Jury decision 3"));
                break;
        }
    }

    private async Task AwayAsync(RaceStep step)
    {
        await _office.DoAsync(step);
        await _office.DoAsync(new OpenTiming(Label, _run));
        // Sometimes the inputs are forgotten on HOLD.
        if (Chance(0.8)) { await _office.InputsOnAsync(_intermediates); }
    }

    // ---- What holds in every race

    /// <summary>A refused decision changes nothing, and undoing one restores what was before it and adds to the history.</summary>
    private async Task<string?> DecideAsync(RaceStep step, bool single = false)
    {
        var before = Everything();
        var list = _office.Driver.Workspace.Timing?.ListId;
        var state = single && list is { } id ? await StateAsync(id) : null;
        var refused = await _office.TryAsync(step);
        if (refused is not null && Everything() != before) { throw new RaceDiffersException($"{step} was refused, but the event file changed: {refused}"); }
        if (refused is null && state is not null && Everything() != before && Chance(0.3))
        {
            await UndoneAsync();
            if (await StateAsync(list!.Value) is var after && after != state) { throw new RaceDiffersException($"Undoing {step} did not restore the results:\n{RaceReference.Differences(state, after)}"); }
        }
        return refused;
    }

    private async Task UndoneAsync()
    {
        var history = Count("TimingAudit");
        await _office.DoAsync(new UndoLast());
        if (Count("TimingAudit") <= history) { throw new RaceDiffersException("An undo added nothing to the history."); }
    }

    private async Task<TimingSnapshot> SnapshotAsync(Guid list) => TimingReplay.Restore(await _office.Driver.Workspace.ReadTimingAsync(list), new AlgeDecoderFactory());

    private async Task<string> StateAsync(Guid list)
    {
        var x = await SnapshotAsync(list);
        return string.Join('\n', x.Results.Select(r => JsonSerializer.Serialize(r)).Concat(x.Observations.Select(o => $"{o.Observation.Key} {o.Bib} {o.State}")));
    }

    // Every value of the event file as it is now, while the application has it open.
    private string Everything() => ReadLive(connection =>
    {
        var text = new StringBuilder();
        foreach (var table in RaceRecording.Rows(connection, "SELECT name FROM sqlite_master WHERE type = 'table'").Select(x => (string)x[0].Value!).ToArray())
        {
            text.Append(table).Append('\n');
            foreach (var row in RaceRecording.Rows(connection, $"SELECT * FROM \"{table}\""))
            { text.AppendJoin('\t', row.Select(x => x.Value is byte[] bytes ? Convert.ToHexString(bytes) : Convert.ToString(x.Value, CultureInfo.InvariantCulture))).Append('\n'); }
        }
        return text.ToString();
    });

    private long Count(string table) => ReadLive(connection => (long)RaceRecording.Rows(connection, $"SELECT COUNT(*) FROM \"{table}\"").Single()[0].Value!);

    private T ReadLive<T>(Func<SqliteConnection, T> read)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _office.Driver.EventFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
        connection.Open();
        return read(connection);
    }

    /// <summary>Everything that the devices sent and the application took is in the event file, unchanged and in order.</summary>
    public static void CheckJournal(byte[] file, IEnumerable<RaceStep> steps)
    {
        // Even when the baseline predates the change log, this desktop race must have
        // committed its creation together with the corresponding command receipt.
        var created = RaceRecording.ReadDatabase(file, connection => RaceRecording.Rows(connection, """
            SELECT 1 FROM CommandReceipts r JOIN ChangeLog c ON c.RequestId = r.RequestId
            WHERE r.Command = 'SeriesCreated' AND r.Channel = 'Desktop' AND c.Event = 'Committed'
            """).Count());
        if (created != 1) { throw new RaceDiffersException("Expected one committed desktop receipt for creating the series."); }
        var sent = steps.Where(x => x.Sent() is not null && DesktopRaceDriver.Refusal(x)?.StartsWith(DesktopRaceDriver.Refused, StringComparison.Ordinal) != true)
            .Select(x => x.Sent()!).SelectMany(x => x.Packets.Select(packet => (x.Device, Packet: ScriptedTimingDevices.Envelope(packet)))).ToLookup(x => x.Device, x => x.Packet, StringComparer.Ordinal);
        foreach (var device in (string[])[ScriptedTimingDevices.TimingA, ScriptedTimingDevices.BClock, ScriptedTimingDevices.HandStart, ScriptedTimingDevices.HandFinish])
        {
            var saved = Journal(file, device);
            if (!sent[device].SequenceEqual(saved, StringComparer.Ordinal))
            { throw new RaceDiffersException($"Device {device} sent {sent[device].Count()} packets and the event file has {saved.Count}, or their order or contents differ."); }
        }
    }

    /// <summary>The packets of a device in the event file, byte for byte, in the order they were saved.</summary>
    public static IReadOnlyList<string> Journal(byte[] file, string device) => RaceRecording.ReadDatabase(file, connection => Journal(connection, device));

    public static IReadOnlyList<string> Journal(SqliteConnection connection, string device)
    {
        var rows = device == ScriptedTimingDevices.TimingA ? RaceRecording.Rows(connection, "SELECT Bytes FROM RawTimingPackets ORDER BY rowid")
            : RaceRecording.Rows(connection, $"SELECT p.Bytes FROM AuxiliaryRawPackets p JOIN AuxiliaryCaptures c ON c.Id = p.SessionId WHERE c.Role = '{Role(device)}' ORDER BY p.rowid");
        return rows.Select(x => Encoding.UTF8.GetString((byte[])x[0].Value!)).ToArray();
    }

    private static AuxiliaryTimingRole Role(string device) => device == ScriptedTimingDevices.BClock ? AuxiliaryTimingRole.B
        : device == ScriptedTimingDevices.HandStart ? AuxiliaryTimingRole.HandStart : AuxiliaryTimingRole.HandFinish;

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>Says which seed failed and what had been done until then.</summary>
internal sealed class RandomRaceException(int seed, string steps, Exception inner) : Exception($"Random race {seed}: {inner.Message}", inner)
{
    public string Steps => steps;
}
