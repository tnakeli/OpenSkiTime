using System.Globalization;
using OpenSkiTime.Domain;
using OpenSkiTime.Tests.FullRace;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>The races that are kept as references. Every racer, club and official is invented.</summary>
internal static class ReferenceRaces
{
    internal sealed record Reference(string Purpose, Func<RaceOffice, Task> RunAsync);

    public static readonly IReadOnlyDictionary<string, Reference> All = new Dictionary<string, Reference>(StringComparer.Ordinal)
    {
        ["fis-slalom"] = new("Two-run FIS slalom with DNS, DNF, DSQ, a hand-timed finish, a false finish impulse, an undone mistake, equal times and results XML", FisSlalomAsync),
        ["speed-race"] = new("One-run FIS downhill with three intermediates and several racers on the course", SpeedRaceAsync),
        ["club-blocks"] = new("Club race with class blocks, a block drawn again and a different later-run order in every block", ClubBlocksAsync),
        ["raw-input"] = new("Split, malformed, repeated, corrected and unknown device input", RawInputAsync),
        ["redraw-and-moves"] = new("A list drawn again, Jury moves, skipped bibs and a start order changed during timing", RedrawAndMovesAsync),
        ["late-entry"] = new("A racer added to the start list after the first starts", LateEntryAsync),
        ["run-change-clocks"] = new("B Clock and hand clocks in both runs, and changing between runs while timing is received", RunChangeAsync),
        ["missing-finish-eet"] = new("A lost finish impulse replaced by an Equivalent Electronic Time from the B Clock", MissingFinishAsync),
        ["wrong-assignment"] = new("A racer who overtakes another, a false start, impulses on HOLD and undone corrections", WrongAssignmentAsync),
        ["hundred-racers"] = new("Two-run FIS slalom with one hundred racers", HundredRacersAsync),
        ["interrupted-capture"] = new("The computer stops while racers are on the course and the race goes on from the saved file", InterruptedCaptureAsync),
        ["printed-memory"] = new("A Timy prints its memory during the race and one impulse is found in it", PrintedMemoryAsync),
        ["seventeen-racers"] = new("More racers than the first group, and two lost finish impulses replaced by an EET whose correction is rounded up", SeventeenRacersAsync),
        ["input-out-of-order"] = new("Impulses that come too late, too early or twice, racers who start in another order, and a run changed while its inputs are on", InputOutOfOrderAsync),
        ["training"] = new("Training with the simulator", TrainingAsync),
    };

    internal static Racer[] Women(params int[] ranks)
    {
        var athletes = new SyntheticRace().Athletes;
        return ranks.Select(x => Racer.From(athletes[x])).ToArray();
    }

    private static string Code(int rank) => (990101 + rank).ToString(CultureInfo.InvariantCulture);

    private static async Task FisSlalomAsync(RaceOffice office)
    {
        // The ranks with special events are those of the synthetic full race; 13 and 14 have equal points and 93 has none.
        await office.PrepareFisRaceAsync("SLW", "Synthetic Women's Slalom", Discipline.Slalom, 2, Women(0, 2, 5, 9, 13, 14, 21, 33, 38, 50, 57, 64, 93));
        await office.DoAsync(new Draw("SLW", 1));
        await office.DoAsync(new ChooseDevices(false, [2]));
        var first = new RehearsedRun(office, "SLW", 1, 1, 48.5m, 45, 1);
        first.Tie(Code(0), Code(13));
        first.DoNotStart.Add(Code(57));
        first.DoNotFinish.Add(Code(9));
        HandTimedFinish(office, first, Code(21));
        FalseFinish(office, first, Code(38));
        first.Instead[(Code(64), "1")] = _ => Task.CompletedTask;
        first.After[(Code(50), "finish")] = async x => { await office.DoAsync(new Classify([x.Bib], "DNF")); await office.DoAsync(new UndoLast()); };
        first.After[(Code(33), "finish")] = x => office.DoAsync(new Disqualify(x.Bib, 27, "Straddled gate 27", "Synthetic Judge"));
        first.Expected[Code(33)] = (TimingStatus.DSQ, null);
        await first.GoAsync();

        await office.DoAsync(new Draw("SLW", 2));
        var second = new RehearsedRun(office, "SLW", 2, 1, 49.3m, 45, 1);
        second.DoNotFinish.Add(Code(5));
        second.After[(Code(64), "finish")] = x => office.DoAsync(new Disqualify(x.Bib, 41, "Missed gate 41", "Synthetic Judge"));
        second.Expected[Code(64)] = (TimingStatus.DSQ, null);
        await second.GoAsync();
        await office.DoAsync(new SaveResultsXml("SLW"));
    }

