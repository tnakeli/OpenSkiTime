using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

// Printing the memory of a Timy also sends every stored record, in the same form as a new impulse (issue #289). The device
// clock shows 12:00:00 at second 0 of every test; a line is received a moment after its time.
[Trait("Shard", "2")]
public sealed class DeviceMemoryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "openskitime-memory", Guid.NewGuid().ToString("N"));
    public DeviceMemoryTests() => Directory.CreateDirectory(_root);
    public void Dispose() => Directory.Delete(_root, true);

    private sealed record Line(double Second, string Text, string? Stream = null);
    private sealed record Part(IEnumerable<Line> Lines, bool Recognizes = true, string Stream = "1");

    private static string Clock(double second) => new TimeOnly(12, 0).Add(TimeSpan.FromSeconds(second)).ToString("HH:mm:ss.ffff", CultureInfo.InvariantCulture);
    private static string Record(int number, int channel, double second, string flag = " ", string mark = " ") => $"{flag}{number:0000}{(mark == "*" ? "*" : "")} C{channel}  {Clock(second)} 00\r";
    private static string Old(int number, int channel, string time) => $" {number:0000} C{channel}  {time} 00\r";
    private static Line[] Beats(params double[] seconds) => seconds.Select(x => new Line(x + 0.05, Clock(x)[..10] + "  \r")).ToArray();
    private static Line Pulse(int number, int channel, double second) => new(second + 0.1, Record(number, channel, second));

    // A listing: no start marker, about 30 lines a second, the maker's name, the version and the date at its end.
    private static Line[] Printout(double second, params string[] records)
        => [.. ((string[])[.. records, "  ALGE-TIMING\r", "  TIMY V 24C1\r", "26-12-27  13:44\r"]).Select((x, i) => new Line(second + i * 0.032, x))];

    // Another day's race: more start and finish times, with the numbers of today and beyond.
    private static readonly string[] s_yesterday =
        [Old(1, 0, "20:18:15.9700"), Old(2, 1, "20:18:57.3800"), Old(3, 0, "20:19:24.9300"), Old(1, 0, "08:48:15.3600"), Old(2, 1, "08:49:01.1200"), Old(3, 0, "08:49:30.0000"), Old(4, 1, "08:50:11.0000")];
    private static readonly string[] s_today = [Record(1, 0, 5), Record(2, 1, 60), Record(3, 0, 90)];
    private static readonly Line[] s_before = [.. Beats(0, 1, 4), Pulse(1, 0, 5), .. Beats(59), Pulse(2, 1, 60), .. Beats(89), Pulse(3, 0, 90), .. Beats(100, 101)];
    private static readonly Line[] s_after = [.. Beats(139), Pulse(4, 1, 140), .. Beats(159), Pulse(5, 0, 160), .. Beats(209), Pulse(6, 1, 210), .. Beats(211)];

    private async Task<TimingSnapshot> RunAsync(IEnumerable<Part> parts, Func<TimingWorkspace, TimingSnapshot, Task>? after = null)
    {
        var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".ost");
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, path, 5);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(list.Id);
        await timing.FollowStartOrderAsync(true);
        var began = DateTimeOffset.UtcNow;
        var sent = 0;
        foreach (var part in parts)
        {
            var source = new LineSource();
            await timing.StartAsync(source, Options(part.Recognizes), "Operator");
            foreach (var line in part.Lines) { await source.SendAsync(line.Text, began.AddSeconds(line.Second), line.Stream ?? part.Stream); }
            sent += source.Sent;
            await TimingStorageTests.UntilAsync(() => timing.SavedPackets == sent && timing.Pending == 0);
            await timing.StopAsync();
        }
        async Task SameAfterReplayAsync()
        {
            var live = timing.Snapshot!;
            var replay = TimingReplay.Restore(await workspace.ReadTimingAsync(list.Id), new AlgeDecoderFactory());
            Assert.Equal(live.Observations, replay.Observations);
            Assert.Equal(live.Results.Select(x => (x.Bib, x.Status, x.Hundredths, x.Detail)), replay.Results.Select(x => (x.Bib, x.Status, x.Hundredths, x.Detail)));
        }
        await SameAfterReplayAsync();
        var snapshot = timing.Snapshot!;
        if (after is not null) { await after(timing, snapshot); await SameAfterReplayAsync(); }
        await timing.SelectRunAsync(list.Id);
        Assert.Equal(snapshot.Observations.Select(x => x.Observation), timing.Snapshot!.Observations.Select(x => x.Observation).Where(x => !x.ManualEntry));
        return snapshot;
    }

    private static CaptureOptions Options(bool recognizes = true) => new("Timy 2/3 · USB", "Timy USB 1", TimingRulesTests.Date)
    { ContinuesClock = true, LateReadingsWait = true, RecognizesDeviceMemory = recognizes };

    private static IEnumerable<(int, TimingStatus, long?)> Times(TimingSnapshot snapshot) => snapshot.Results.Select(x => (x.Bib, x.Status, x.Hundredths));
    private static ObservationReview[] Impulses(TimingSnapshot snapshot) => snapshot.Observations.Where(x => x.Observation.Kind == ObservationKind.Impulse).ToArray();
    private static string[] Notices(TimingSnapshot snapshot) => snapshot.Observations.Where(x => x.Observation.Memory == DeviceMemoryRole.Notice).Select(x => x.Observation.Message).ToArray();

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ARaceIsTimedTheSameWithAndWithoutPrintouts(int printouts)
    {
        var plain = await RunAsync([new([.. s_before, .. s_after])]);
        Assert.Equal([5500L, 5000L, 5000L], plain.Results.Where(x => x.Status == TimingStatus.Finished).OrderBy(x => x.Entry.Position).Select(x => x.Hundredths!.Value));
        var lines = new List<Line>(s_before);
        for (var i = 0; i < printouts; i++) { lines.AddRange([.. Printout(101.2 + i * 10, [.. s_yesterday, .. s_today]), .. Beats(108 + i * 10, 109 + i * 10, 110 + i * 10)]); }
        var printed = await RunAsync([new([.. lines, .. s_after])]);
        Assert.Equal(Times(plain), Times(printed));
        Assert.Equal(6, Impulses(printed).Length);
        Assert.Equal((0, 0), (printed.Unresolved, printed.NeedsReview));
        Assert.Equal(printouts, Notices(printed).Length);
        Assert.All(Notices(printed), x => Assert.Equal("The device sent its memory (10 records). Stored records are not used as new impulses. No missing impulse of this run was found. 7 records left out (another run or day, or deleted on the device).", x));
        Assert.Single(printed.Observations.Where(x => x.Observation.ClockId.Length > 0).Select(x => x.Observation.ClockId).Distinct());
    }

    [Fact]
    public async Task APrintoutSplitAnywhereBetweenPacketsIsRecognized()
    {
        var text = string.Concat(Printout(0, [.. s_yesterday, .. s_today]).Select(x => x.Text));
        foreach (var size in new[] { 1, 17 })
        {
            var chunks = text.Chunk(size).Select((x, i) => new Line(101.2 + i * size * 0.0012, new string(x)));
            var printed = await RunAsync([new([.. s_before, .. chunks, .. Beats(108, 109), .. s_after])]);
            Assert.Equal(3, printed.Results.Count(x => x.Status == TimingStatus.Finished));
            Assert.Equal((6, 0), (Impulses(printed).Length, printed.Unresolved));
        }
    }

    [Fact]
    public async Task AListingWithTheTimeOfDayInBetweenStaysOneListing()
    {
        // A Timy sends its time of day ten times a second.
        var listing = Printout(101.2, [.. s_yesterday, .. s_today, Record(4, 1, 99)]);
        var printed = await RunAsync([new([.. s_before, .. listing.Concat(Beats([.. Enumerable.Range(1012, 6).Select(x => x / 10.0)])).OrderBy(x => x.Second), .. Beats(108, 109)])]);
        Assert.Single(Notices(printed));
        Assert.Equal((DeviceMemoryRole.Recovered, 1), (Assert.Single(printed.Observations, x => x.State == "Unassigned").Observation.Memory, printed.Unresolved));
    }

    [Fact]
    public async Task AnOlderTimyWhoseClockStandsStillWhilePrintingSendsOneListing()
    {
        // As recorded from a Timy V14.41: about nine records a second, its time of day in between, pauses of three seconds,
        // once in the middle of a record, and nothing at all for 12 s, during which its clock stood still.
        var given = Record(4, 1, 104);
        var torn = Record(2, 1, 60);
        IEnumerable<Line> Late(IEnumerable<Line> lines) => lines.Select(x => x with { Second = x.Second + 12 });
        Line[] lines = [.. s_before, new(101.2, s_yesterday[0]), new(101.3, s_yesterday[1]), .. Beats(101.4, 102.4, 103.4, 104.3), new(104.4, s_yesterday[2]), .. Beats(104.5),
            .. Late([.. Beats(104.6), new(104.7, s_yesterday[3]), .. Beats(104.8, 104.9), new(105, s_yesterday[4]), new(105.1, s_yesterday[5]), new(105.2, s_yesterday[6]),
                new(105.3, s_today[0]), new(105.40, torn[..^11]), new(105.41, Clock(105.4)[..10] + "  \r   "), new(105.42, torn[^11..]), new(105.5, s_today[2]), new(105.6, given),
                new(105.7, "  ALGE-TIMING\r"), new(105.8, "  TIMY V 1441\r"), new(105.9, "26-12-27  16:18\r"), .. Beats(106, 106.1), Pulse(5, 0, 160), .. Beats(209), Pulse(6, 1, 210), .. Beats(211)])];
        var printed = await RunAsync([new(lines)]);
        Assert.Equal([5500L, 1400L, 5000L], printed.Results.Where(x => x.Status == TimingStatus.Finished).OrderBy(x => x.Entry.Position).Select(x => x.Hundredths!.Value));
        Assert.Equal((0, 0), (printed.Unresolved, printed.NeedsReview));
        Assert.StartsWith("The device sent its memory (10 records).", Assert.Single(Notices(printed)), StringComparison.Ordinal);
        Assert.All(printed.Observations, x => Assert.True(x.State is "Assigned" or "Notice", x.State + ": " + x.Observation.Message));
    }

    [Fact]
    public async Task ATimeOfDayInTheMiddleOfAnImpulseDoesNotLoseIt()
    {
        var finish = Record(4, 1, 140);
        Line[] torn = [new(140.1, finish[..^11]), new(140.11, Clock(140.1)[..10] + "  \r   ")];
        var whole = await RunAsync([new([.. s_before, .. Beats(139), .. torn, new(140.12, finish[^11..]), .. Beats(141)])]);
        Assert.Equal([5500L, 5000L], whole.Results.Where(x => x.Status == TimingStatus.Finished).OrderBy(x => x.Entry.Position).Select(x => x.Hundredths!.Value));
        Assert.Equal(0, whole.NeedsReview);
        // Without its rest the time is unknown: it is shown for review, never guessed.
        foreach (var rest in new Line[][] { [], Beats(141) })
        {
            var broken = await RunAsync([new([.. s_before, .. Beats(139), .. torn, .. rest])]);
            Assert.Equal("Incomplete device line; original bytes retained: 0004 C1  12:02:", Assert.Single(broken.Observations, x => x.State == "Review").Observation.Message);
            Assert.Equal(3, Impulses(broken).Length);
        }
    }

    [Fact]
    public async Task AnOldRecordWithThePresentTimeAndTheNextNumberIsNotTimed()
    {
        var printed = await RunAsync([new([.. s_before, .. Printout(101.2, [.. s_yesterday, Old(4, 1, Clock(101.3)), .. s_today]), .. Beats(108, 109), .. s_after])]);
        Assert.Equal([5500L, 5000L, 5000L], printed.Results.Where(x => x.Status == TimingStatus.Finished).OrderBy(x => x.Entry.Position).Select(x => x.Hundredths!.Value));
        Assert.Equal((6, 0), (Impulses(printed).Length, printed.Unresolved));
    }

    [Theory]
    [InlineData(true)] // sent within the listing, as the newest record
    [InlineData(false)] // sent right after it, before the time of day runs again
    public async Task AnImpulseGivenWhileTheDevicePrintsIsTimedOnce(bool within)
    {
        var given = Record(4, 1, 101.5);
        Line[] first = within ? Printout(101.2, [.. s_yesterday, .. s_today, given]) : [.. Printout(101.2, [.. s_yesterday, .. s_today]), new(103, given)];
        var printed = await RunAsync([new([.. s_before, .. first, .. Beats(108, 109), .. Printout(109.5, [.. s_yesterday, .. s_today, given]), .. Beats(115, 116)])]);
        Assert.Equal([5500L, 1150L], printed.Results.Where(x => x.Status == TimingStatus.Finished).OrderBy(x => x.Entry.Position).Select(x => x.Hundredths!.Value));
        Assert.Equal((4, 0), (Impulses(printed).Length, printed.Unresolved));
        Assert.All(Impulses(printed), x => Assert.Null(x.Observation.Memory));
    }

    [Theory]
    [InlineData("")]
    [InlineData("cable")] // the printout is made after a reconnect: it still finds the clock of the start
    [InlineData("timing")] // and after Timing was closed and opened
    public async Task AnImpulseThatWasNotReceivedIsOfferedOnceAndNeverAssignedAutomatically(string interruption)
    {
        // The finish of the second starter (number 4) never arrived.
        Line[] later = [.. Beats(148, 149), .. Printout(149.5, [.. s_yesterday, .. s_today, Record(4, 1, 140)]), .. Beats(155, 156),
            .. Printout(156.5, [.. s_yesterday, .. s_today, Record(4, 1, 140)]), .. Beats(165, 166)];
        await RunAsync(interruption == "timing" ? [new(s_before), new(later, Stream: "2")]
            : [new([.. s_before, .. later.Select(x => interruption == "cable" ? x with { Stream = "2" } : x)])], async (timing, snapshot) =>
        {
            var offered = Assert.Single(snapshot.Observations, x => x.Observation.Memory == DeviceMemoryRole.Recovered);
            Assert.Equal(("Unassigned", ObservationKind.Impulse, 1), (offered.State, offered.Observation.Kind, offered.Observation.Channel));
            Assert.StartsWith("Not received when the device recorded it, found in its memory: ", offered.Observation.Message, StringComparison.Ordinal);
            Assert.Equal((1, 0), (snapshot.Unresolved, snapshot.NeedsReview));
            var second = snapshot.Results.Single(x => x.Status == TimingStatus.OnCourse);
            Assert.Equal(["1 impulse of this run had not been received: review in the unassigned impulses.", "No missing impulse of this run was found."],
                Notices(snapshot).Select(x => x.Split("new impulses. ")[1].Split(" 7 records")[0]));
            await timing.CorrectAsync(new(DecisionKind.Assignment, offered.Observation.Key, Bib: second.Bib), "Operator", "Missing finish");
            var result = timing.Snapshot!.Results.Single(x => x.Bib == second.Bib);
            Assert.Equal((TimingStatus.Finished, 5000L), (result.Status, result.Hundredths));
            Assert.Contains("device memory", result.Detail, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task TheFirstImpulseOfTheRunIsOfferedWhenOnlyTheNextOneWasReceived()
    {
        // Number 1 was recorded while timing was on but never arrived; the numbers run on to a received one.
        var printed = await RunAsync([new([.. Beats(0, 1, 59), Pulse(2, 1, 60), .. Beats(100, 101), .. Printout(101.2, [.. s_yesterday, Record(1, 0, 5), Record(2, 1, 60)]), .. Beats(108)])]);
        var offered = Assert.Single(printed.Observations, x => x.Observation.Memory == DeviceMemoryRole.Recovered);
        Assert.Equal(TimeSpan.FromSeconds(55).Ticks, Impulses(printed).Single(x => x.Observation.Memory is null).Observation.DeviceTicks - offered.Observation.DeviceTicks);
    }

    [Fact]
    public async Task AnImpulseGivenDuringThePrintoutOfADeviceThatSentNothingBeforeIsOffered()
    {
        var printed = await RunAsync([new([.. Beats(0, 1), .. Printout(1.2, [.. s_yesterday, Record(5, 0, 1.4)]), .. Beats(8, 9)])]);
        // Should the device send it once more as an impulse, it is the same one.
        var repeated = await RunAsync([new([.. Beats(0, 1), .. Printout(1.2, [.. s_yesterday, Record(5, 0, 1.4)]), new(2.5, Record(5, 0, 1.4)), .. Beats(8, 9)])]);
        Assert.Equal(["Unassigned", "Duplicate"], Impulses(repeated).Select(x => x.State));
        var offered = Assert.Single(Impulses(printed));
        Assert.Equal((DeviceMemoryRole.Recovered, "Unassigned", Clock(1.4)), (offered.Observation.Memory, offered.State, TimingTime.FormatTimeOfDay(offered.Observation.DeviceTicks)[..13]));
    }

    [Fact]
    public async Task AfterAReconnectAPrintoutOfRecentRecordsAloneIsNotTimed()
    {
        // The memory was cleared just before the race: nothing in the listing is old, and the new connection knows no record.
        // The finish (number 2) never arrived. It must not become the next impulse of the run by itself.
        await RunAsync([new([.. Beats(0, 1, 4), Pulse(1, 0, 5), .. Beats(20)]),
            new([.. Beats(34, 35), .. Printout(36, [Record(1, 0, 5), Record(2, 1, 25)]), .. Beats(41, 42), Pulse(3, 0, 50), .. Beats(51)], Stream: "2")], async (timing, snapshot) =>
        {
            var offered = Assert.Single(snapshot.Observations, x => x.State == "Unassigned").Observation;
            Assert.Equal((DeviceMemoryRole.Recovered, 1), (offered.Memory, offered.Channel));
            Assert.Equal(2, snapshot.Results.Count(x => x.Status == TimingStatus.OnCourse));
            Assert.DoesNotContain(snapshot.Results, x => x.Status == TimingStatus.Finished);
            // A manual time is placed on the clock of the newest impulse, not of the one that was found afterwards.
            var newest = Impulses(snapshot).Last(x => x.Observation.Memory is null).Observation;
            var key = await timing.AddManualTimestampAsync(snapshot.ListId, 1, "12:01:30.00", "Operator", "Test");
            Assert.Equal(newest.Key, TimingEngine.CurrentDecision(new(DecisionKind.ManualTime, key), timing.Snapshot!.Audit).Timestamp!.ReferenceKey);
        });
    }

    [Fact]
    public async Task AFirstImpulseThatArrivesLateIsOfferedInsteadOfTimed()
    {
        // Nothing tells it from a printout of one record.
        var snapshot = await RunAsync([new([.. Beats(0, 1, 20), new(20.5, Record(4, 0, 5)), .. Beats(21, 22)])]);
        Assert.Equal(("Unassigned", DeviceMemoryRole.Recovered), Impulses(snapshot).Select(x => (x.State, x.Observation.Memory!.Value)).Single());
    }

    [Fact]
    public async Task AnElapsedTimeAcrossAResetOfTheDeviceClockNeedsReview()
    {
        // Start at 12:00:05. At 12:10 the clock is set back to 12:00:30. The finish at 12:01 by the new clock never arrived.
        static Line[] Reset(params double[] seconds) => seconds.Select(x => new Line(x + 570.05, Clock(x)[..10] + "  \r")).ToArray();
        await RunAsync([new([.. Beats(0, 1, 4), Pulse(1, 0, 5), .. Beats(599, 600), .. Reset(31, 32, 68, 69), .. Printout(639.5, [Record(1, 0, 5), Record(2, 1, 60)]), .. Reset(75, 76)])], async (timing, snapshot) =>
        {
            var offered = Assert.Single(snapshot.Observations, x => x.Observation.Memory == DeviceMemoryRole.Recovered);
            var bib = snapshot.Results.Single(x => x.Status == TimingStatus.OnCourse).Bib;
            await timing.CorrectAsync(new(DecisionKind.Assignment, offered.Observation.Key, Bib: bib), "Operator", "Missing finish");
            var result = timing.Snapshot!.Results.Single(x => x.Bib == bib);
            Assert.Equal((TimingStatus.Review, null), (result.Status, result.Hundredths));
        });
    }

    [Fact]
    public async Task OldRecordsRightBeforeTheFirstOneOfTheRunAreNotOffered()
    {
        // Yesterday's last record has a time of day within the run, but not the number before today's first one.
        var numbered = await RunAsync([new([.. Beats(0, 1, 301), Pulse(1, 0, 302), .. Beats(310, 311), .. Printout(311.5, [Old(74, 0, "12:01:05.0000"), Old(75, 1, "12:02:05.0000"), Record(1, 0, 302)]), .. Beats(320)])]);
        Assert.Equal((1, 0), (Impulses(numbered).Length, numbered.Unresolved));
        // Bib numbers that follow each other mean nothing: the start order does that too.
        var bibs = await RunAsync([new([.. Beats(0, 1, 301), new(302.1, Record(3, 0, 302, mark: "*")), .. Beats(310, 311), .. Printout(311.5, [Record(2, 0, 65, mark: "*"), Record(3, 0, 302, mark: "*")]), .. Beats(320)])]);
        Assert.Equal((1, 0), (Impulses(bibs).Length, bibs.Unresolved));
    }

    [Fact]
    public async Task TimesDeletedOrTypedOnTheDeviceAreNotOffered()
    {
        var printed = await RunAsync([new([.. s_before, .. Beats(148, 149), .. Printout(149.5, [.. s_today, Record(4, 1, 120, "c"), Record(4, 1, 130, "d"), Record(4, 1, 140, "i")]), .. Beats(155)])]);
        Assert.Equal((3, 0), (Impulses(printed).Length, printed.Unresolved));
    }

    [Fact]
    public async Task ABibChangedOnTheDeviceIsNotOfferedAsAnotherImpulse()
    {
        var printed = await RunAsync([new([.. s_before, .. Printout(101.2, [Record(1, 0, 5), Record(27, 1, 60), Record(3, 0, 90)]), .. Beats(108)])]);
        Assert.Equal((3, 0), (Impulses(printed).Length, printed.Unresolved));
    }

    [Fact]
    public async Task RecordsWithBibNumbersAreToldApartByTheirTime()
    {
        string Bib(int bib, int channel, double second) => Record(bib, channel, second, mark: "*");
        // Yesterday's times of the same bibs; bib 2's finish of today never arrived.
        string[] memory = [" 0001* C0  08:48:15.3600 00\r", " 0002* C0  08:48:45.0000 00\r", " 0001* C1  08:49:01.1200 00\r", " 0002* C1  08:49:40.0000 00\r",
            Bib(1, 0, 5), Bib(2, 0, 30), Bib(1, 1, 60), Bib(2, 1, 82)];
        var printed = await RunAsync([new([.. Beats(0, 1), new(5.1, Bib(1, 0, 5)), new(30.1, Bib(2, 0, 30)), new(60.1, Bib(1, 1, 60)), .. Beats(100, 101),
            .. Printout(101.2, memory), .. Beats(108, 109), new(120.1, Bib(3, 0, 120)), new(170.1, Bib(3, 1, 170)), .. Beats(171)])]);
        Assert.Equal((TimingStatus.Finished, 5500L), Result(printed, 1));
        Assert.Equal((TimingStatus.OnCourse, null), Result(printed, 2));
        Assert.Equal((TimingStatus.Finished, 5000L), Result(printed, 3));
        var offered = Assert.Single(printed.Observations, x => x.State == "Unassigned");
        Assert.Equal((DeviceMemoryRole.Recovered, 2), (offered.Observation.Memory, offered.Observation.SuggestedBib));
    }

    private static (TimingStatus, long?) Result(TimingSnapshot snapshot, int bib) { var x = snapshot.Results.Single(x => x.Bib == bib); return (x.Status, x.Hundredths); }

    [Fact]
    public async Task AResetDeviceClockIsStillReportedAndAClearedMemoryStillTimed()
    {
        // The memory is cleared (numbers begin at 1 again): the device clock runs on, so timing does.
        var cleared = await RunAsync([new([.. s_before, .. Beats(139), Pulse(1, 1, 140), .. Beats(141)])]);
        Assert.Equal(2, cleared.Results.Count(x => x.Status == TimingStatus.Finished));
        Assert.Empty(Notices(cleared));
        // The device clock is set back by hours: the operator must see it, and the next impulse is not taken for an old one.
        var reset = await RunAsync([new([.. s_before, new(110, "08:00:00.0  \r"), new(111.1, " 0004 C1  08:00:01.0000 00\r"), new(112, "08:00:02.0  \r")])]);
        Assert.Contains(reset.Observations, x => x.State == "Review" && x.Observation.Message.StartsWith("Device clock moved backwards/reset", StringComparison.Ordinal));
        Assert.Contains(Impulses(reset), x => x.Observation.Message.Contains("08:00:01", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ASingleImpulseWithAnImpossibleTimeIsNotLeftOutSilently()
    {
        var snapshot = await RunAsync([new([.. s_before, new(105, Old(4, 1, "15:30:00.0000")), .. Beats(106)])]);
        Assert.Equal((3, 0), (Impulses(snapshot).Length, snapshot.Unresolved));
        Assert.Equal("The device sent its memory (1 record). Stored records are not used as new impulses. No missing impulse of this run was found. 1 record left out (another run or day, or deleted on the device).", Assert.Single(Notices(snapshot)));
    }

    [Theory]
    [InlineData(20)] // a radio link delivered it late, with the next number
    [InlineData(1)]
    public async Task ALateImpulseIsStillTimed(double late)
    {
        var snapshot = await RunAsync([new([.. s_before, .. Beats(140, 140 + late - 0.5), new(140 + late, Record(4, 1, 140)), .. Beats(141 + late)])]);
        Assert.Equal([5500L, 5000L], snapshot.Results.Where(x => x.Status == TimingStatus.Finished).OrderBy(x => x.Entry.Position).Select(x => x.Hundredths!.Value));
        Assert.Empty(Notices(snapshot));
    }

    [Fact]
    public async Task TimingOpenedWhileTheDevicePrintsLeavesTheListingOut()
    {
        // No time of day before the listing: only lines received before two of them disagree can pass as impulses.
        string[] rest = [.. s_yesterday, .. Enumerable.Range(1, 40).Select(x => Old(x, x % 2, $"09:{x:00}:00.0000"))];
        var snapshot = await RunAsync([new([.. Printout(0, rest), .. Beats(3, 4), .. s_after])]);
        Assert.True(Impulses(snapshot).Length <= 3 + 3, string.Join('\n', Impulses(snapshot).Select(x => x.Observation.Message)));
        Assert.Contains("Timing was opened during the printout", Assert.Single(Notices(snapshot)), StringComparison.Ordinal);
        // The time of day was never sent at all: a silence ends the listing and the next impulse is new again.
        var silent = await RunAsync([new([new(0, Old(1, 0, "08:48:15.3600")), new(0.03, Old(2, 1, "08:52:01.1200")), new(0.06, Old(3, 0, "08:55:30.0000")), Pulse(4, 1, 30)])]);
        Assert.Contains(Impulses(silent), x => x.Observation.Message.Contains(Clock(30), StringComparison.Ordinal));
        Assert.Single(Notices(silent));
    }

    [Fact]
    public void ASimulatorHasNoRunningClockSoItsTimesMayJump()
    {
        var list = TimingRulesTests.List(1);
        var session = new CaptureSession(Guid.NewGuid(), list.Id, Options() with { Simulation = true }, TimingRulesTests.At, null, false);
        var packets = new[] { Record(1, 0, 0, mark: "*"), Record(1, 1, 300, mark: "*"), Record(2, 0, 120, mark: "*") }.Select((x, i) =>
            new RawTimingPacket(session.Id, i + 1, TimingRulesTests.At.AddMilliseconds(i * 10), "alge-ascii/v1", "Simulator", "1", Encoding.ASCII.GetBytes(x))).ToArray();
        var snapshot = TimingReplay.Restore(new(list, [session], packets, []), new AlgeDecoderFactory());
        Assert.Equal(3, Impulses(snapshot).Length);
        Assert.Empty(Notices(snapshot));
    }

    [Fact]
    public async Task SessionsRecordedBeforeThisRuleReplayAsTheyWereRecorded()
    {
        var snapshot = await RunAsync([new([.. s_before, .. Printout(101.2, [.. s_yesterday, .. s_today]), .. Beats(108, 109), .. s_after], Recognizes: false)]);
        Assert.Empty(Notices(snapshot));
        Assert.Contains(Impulses(snapshot), x => x.Observation.Message.Contains("20:18:57", StringComparison.Ordinal));
        Assert.Contains(snapshot.Observations, x => x.Observation.Message.StartsWith("Device clock moved backwards/reset", StringComparison.Ordinal));
        Assert.DoesNotContain("Memory", JsonSerializer.Serialize(Options(false)), StringComparison.Ordinal);
        Assert.True(JsonSerializer.Deserialize<CaptureOptions>(JsonSerializer.Serialize(Options()))!.RecognizesDeviceMemory);
        Assert.DoesNotContain("Memory", JsonSerializer.Serialize(Impulses(snapshot)[0].Observation), StringComparison.Ordinal);
    }

    [Fact]
    public void RecordsOfAnotherRunAreNotOffered()
    {
        // Run 1 was timed at 0–100 s and again from 1000 s; another run between them, at 200–900 s, received nothing of number 5.
        var list = TimingRulesTests.List(2);
        var other = Guid.NewGuid();
        var at = TimingRulesTests.At;
        CaptureSession Session(double from, double to) => new(Guid.NewGuid(), list.Id, Options(), at.AddSeconds(from), at.AddSeconds(to), true);
        var sessions = new[] { Session(0, 100), Session(1000, 1100) };
        IEnumerable<RawTimingPacket> Packets(CaptureSession session, params Line[] lines) => lines.Select((x, i) =>
            new RawTimingPacket(session.Id, i + 1, at.AddSeconds(x.Second), "alge-ascii/v1", "Timy:1", session.Id.ToString("N"), Encoding.ASCII.GetBytes(x.Text)));
        RawTimingPacket[] packets = [.. Packets(sessions[0], [.. Beats(0, 1), Pulse(1, 0, 5), .. Beats(6)]),
            .. Packets(sessions[1], [.. Beats(1000, 1001), .. Printout(1001.2, Record(1, 0, 5), Record(2, 1, 60), Record(3, 0, 150), Record(4, 0, 300), Record(5, 1, 850), Record(6, 0, 950)), .. Beats(1010)])];
        TimingSnapshot Restore(params RunWindow[] windows) => TimingReplay.Restore(new(list, sessions, packets, []) { Windows = windows }, new AlgeDecoderFactory());
        string[] Offered(TimingSnapshot snapshot) => snapshot.Observations.Where(x => x.Observation.Memory == DeviceMemoryRole.Recovered).Select(x => TimingTime.FormatTimeOfDay(x.Observation.DeviceTicks)[..8]).ToArray();
        RunWindow[] own = [new(list.Id, at, at.AddSeconds(100)), new(list.Id, at.AddSeconds(1000), null)];
        Assert.Equal(["12:01:00", "12:02:30", "12:15:50"], Offered(Restore([.. own, new(other, at.AddSeconds(200), at.AddSeconds(900))])));
        // While this run is being timed the other run's window may still look open; the decision is the same.
        Assert.Equal(["12:01:00", "12:02:30"], Offered(Restore(new RunWindow(other, at.AddSeconds(200), null))));
        Assert.Equal(5, Offered(Restore(own)).Length);
    }

    [Fact]
    public async Task ARunChangeWaitsForTheEndOfThePrintout()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root, "change.ost"), 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var plan = FisStartOrder.SecondRun(first, first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        var source = new LineSource();
        await timing.StartAsync(source, Options(), "Operator");
        var began = DateTimeOffset.UtcNow;
        async Task SendAsync(IEnumerable<Line> lines)
        {
            foreach (var line in lines) { await source.SendAsync(line.Text, began.AddSeconds(line.Second), "1"); }
            await TimingStorageTests.UntilAsync(() => timing.Pending == 0);
        }
        var listing = Printout(1.2, s_yesterday);
        await SendAsync([.. Beats(0, 1), .. listing[..5]]);
        await TimingStorageTests.UntilAsync(() => timing.IsReceivingDeviceMemory);
        var change = timing.SelectRunAsync(second.Id);
        await SendAsync(listing[5..7]);
        Assert.False(change.IsCompleted);
        await SendAsync([.. listing[7..], .. Beats(8, 9)]);
        await change.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.False(timing.IsReceivingDeviceMemory);
        Assert.Equal(second.Id, timing.ListId);
        await SendAsync([Pulse(1, 0, 10), .. Beats(11)]);
        await timing.StopAsync();
        Assert.Single(Impulses(timing.Snapshot!));
        Assert.Equal(0, timing.Snapshot!.NeedsReview); // the last two lines of the printout came after the change
        Assert.Empty(Impulses(TimingReplay.Restore(await workspace.ReadTimingAsync(first.Id), new AlgeDecoderFactory())));
        // Both runs know when timing system A timed the other one.
        Assert.Equal(new[] { first.Id, second.Id }.Order(), (await workspace.ReadTimingAsync(second.Id)).Windows.Select(x => x.ListId).Order());
    }

    [Fact]
    public async Task AListingThatNeverEndsHoldsTheRunOnlyUntilTimingIsLeft()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());
        var first = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root, "endless.ost"), 1);
        await workspace.MarkRunStartedAsync(first.Id, (await workspace.ReadAsync()).Revision, "Operator", TimingRulesTests.At);
        var plan = FisStartOrder.SecondRun(first, first.Plan.Entries.Select(x => new RunFinish(x.Entrant.CompetitorId, FinishStatus.Finished, 6000)).ToArray());
        var second = (await workspace.SaveStartListAsync(new(plan, (await workspace.ReadAsync()).Revision, "Operator", "Run 2",
            TimingRulesTests.At, TimingReplay.InputVersion(await workspace.ReadTimingAsync(first.Id))))).Revisions.Single(x => x.Plan.RunNumber == 2);
        var timing = workspace.Timing!;
        await timing.SelectRunAsync(first.Id);
        var source = new LineSource();
        await timing.StartAsync(source, Options(), "Operator");
        // No time of day before or after the lines, and no last line.
        await source.SendAsync(Old(1, 1, "08:48:15.3600"), DateTimeOffset.UtcNow, "1");
        await source.SendAsync(Old(2, 1, "09:49:01.1200"), DateTimeOffset.UtcNow, "1");
        await TimingStorageTests.UntilAsync(() => timing.IsReceivingDeviceMemory);
        var change = timing.SelectRunAsync(second.Id);
        await timing.StopAsync();
        await Assert.ThrowsAsync<SeriesFileException>(() => change);
        Assert.False(timing.IsReceivingDeviceMemory);
        await timing.SelectRunAsync(second.Id);
        Assert.Equal(second.Id, timing.ListId);
        Assert.Empty(timing.Snapshot!.Observations);
    }

    [Fact]
    public async Task APrintoutIsNoEvidenceOfASupportingClock()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(new AlgeDecoderFactory()), new AlgeDecoderFactory());
        var list = await TimingStorageTests.SeedAsync(workspace, Path.Combine(_root, "b.ost"), 1);
        await workspace.Timing!.SelectRunAsync(list.Id);
        var source = new LineSource();
        await workspace.Auxiliary!.StartAsync(list.Id, AuxiliaryTimingRole.B, source, Options(), "Operator");
        var began = DateTimeOffset.UtcNow;
        foreach (var line in (Line[])[.. s_before, .. Printout(101.2, [.. s_yesterday, .. s_today, Record(4, 1, 95)]), .. Beats(108, 109), .. s_after])
        { await source.SendAsync(line.Text, began.AddSeconds(line.Second), "1"); }
        await TimingStorageTests.UntilAsync(() => workspace.Auxiliary.State(AuxiliaryTimingRole.B) is { Pending: 0 } state && state.SavedPackets == source.Sent);
        await workspace.Auxiliary.StopAsync(AuxiliaryTimingRole.B);
        var live = workspace.Auxiliary.State(AuxiliaryTimingRole.B).Observations.Select(x => x.Observation).ToArray();
        Assert.Equal(6, live.Length);
        Assert.All(live, x => Assert.Equal((ObservationKind.Impulse, (DeviceMemoryRole?)null), (x.Kind, x.Memory)));
        Assert.Equal(live, (await workspace.ReadAuxiliaryTimingAsync(list.Id)).Decode(new AlgeDecoderFactory()).Select(x => x.Observation));
    }

    [Fact]
    public void AListingAloneIsNoTimingOfTheRun()
    {
        var list = TimingRulesTests.List(1);
        var session = new CaptureSession(Guid.NewGuid(), list.Id, Options(), TimingRulesTests.At, null, false);
        Line[] lines = [.. Beats(0, 1), .. Printout(1.2, [.. s_yesterday, Record(5, 0, 1.4)]), .. Beats(8)];
        var packets = lines.Select((x, i) => new RawTimingPacket(session.Id, i + 1, TimingRulesTests.At.AddSeconds(x.Second), "alge-ascii/v1", "Timy:1", "1", Encoding.ASCII.GetBytes(x.Text))).ToArray();
        var data = new TimingReplayData(list, [session], packets, []);
        var snapshot = TimingReplay.Restore(data, new AlgeDecoderFactory());
        Assert.Single(snapshot.Observations, x => x.Observation.Memory == DeviceMemoryRole.Recovered);
        Assert.False(TimingReplay.HasInput(data, snapshot));
        Assert.False(TimingReplay.HasInput(data, new AlgeDecoderFactory()));
    }

    private sealed class LineSource : ITimingSource
    {
        private readonly Channel<TransportPacket> _input = Channel.CreateUnbounded<TransportPacket>();
        public int Sent { get; private set; }
        public ValueTask SendAsync(string text, DateTimeOffset at, string stream)
        {
            Sent++;
            return _input.Writer.WriteAsync(new("alge-ascii/v1", "Timy:1", stream, Encoding.ASCII.GetBytes(text), at));
        }
        public async Task ReceiveAsync(Func<TransportPacket, ValueTask> receive, Action<string> status, CancellationToken ct)
        { await foreach (var packet in _input.Reader.ReadAllAsync(ct)) { await receive(packet); } }
        public ValueTask DisposeAsync() { _input.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
