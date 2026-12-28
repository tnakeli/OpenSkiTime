using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using OpenSkiTime.Application;

namespace OpenSkiTime.AiControl;

public sealed record AccountDevice(string Id, string Name, string Type);
public sealed record DeviceChange(CommandTarget Target, TimingRoleConfiguration? Expected, TimingRoleConfiguration Settings);

public sealed class ControlDevices(Func<TimingRoleConfiguration?> load, Func<DeviceChange, CancellationToken, Task> save,
    Func<string, CancellationToken, Task<IReadOnlyList<AccountDevice>>> fetch)
{
    internal TimingRoleConfiguration? Load() => load();
    public static string Version(TimingRoleConfiguration? settings) => ReadQuery.Digest(settings);
    internal static ReadBasis Basis(ReadBasis basis, TimingRoleConfiguration? settings)
        => basis with { Evidence = Version(settings) };

    private static readonly JsonSerializerOptions s_settings = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true
    };

    // An account can only come from a saved role. Neither the username nor the credential crosses the pipe.
    internal sealed record Assignment(string Role, string Source, int Channel, string? UsbId = null, string? Port = null,
        int? BaudRate = null, string? Path = null, string? AccountFrom = null, string? DeviceId = null);

    internal static Assignment Describe(TimingSourceAssignment assignment)
    {
        var connection = assignment.Connection;
        var role = assignment.Role.Kind == TimingRoleKind.Intermediate
            ? "i" + assignment.Role.Index.ToString(CultureInfo.InvariantCulture) : assignment.Role.Kind.ToString();
        var result = new Assignment(role, connection.Source.ToString(), assignment.Channel);
        return connection.Source switch
        {
            TimingSourceType.TimyUsb => result with { UsbId = connection.UsbId },
            TimingSourceType.Mt1Serial => result with { Port = connection.Port, BaudRate = connection.BaudRate },
            TimingSourceType.ReplayFile => result with { Path = connection.ReplayPath },
            TimingSourceType.AlgeResults => result with { AccountFrom = role, DeviceId = connection.AlgeDeviceId },
            _ => result
        };
    }

    private static TimingRole Role(string? value) => value switch
    {
        "Start" => TimingRole.Start, "Finish" => TimingRole.Finish,
        "BackupStart" => TimingRole.BackupStart, "BackupFinish" => TimingRole.BackupFinish,
        "HandStart" => TimingRole.HandStart, "HandFinish" => TimingRole.HandFinish,
        { Length: > 1 } when value[0] == 'i' && int.TryParse(value.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture,
            out var index) && index is >= 1 and <= 20 => TimingRole.Intermediate(index),
        _ => throw CommandArguments.Invalid("Give a timing role such as Start, Finish or i1.")
    };

    private static string Account(TimingRoleConfiguration? saved, string? role)
    {
        var account = saved?.Find(Role(role))?.Connection;
        if (account?.Source != TimingSourceType.AlgeResults || string.IsNullOrWhiteSpace(account.AlgeUsername))
        { throw CommandArguments.Invalid("Choose a role with a saved ALGE Results account."); }
        return account.AlgeUsername;
    }

    internal static TimingSourceAssignment Map(Assignment row, TimingRoleConfiguration? saved, ControlFiles files)
    {
        var role = Role(row.Role);
        var previous = saved?.Find(role)?.Connection;
        if (row.UsbId is not null && row.Source != "TimyUsb" ||
            (row.Port is not null || row.BaudRate is not null) && row.Source != "Mt1Serial" ||
            (row.AccountFrom is not null || row.DeviceId is not null) && row.Source != "AlgeResults" ||
            row.Path is not null && row.Source != "ReplayFile")
        { throw CommandArguments.Invalid("Only give the connection fields for the chosen timing source."); }
        var connection = row.Source switch
        {
            "Simulator" => new TimingConnection(TimingSourceType.Simulator),
            "TimyUsb" when string.IsNullOrEmpty(row.UsbId) || !row.UsbId.Any(char.IsControl) &&
                (TimyUsbIdentity.IsSerial(row.UsbId) || TimyUsbIdentity.IsPort(row.UsbId)) =>
                new TimingConnection(TimingSourceType.TimyUsb) { UsbId = row.UsbId ?? "" },
            "Mt1Serial" when row.Port is { Length: > 3 and <= 9 } port && port.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                && port[3..].All(char.IsAsciiDigit) =>
                new TimingConnection(TimingSourceType.Mt1Serial) { Port = port.ToUpperInvariant(), BaudRate = row.BaudRate ?? 38400 },
            "ReplayFile" when row.Path is not null => new TimingConnection(TimingSourceType.ReplayFile) { ReplayPath = files.CheckReplay(row.Path) },
            "AlgeResults" when row.DeviceId is { Length: > 0 and <= 32 } id && id.All(char.IsAsciiDigit) =>
                new TimingConnection(TimingSourceType.AlgeResults) { AlgeUsername = Account(saved, row.AccountFrom), AlgeDeviceId = id },
            _ => throw CommandArguments.Invalid("Give a supported source and its connection fields. See devices.configure.")
        };
        if (previous?.ConnectionKey == connection.ConnectionKey) { connection = connection with { Firmware = previous.Firmware }; }
        return new(role, connection, row.Channel);
    }

    private (CommandTarget Target, TimingRoleConfiguration? Saved) Read(ControlHello client, SeriesWorkspace workspace, CommandArguments args)
    {
        var generation = workspace.Session.Generation;
        var series = workspace.Session.Series;
        var saved = load();
        var basis = Basis(new(client.Instance, generation, series?.Id, series?.Revision), saved);
        if (args.Text("basis") != ReadQuery.Digest(basis)) { throw ReadQuery.Conflict(); }
        return (new(generation, series?.Id ?? Guid.Empty), saved);
    }

    internal OnlineQuery Fetch(ControlHello client, SeriesWorkspace workspace, CommandArguments args)
    {
        var (target, saved) = Read(client, workspace, args);
        var account = Account(saved, args.Text("role"));
        return new(target, async token => new LookupRows<AccountDevice>(await fetch(account, token)));
    }

    internal PreparedChange Configure(ControlHello client, SeriesWorkspace workspace, ControlCommand command,
        ControlRequest request, ControlFiles files, bool storageFault)
    {
        var args = new CommandArguments(command, request.Arguments);
        if (request.Id != args.RequestId) { throw CommandArguments.Invalid("The request IDs do not match."); }
        if (storageFault) { throw new TimingBlockedException("Timing is waiting for storage. Check app.status."); }
        var (target, saved) = Read(client, workspace, args);
        Assignment[]? rows;
        try { rows = JsonSerializer.Deserialize<Assignment[]>(args.Text("assignments")!, s_settings); }
        catch (JsonException) { throw CommandArguments.Invalid("Invalid assignments. Give one JSON array of timing roles."); }
        if (rows is not { Length: >= 2 and <= 26 } || rows.Any(row => row is null))
        { throw CommandArguments.Invalid("Give all timing roles including Start and Finish."); }
        var warnings = saved?.BackupWarnings ?? new();
        var configuration = new TimingRoleConfiguration(rows.Select(row => Map(row, saved, files)).ToArray())
        {
            BackupWarnings = new(args.Number("start_ms") ?? warnings.StartWarningMilliseconds,
                args.Number("finish_ms") ?? warnings.FinishWarningMilliseconds, args.Number("wait_seconds") ?? warnings.MissingSignalWaitSeconds)
        };
        if (!configuration.HasPrimary) { throw CommandArguments.Invalid("Give both Start and Finish."); }
        configuration.Validate();
        return new(target, command.Risk, "Timing devices", command.Summary, ReadQuery.Digest(configuration),
            new(EditorKind.Devices), (context, token) => save(new(context.Target!, saved, configuration), token));
    }
}