    // The finish impulse is lost and the operator types the time of the hand clock, which has hundredths.
    internal static void HandTimedFinish(RaceOffice office, RehearsedRun run, string key)
    {
        run.Instead[(key, "finish")] = async x =>
        {
            await office.DoAsync(new EnterTime("finish", RaceOffice.Hundredths(x.Finish)));
            await office.DoAsync(new AssignTime("finish", RaceOffice.Hundredths(x.Finish), x.Bib));
            // Only the typed finish is cut to hundredths; the start keeps the precision of the device.
            run.Expected[key] = (TimingStatus.Finished, (x.Finish / 100_000 * 100_000 - x.Start) / 100_000);
        };
    }

    // The photocell gives a second impulse when nobody finishes. It goes to the next racer on the course until it is ignored.
    internal static void FalseFinish(RaceOffice office, RehearsedRun run, string key)
        => run.After[(key, "finish")] = async x =>
        {
            var again = x.Finish + TimeSpan.FromMilliseconds(740).Ticks;
            await office.ImpulseAsync(1, again);
            await office.DoAsync(new IgnoreLastFinish(RaceOffice.Clock(again)));
        };

    private static async Task SpeedRaceAsync(RaceOffice office)
    {
        await office.PrepareFisRaceAsync("DHW", "Synthetic Women's Downhill", Discipline.Downhill, 1, Women(1, 3, 4, 8, 12, 16, 22, 30, 41, 55, 63, 95));
        await office.DoAsync(new Draw("DHW", 1));
        await office.DoAsync(new ChooseDevices(false, [2, 3, 4]));
        var run = new RehearsedRun(office, "DHW", 1, 3, 101.7m, 60, 7);
        run.Tie(Code(4), Code(22));
        run.DoNotStart.Add(Code(63));
        run.DoNotFinish.Add(Code(30));
        await run.GoAsync();
        await office.DoAsync(new SaveResultsXml("DHW"));
    }

    internal static Racer[] ClubRacers(int perClass, params int[] youngest)
    {
        var names = new SyntheticRace().Athletes;
        return youngest.SelectMany((year, c) => Enumerable.Range(0, perClass).Select(i =>
        {
            var x = names[c * perClass + i];
            return new Racer(null, x.Surname, x.FirstName, year - i % 2, i % 3 == 0 ? Gender.Male : Gender.Female, "FIN", x.Club, null);
        })).ToArray();
    }

    internal static async Task PrepareClubRaceAsync(RaceOffice office, string label, Discipline discipline, int runs, IReadOnlyList<Racer> racers)
    {
        await office.DoAsync(new CreateEvent(new("Synthetic Club Evening", "Synthetic Hill", "Synthetic Ski Club", RaceOffice.RaceDay, RaceOffice.RaceDay, "FIN", "2026/27")));
        await office.DoAsync(new AddCompetition(new("Synthetic Club Race", label, RaceOffice.RaceDay, discipline, RaceType.Club, runs, 0)));
        await office.DoAsync(new SetCategories([new("U10", 2017, 2018, null, 0), new("U12", 2015, 2016, null, 1), new("U14", 2013, 2014, null, 2)]));
        await office.DoAsync(new PasteEntries(RaceOffice.Table(label, racers)));
    }

