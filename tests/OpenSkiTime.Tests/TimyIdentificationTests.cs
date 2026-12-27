using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.Timing;
using OpenSkiTime.TimyUsbHost;
using Xunit;

namespace OpenSkiTime.Tests;

// The USB helper's question for a Timy's serial number, and the identity built from the answer. Synthetic numbers.
public sealed class TimyIdentificationTests
{
    private const string PortA = @"USB\VID_0C4A&PID_0889\SYNTHETIC&0&11";
    private const string PortB = @"USB\VID_0C4A&PID_088B\SYNTHETIC&0&13";
    private readonly List<object> _asked = [];
    private readonly List<(string Id, string Serial)> _named = [];
    // The questions for the printed number and the program version, and what was announced from their answers.
    private readonly List<string> _detailQuestions = [];
    private readonly List<(string Id, string Number, string Firmware)> _details = [];
    private TimyIdentification Identification() => new((device, query) => { if (query == TimyIdentification.Query) { _asked.Add(device); } else { _detailQuestions.Add(query); } },
        (id, serial) => _named.Add((id, serial)), (id, number, firmware) => _details.Add((id, number, firmware)));

    [Fact]
    public void ANamedTimyIsAskedForItsPrintedNumberAndProgramVersion()
    {
        var identification = Identification();
        identification.Connected(PortB, "timy3", 0);
        identification.Received(PortB, "12:00:00.0  \r   ", 10);
        identification.Received(PortB, "TIM3INIT\rHW_SN = 00000009a848\r", 20);
        Assert.Equal([TimyIdentification.NumberQuery], _detailQuestions);
        identification.Received(PortB, "12:00:01.0  \r   ", 30); // the padding after a running time precedes the next line
        identification.Received(PortB, "DEVNR180", 40); identification.Received(PortB, "000321\r", 41);
        Assert.Equal([TimyIdentification.NumberQuery, TimyIdentification.FirmwareQuery], _detailQuestions);
        Assert.Empty(_details);
        identification.Received(PortB, "NSFFV24C1\r", 50);
        Assert.Equal((PortB, "180000321", "V24.C1"), Assert.Single(_details));
        for (var now = 60L; now <= 60_000; now += 5) { identification.Tick(now); }
        identification.Received(PortB, "DEVNR999\rNSFFV99A9\r", 60_001);
        Assert.Single(_details); Assert.Equal(2, _detailQuestions.Count); Assert.Single(_asked);
    }

    [Fact]
    public void ATimyThatDoesNotKnowItsPrintedNumberOrDoesNotAnswerStillEndsTheQuestions()
    {
        var identification = Identification();
        identification.Connected(PortA, "original", 0);
        identification.Received(PortA, "TIMY: 371980800\rHW_SN = 000000123321\rNOT\rNSFFV1441\r", 10);
        Assert.Equal((PortA, "", "V14.41"), Assert.Single(_details));
        identification.Connected(PortB, "mute", 0);
        identification.Received(PortB, "HW_SN = 00000009a848\r", 100);
        _detailQuestions.Clear();
        for (var now = 100L; now <= 60_000; now += 5) { identification.Tick(now); }
        Assert.Equal((PortB, "", ""), _details[1]);
        Assert.Equal((2 * TimyIdentification.DetailQueries) - 1, _detailQuestions.Count); // the first had been asked before
        // Unplugged between the questions: announced with what is known, so nobody waits for the rest.
        identification.Connected(PortB, "loose", 70_000);
        identification.Received(PortB, "HW_SN = 00000009a848\rDEVNR180000321\r", 70_010);
        identification.Disconnected(PortB);
        Assert.Equal((PortB, "180000321", ""), _details[2]);
    }

    [Theory]
    [InlineData("DEVNR180000321", "180000321")]
    [InlineData("DEVNR 0567890 \0", "0567890")]
    [InlineData("DEVNR", "")]
    [InlineData("DEVNR000000000", "")] // none stored
    [InlineData("DEVNR\u00ff\u00ff\u00ff", "")]
    [InlineData("DEVNR?", "")]
    [InlineData("NOT", "")]
    public void ThePrintedNumberIsTakenOnlyFromAStoredOne(string line, string number) => Assert.Equal(number, TimyIdentification.Number(line ?? ""));

