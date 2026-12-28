using System.Text.Json;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed partial class ReadDispatcher
{
    internal ControlReports Reports => reports ?? throw new ControlException(ControlErrors.Blocked, "Timing report settings are unavailable.");
}

public sealed record ReportSettingsChange(CommandTarget Target, TimingReportDefaults Before, TimingReportDefaults After);
public sealed record ReportCatalogue(DateTimeOffset RetrievedAt, IReadOnlyList<FisTimingDevice> Devices);

public sealed partial class ControlReports(string version, Func<TimingReportDefaults> load,
    Func<ReportSettingsChange, CancellationToken, Task> save, Func<CancellationToken, Task<ReportCatalogue>> refresh,
    Func<byte[], CancellationToken, Task<TimingImageText>> recognize,
    Func<ReportDeviceRequest, Task, CancellationToken, Task<IReadOnlyList<OpenSkiTime.Timing.EvidenceTimestamp>>> readDevice)
{
    internal string Version { get; } = version;
    internal TimingReportDefaults Settings()
    {
        try { return load(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { throw new ControlException(ControlErrors.Blocked, "Check the saved timing report settings in OpenSkiTime."); }
    }

    private sealed record Equipment(FisTimingDevice Device, DateTimeOffset At);
    internal OnlineQuery RefreshCatalogue(CommandTarget target) => new(target, async token =>
    {
        var catalogue = await refresh(token);
        return new LookupRows<Equipment>(catalogue.Devices.Select(x => new Equipment(x, catalogue.RetrievedAt)).ToArray(),
            new { catalogue.RetrievedAt }, x => x.Device);
    });

    internal ControlReply ReadSettings(ReadQuery query)
    {
        var d = Settings();
        query.Basis = query.Basis with { Evidence = ReadQuery.Digest(d) };
        static object Person(TimingReportPerson p) => new { surname = p.LastName, p.FirstName, p.Nation, p.Number, p.Company,
            hasEmail = p.Email.Length != 0, hasPhone = p.Phone.Length != 0 };
        return query.Answer(new
        {
            chiefOfTiming = Person(d.ChiefOfTiming), timekeeper = Person(d.Timekeeper), d.ConnectionA, d.ConnectionB, d.Voice,
            d.TimerA, d.TimerB, d.StartDevice, d.StartClock, d.FinishCellsA, d.FinishCellsB, d.TimerStartA, d.TimerStartB
        });
    }

    internal PreparedChange Configure(ControlHello client, SeriesWorkspace workspace, ControlCommand command,
        ControlRequest request, ChangeRequests coordinator)
    {
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        var generation = workspace.Session.Generation;
        var series = workspace.Session.Series;
        var d = Settings();
        var basis = new ReadBasis(client.Instance, generation, series?.Id, series?.Revision, Evidence: ReadQuery.Digest(d));
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        var target = new CommandTarget(generation, series?.Id ?? Guid.Empty);
        var field = args.Text("field");
        var clear = args.Flag("clear") == true;
        var value = args.Text("value")?.Trim();
        var catalogue = args.Id("operation") is not null;
        if (catalogue != (args.Number("item") is not null) || catalogue && field is not null ||
            (catalogue ? 1 : 0) + (clear ? 1 : 0) + (value is null ? 0 : 1) != 1 || value?.Length > 250)
        { throw CommandArguments.Invalid("Choose one catalogue item, clear, or a new value up to 250 characters."); }
        value ??= "";
        TimingReportDevice Device(TimingReportDevice? current, params int[] categories)
        {
            current ??= new();
            if (catalogue)
            {
                var choice = coordinator.LookupItem<Equipment>(args);
                var model = choice.Device;
                if (!categories.Contains(model.CategoryId)) { throw CommandArguments.Invalid("Choose a model of this equipment type."); }
                return new(model.CompanyName, model.Name, current.Serial, model.HomologationCode)
                    { ValidUntilSeason = model.ValidUntilSeason, HomologationRetrievedAt = choice.At };
            }
            if (field == "Serial") { return current with { Serial = value }; }
            // Only a catalogue choice can supply evidence of validity.
            var manual = current with { ValidUntilSeason = null, HomologationRetrievedAt = null };
            return field switch
            {
                null when clear => new(), "Brand" => manual with { Brand = value }, "Model" => manual with { Model = value },
                "Homologation" => manual with { Homologation = value },
                _ => throw CommandArguments.Invalid("Choose an equipment field.")
            };
        }
        TimingReportDevice? Optional(TimingReportDevice? current)
        {
            var item = Device(current, 1);
            return item == new TimingReportDevice() ? null : item;
        }
        TimingReportPerson Person(TimingReportPerson person) => field switch
        {
            "FirstName" => person with { FirstName = value }, "LastName" => person with { LastName = value.ToUpperInvariant() },
            "Nation" when clear || value.Length == 3 && value.All(char.IsAsciiLetter) => person with { Nation = value.ToUpperInvariant() },
            "Company" => person with { Company = value }, "Email" => person with { Email = value },
            "Phone" => person with { Phone = value }, "Number" => person with { Number = value },
            _ => throw CommandArguments.Invalid("Choose a contact field and use a three-letter nation code.")
        };
        string Connection() => field is null && value is "Cable" or "Radio" or "LAN" or "WLAN" or "Mobile" or "USB" or "Other"
            ? value : throw CommandArguments.Invalid("Give a connection mode without a field.");
        var after = args.Text("row") switch
        {
            "ChiefOfTiming" => d with { ChiefOfTiming = Person(d.ChiefOfTiming) },
            "Timekeeper" => d with { Timekeeper = Person(d.Timekeeper) },
            "ConnectionA" => d with { ConnectionA = Connection() }, "ConnectionB" => d with { ConnectionB = Connection() },
            "Voice" => d with { Voice = Connection() }, "TimerA" => d with { TimerA = Device(d.TimerA, 1) },
            "TimerB" => d with { TimerB = Device(d.TimerB, 1) }, "StartDevice" => d with { StartDevice = Device(d.StartDevice, 10, 15) },
            "StartClock" => d with { StartClock = Device(d.StartClock, 0) }, "FinishCellsA" => d with { FinishCellsA = Device(d.FinishCellsA, 20) },
            "FinishCellsB" => d with { FinishCellsB = Device(d.FinishCellsB, 20) },
            "TimerStartA" => d with { TimerStartA = Optional(d.TimerStartA) }, "TimerStartB" => d with { TimerStartB = Optional(d.TimerStartB) },
            _ => throw CommandArguments.Invalid("Choose a timing report setting.")
        };
        if (d == after) { throw CommandArguments.Invalid("Choose a different setting."); }
        return new(target, command.Risk, command.Summary, args.Text("row")!, ReadQuery.Digest(new { basis, after }),
            new(EditorKind.TimingReport), (_, token) => save(new(target, d, after), token));
    }
}