    private static async Task ClubBlocksAsync(RaceOffice office)
    {
        var racers = ClubRacers(5, 2018, 2016, 2014);
        await PrepareClubRaceAsync(office, "GS", Discipline.GiantSlalom, 2, racers);
        await office.DoAsync(new ArrangeBlocks("GS", 1, [new("U12"), new("U10", FirstBib: "21"), new("U14", FirstBib: "41")]));
        await office.DoAsync(new DrawBlockAgain("GS", 1, "U10"));
        await office.DoAsync(new ChooseDevices(false, []));
        var first = new RehearsedRun(office, "GS", 1, 0, 41.2m, 30, 3);
        first.DoNotFinish.Add(racers[6].Key);
        first.DoNotStart.Add(racers[12].Key);
        await first.GoAsync();
        await office.DoAsync(new ArrangeBlocks("GS", 2, [new("U12", LaterRun: "Reverse results", ReverseFirst: "3"), new("U10", LaterRun: "Same order"),
            new("U14", LaterRun: "Reverse start order")]));
        await new RehearsedRun(office, "GS", 2, 0, 42.0m, 30, 3).GoAsync();
    }

    private static async Task RawInputAsync(RaceOffice office)
    {
        var racers = Women(0, 4, 10, 20, 35, 60);
        await office.PrepareFisRaceAsync("SGW", "Synthetic Women's Super G", Discipline.SuperG, 1, racers, xml: false);
        await office.DoAsync(new Draw("SGW", 1));
        await office.DoAsync(new ChooseDevices(false, [2]));
        var run = new RehearsedRun(office, "SGW", 1, 1, 71.4m, 50, 11);
        var keys = racers.Select(x => x.Key).ToArray();
        // A heartbeat of the running device clock, and a line that arrives in three packets.
        run.Instead[(keys[0], "start")] = async x =>
        {
            await office.SendAsync(x.Start - 20_000_000, [$"      {RaceOffice.Clock(x.Start - 20_000_000)[..10]}  \r"]);
            var line = office.Line("A", 0, x.Start);
            await office.SendAsync(x.Start, [line[..9], line[9..17], line[17..]]);
        };
        // Damaged lines before a good impulse. They are kept for review and change nothing.
        run.Instead[(keys[1], "1")] = async x =>
        {
            await office.SendAsync(x.Splits[0], [" 00#7 C2  1x:0?:33.1\r", "\r", " C2\r"]);
            await office.ImpulseAsync(2, x.Splits[0]);
        };
        // The same line twice: the second one is a duplicate.
        run.Instead[(keys[2], "finish")] = async x =>
        {
            var line = office.Line("A", 1, x.Finish);
            await office.SendAsync(x.Finish, [line, line]);
        };
        // An impulse on a channel without a timing position, and one with the letter of a manual impulse.
        run.After[(keys[3], "start")] = x => office.ImpulseAsync(7, x.Start + 30_000_000);
        // The device deletes a stored time ("c") after sending it; the operator decides what it means.
        run.After[(keys[4], "finish")] = async x =>
        {
            var line = office.Line("A", 1, x.Finish + 5_000_000);
            await office.SendAsync(x.Finish + 5_000_000, ["c" + line[1..]]);
        };
        // Two impulses in one packet: the start and a second one from a vibrating start gate, which is ignored.
        run.Instead[(keys[5], "start")] = async x =>
        {
            var again = x.Start + 1_500_000;
            await office.SendAsync(x.Start, [office.Line("A", 0, x.Start) + office.Line("A", 0, again)]);
            // The second impulse has started the next racer, who is still waiting: she is returned to the start. After the
            // last racer it belongs to nobody and is ignored.
            if ((await office.StartListAsync("SGW", 1)).Plan.Entries.SingleOrDefault(o => o.Position == x.Entry.Position + 1) is { } next)
            { await office.DoAsync(new ReturnToStart(next.Bib)); }
            else { await office.DoAsync(new IgnoreTime("start", RaceOffice.Clock(again), "Start gate vibrated")); }
        };
        await run.GoAsync();
    }