    [Theory]
    [InlineData("NSFFV24C1", "V24.C1")]
    [InlineData("NSFFV1441", "V14.41")]
    [InlineData("NSFV03B2", "V03.B2")] // the form in ALGE's manual
    [InlineData("NSFV1", "V1")]
    [InlineData("NSF", "")]
    [InlineData("NOT", "")]
    public void TheProgramVersionIsWrittenAsAlgeWritesIt(string line, string version) => Assert.Equal(version, TimyIdentification.Firmware(line ?? ""));

    [Theory]
    [InlineData("HW_SN = 00000009a848", "9A848")] // as a Timy 2 and a Timy3 send it
    [InlineData("HW_SN: 00000009A848", "9A848")]
    [InlineData("HW_SN 00000009a848  \0", "9A848")]
    [InlineData("HW_SN=000000123321", "123321")]
    [InlineData("\0 HW_SN : 123321", "123321")]
    [InlineData("HW_SN: 000000000000", "")] // no number of its own: two such devices could not be told apart
    [InlineData("HW_SN:", "")]
    [InlineData("HW_SN: 12", "")]
    [InlineData("HW_SN: 0000000G1234", "")]
    [InlineData("HW_SN: 00000000000000001234", "")]
    [InlineData("TIMYINIT", "")]
    [InlineData("TIM3INIT", "")]
    [InlineData("TIMY: 770690100", "")]
    [InlineData(" 0001 C0 12:00:00.1234 00", "")]
    public void OnlyTheAnswersNumberIsASerialNumber(string line, string serial)
        => Assert.Equal(serial, TimyIdentification.Serial(line ?? ""));

    [Fact]
    public void ATimyIsAskedWhenItSendsSomethingAndNamedByAnAnswerInSeveralPackets()
    {
        var identification = Identification();
        var device = new object();
        identification.Connected(PortA, device, 0);
        identification.Tick(100);
        Assert.Empty(_asked); // its program may not run yet
        identification.Received(PortA, "12:00:00.1\r", 100);
        Assert.Same(device, Assert.Single(_asked));
        identification.Received(PortA, "TIMYINIT\rHW_SN: 0000", 150);
        identification.Received(PortA, "00123321", 151);
        Assert.Empty(_named); // the line has not ended
        identification.Received(PortA, "\r12:00:00.2\r", 152);
        Assert.Equal((PortA, "123321"), Assert.Single(_named));
        identification.Received(PortA, "HW_SN: 00000009A848\r", 200);
        identification.Tick(60_000);
        Assert.Single(_asked); Assert.Single(_named); // named once
    }

    [Fact]
    public void AQuietTimyIsAskedAndASilentOneIsAnnouncedWithoutANumberButMayStillAnswer()
    {
        var identification = Identification();
        identification.Connected(PortB, "quiet", 0);
        for (var now = 0L; now <= 10_000; now += 5) { identification.Tick(now); }
        Assert.Equal(TimyIdentification.FirstQueries, _asked.Count);
        Assert.Equal((PortB, ""), Assert.Single(_named));
        // Its program starts later: the first impulse asks again, and the answer names it.
        identification.Received(PortB, " 0001 C0 12:00:00.1234 00\r", 20_000);
        Assert.Equal(TimyIdentification.FirstQueries + 1, _asked.Count);
        identification.Received(PortB, "HW_SN: 00000009A848\r", 20_050);
        Assert.Equal([(PortB, ""), (PortB, "9A848")], _named);
    }

    [Fact]
    public void ATimyThatNeverAnswersIsAskedOnlyAFewTimes()
    {
        var identification = Identification();
        identification.Connected(PortA, "old", 0);
        for (var now = 0L; now <= 3_600_000; now += 100) { identification.Received(PortA, "12:00:00.1\r", now); identification.Tick(now); }
        Assert.Equal(TimyIdentification.MaximumQueries, _asked.Count);
        Assert.Single(_named);
    }

