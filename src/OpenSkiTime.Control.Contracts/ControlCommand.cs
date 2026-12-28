namespace OpenSkiTime.AiControl;

/// <summary>What a command may do without asking the operator.</summary>
public enum RiskClass
{
    /// <summary>Changes nothing: no file, setting, device or service.</summary>
    Read,
    /// <summary>Runs and is recorded. It can be corrected or undone.</summary>
    Change,
    /// <summary>Waits for the operator, unless the operator turned approvals off.</summary>
    Approval,
    /// <summary>Always waits for the operator.</summary>
    ApprovalAlways,
    /// <summary>Never available to a client, even when the operator turned approvals off.</summary>
    ApplicationOnly
}

public enum ParameterKind { Text, WholeNumber, YesNo, Date, DateTime, Choice }

/// <summary>One named value of a command.</summary>
public sealed record CommandParameter(string Name, ParameterKind Kind, string Description)
{
    public bool Required { get; init; }
    /// <summary>The allowed values of a <see cref="ParameterKind.Choice"/>.</summary>
    public IReadOnlyList<string> Choices { get; init; } = [];
    public int? Minimum { get; init; }
    public int? Maximum { get; init; }
}

/// <summary>
/// One thing a client can ask for. This description is the only one: the help of the command line program, the tools of the
/// MCP server and the reference in docs/ are made from it.
/// </summary>
/// <param name="Name">Area and verb, such as "startlists.show".</param>
/// <param name="Risk">What it may do without asking.</param>
/// <param name="Summary">One sentence.</param>
/// <param name="Returns">What the result holds.</param>
/// <param name="Parameters">The values it takes.</param>
public sealed record ControlCommand(string Name, RiskClass Risk, string Summary, string Returns, params CommandParameter[] Parameters)
{
    public string Area => Name[..Name.IndexOf('.', StringComparison.Ordinal)];
    public string Verb => Name[(Name.IndexOf('.', StringComparison.Ordinal) + 1)..];
}