    private static async Task RedrawAndMovesAsync(RaceOffice office)
    {
        await office.PrepareFisRaceAsync("GSW", "Synthetic Women's Giant Slalom", Discipline.GiantSlalom, 2, Women(2, 6, 13, 14, 15, 24, 31, 44, 58, 77));
        await office.DoAsync(new Draw("GSW", 1));
        await office.DoAsync(new Draw("GSW", 1));
        await office.DoAsync(new MoveInStartList("GSW", 1, 3, 9, "Late to the start inspection", "Jury decision 1"));
        await office.DoAsync(new AssignBibs("GSW", 11, "13, 17-18"));
        await office.DoAsync(new ChooseDevices(false, []));
        await office.DoAsync(new OpenTiming("GSW", 1));
        await office.InputsOnAsync(0);
        // The third starter asks to start later: the fifth one is taken first, then the order goes on.
        var order = (await office.StartListAsync("GSW", 1)).Plan.Entries.OrderBy(x => x.Position).ToArray();
        await office.DoAsync(new MoveInQueue(order[4].Bib, order[2].Bib));
        var first = new RehearsedRun(office, "GSW", 1, 0, 58.8m, 50, 23);
        await FollowQueueAsync(office, first, "GSW", 1);

        await office.DoAsync(new Draw("GSW", 2));
        var later = (await office.StartListAsync("GSW", 2)).Plan.Entries.OrderBy(x => x.Position).ToArray();
        await office.DoAsync(new MoveInStartList("GSW", 2, later[1].Bib, later.Length, "Equipment check", "Jury decision 2"));
        await new RehearsedRun(office, "GSW", 2, 0, 59.6m, 50, 23).GoAsync();
        await office.DoAsync(new SaveResultsXml("GSW"));
    }

    // Starts the racers in the order the application shows, which the operator has changed from the start list.
    private static async Task FollowQueueAsync(RaceOffice office, RehearsedRun run, string competition, int number)
    {
        var entries = (await office.StartListAsync(competition, number)).Plan.Entries.ToDictionary(x => x.Bib);
        for (var slot = 0; slot < entries.Count; slot++)
        {
            var bib = office.Driver.Workspace.Timing!.ArmedStart ?? throw new InvalidOperationException("Nobody is waiting at the start.");
            // One racer at a time on the course, so the interval of the plan does not matter.
            var x = run.Plan(entries[bib], slot * 2);
            await office.ImpulseAsync(0, x.Start);
            await office.ImpulseAsync(1, x.Finish);
        }
        await run.CheckAsync();
    }

    private static async Task LateEntryAsync(RaceOffice office)
    {
        var racers = Women(3, 9, 17, 26, 38, 52, 70, 88);
        await office.PrepareFisRaceAsync("SLW", "Synthetic Women's Slalom", Discipline.Slalom, 2, racers);
        await office.DoAsync(new Draw("SLW", 1));
        await office.DoAsync(new ChooseDevices(false, []));
        var third = Racer.KeyOf((await office.StartListAsync("SLW", 1)).Plan.Entries.Single(x => x.Position == 3).Entrant.Athlete);
        var first = new RehearsedRun(office, "SLW", 1, 0, 50.1m, 60, 31);
        // Added when three racers have started. The late racer starts last, after everyone on the drawn list.
        first.After[(third, "start")] = _ => office.DoAsync(new AddLateEntry("LATECOMER", "Synthia", 2004, "990999", "FIN", "Female", "Entry was left out by mistake", "Jury decision 3"));
        await first.GoAsync();
        await office.DoAsync(new Draw("SLW", 2));
        await new RehearsedRun(office, "SLW", 2, 0, 50.9m, 60, 31).GoAsync();
        await office.DoAsync(new SaveResultsXml("SLW"));
    }

    private static async Task RunChangeAsync(RaceOffice office)
    {
        await office.PrepareFisRaceAsync("GSW", "Synthetic Women's Giant Slalom", Discipline.GiantSlalom, 2, Women(0, 7, 19, 28, 39, 47, 66, 81));
        await office.DoAsync(new Draw("GSW", 1));
        await office.DoAsync(new ChooseDevices(false, [], BClock: true, HandStart: true, HandFinish: true));
        await WithClocks(office, new RehearsedRun(office, "GSW", 1, 0, 61.3m, 70, 41)).GoAsync();
        await office.DoAsync(new Draw("GSW", 2));
        await office.DoAsync(new OpenTiming("GSW", 2));
        // Back to the first run to look at it, and again to the second one, without leaving the timing view.
        await office.DoAsync(new OpenTiming("GSW", 1));
        await office.DoAsync(new OpenTiming("GSW", 2));
        await office.InputsOnAsync(0);
        await WithClocks(office, new RehearsedRun(office, "GSW", 2, 0, 62.0m, 70, 41)).GoAsync(open: false);
        await office.DoAsync(new SaveResultsXml("GSW"));
    }

