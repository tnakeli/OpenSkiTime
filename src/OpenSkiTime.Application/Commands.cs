namespace OpenSkiTime.Application;

/// <summary>Where a change was asked for. The names are saved in the event file.</summary>
public enum ChangeChannel
{
    /// <summary>The operator, in the views of the application.</summary>
    Desktop,
    /// <summary>The command line program.</summary>
    Cli,
    /// <summary>An AI agent.</summary>
    Mcp,
    /// <summary>The application itself, such as the bookkeeping of Live.</summary>
    System
}

/// <summary>Who asked for a change. The client's name and version are what the client says about itself.</summary>
public sealed record ChangeOrigin(ChangeChannel Channel, string? Client = null, string? ClientVersion = null, Guid? ConnectionId = null)
{
    public static ChangeOrigin Desktop { get; } = new(ChangeChannel.Desktop);
    public static ChangeOrigin System { get; } = new(ChangeChannel.System);
}

/// <summary>
/// One request to change the race: what the event file keeps of who made it and when, in the same transaction as the
/// change. Every change needs one, so nothing can be saved without saying where it came from.
/// </summary>
/// <param name="RequestId">Identifies the request; the same request is never carried out twice.</param>
/// <param name="Origin">Where the request came from.</param>
/// <param name="Operator">The operator name in the timing settings when the change was asked for.</param>
/// <param name="At">When the change was asked for.</param>
public sealed record CommandContext(Guid RequestId, ChangeOrigin Origin, string Operator, DateTimeOffset At)
{
    /// <summary>The name of the command; null for work in the application's own views, where the kind of change says it.</summary>
    public string? Command { get; init; }
    /// <summary>A hash of the whole request, which tells a repeated request from another one with the same ID.</summary>
    public string? ContentHash { get; init; }
    /// <summary>Set by the application for a client change to a particular opening of a series.</summary>
    public CommandTarget? Target { get; init; }
    /// <summary>A timing correction is bound to the displayed run and the evidence read by the caller.</summary>
    public TimingTarget? Timing { get; init; }
    public string? TimingReason { get; init; }
    public PdfExpectation? ExpectedPdf { get; init; }
    public PdfWrite? RenderedPdf { get; init; }
    /// <summary>Present only when the same transaction must reserve a FIS upload.</summary>
    public FisDispatch? Dispatch { get; internal init; }
}
