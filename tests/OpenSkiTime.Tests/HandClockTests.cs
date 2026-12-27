using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class HandClockTests
{
    private static readonly DateOnly Date = TimingRulesTests.Date;
    private static readonly TimingConnection TimyA = new(TimingSourceType.TimyUsb) { UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&1" };
    private static readonly TimingConnection Simulator = new(TimingSourceType.Simulator);
    private static long At(int hour, int minute, int second, int tenThousandths = 0)
        => Date.ToDateTime(TimeOnly.MinValue).Ticks + new TimeSpan(hour, minute, second).Ticks + tenThousandths * 1000L;

    private static TimingRoleConfiguration Primary(TimingConnection connection) => new(
        [new(TimingRole.Start, connection, 0), new(TimingRole.Finish, connection, 1)]);

    [Fact]
    public void HandClocksAreOptionalSeparateRolesRoutedToTheirTimingPosition()
    {
        var start = new TimingConnection(TimingSourceType.Mt1Serial) { Port = "COM5" };
        var finish = new TimingConnection(TimingSourceType.AlgeResults) { AlgeUsername = "club", AlgeDeviceId = "4711" };
        var configuration = Primary(TimyA).With(new(TimingRole.HandStart, start, 3));
        configuration.Validate();
        Assert.True(configuration.HasHandClock);
        Assert.Null(configuration.HandFinish);
        Assert.Equal(["Hand Start", "Hand Finish"], new[] { TimingRole.HandStart.Label, TimingRole.HandFinish.Label });
        Assert.False(TimingRole.HandStart.IsPrimary); Assert.False(TimingRole.HandStart.IsBackup);

        var handStart = configuration.HandCapture(AuxiliaryTimingRole.HandStart, Date).Options;
        Assert.Equal((TimingSourceTypes.Mt1SerialLabel, "COM5"), (handStart.Device, handStart.Endpoint));
        Assert.Equal(new CaptureChannelRoute(3, 0), Assert.Single(handStart.Routes!));
        // A local device keeps a clock identity per received stream (no shared clock group).
        Assert.Null(handStart.ClockGroup);
        // Hand clocks never change what primary timing opens.
        Assert.Equal(@"Timy USB USB\VID_0C4A&PID_088B\SYNTHETIC&0&1", Assert.Single(configuration.PrimaryCapture(Date)).Options.Endpoint);

        configuration = configuration.With(new(TimingRole.HandFinish, finish, 1));
        configuration.Validate();
        var handFinish = configuration.HandCapture(AuxiliaryTimingRole.HandFinish, Date, new DateTimeOffset(2026, 9, 27, 8, 0, 0, TimeSpan.Zero)).Options;
        Assert.Equal(new CaptureChannelRoute(1, 1, "4711"), Assert.Single(handFinish.Routes!));
        Assert.Equal("4711/1", handFinish.Endpoint);
        // ALGE Results has no stream identity: every capture gets a clock group of its own.
        Assert.NotNull(handFinish.ClockGroup);
        Assert.NotEqual(handFinish.ClockGroup, configuration.HandCapture(AuxiliaryTimingRole.HandFinish, Date).Options.ClockGroup);
        Assert.Equal("given", configuration.HandCapture(AuxiliaryTimingRole.HandFinish, Date, clockGroup: "given").Options.ClockGroup);
        Assert.Null(configuration.HandCapture(AuxiliaryTimingRole.HandStart, Date, clockGroup: "given").Options.ClockGroup);
        Assert.Throws<DomainValidationException>(configuration.With(new(TimingRole.HandFinish, finish with { AlgeDeviceId = "" }, 1)).Validate);
        Assert.NotNull(handFinish.FromUtc);
        Assert.Throws<DomainValidationException>(() => configuration.HandCapture(AuxiliaryTimingRole.B, Date));
    }

    [Theory]
    [InlineData("A")] // the primary Timy
    [InlineData("B")] // the B Clock port
    public void AHandClockNeedsADeviceSeparateFromAAndB(string sharedWith)
    {
        var mt1 = new TimingConnection(TimingSourceType.Mt1Serial) { Port = "COM7" };
        var configuration = Primary(TimyA)
            .With(new(TimingRole.BackupStart, mt1, 0)).With(new(TimingRole.BackupFinish, mt1, 1))
            .With(new(TimingRole.HandStart, new TimingConnection(TimingSourceType.Mt1Serial) { Port = "COM8" }, 0));
        configuration.Validate();
        var shared = sharedWith == "A" ? TimyA : mt1 with { BaudRate = 9600 };
        var invalid = configuration.With(new(TimingRole.HandFinish, shared, 5));
        var error = Assert.Throws<DomainValidationException>(invalid.Validate);
        Assert.Contains("own device", error.Message, StringComparison.Ordinal);
        // A first-connected Timy cannot be told apart from another Timy either.
        Assert.Throws<DomainValidationException>(configuration.With(new(TimingRole.HandFinish, new TimingConnection(TimingSourceType.TimyUsb), 0)).Validate);
        configuration.With(new(TimingRole.HandFinish, new TimingConnection(TimingSourceType.TimyUsb) { UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&2" }, 0)).Validate();
    }

    [Fact]
    public void TheHandClocksMayBeTwoChannelsOfOneDevice()
    {
        var alge = new TimingConnection(TimingSourceType.AlgeResults) { AlgeUsername = "club", AlgeDeviceId = "100000002" };
        var timy = TimyA with { UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&2" };
        // Start and Finish on one MT1, both hand clocks on another.
        var primary = Primary(alge with { AlgeDeviceId = "100000001" });
        Assert.Equal("100000001/0;100000001/1", Assert.Single(primary.PrimaryCapture(Date)).Options.Endpoint);
        foreach (var shared in new[] { alge, timy })
        {
            var configuration = primary.With(new(TimingRole.HandStart, shared, 0)).With(new(TimingRole.HandFinish, shared, 1));
            configuration.Validate();
            var start = configuration.HandCapture(AuxiliaryTimingRole.HandStart, Date).Options;
            var finish = configuration.HandCapture(AuxiliaryTimingRole.HandFinish, Date).Options;
            Assert.Equal([(0, 0), (1, 1)], new[] { start, finish }.Select(x => Assert.Single(x.Routes!)).Select(x => (x.Channel, x.Position)));
            // One press would be a hand start and a hand finish.
            var error = Assert.Throws<DomainValidationException>(configuration.With(new(TimingRole.HandFinish, shared, 0)).Validate);
            Assert.Contains("different channels", error.Message, StringComparison.Ordinal);
        }
        // A COM port can be opened once.
        var port = new TimingConnection(TimingSourceType.Mt1Serial) { Port = "COM8" };
        var serial = primary.With(new(TimingRole.HandStart, port, 0)).With(new(TimingRole.HandFinish, port with { Port = "com8" }, 1));
        Assert.Contains("COM8", Assert.Throws<DomainValidationException>(serial.Validate).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnIncompleteHandClockNeverBlocksTheBClockOrTheOtherHandClock()
    {
        var mt1 = new TimingConnection(TimingSourceType.Mt1Serial) { Port = "COM7" };
        var configuration = Primary(TimyA).With(new(TimingRole.BackupStart, mt1, 0)).With(new(TimingRole.BackupFinish, mt1, 1))
            .With(new(TimingRole.HandStart, new TimingConnection(TimingSourceType.Mt1Serial), 0)) // no COM port yet
            .With(new(TimingRole.HandFinish, new TimingConnection(TimingSourceType.TimyUsb) { UsbId = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&2" }, 0));
        Assert.Throws<DomainValidationException>(configuration.Validate);
        configuration.WithoutHandClocks().Validate();
        Assert.Single(configuration.WithoutHandClocks().BackupCapture(Date));
        configuration.ForHandClock(TimingRole.HandFinish).Validate();
        Assert.Throws<DomainValidationException>(configuration.ForHandClock(TimingRole.HandStart).Validate);
    }

    [Fact]
    public void TrainingAuxiliarySessionsAreNotEvidenceForARealRun()
    {
        CaptureSession Session(bool simulation) => new(Guid.NewGuid(), Guid.NewGuid(),
            new CaptureOptions(simulation ? TimingSourceTypes.SimulatorLabel : TimingSourceTypes.Mt1SerialLabel, "x", Date, 0, 1, simulation), TimingRulesTests.At, null, true);
        var training = new AuxiliaryCaptureSession(Session(true), AuxiliaryTimingRole.HandStart, true);
        var real = new AuxiliaryCaptureSession(Session(false), AuxiliaryTimingRole.HandStart, true);
        RawTimingPacket Packet(AuxiliaryCaptureSession s) => new(s.Capture.Id, 1, TimingRulesTests.At, "alge-ascii/v1", "x", "1", [0x0D]);
        var data = new AuxiliaryTimingData(Guid.NewGuid(), [training, real], [Packet(training), Packet(real)]);
        Assert.Equal([real], data.ForRun(trainingRun: false).Sessions);
        Assert.Equal([real.Capture.Id], data.ForRun(trainingRun: false).Packets.Select(x => x.SessionId));
        Assert.Same(data, data.ForRun(trainingRun: true)); // the raw records themselves are never removed
    }

    [Fact]
    public void SimulatedHandTimesBelongToTrainingFilesOnly()
    {
        var hand = new TimingSourceAssignment(TimingRole.HandStart, Simulator, 0);
        Assert.Contains("training", Assert.Throws<DomainValidationException>(Primary(TimyA).With(hand).Validate).Message, StringComparison.Ordinal);
        var training = Primary(Simulator).With(hand).With(hand with { Role = TimingRole.HandFinish });
        training.Validate();
        Assert.True(training.HandCapture(AuxiliaryTimingRole.HandFinish, Date).Options.Simulation);
    }

    [Fact]
    public async Task LiveHandTimesAreSavedRawApartFromAAndComparedWithTheirPosition()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-hand-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "race.ost");
            var configuration = Primary(Simulator)
                .With(new(TimingRole.HandStart, Simulator, 3)).With(new(TimingRole.HandFinish, Simulator, 5));
            configuration.Validate();
            Guid listId;
            TimingSnapshot snapshot;
            await using (var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory()))
            {
                var list = await TimingStorageTests.SeedAsync(workspace, path, 2);
                listId = list.Id;
                var a = workspace.Timing!; var auxiliary = workspace.Auxiliary!;
                await a.SelectRunAsync(list.Id);
                var sourceA = new SimulatorTimingSource();
                await a.StartAsync(sourceA, new CaptureOptions("Synthetic", "A", Date, Simulation: true), "Operator");
                var handStart = new SimulatorTimingSource(); var handFinish = new SimulatorTimingSource();
                await auxiliary.StartAsync(list.Id, AuxiliaryTimingRole.HandStart, handStart,
                    configuration.HandCapture(AuxiliaryTimingRole.HandStart, Date).Options, "Operator");
                await auxiliary.StartAsync(list.Id, AuxiliaryTimingRole.HandFinish, handFinish,
                    configuration.HandCapture(AuxiliaryTimingRole.HandFinish, Date).Options, "Operator");

                var bib = a.Snapshot!.Results[0].Bib;
                await sourceA.PulseAsync(0, At(12, 0, 0) - Date.ToDateTime(TimeOnly.MinValue).Ticks, bib);
                await sourceA.PulseAsync(1, At(12, 1, 0, 1234) - Date.ToDateTime(TimeOnly.MinValue).Ticks, bib);
                await TimingStorageTests.UntilAsync(() => a.Snapshot!.Results.Single(x => x.Bib == bib).Status == TimingStatus.Finished);
                var result = a.Snapshot!.Results.Single(x => x.Bib == bib);
                var input = TimingReplay.InputVersion(await workspace.ReadTimingAsync(list.Id));

                long Time(long ticks) => ticks - Date.ToDateTime(TimeOnly.MinValue).Ticks;
                await handStart.PulseAsync(3, Time(At(12, 0, 0, 2100)));
                await handStart.PulseAsync(4, Time(At(12, 0, 30))); // a channel without the hand role
                await handFinish.PulseAsync(5, Time(At(12, 1, 0, 9000)));
                await handFinish.PulseAsync(5, Time(At(12, 5, 0))); // pressed with no competitor near
                await TimingStorageTests.UntilAsync(() => auxiliary.State(AuxiliaryTimingRole.HandStart).SavedPackets == 2
                    && auxiliary.State(AuxiliaryTimingRole.HandFinish).SavedPackets == 2);

                // A is unchanged: same result, same raw input.
                Assert.Equal(result, a.Snapshot!.Results.Single(x => x.Bib == bib));
                Assert.Equal(input, TimingReplay.InputVersion(await workspace.ReadTimingAsync(list.Id)));
                snapshot = a.Snapshot!;
                await auxiliary.StopAllAsync();
                await a.StopAsync();
            }

            // Reopened, the saved hand times keep their role and timing position for the timing report.
            await using var reopened = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            await reopened.OpenAsync(path);
            var data = await reopened.Auxiliary!.ReadAsync(listId);
            Assert.All(data.Sessions, x => Assert.True(x.Live && x.Capture.CleanStop));
            Assert.Equal(4, data.Packets.Count);
            var decoded = data.Decode(new AlgeDecoderFactory()).Where(x => x.Observation.Kind == ObservationKind.Impulse).ToArray();
            Assert.Equal([(AuxiliaryTimingRole.HandStart, 0, At(12, 0, 0, 2100)), (AuxiliaryTimingRole.HandFinish, 1, At(12, 1, 0, 9000)), (AuxiliaryTimingRole.HandFinish, 1, At(12, 5, 0))],
                decoded.Where(x => x.Observation.Channel is 0 or 1).Select(x => (x.Role, x.Observation.Channel!.Value, x.Observation.DeviceTicks!.Value)));
            Assert.Equal(104, decoded.Single(x => x.Observation.Channel is not (0 or 1)).Observation.Channel);

            var rows = HandTimingComparison.Compare(snapshot, decoded.Select(x => x.Observation).ToArray(), [0, 1]);
            var matchedBib = snapshot.Results.Single(x => x.Status == TimingStatus.Finished).Bib;
            Assert.Contains(new HandTimingRow(matchedBib, 0, At(12, 0, 0), At(12, 0, 0, 2100), 7, 2100 * 1000L, HandTimingState.Matched), rows);
            Assert.Contains(new HandTimingRow(matchedBib, 1, At(12, 1, 0, 1234), At(12, 1, 0, 9000), 7, 7766 * 1000L, HandTimingState.Check), rows);
            Assert.Contains(new HandTimingRow(null, 1, null, At(12, 5, 0), 7, null, HandTimingState.Unmatched), rows);
            Assert.Equal(3, rows.Count); // the competitor without A times has nothing to compare
            Assert.Equal(At(12, 5, 0), rows[0].SortTicks); // newest first
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void AHandTimeBetweenTwoCloseStartsIsNotGuessed()
    {
        var listId = Guid.NewGuid(); var session = Guid.NewGuid();
        TimingObservation Impulse(string key, int channel, long ticks) => new(key, session, 1, "test", key, ObservationKind.Impulse,
            channel, ticks, 4, null, false, "clock", "");
        var a = new[] { Impulse("a1", 0, At(10, 0, 0)), Impulse("a2", 0, At(10, 0, 1)) };
        TimingResult Result(int bib, string key) => new(TimingRulesTests.List(2).Plan.Entries[bib - 1], TimingStatus.OnCourse, null, null, key, null, "");
        var snapshot = new TimingSnapshot(listId, 0, [Result(1, "a1"), Result(2, "a2")],
            a.Select((x, i) => new ObservationReview(x, i + 1, false, null, "Assigned")).ToArray(), []);
        // One hand time between two A starts: every row says it is near several A times.
        var rows = HandTimingComparison.Compare(snapshot, [Impulse("h", 0, At(10, 0, 0, 5000))], [0, 1]);
        Assert.All(rows, x => Assert.Equal(HandTimingState.NearSeveralA, x.State));
        Assert.Equal(3, rows.Count);
        // Two hand times near the first start only: that start, and both hand times, have several hand times near.
        rows = HandTimingComparison.Compare(snapshot, [Impulse("h1", 0, At(9, 59, 58, 5000)), Impulse("h2", 0, At(9, 59, 58, 8000))], [0]);
        Assert.Equal(HandTimingState.Ambiguous, rows.Single(x => x.Bib == 1).State);
        Assert.Equal(HandTimingState.Missing, rows.Single(x => x.Bib == 2).State); // more than 2 s from both
        Assert.Equal([HandTimingState.Ambiguous, HandTimingState.Ambiguous], rows.Where(x => x.Bib is null).Select(x => x.State));
        // The same time delivered twice is one hand time.
        Assert.Equal(1, HandTimingComparison.CountHandTimes([Impulse("d1", 1, At(10, 1, 0)), Impulse("d2", 1, At(10, 1, 0)), Impulse("s", 0, At(10, 0, 0))], 1));
        // A position without a hand clock is not compared.
        Assert.DoesNotContain(HandTimingComparison.Compare(snapshot, [Impulse("h", 0, At(10, 0, 0, 5000))], [1]), x => x.Position == 0);
    }
}