    // Every start and finish is also timed by the B Clock (a little later) and by a hand clock with hundredths.
    internal static RehearsedRun WithClocks(RaceOffice office, RehearsedRun run, bool hands = true)
    {
        run.AlsoAt = async (channel, at) =>
        {
            if (channel > 1) { return; }
            await office.ImpulseAsync(channel, BClock(channel, at), "B");
            if (!hands) { return; }
            var hand = (at + 1_100_000) / 100_000 * 100_000;
            await office.ImpulseAsync(channel, hand, channel == 0 ? "hand start" : "hand finish");
        };
        return run;
    }

    private static long BClock(int channel, long at) => at + (channel == 0 ? 118_000 : 123_000) + at / 1_000 % 7 * 1_000;

    private static async Task MissingFinishAsync(RaceOffice office)
    {
        await office.PrepareFisRaceAsync("SGW", "Synthetic Women's Super G", Discipline.SuperG, 1, Women(1, 2, 5, 8, 11, 18, 23, 29, 36, 42, 50, 61, 73, 90));
        await office.DoAsync(new Draw("SGW", 1));
        await office.DoAsync(new ChooseDevices(false, [], BClock: true));
        var run = WithClocks(office, new RehearsedRun(office, "SGW", 1, 0, 52.4m, 60, 53), hands: false);
        var order = (await office.StartListAsync("SGW", 1)).Plan.Entries.OrderBy(x => x.Position).ToArray();
        var missed = order[11]; // ten racers with both times are needed before an EET can be calculated
        var key = Racer.KeyOf(missed.Entrant.Athlete);
        run.Instead[(key, "finish")] = async x =>
        {
            await office.ImpulseAsync(1, BClock(1, x.Finish), "B");
            await office.DoAsync(new ReplaceByEet(x.Bib, "finish", "Wire break"));
            // The mean difference of the ten racers before, rounded to the 0.0001 s of the device, is taken off the B time.
            var difference = order.Take(11).TakeLast(10).Sum(o => { var p = run.Plan(o, o.Position - 1); return BClock(1, p.Finish) - p.Finish; });
            var correction = (difference + 5_000) / 10_000 * 1_000;
            run.Expected[key] = (TimingStatus.Finished, (BClock(1, x.Finish) - correction - x.Start) / 100_000);
        };
        await run.GoAsync();
        await office.DoAsync(new SaveResultsXml("SGW"));
    }

    private static async Task WrongAssignmentAsync(RaceOffice office)
    {
        await office.PrepareFisRaceAsync("SGW", "Synthetic Women's Super G", Discipline.SuperG, 1, Women(0, 5, 12, 25, 33, 48, 59, 74));
        await office.DoAsync(new Draw("SGW", 1));
        await office.DoAsync(new ChooseDevices(false, []));
        var order = (await office.StartListAsync("SGW", 1)).Plan.Entries.OrderBy(x => x.Position).ToArray();
        string Key(int position) => Racer.KeyOf(order[position - 1].Entrant.Athlete);
        int Bib(int position) => order[position - 1].Bib;
        var run = new RehearsedRun(office, "SGW", 1, 0, 57.5m, 40, 61);
        // The third racer loses a ski and skis down slowly; the fourth passes her. The finish goes to the wrong racer first.
        run.SetNet(Key(3), TimeSpan.FromSeconds(104).Ticks);
        run.After[(Key(4), "finish")] = async x =>
        {
            await office.DoAsync(new AssignTime("finish", RaceOffice.Clock(x.Finish), Bib(4)));
            await office.DoAsync(new ExpectNext("finish", Bib(3)));
        };
        // The fifth racer breaks the wand too early, is called back and starts again. The start is on HOLD meanwhile.
        run.Instead[(Key(5), "start")] = async x =>
        {
            await office.ImpulseAsync(0, x.Start - 60_000_000);
            await office.DoAsync(new ReturnToStart(x.Bib));
            await office.DoAsync(new SetInput("start", false));
            await office.ImpulseAsync(0, x.Start - 30_000_000);
            await office.DoAsync(new IgnoreTime("start", RaceOffice.Clock(x.Start - 30_000_000), "Start wand tested"));
            await office.DoAsync(new SetInput("start", true));
            await office.ImpulseAsync(0, x.Start);
        };
        // Two racers are marked by mistake. One undo takes back the later of the two marks; the other is cleared by hand.
        run.After[(Key(6), "finish")] = async x =>
        {
            await office.DoAsync(new Classify([Bib(6), Bib(1)], "DNF"));
            await office.DoAsync(new UndoLast());
            await office.DoAsync(new Classify([Bib(6)], "Clear"));
        };
        await run.GoAsync();
        await office.DoAsync(new SaveResultsXml("SGW"));
    }

