using System.Text.Json.Serialization;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Tests.Rehearsal;

// What a race office does to run a race, one record per action. A step names people, bibs and times the way an operator
// sees them, never by an internal ID, so the same list can be performed through any way of controlling the application.
// "Saw" is what the operator was told after the step; it is written when a race is recorded.
[JsonPolymorphic(TypeDiscriminatorPropertyName = "do")]
[JsonDerivedType(typeof(CreateEvent), "create event")]
[JsonDerivedType(typeof(AddCompetition), "add competition")]
[JsonDerivedType(typeof(SetCategories), "set categories")]
[JsonDerivedType(typeof(PasteEntries), "paste entries")]
[JsonDerivedType(typeof(StorePointsList), "store points list")]
[JsonDerivedType(typeof(UpdatePoints), "update points")]
[JsonDerivedType(typeof(SetRaceInformation), "set race information")]
[JsonDerivedType(typeof(Draw), "draw")]
[JsonDerivedType(typeof(ArrangeBlocks), "arrange blocks")]
[JsonDerivedType(typeof(DrawBlockAgain), "draw block again")]
[JsonDerivedType(typeof(MoveInStartList), "move in start list")]
[JsonDerivedType(typeof(AssignBibs), "assign bibs")]
[JsonDerivedType(typeof(ChooseDevices), "choose devices")]
[JsonDerivedType(typeof(OpenTiming), "open timing")]
[JsonDerivedType(typeof(LeaveTiming), "leave timing")]
[JsonDerivedType(typeof(SetInput), "set input")]
[JsonDerivedType(typeof(DeviceSends), "device sends")]
[JsonDerivedType(typeof(ExpectNext), "expect next")]
[JsonDerivedType(typeof(NextDoesNotStart), "next does not start")]
[JsonDerivedType(typeof(Classify), "classify")]
[JsonDerivedType(typeof(Disqualify), "disqualify")]
[JsonDerivedType(typeof(EnterTime), "enter time")]
[JsonDerivedType(typeof(AssignTime), "assign time")]
[JsonDerivedType(typeof(IgnoreTime), "ignore time")]
[JsonDerivedType(typeof(IgnoreLastFinish), "ignore last finish")]
[JsonDerivedType(typeof(ReturnToStart), "return to start")]
[JsonDerivedType(typeof(MoveInQueue), "move in queue")]
[JsonDerivedType(typeof(UndoLast), "undo last")]
[JsonDerivedType(typeof(ReplaceByEet), "replace by EET")]
[JsonDerivedType(typeof(AddLateEntry), "add late entry")]
[JsonDerivedType(typeof(SaveResultsXml), "save results XML")]
[JsonDerivedType(typeof(SaveTimingReportXml), "save timing report XML")]
[JsonDerivedType(typeof(GeneratePdfs), "generate PDFs")]
[JsonDerivedType(typeof(ReopenEvent), "reopen event")]
[JsonDerivedType(typeof(PowerFailure), "power failure")]
internal abstract record RaceStep
{
    /// <summary>The clock of the application when the step was done.</summary>
    [JsonPropertyOrder(99), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DateTimeOffset? Clock { get; init; }
    [JsonPropertyOrder(100), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Saw { get; init; }

    /// <summary>What the timing devices send during the step.</summary>
    public DeviceSends? Sent() => this as DeviceSends ?? (this as OpenTiming)?.Meanwhile; // A property would be printed as a part of the step, for ever.
}

internal sealed record CreateEvent(SeriesValues Event) : RaceStep;
internal sealed record AddCompetition(CompetitionValues Competition) : RaceStep;
internal sealed record SetCategories(IReadOnlyList<CategoryRuleValues> Categories) : RaceStep;
/// <summary>A table with a header row, pasted from a spreadsheet; one column per competition says who takes part.</summary>
internal sealed record PasteEntries(string Table) : RaceStep;
internal sealed record StorePointsList(SyntheticPointsList List) : RaceStep;
internal sealed record UpdatePoints : RaceStep;
internal sealed record SetRaceInformation(string Competition, string Category, IReadOnlyDictionary<string, FisPerson> Officials,
    IReadOnlyList<CourseOfRun> Runs) : RaceStep;
internal sealed record CourseOfRun(int Gates, int TurningGates, string StartTime, FisPerson Setter);

internal sealed record Draw(string Competition, int Run) : RaceStep;
/// <summary>Class blocks of a non-FIS start list in the wanted order, with the choices of each block.</summary>
internal sealed record ArrangeBlocks(string Competition, int Run, IReadOnlyList<BlockChoice> Blocks) : RaceStep;
internal sealed record BlockChoice(string Classes, string FirstRun = "Draw all", string LaterRun = "Reverse start order",
    string ReverseFirst = "30", string NonFinishers = "Start last", string FirstBib = "");
internal sealed record DrawBlockAgain(string Competition, int Run, string Classes) : RaceStep;
internal sealed record MoveInStartList(string Competition, int Run, int Bib, int ToPosition, string Reason, string JuryReference) : RaceStep;
internal sealed record AssignBibs(string Competition, int FirstBib, string SkippedBibs) : RaceStep;

/// <summary>Timy: real timing input. Simulator: training. Channels of intermediates; the start is C0 and the finish C1.</summary>
internal sealed record ChooseDevices(bool Training, IReadOnlyList<int> Intermediates, bool BClock = false, bool HandStart = false, bool HandFinish = false) : RaceStep;
internal sealed record OpenTiming(string Competition, int Run) : RaceStep
{
    /// <summary>Arrives when a running capture has just changed to this run, before the view shows it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public DeviceSends? Meanwhile { get; init; }
}
internal sealed record LeaveTiming : RaceStep;
/// <summary>Input of a timing position ("start", "finish", "intermediate:1") on, or on HOLD.</summary>
internal sealed record SetInput(string Position, bool On) : RaceStep;
/// <summary>
/// Raw text from a timing device ("A", "B", "hand start", "hand finish"), one string per packet, and the time of day when the
/// first packet reached the computer.
/// </summary>
internal sealed record DeviceSends(string Device, string At, IReadOnlyList<string> Packets) : RaceStep
{
    /// <summary>The packets are a printout of the device memory; the race goes on when it has ended.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool MemoryPrintout { get; init; }
}
internal sealed record ExpectNext(string Position, int Bib) : RaceStep;
internal sealed record NextDoesNotStart(int Bib) : RaceStep;
internal sealed record Classify(IReadOnlyList<int> Bibs, string Status) : RaceStep;
internal sealed record Disqualify(int Bib, int Gate, string Reason, string Judge) : RaceStep;
/// <summary>A time typed by the operator for a missing impulse. It has no racer before it is assigned.</summary>
internal sealed record EnterTime(string Position, string Time) : RaceStep;
/// <summary>The racer is dragged onto a received or typed time.</summary>
internal sealed record AssignTime(string Position, string Time, int Bib) : RaceStep;
internal sealed record IgnoreTime(string Position, string Time, string Reason) : RaceStep;
internal sealed record IgnoreLastFinish(string Time) : RaceStep;
internal sealed record ReturnToStart(int Bib) : RaceStep;
internal sealed record MoveInQueue(int Bib, int BeforeBib) : RaceStep;
internal sealed record UndoLast : RaceStep;
internal sealed record ReplaceByEet(int Bib, string Position, string Reason) : RaceStep
{
    /// <summary>Typed by the operator when the application does not propose a time of the B Clock.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? BackupTime { get; init; }
}
internal sealed record AddLateEntry(string Surname, string FirstName, int BirthYear, string Code, string Nation, string Gender,
    string Reason, string JuryReference) : RaceStep;
internal sealed record SaveResultsXml(string Competition) : RaceStep;
/// <summary>
/// Fills in the timing report with the invented equipment of the rehearsal and saves its XML. A backup or hand time that no
/// device gave is typed as the time of System A.
/// </summary>
internal sealed record SaveTimingReportXml(string Competition) : RaceStep;
/// <summary>Every PDF of the competition and of the event that can be generated.</summary>
internal sealed record GeneratePdfs(string Competition) : RaceStep;
internal sealed record ReopenEvent : RaceStep;
/// <summary>The computer stops while timing is received; the event file is opened again as it was on the disk.</summary>
internal sealed record PowerFailure : RaceStep;
