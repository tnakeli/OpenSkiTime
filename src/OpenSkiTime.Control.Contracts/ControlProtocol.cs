using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace OpenSkiTime.AiControl;

/// <summary>What the application and its clients must agree on.</summary>
public static class ControlProtocol
{
    /// <summary>Raised when a command is removed or changes so that an earlier client would misunderstand it.</summary>
    public const int Version = 1;
    // Include pre-release labels. An MCP process can outlive an upgrade from a preview to the final release.
    public static string Build { get; } = typeof(ControlProtocol).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public static string PipeName(Guid instance) => "OpenSkiTime-control-" + instance.ToString("N");

    /// <summary>One message is one line of UTF-8 JSON.</summary>
    public const int MaxRequestBytes = 1024 * 1024;
    public const int MaxReplyBytes = 8 * 1024 * 1024;

    /// <summary>Who may be connected at the same time.</summary>
    public const int MaxConnections = 8;

    /// <summary>Also the longest wait of a client: AI clients end a tool call after about a minute.</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(45);
}

/// <summary>The kinds of failure. Each is also an exit code of the command line program.</summary>
public static class ControlErrors
{
    /// <summary>Storage, a device or a service failed. Nothing was saved.</summary>
    public const string Failed = "failed";
    /// <summary>The input is wrong. Nothing was saved.</summary>
    public const string Invalid = "invalid";
    /// <summary>What the request was based on has changed: read again, then decide again.</summary>
    public const string Conflict = "conflict";
    /// <summary>The operator must approve the action in the application.</summary>
    public const string ApprovalRequired = "approval_required";
    /// <summary>The application is not running or AI control is off.</summary>
    public const string NotAvailable = "not_available";
    /// <summary>A rule or the operator's unfinished work prevents it.</summary>
    public const string Blocked = "blocked";
    /// <summary>It may have been saved or sent. Ask for the state of the request; do not repeat it in another way.</summary>
    public const string OutcomeUnknown = "outcome_unknown";
    /// <summary>Some steps were done and one failed.</summary>
    public const string Incomplete = "incomplete";

    public static IReadOnlyList<string> All { get; } =
        [Failed, Invalid, Conflict, ApprovalRequired, NotAvailable, Blocked, OutcomeUnknown, Incomplete];

    /// <summary>The exit code of the command line program: 1–8, in the order of <see cref="All"/>.</summary>
    public static int ExitCode(string code)
    {
        for (var i = 0; i < All.Count; i++) { if (All[i] == code) { return i + 1; } }
        return 1;
    }
}

public sealed record ControlError(string Code, string Message);

/// <summary>A command failed in a way the client can act on.</summary>
public sealed class ControlException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>
/// The first message of a client: the <see cref="ControlProtocol.Version"/> it was built with, the instance it means to talk
/// to (from the discovery record), "cli" or "mcp", and the name and version that the client says are its own.
/// </summary>
public sealed record ControlHello(int Protocol, Guid Instance, string Build, string Channel, string Client, string ClientVersion);

/// <summary>
/// The answer to <see cref="ControlHello"/>. The name of the open event series tells several instances apart. With an error
/// the connection ends.
/// </summary>
public sealed record ControlWelcome(int Protocol, Guid Instance, string Version, string? Series = null, ControlError? Error = null);

public sealed record ControlRequest(Guid Id, string Command, JsonElement? Arguments = null)
{
    [JsonIgnore]
    public bool CanChange => Command is not null && CommandCatalogue.Find(Command)?.Risk is
        RiskClass.Change or RiskClass.Approval or RiskClass.ApprovalAlways;
}

/// <summary>
/// Either a result or an error. The basis names what the result was read from. A later change carries it, so that nothing is
/// applied to a race that is no longer the one that was read.
/// </summary>
public sealed record ControlReply(Guid Id, JsonElement? Result = null, string? Basis = null, ControlError? Error = null)
{
    public static ControlReply Unknown(Guid id) => new(id, Error: new(ControlErrors.OutcomeUnknown,
        $"Check request {id} with requests.wait in the original event. Do not repeat the action with another ID."));
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowDuplicateProperties = false, UseStringEnumConverter = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    // A message without a needed value is refused instead of giving null to code that does not expect it.
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(ControlHello))]
[JsonSerializable(typeof(ControlWelcome))]
[JsonSerializable(typeof(ControlRequest))]
[JsonSerializable(typeof(ControlReply))]
[JsonSerializable(typeof(ControlError))]
[JsonSerializable(typeof(InstanceRecord))]
[JsonSerializable(typeof(InstanceRecord[]))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(ControlCommand[]))]
[JsonSerializable(typeof(ControlCommand))]
public sealed partial class ControlJson : JsonSerializerContext;