    private static async Task HundredRacersAsync(RaceOffice office)
    {
        await office.PrepareFisRaceAsync("SLW", "Synthetic Women's Slalom", Discipline.Slalom, 2, Women(Enumerable.Range(0, 100).ToArray()));
        await office.DoAsync(new Draw("SLW", 1));
        await office.DoAsync(new ChooseDevices(false, [2]));
        var first = new RehearsedRun(office, "SLW", 1, 1, 48.1m, 45, 77);
        foreach (var rank in SyntheticRace.Run1Dns) { first.DoNotStart.Add(Code(rank)); }
        foreach (var rank in SyntheticRace.Run1Dnf) { first.DoNotFinish.Add(Code(rank)); }
        first.Tie(Code(11), Code(29));
        HandTimedFinish(office, first, Code(SyntheticRace.Run1MissingFinish));
        FalseFinish(office, first, Code(SyntheticRace.Run1DuplicateFinish));
        await first.GoAsync();
        await office.DoAsync(new Draw("SLW", 2));
        var second = new RehearsedRun(office, "SLW", 2, 1, 49.0m, 45, 77);
        foreach (var rank in SyntheticRace.Run2Dnf) { second.DoNotFinish.Add(Code(rank)); }
        await second.GoAsync();
        await office.DoAsync(new SaveResultsXml("SLW"));
    }

    private static async Task InterruptedCaptureAsync(RaceOffice office)
    {
        await office.PrepareFisRaceAsync("SGW", "Synthetic Women's Super G", Discipline.SuperG, 1, Women(1, 6, 16, 27, 34, 45, 57, 68));
        await office.DoAsync(new Draw("SGW", 1));
        await office.DoAsync(new ChooseDevices(false, []));
        var order = (await office.StartListAsync("SGW", 1)).Plan.Entries.OrderBy(x => x.Position).ToArray();
        string Key(int position) => Racer.KeyOf(order[position - 1].Entrant.Athlete);
        var run = new RehearsedRun(office, "SGW", 1, 0, 60.2m, 40, 83);
        // The fifth racer has just started and the fourth is on the course when the power fails. The finish of the fourth is
        // given while the computer is off and typed in afterwards from the device.
        run.After[(Key(5), "start")] = _ => office.DoAsync(new PowerFailure());
        run.Instead[(Key(4), "finish")] = async x =>
        {
            await office.DoAsync(new OpenTiming("SGW", 1));
            await office.InputsOnAsync(0);
            await office.DoAsync(new EnterTime("finish", RaceOffice.Hundredths(x.Finish)));
            await office.DoAsync(new AssignTime("finish", RaceOffice.Hundredths(x.Finish), x.Bib));
            run.Expected[Key(4)] = (TimingStatus.Finished, (x.Finish / 100_000 * 100_000 - x.Start) / 100_000);
        };
        await run.GoAsync();
        // The capture that the power failure cut off never gets an end, and the results of the race cannot be approved.
        await office.DoAsync(new SaveResultsXml("SGW"), refused: true);
    }