    [Fact]
    public void ATimyThatDisconnectsWhileBeingAskedIsAnnouncedOnceAndAskedAgainAfterReconnecting()
    {
        var identification = Identification();
        identification.Connected(PortA, "first", 0);
        identification.Received(PortA, "12:00:00.1\rHW_SN: 0000", 10);
        identification.Disconnected(PortA);
        Assert.Equal((PortA, ""), Assert.Single(_named));
        identification.Connected(PortA, "second", 1000);
        identification.Received(PortA, "00123321\r", 1010); // no answer of this connection
        Assert.Equal(["first", "second"], _asked);
        identification.Received(PortA, "HW_SN: 000000123321\r", 1020);
        Assert.Equal([(PortA, ""), (PortA, "123321")], _named);
        identification.Disconnected(PortA);
        Assert.Equal(2, _named.Count);
    }

    public sealed class SendingDevice
    {
        public List<string> Sent { get; } = [];
        public bool Fails { get; init; }
        public void Send(string command) { if (Fails) { throw new InvalidOperationException("synthetic"); } Sent.Add(command); }
        public void Send(byte[] bytes) => throw new NotSupportedException(bytes?.Length + " bytes");
    }

    [Fact]
    public void TheQuestionGoesToOneTimyAndAFailedOneNeverStopsReceiving()
    {
        var device = new SendingDevice();
        TimySdkEvent.Send(device, TimyIdentification.Query);
        Assert.Equal(["TIMYINIT\r"], device.Sent);
        TimySdkEvent.Send(new SendingDevice { Fails = true }, TimyIdentification.Query);
        TimySdkEvent.Send(new object(), TimyIdentification.Query); // a library without it
    }