    private static async Task SeventeenRacersAsync(RaceOffice office)
    {
        // Nobody has the same points as another, so the first group has exactly fifteen racers.
        await office.PrepareFisRaceAsync("SGW", "Synthetic Women's Super G", Discipline.SuperG, 1, Women(0, 2, 4, 6, 8, 10, 12, 17, 19, 22, 26, 30, 35, 41, 46, 52, 60));
        await office.DoAsync(new Draw("SGW", 1));
        await office.DoAsync(new ChooseDevices(false, [], BClock: true));
        var order = (await office.StartListAsync("SGW", 1)).Plan.Entries.OrderBy(x => x.Position).ToArray();
        var run = new RehearsedRun(office, "SGW", 1, 0, 46.3m, 55, 97);
        // The B Clock is 0.0123 s behind at the finish, and 0.0130 s for the seventh racer. The mean of ten racers is 0.01237 s.
        const long Behind = 123_000, More = 7_000, Correction = 124_000;
        var finishes = order.ToDictionary(x => run.Plan(x, x.Position - 1).Finish, x => x.Position);
        run.AlsoAt = (channel, at) => office.ImpulseAsync(channel, at + Behind + (channel == 1 && finishes[at] == 7 ? More : 0), "B");
        foreach (var position in (int[])[13, 16])
        {
            var key = Racer.KeyOf(order[position - 1].Entrant.Athlete);
            run.Instead[(key, "finish")] = async x =>
            {
                await office.ImpulseAsync(1, x.Finish + Behind, "B");
                // The B time of the first lost finish has no racer either, so for the second one the operator types the time.
                await office.DoAsync(new ReplaceByEet(x.Bib, "finish", "Photocell misaligned") { BackupTime = position == 16 ? RaceOffice.Clock(x.Finish + Behind) : null });
                run.Expected[key] = (TimingStatus.Finished, (x.Finish + Behind - Correction - x.Start) / 100_000);
            };
        }
        await run.GoAsync();
        await office.DoAsync(new SaveResultsXml("SGW"));
    }

    private static async Task InputOutOfOrderAsync(RaceOffice office)
    {
        await office.PrepareFisRaceAsync("SLW", "Synthetic Women's Slalom", Discipline.Slalom, 2, Women(1, 3, 7, 11, 16, 23, 37, 49, 62));
        await office.DoAsync(new Draw("SLW", 1));
        await office.DoAsync(new ChooseDevices(false, [2]));
        var order = (await office.StartListAsync("SLW", 1)).Plan.Entries.OrderBy(x => x.Position).ToArray();
        string Key(int position) => Racer.KeyOf(order[position - 1].Entrant.Athlete);
        var run = new RehearsedRun(office, "SLW", 1, 1, 52.7m, 30, 71);
        // The seventh racer starts before the sixth, and both are on the course at the same time.
        run.StartsAs = entries => [.. entries[..5], entries[6], entries[5], .. entries[7..]];
        run.After[(Key(5), "start")] = async _ => await office.DoAsync(new MoveInQueue(order[6].Bib, order[5].Bib));
        // Somebody crossed the intermediate just before the second racer started; the impulse arrives after the start. It is
        // newer than the impulse of the first racer there, so only the start tells that it is not the second racer's.
        run.After[(Key(2), "start")] = async x =>
        {
            var crossed = x.Start - 3_000_000;
            Assert.True(crossed > run.Plan(order[0], 0).Splits[0], "The first racer must have passed the intermediate already.");
            await office.ImpulseAsync(2, crossed);
            await office.DoAsync(new IgnoreTime("intermediate:1", RaceOffice.Clock(crossed), "Course worker crossed the light beam"));
        };
        // An impulse that is older than the finish before it.
        run.After[(Key(3), "finish")] = async x =>
        {
            await office.ImpulseAsync(1, x.Finish - 20_000_000);
            await office.DoAsync(new IgnoreTime("finish", RaceOffice.Clock(x.Finish - 20_000_000), "Finish wand tested"));
        };
        // The start is on HOLD when the wand is tested. The device sends the same time again with another record number
        // after the input is on: that is a change of the first record, not a start.
        run.After[(Key(8), "start")] = async x =>
        {
            var tested = x.Start + 50_000_000;
            await office.DoAsync(new SetInput("start", false));
            await office.ImpulseAsync(0, tested);
            await office.DoAsync(new SetInput("start", true));
            await office.ImpulseAsync(0, tested);
        };
        await run.GoAsync();

        await office.DoAsync(new Draw("SLW", 2));
        await office.DoAsync(new OpenTiming("SLW", 1));
        await office.InputsOnAsync(1);
        // Every input goes on HOLD when the run changes. The wand is touched at that very moment.
        var early = TimeSpan.FromHours(12.9).Ticks;
        await office.DoAsync(new OpenTiming("SLW", 2) { Meanwhile = new("A", RaceOffice.Arrival(early), [office.Line("A", 0, early)]) });
        await office.DoAsync(new IgnoreTime("start", RaceOffice.Clock(early), "Start wand tested"));
        await office.InputsOnAsync(1);
        await new RehearsedRun(office, "SLW", 2, 1, 53.3m, 45, 71).GoAsync(open: false);
        await office.DoAsync(new SaveResultsXml("SLW"));
    }

    // The device tells its memory from new impulses by the time of day, so this race happens at the present time.
    private static async Task PrintedMemoryAsync(RaceOffice office)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        await office.DoAsync(new CreateEvent(new("Synthetic Club Evening", "Synthetic Hill", "Synthetic Ski Club", today, today, "FIN", "2026/27")));
        await office.DoAsync(new AddCompetition(new("Synthetic Club Race", "SL", today, Discipline.Slalom, RaceType.Club, 1, 0)));
        await office.DoAsync(new SetCategories([new("U14", 2013, 2014, null, 0)]));
        await office.DoAsync(new PasteEntries(RaceOffice.Table("SL", ClubRacers(4, 2014))));
        await office.DoAsync(new Draw("SL", 1));
        await office.DoAsync(new ChooseDevices(false, []));
        await office.DoAsync(new OpenTiming("SL", 1));
        await office.InputsOnAsync(0);
        var bibs = (await office.StartListAsync("SL", 1)).Plan.Entries.OrderBy(x => x.Position).Select(x => x.Bib).ToArray();
        static long Now() => DateTime.Now.TimeOfDay.Ticks / 1_000 * 1_000;
        // Records of a training session this morning and the ones of this race, in the order the device stored them.
        var memory = Enumerable.Range(0, 3).Select(i => office.Line("A", i % 2, (Now() + TimeSpan.FromHours(21).Ticks + i * TimeSpan.FromSeconds(40).Ticks) % TimeSpan.TicksPerDay)).ToList();
        for (var i = 0; i < 2; i++)
        {
            await office.SendAsync(Now(), [$"      {RaceOffice.Clock(Now())[..10]}  \r"]);
            await Task.Delay(1000);
        }
        async Task GiveAsync(int channel, bool received = true)
        {
            var at = Now();
            var line = office.Line("A", channel, at);
            memory.Add(line);
            if (received) { await office.SendAsync(at, [line]); }
            await Task.Delay(300);
        }
        await GiveAsync(0); await GiveAsync(0);
        await GiveAsync(1);
        await GiveAsync(1, received: false); // the finish of the second racer never reaches the computer
        // An impulse given within two seconds of the printout counts as a new one, so the operator prints a moment later.
        await Task.Delay(2_500);
        await office.DoAsync(new DeviceSends("A", RaceOffice.Arrival(Now()), [.. memory, "  ALGE-TIMING\r", "  TIMY V 24C1\r", $"  {today:yy-MM-dd}  {RaceOffice.Clock(Now())[..5]}\r"]) { MemoryPrintout = true });
        await office.DoAsync(new AssignTime("finish", memory[^1].Split(' ', StringSplitOptions.RemoveEmptyEntries)[2], bibs[1]));
        await GiveAsync(0); await GiveAsync(1);
        await office.DoAsync(new NextDoesNotStart(bibs[3]));
    }

    private static async Task TrainingAsync(RaceOffice office)
    {
        var racers = ClubRacers(3, 2016, 2014);
        await PrepareClubRaceAsync(office, "SL", Discipline.Slalom, 1, racers);
        await office.DoAsync(new Draw("SL", 1));
        await office.DoAsync(new ChooseDevices(true, [2]));
        var run = new RehearsedRun(office, "SL", 1, 1, 38.6m, 45, 5);
        run.DoNotFinish.Add(racers[1].Key);
        await run.GoAsync();
        await office.DoAsync(new LeaveTiming());
        await office.DoAsync(new ReopenEvent());
    }
}