    [Fact]
    public void ASerialNumberNamesTheTimyInAnyUsbPort()
    {
        var timy = TimyUsbIdentity.ForSerial(PortA, "123321");
        var timy3 = TimyUsbIdentity.ForSerial(PortB, "9A848");
        Assert.Equal((@"SN\TIMY\123321", @"SN\TIMY3\9A848"), (timy, timy3));
        Assert.Equal(("Timy - HW_SN 123321", "Timy3 - HW_SN 9A848"), (TimyUsbIdentity.Name(timy), TimyUsbIdentity.Name(timy3)));
        // The number printed under the device, entered by the operator, replaces it with its leading zeros.
        Assert.Equal("Timy - 0567890", TimyUsbIdentity.Name(timy, TimyUsbIdentity.PrintedNumber(" 0567890 ")));
        Assert.Equal("", TimyUsbIdentity.PrintedNumber(new string('1', TimyUsbIdentity.MaximumPrintedNumber + 1)));
        Assert.Equal("", TimyUsbIdentity.PrintedNumber("12\t34"));
        Assert.Equal(timy3, TimyUsbIdentity.ForSerial(PortB.Replace("&13", "&14", StringComparison.Ordinal), "9A848"));
        Assert.True(TimyUsbIdentity.IsSerial(timy) && !TimyUsbIdentity.IsPort(timy) && !TimyUsbIdentity.IsSerial(PortA) && TimyUsbIdentity.IsPort(PortA));
        string[] others = ["", "1", @"SN\", @"SN\TIMY", @"SN\TIMY\"];
        Assert.All(others, x => Assert.False(TimyUsbIdentity.IsSerial(x)));
        Assert.Equal("Timy3 - HW_SN 9A848", new TimingConnection(TimingSourceType.TimyUsb) { UsbId = timy3 }.Summary);

        // A port and a serial number may be one device, unless the models differ.
        Assert.True(TimyUsbIdentity.MayBeSame(timy, PortA));
        Assert.False(TimyUsbIdentity.MayBeSame(timy3, PortA));
        Assert.False(TimyUsbIdentity.MayBeSame(timy, TimyUsbIdentity.ForSerial(PortA, "123322")));
        Assert.True(TimyUsbIdentity.MayBeSame(timy, ""));

        // Selection follows the number, and never a Timy that has not reported one.
        var selection = new TimyUsbSelection(timy);
        Assert.False(selection.IsLegacyChoice);
        Assert.False(selection.Connect(PortA));
        Assert.False(selection.Connect(PortA, ""));
        Assert.False(selection.Connect(PortB, "123321")); // another model
        Assert.True(selection.Connect(PortA, "123321"));
    }

    [Fact]
    public void TimysAreListedBySerialNumberAndByUsbPortWithoutOne()
    {
        TimyUsbDeviceInfo[] timys = [new(PortA, "Timy USB Device", "Port_#0011.Hub_#0002"), new(PortB, "Timy3 USB Device", "Port_#0013.Hub_#0002")];
        var listed = SystemTimingDeviceCatalog.WithReports(timys, new Dictionary<string, TimyReport> { [PortB] = new("9A848") });
        Assert.Equal(["Timy · port 11, hub 2", "Timy3 - HW_SN 9A848"], listed.Select(x => x.Label));
        Assert.Equal("Timy3 - 180000321", SystemTimingDeviceCatalog.WithReports(timys, new Dictionary<string, TimyReport> { [PortB] = new("9A848", "180000321") })[1].Label);
        Assert.Equal([PortA, @"SN\TIMY3\9A848"], listed.Select(x => x.Id));
        // One number on two devices names neither.
        TimyUsbDeviceInfo[] twins = [timys[0], timys[0] with { InstanceId = PortA + "2" }];
        Assert.All(SystemTimingDeviceCatalog.WithReports(twins, twins.ToDictionary(x => x.InstanceId, _ => new TimyReport("123321"))), x => Assert.Equal(x.InstanceId, x.Id));
    }

    [Fact]
    public void RolesMayUseSerialNumbersButNotOneTimyTwice()
    {
        static TimingSourceAssignment Role(TimingRole role, string id, int channel) => new(role, new(TimingSourceType.TimyUsb) { UsbId = id }, channel);
        static void Validate(string primary, string backup) => new TimingRoleConfiguration(
            [Role(TimingRole.Start, primary, 0), Role(TimingRole.Finish, primary, 1), Role(TimingRole.BackupStart, backup, 0), Role(TimingRole.BackupFinish, backup, 1)]).Validate();
        const string timy = @"SN\TIMY\123321";
        Validate(timy, @"SN\TIMY\123322");
        Validate(timy, PortB); // another model is another device
        Assert.Contains("choose a different Timy", Assert.Throws<DomainValidationException>(() => Validate(timy, timy)).Message, StringComparison.Ordinal);
        Assert.Contains("by serial number", Assert.Throws<DomainValidationException>(() => Validate(timy, PortA)).Message, StringComparison.Ordinal);
        // Start and Finish on "two" Timys that may be one would record every impulse twice.
        var split = new TimingRoleConfiguration([Role(TimingRole.Start, timy, 0), Role(TimingRole.Finish, PortA, 1)]);
        Assert.Contains("by serial number", Assert.Throws<DomainValidationException>(() => split.PrimaryCapture(new DateOnly(2026, 12, 27), null)).Message, StringComparison.Ordinal);
        // The saved session names the same Timy again.
        var saved = new TimingRoleConfiguration([Role(TimingRole.Start, timy, 0), Role(TimingRole.Finish, timy, 1)]).PrimaryCapture(new DateOnly(2026, 12, 27), null);
        Assert.Equal(timy, TimingRoleConfiguration.FromCaptureOptions(saved.Select(x => x.Options).ToArray()).Start!.Connection.UsbId);
    }

    [Fact]
    public void TheAnswerIsInformationAndNeverAnInvalidTime()
    {
        var session = TimingRulesTests.Session(TimingRulesTests.List());
        var decoder = new AlgeDecoderFactory().Create(session, "alge-timy-sdk/v1", @"Timy:SN\TIMY\123321", "1");
        var bytes = TimySdkEvent.Capture(new TimyUsbContractTests.Received { Text = "TIMYINIT\rTIM3INIT\rHW_SN = 00000009a848\rDEVNR180000321\rNOT\rNSFFV24C1\r 0001 C0 12:00:00.1234 00\r" });
        Assert.Equal([.. Enumerable.Repeat(ObservationKind.Information, 6), ObservationKind.Impulse],
            decoder.Feed(new(session.Id, 1, DateTimeOffset.UnixEpoch, "alge-timy-sdk/v1", @"Timy:SN\TIMY\123321", "1", bytes)).Select(x => x.Kind));
    }
}
