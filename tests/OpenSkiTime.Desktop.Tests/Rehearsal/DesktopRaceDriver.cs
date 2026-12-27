using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Runs a race through the desktop application: every step uses the commands and fields that the views are bound to. The
/// application itself is not changed for it.
/// </summary>
internal sealed partial class DesktopRaceDriver : IAsyncDisposable
{
    public const string Operator = "Race Secretary";
    private static readonly string[] s_databaseFiles = ["", "-wal"];
    private readonly RaceEnvironment _environment;
    private readonly string _folder;
    private readonly ScriptedTimingDevices _devices = new();
    private readonly Clipboard _clipboard = new();
    private readonly FisLocalStore _points;
    private SeriesWorkspace _workspace;
    private MainViewModel _vm;
    private string _file;
    private int _failures;
    private bool _ended;

    public DesktopRaceDriver(string folder, RaceEnvironment? environment = null)
    {
        _environment = environment ?? RaceEnvironment.System;
        _folder = folder;
        _file = Path.Combine(folder, "race.ost");
        _points = new FisLocalStore(folder, new NoCredentials());
        (_workspace, _vm) = Start();
    }

    public SeriesWorkspace Workspace => _workspace;
    public MainViewModel ViewModel => _vm;
    public string EventFile => _file;

    /// <summary>Performs a step and returns it with what the operator was told and shown after it.</summary>
    public async Task<RaceStep> PerformAsync(RaceStep step)
    {
        _vm.SetStatus("");
        var clock = _environment.Clock.GetUtcNow();
        string? refused = null;
        try { await DoAsync(step); }
        catch (Exception ex) when (ex is DomainValidationException or StepRefusedException) { refused = Refused + ex.Message; }
        Dispatcher.UIThread.RunJobs();
        return step with { Clock = clock, Saw = refused is null ? Seen() : [refused, .. Seen()] };
    }

    /// <summary>Begins what the operator was told when a step could not be done.</summary>
    public const string Refused = "refused: ", Error = "error: ";
    public static string? Refusal(RaceStep done) => done.Saw!.FirstOrDefault(x => x.StartsWith(Error, StringComparison.Ordinal) || x.StartsWith(Refused, StringComparison.Ordinal));

    /// <summary>The application does not let the operator do the step now.</summary>
    private sealed class StepRefusedException(string message) : InvalidOperationException(message);

    private Task DoAsync(RaceStep step) => step switch
    {
        CreateEvent x => CreateEventAsync(x.Event),
        AddCompetition x => AddCompetitionAsync(x.Competition),
        SetCategories x => SetCategoriesAsync(x.Categories),
        PasteEntries x => PasteEntriesAsync(x.Table),
        StorePointsList x => _points.SaveListAsync(x.List.ToArchive()),
        UpdatePoints => UpdatePointsAsync(),
        SetRaceInformation x => SetRaceInformationAsync(x),
        Draw x => DrawAsync(x.Competition, x.Run),
        ArrangeBlocks x => ArrangeBlocksAsync(x),
        DrawBlockAgain x => DrawBlockAgainAsync(x),
        MoveInStartList x => MoveInStartListAsync(x),
        AssignBibs x => AssignBibsAsync(x),
        ChooseDevices x => ChooseDevicesAsync(x),
        OpenTiming x => OpenTimingAsync(x),
        LeaveTiming => LeaveTimingAsync(),
        SetInput x => SetInputAsync(x),
        DeviceSends x => SendAsync(x),
        ExpectNext x => SelectedAsync(x.Bib, () => _vm.ExpectSelectedCommand.ExecuteAsync(x.Position)),
        NextDoesNotStart x => NextDoesNotStartAsync(x.Bib),
        Classify x => ClassifyAsync(x),
        Disqualify x => DisqualifyAsync(x),
        EnterTime x => EnterTimeAsync(x),
        AssignTime x => DragAsync(x.Bib, Cell(x.Position, x.Time)),
        IgnoreTime x => IgnoreAsync(x),
        IgnoreLastFinish x => IgnoreLastFinishAsync(x),
        ReturnToStart x => SelectedAsync(x.Bib, () => _vm.ReturnToStartCommand.ExecuteAsync(null)),
        MoveInQueue x => MoveInQueueAsync(x),
        UndoLast => _vm.UndoLastTimingChangeCommand.ExecuteAsync(null),
        ReplaceByEet x => ReplaceByEetAsync(x),
        AddLateEntry x => AddLateEntryAsync(x),
        SaveResultsXml x => SaveResultsXmlAsync(x),
        SaveTimingReportXml x => SaveTimingReportXmlAsync(x),
        GeneratePdfs x => GeneratePdfsAsync(x),
        ReopenEvent => ReopenAsync(),
        PowerFailure => PowerFailureAsync(),
        _ => throw new NotSupportedException($"The desktop driver cannot do {step.GetType().Name}.")
    };

    // ---- Event, entries and start lists

    private async Task CreateEventAsync(SeriesValues x)
    {
        _vm.Name = x.Name; _vm.Location = x.Location; _vm.Organizer = x.Organizer; _vm.Nation = x.Nation; _vm.Season = x.Season;
        _vm.StartDateText = Date(x.StartDate); _vm.EndDateText = Date(x.EndDate);
        await _vm.CreateSeriesCommand.ExecuteAsync(null);
    }

    private async Task AddCompetitionAsync(CompetitionValues x)
    {
        await _vm.ShowCompetitionsCommand.ExecuteAsync(null);
        _vm.NewCompetitionCommand.Execute(null);
        _vm.CompetitionName = x.Name; _vm.CompetitionShortLabel = x.ShortLabel; _vm.CompetitionDateText = Date(x.Date);
        _vm.CompetitionDiscipline = x.Discipline; _vm.CompetitionRaceType = x.RaceType; _vm.CompetitionRunCount = x.RunCount;
        _vm.CompetitionFisCode = x.FisCode ?? "";
        _vm.CompetitionCourseName = x.CourseName ?? ""; _vm.CompetitionHomologation = x.HomologationNumber ?? "";
        _vm.CompetitionStartAltitude = Text(x.StartAltitudeMeters); _vm.CompetitionFinishAltitude = Text(x.FinishAltitudeMeters);
        _vm.CompetitionVerticalDrop = Text(x.VerticalDropMeters); _vm.CompetitionCourseLength = Text(x.CourseLengthMeters);
        if (x.Calendar is { } c)
        {
            _vm.CompetitionSeason = Text(c.Season); _vm.CompetitionLocation = c.Location; _vm.CompetitionNation = c.Nation;
            _vm.CompetitionCalendarCategory = c.Category; _vm.CompetitionGender = c.Gender;
            if (c.TechnicalDelegate is { } td)
            { _vm.CompetitionTdLastName = td.LastName; _vm.CompetitionTdFirstName = td.FirstName; _vm.CompetitionTdNation = td.Nation; _vm.CompetitionTdNumber = td.Number; }
        }
        await _vm.SaveCompetitionCommand.ExecuteAsync(null);
    }

    private async Task SetCategoriesAsync(IReadOnlyList<CategoryRuleValues> rules)
    {
        await _vm.ShowCompetitorsCommand.ExecuteAsync(null);
        // A new event has default categories; the rehearsal says exactly which ones the race uses.
        while (_vm.CategoryRules.Count > 0)
        {
            _vm.SelectedCategoryRule = _vm.CategoryRules[0];
            await _vm.RemoveCategoryRuleCommand.ExecuteAsync(null);
            Require("remove a default category");
        }
        foreach (var rule in rules)
        {
            _vm.NewCategoryRuleCommand.Execute(null);
            _vm.CategoryLabel = rule.Label; _vm.CategoryMinYearText = Text(rule.BirthYearMin); _vm.CategoryMaxYearText = Text(rule.BirthYearMax);
            _vm.CategoryGenderText = rule.Gender is null ? "Any" : GenderLabels.Format(rule.Gender); _vm.CategoryOrderText = Text(rule.DisplayOrder);
            await _vm.SaveCategoryRuleCommand.ExecuteAsync(null);
            Require("category " + rule.Label);
        }
    }

    private async Task PasteEntriesAsync(string table)
    {
        await _vm.ShowCompetitorsCommand.ExecuteAsync(null);
        _clipboard.Text = table;
        await _vm.PasteFromExcelCommand.ExecuteAsync(null);
        Require("paste");
        await _vm.CommitDeskChangesCommand.ExecuteAsync(null);
    }

    private async Task UpdatePointsAsync()
    {
        await _vm.ShowCompetitorsCommand.ExecuteAsync(null);
        _vm.StageFisUpdatesCommand.Execute(null);
        Require("update from the points list");
        await _vm.CommitDeskChangesCommand.ExecuteAsync(null);
    }

    private async Task DrawAsync(string competition, int run)
    {
        await OpenDrawAsync(competition, run);
        await _vm.PrepareDrawCommand.ExecuteAsync(null);
    }

    private async Task OpenDrawAsync(string competition, int run)
    {
        await _vm.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(Competition(competition), run));
        Require($"open the start list of run {run}");
    }

    private async Task ArrangeBlocksAsync(ArrangeBlocks x)
    {
        await OpenDrawAsync(x.Competition, x.Run);
        for (var i = 0; i < x.Blocks.Count; i++)
        {
            var wanted = x.Blocks[i];
            var row = _vm.DrawBlocks.Single(b => b.ClassesText == wanted.Classes);
            row.FirstRun = wanted.FirstRun; row.LaterRun = wanted.LaterRun; row.ReverseFirst = wanted.ReverseFirst;
            row.NonFinishers = wanted.NonFinishers; row.FirstBib = wanted.FirstBib;
            while (_vm.DrawBlocks.IndexOf(row) > i) { _vm.SelectedDrawBlock = row; _vm.MoveDrawBlockUpCommand.Execute(null); }
        }
        await _vm.PrepareDrawCommand.ExecuteAsync(null);
    }

    private async Task DrawBlockAgainAsync(DrawBlockAgain x)
    {
        await OpenDrawAsync(x.Competition, x.Run);
        _vm.SelectedDrawBlock = _vm.DrawBlocks.Single(b => b.ClassesText == x.Classes);
        await _vm.DrawSelectedBlockAgainCommand.ExecuteAsync(null);
    }

    private async Task MoveInStartListAsync(MoveInStartList x)
    {
        await OpenDrawAsync(x.Competition, x.Run);
        _vm.SelectedDrawRow = _vm.DrawStartListRows.Single(row => row.Entry.Bib == x.Bib);
        _vm.DrawMoveToPosition = Text(x.ToPosition); _vm.DrawMoveReason = x.Reason;
        _vm.DrawMoveJuryReference = x.JuryReference; _vm.DrawMoveOperator = Operator;
        await _vm.MoveDrawEntryCommand.ExecuteAsync(null);
    }

    private async Task AssignBibsAsync(AssignBibs x)
    {
        await OpenDrawAsync(x.Competition, 1);
        _vm.DrawFirstBib = x.FirstBib; _vm.DrawSkippedBibsText = x.SkippedBibs;
        await _vm.AssignBibsCommand.ExecuteAsync(null);
    }

    // ---- Timing

    private Task ChooseDevicesAsync(ChooseDevices x)
    {
        static void Use(TimingRoleEditor role, string device) { role.Source = TimingSourceTypes.TimyUsbLabel; role.UsbId = ScriptedTimingDevices.UsbId(device); }
        if (x.Training) { _vm.TimingStartRole.Source = TimingSourceTypes.SimulatorLabel; } else { Use(_vm.TimingStartRole, ScriptedTimingDevices.TimingA); }
        while (_vm.HasTimingIntermediateRoles) { _vm.RemoveTimingIntermediateCommand.Execute(null); }
        foreach (var channel in x.Intermediates)
        {
            _vm.AddTimingIntermediateCommand.Execute(null);
            _vm.TimingIntermediateRoles[^1].Channel = channel;
        }
        if (x.BClock) { _vm.AddBackupClockCommand.Execute(null); Use(_vm.BackupTimingRoles[0], ScriptedTimingDevices.BClock); }
        if (x.HandStart) { _vm.AddHandClockCommand.Execute("start"); Use(_vm.HandTimingRoles.Single(r => r.Role == TimingRole.HandStart), ScriptedTimingDevices.HandStart); }
        if (x.HandFinish) { _vm.AddHandClockCommand.Execute("finish"); Use(_vm.HandTimingRoles.Single(r => r.Role == TimingRole.HandFinish), ScriptedTimingDevices.HandFinish); }
        return Task.CompletedTask;
    }

    private async Task OpenTimingAsync(OpenTiming x)
    {
        if (x.Meanwhile is { } sent)
        {
            _devices.BeforeRunChange = () =>
            {
                var leaving = _workspace.Timing!.ListId;
                Dispatcher.UIThread.Post(() => ArriveInNewRun(sent, leaving), DispatcherPriority.Send);
            };
        }
        await _vm.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(Competition(x.Competition), x.Run));
        Require("open timing");
        if (_devices.BeforeRunChange is not null) { throw new InvalidOperationException("The capture did not change from one run to another."); }
        if (!_vm.IsTimingConnected) { throw new StepRefusedException("Timing is not received: " + _vm.TimingProblem); }
        if (_vm.TimingStartRole.SourceType == TimingSourceType.TimyUsb)
        {
            string[] others = [.. _vm.HasBackupClockRoles ? [ScriptedTimingDevices.BClock] : Array.Empty<string>(),
                .. _vm.HandTimingRoles.Select(r => r.Role == TimingRole.HandStart ? ScriptedTimingDevices.HandStart : ScriptedTimingDevices.HandFinish)];
            // The B Clock and the hand clocks follow the timing to another run a moment later, while their devices stay open.
            await UntilAsync(() => _devices.IsOpen(ScriptedTimingDevices.TimingA) && others.All(d => _devices.IsOpen(d)
                && _workspace.Auxiliary!.State(Role(d)) is { IsActive: true } state && state.ListId == _workspace.Timing!.ListId), "every timing device is received in this run");
        }
    }

    // Runs in the thread that the view needs, so the view goes on only after the capture has handled the impulse.
    private void ArriveInNewRun(DeviceSends sent, Guid? leaving)
    {
        var timing = _workspace.Timing!;
        void Wait(Func<bool> condition, string expectation)
        { if (!SpinWait.SpinUntil(condition, TimeSpan.FromSeconds(30))) { throw new TimeoutException($"Waited 30 s until {expectation}."); } }
        // What is shown changes last, after the count of saved packets.
        Wait(() => timing.ReadProjection() is { } shown && shown.List.Id != leaving, "the capture has changed to the other run");
        var saved = Saved(sent.Device);
        _ = _devices.SendAsync(sent.Device, _vm.TimingCompetition!.Values.Date, sent.At, sent.Packets);
        Wait(() => Saved(sent.Device) >= saved + sent.Packets.Count && timing.Snapshot!.Observations.Count >= sent.Packets.Count, "the impulse is handled");
    }

    private async Task LeaveTimingAsync()
    {
        await _vm.ShowCompetitionsCommand.ExecuteAsync(null);
        await TimingEndsAsync();
    }

    // The timing itself ends first. The B Clock and the hand clocks save their last input after that, and until then the
    // event file accepts no results.
    private async Task TimingEndsAsync()
    {
        await _vm.TimingListeningTask;
        await UntilAsync(() => Enum.GetValues<AuxiliaryTimingRole>().All(x => _workspace.Auxiliary?.State(x).IsActive != true), "the B Clock and the hand clocks have ended");
    }

    private async Task SetInputAsync(SetInput x)
    {
        if (_workspace.Timing!.IsHeld(Channel(x.Position)) == x.On) { await _vm.ToggleTimingChannelCommand.ExecuteAsync(x.Position); }
    }

    /// <summary>Gives input to the application and does not wait until it is saved, to measure how long that takes.</summary>
    public Task DeliverAsync(string at, IReadOnlyList<string> packets) => _devices.SendAsync(ScriptedTimingDevices.TimingA, _vm.TimingCompetition!.Values.Date, at, packets);

    private async Task SendAsync(DeviceSends x)
    {
        if (_vm.TimingStartRole.SourceType == TimingSourceType.Simulator) { await SimulateAsync(x); return; }
        if (!_devices.IsOpen(x.Device)) { throw new StepRefusedException($"The application is not listening to device {x.Device}."); }
        var saved = Saved(x.Device); var impulses = _workspace.Timing!.Snapshot?.Observations.Count ?? 0;
        await _devices.SendAsync(x.Device, _vm.TimingCompetition!.Values.Date, x.At, x.Packets);
        await SavedAsync(x, saved + x.Packets.Count, impulses);
        if (x.MemoryPrintout) { await UntilAsync(() => !_workspace.Timing!.IsReceivingDeviceMemory, "the printout has ended"); }
    }

    // The training simulator is operated with its own time field and buttons.
    private async Task SimulateAsync(DeviceSends x)
    {
        foreach (var packet in x.Packets)
        {
            var saved = Saved(x.Device); var impulses = _workspace.Timing!.Snapshot?.Observations.Count ?? 0;
            var channel = packet[packet.IndexOf('C', StringComparison.Ordinal) + 1] - '0';
            _vm.SimulationTime = packet.Split(' ', StringSplitOptions.RemoveEmptyEntries).Single(t => t.Contains(':', StringComparison.Ordinal));
            await _vm.SimulatePulseCommand.ExecuteAsync(channel switch { 0 => "start", 1 => "finish", _ => "intermediate:" + (channel - 1).ToString(CultureInfo.InvariantCulture) });
            Require("simulated impulse");
            await SavedAsync(x with { Packets = [packet] }, saved + 1, impulses);
        }
    }

    private long Saved(string device) => device == ScriptedTimingDevices.TimingA ? _workspace.Timing!.SavedPackets : _workspace.Auxiliary!.State(Role(device)).SavedPackets;

    private static AuxiliaryTimingRole Role(string device) => device switch
    {
        ScriptedTimingDevices.BClock => AuxiliaryTimingRole.B, ScriptedTimingDevices.HandStart => AuxiliaryTimingRole.HandStart,
        ScriptedTimingDevices.HandFinish => AuxiliaryTimingRole.HandFinish, _ => throw new ArgumentOutOfRangeException(nameof(device), device, null)
    };

    // An input is saved first and decoded after that, so a saved one may not be an impulse of the run yet.
    private async Task DecodedAsync(DeviceSends x, int impulses)
    {
        var timing = _workspace.Timing!;
        // Every complete line of an impulse gives one, also when it repeats an earlier one.
        if (x.Packets.All(p => CompleteImpulse().IsMatch(p)))
        {
            await UntilAsync(() => timing.Snapshot!.Observations.Count >= impulses + x.Packets.Count, "the impulse is decoded");
            return;
        }
        // For anything else, what the event file holds says which impulses must come of it.
        var decoded = TimingReplay.Restore(await _workspace.ReadTimingAsync(timing.ListId!.Value), new AlgeDecoderFactory()).Observations
            .Select(o => o.Observation).Where(o => !EndsCapture(o)).Select(o => o.Key).ToArray();
        await UntilAsync(() => decoded.All(timing.Snapshot!.Observations.Select(o => o.Observation.Key).ToHashSet().Contains), "the input is decoded");
    }

    // A capture that is read from the file ends there, so a line that is still coming counts as incomplete and the open
    // capture as interrupted. The capture that goes on has neither.
    private static bool EndsCapture(TimingObservation o) => o.Kind == ObservationKind.Invalid
        && (o.Key.EndsWith(":interrupted", StringComparison.Ordinal) || o.Message.StartsWith("Incomplete", StringComparison.Ordinal));

    [GeneratedRegex(@"^ \d{4}  ?C\d+ +\d\d:\d\d:\d\d\.\d{4} 00\r$")] private static partial Regex CompleteImpulse();

    private async Task SavedAsync(DeviceSends x, long expected, int impulses)
    {
        await UntilAsync(() => Saved(x.Device) >= expected && _workspace.Timing!.Pending == 0, $"{x.Packets.Count} packet(s) of device {x.Device} are saved");
        if (x.Device == ScriptedTimingDevices.TimingA) { await DecodedAsync(x, impulses); }
        // An impulse is assigned under the same lock in which it was decoded, and this command waits for that lock.
        await _vm.ApplyFollowTimingOrderCommand.ExecuteAsync(null);
        _vm.RefreshTiming();
    }

    private async Task NextDoesNotStartAsync(int bib)
    {
        if (_workspace.Timing!.ArmedStart != bib) { throw new StepRefusedException($"Bib {_workspace.Timing.ArmedStart} is next at the start, not {bib}."); }
        await _vm.NextStartDnsCommand.ExecuteAsync(null);
    }

    private async Task ClassifyAsync(Classify x)
    {
        _vm.SelectTimingBibs(x.Bibs, x.Bibs[0]);
        await _vm.ClassifyTimingCommand.ExecuteAsync(x.Status);
    }

    private Task DisqualifyAsync(Disqualify x) => SelectedAsync(x.Bib, async () =>
    {
        _vm.ShowTimingClassificationEditor = true;
        _vm.TimingClassification = "DSQ"; _vm.TimingDsqGate = Text(x.Gate); _vm.TimingDsqReason = x.Reason; _vm.TimingDsqJudge = x.Judge;
        await _vm.SaveTimingClassificationCommand.ExecuteAsync(null);
        _vm.ShowTimingClassificationEditor = false;
    });

    private async Task EnterTimeAsync(EnterTime x)
    {
        if (!_vm.BeginManualTimestamp(Channel(x.Position))) { throw new StepRefusedException(_vm.StatusMessage); }
        _vm.ManualTimestampText = x.Time;
        await _vm.SaveManualTimestampCommand.ExecuteAsync(null);
    }

    private async Task DragAsync(int bib, TimingTimestampCell cell)
        => await _vm.DropTimingCompetitorAsync(_vm.CreateTimingDrag(bib)!, cell, toStart: false);

    private async Task MoveInQueueAsync(MoveInQueue x)
    {
        // The At start list has the next starter at the bottom, so an earlier start is a drop below the other racer.
        await _vm.DropStartQueueAsync(_vm.CreateTimingDrag(x.Bib)!, x.BeforeBib, visuallyAbove: false);
    }

    private Task IgnoreAsync(IgnoreTime x) => _vm.PrepareTimestampIgnore([Cell(x.Position, x.Time)])(Operator, x.Reason);

    private async Task IgnoreLastFinishAsync(IgnoreLastFinish x)
    {
        _vm.RefreshTiming();
        var last = _workspace.Timing!.Snapshot!.Observations.Last(o => o.Observation.Channel == 1 && o.State is "Assigned" or "Unassigned");
        if (!TimingTime.FormatTimeOfDay(last.Observation.DeviceTicks).StartsWith(x.Time, StringComparison.Ordinal))
        { throw new StepRefusedException($"The last finish is not {x.Time}."); }
        await _vm.IgnoreLastFinishCommand.ExecuteAsync(null);
    }

    private Task ReplaceByEetAsync(ReplaceByEet x) => SelectedAsync(x.Bib, async () =>
    {
        _vm.TimingResultTab = 2;
        _vm.EetPosition = x.Position == "start" ? "Start" : "Finish";
        _vm.EetSource = "System B";
        _vm.ShowTimingClassificationEditor = true;
        await UntilAsync(() => _vm.EetRows.Count > 0 || _vm.HasEetMessage, "the EET table is ready");
        _vm.EetReplacementReason = x.Reason;
        if (x.BackupTime is { } typed) { _vm.EetBackupText = typed; }
        if (!_vm.CanSaveEet) { throw new StepRefusedException("The EET cannot be saved: " + _vm.EetMessage); }
        await _vm.SaveEetCommand.ExecuteAsync(null);
        _vm.ShowTimingClassificationEditor = false;
        _vm.TimingResultTab = 0;
    });

    private async Task AddLateEntryAsync(AddLateEntry x)
    {
        var owner = new Window();
        owner.Show();
        try
        {
            var adding = _vm.ShowLateEntryAsync(owner, fromTiming: true);
            await UntilAsync(() => adding.IsCompleted || owner.OwnedWindows.OfType<LateEntryDialog>().Any(), "the late entry dialog is open");
            if (adding.IsCompleted) { throw new StepRefusedException("The late entry dialog did not open: " + _vm.StatusMessage); }
            var dialog = owner.OwnedWindows.OfType<LateEntryDialog>().Single();
            void Type(string field, string value) => dialog.FindControl<TextBox>(field)!.Text = value;
            Type("LateSurname", x.Surname); Type("LateFirstName", x.FirstName); Type("LateYear", Text(x.BirthYear)); Type("LateCode", x.Code);
            Type("LateNation", x.Nation); Type("LateOperator", Operator); Type("LateReason", x.Reason); Type("LateJuryReference", x.JuryReference);
            dialog.FindControl<ComboBox>("LateGender")!.SelectedItem = Enum.Parse<Gender>(x.Gender);
            dialog.FindControl<CheckBox>("LateMissingPoints")!.IsChecked = true;
            Dispatcher.UIThread.RunJobs();
            dialog.FindControl<Button>("SaveLateCompetitor")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await UntilAsync(() => adding.IsCompleted || !string.IsNullOrEmpty(dialog.FindControl<TextBlock>("LateError")!.Text), "the late entry is saved");
            if (!adding.IsCompleted) { throw new StepRefusedException("Late entry: " + dialog.FindControl<TextBlock>("LateError")!.Text); }
            await adding;
        }
        finally { owner.Close(); }
    }

    // ---- Results and the event file

    private async Task SetRaceInformationAsync(SetRaceInformation x)
    {
        await ShowResultsAsync(x.Competition);
        _vm.ResultsCategory = x.Category;
        foreach (var editor in _vm.ResultsJury)
        {
            if (!x.Officials.TryGetValue(editor.Function, out var person)) { continue; }
            editor.LastName = person.LastName; editor.FirstName = person.FirstName; editor.Nation = person.Nation;
        }
        for (var i = 0; i < x.Runs.Count; i++)
        {
            var editor = _vm.ResultsRuns[i]; var run = x.Runs[i];
            editor.Gates = Text(run.Gates); editor.TurningGates = Text(run.TurningGates); editor.StartTime = run.StartTime;
            editor.Setter.LastName = run.Setter.LastName; editor.Setter.FirstName = run.Setter.FirstName; editor.Setter.Nation = run.Setter.Nation;
        }
        if (!await _vm.FlushRaceInformationAsync()) { throw new InvalidOperationException(_vm.StatusMessage); }
    }

    private async Task ShowResultsAsync(string competition)
    {
        await _vm.ShowResultsCommand.ExecuteAsync(null);
        await TimingEndsAsync();
        if (_vm.ResultsCompetition?.Values.ShortLabel != competition) { _vm.ResultsCompetition = Competition(competition); }
        await UntilAsync(() => _vm.ResultsJury.Count > 0, "race information is shown");
    }

    private async Task SaveResultsXmlAsync(SaveResultsXml x)
    {
        await ShowResultsAsync(x.Competition);
        await _vm.LoadResultsCommand.ExecuteAsync(null);
        if (!_vm.ResultsReady) { throw new StepRefusedException("Results are not ready: " + _vm.ResultsRuleSource + " " + _vm.ResultsState); }
        await _vm.SaveFisXmlCommand.ExecuteAsync(null);
    }

    private async Task SaveTimingReportXmlAsync(SaveTimingReportXml x)
    {
        EnterReportEquipment();
        await _vm.ShowTimingReportCommand.ExecuteAsync(null);
        await TimingEndsAsync();
        Require("open the timing report");
        if (_vm.ReportCompetition?.Values.ShortLabel != x.Competition) { await _vm.SelectReportCompetitionAsync(Competition(x.Competition)); }
        _vm.ReportLevel ??= 3;
        _vm.ReportSync = "08:30:00.0000"; _vm.ReportHandSync = "08:30:00.0000"; _vm.ReportCheckA = "08:45:00.0000"; _vm.ReportCheckB = "08:45:00.0000";
        foreach (var row in _vm.ReportRuns.SelectMany(run => new[] { run.First, run.Last }).OfType<TimingReportEvidenceRow>().Distinct())
        {
            if (row.BStart.Length == 0) { row.BStart = row.AStart; }
            if (row.BFinish.Length == 0) { row.BFinish = row.AFinish; }
            if (row.HandStart.Length == 0) { row.HandStart = row.AStart; }
            if (row.HandFinish.Length == 0) { row.HandFinish = row.AFinish; }
        }
        foreach (var row in _vm.ReportMissed) { row.Reason = "Photocell alignment"; row.TimeFrom = "Manual"; }
        _vm.ReportReviewed = true; _vm.ReportCertified = true;
        await _vm.SaveTimingReportXmlCommand.ExecuteAsync(null);
    }

    private void EnterReportEquipment()
    {
        _vm.EnsureReportSettingsLoaded();
        foreach (var (device, i) in _vm.ReportDefaultDevices.Take(6).Select((device, i) => (device, i + 1)))
        { device.Brand = "Synthetic"; device.Model = "Model " + Text(i); device.Serial = "SN-" + Text(i); device.Homologation = "HOM-" + Text(i); }
        var person = _vm.ReportDefaultTimekeeper;
        person.FirstName = "Synthetic"; person.LastName = "TIMEKEEPER"; person.Nation = "FIN"; person.Email = "timing@example.invalid"; person.Phone = "+358 000 000";
        _vm.SaveTimingReportDefaultsCommand.Execute(null);
        if (!_vm.ReportDefaultsStatus.StartsWith("Saved", StringComparison.Ordinal)) { throw new InvalidOperationException(_vm.ReportDefaultsStatus); }
    }

    private async Task GeneratePdfsAsync(GeneratePdfs x)
    {
        await _vm.ShowPdfFactoryCommand.ExecuteAsync(null);
        await TimingEndsAsync();
        if (_vm.PdfCompetition?.Values.ShortLabel != x.Competition) { throw new InvalidOperationException($"The PDF Factory shows {_vm.PdfCompetition?.Values.ShortLabel}, not {x.Competition}."); }
        await _vm.GenerateAllPdfsCommand.ExecuteAsync(null);
    }

    /// <summary>What live timing would publish now, or null when no run is timed.</summary>
    public async Task<LiveSnapshot?> LiveAsync()
    {
        if (!_vm.IsTimingSection || _workspace.Timing is not { IsActive: true }) { return null; }
        _vm.LiveTimeZone = "Europe/Helsinki";
        await _vm.BuildLiveSnapshotAsync();
        return _vm.PublishedLiveSnapshot;
    }

    private async Task ReopenAsync()
    {
        await CloseAsync();
        (_workspace, _vm) = Start();
        await _vm.OpenSeriesCommand.ExecuteAsync(null);
    }

    /// <summary>Opens the event file that is already in the folder, after another process has worked with it.</summary>
    public async Task OpenAsync()
    {
        await _vm.OpenSeriesCommand.ExecuteAsync(null);
        Require("open the event file");
    }

    private async Task PowerFailureAsync()
    {
        // What the disk holds at this moment: the event file with its write-ahead log, while the capture is still open.
        var copy = Path.Combine(_folder, string.Create(CultureInfo.InvariantCulture, $"race-after-failure-{++_failures}.ost"));
        foreach (var suffix in s_databaseFiles.Where(x => File.Exists(_file + x)))
        {
            await using var from = new FileStream(_file + suffix, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            await using var to = File.Create(copy + suffix);
            await from.CopyToAsync(to);
        }
        await CloseAsync();
        _file = copy;
        (_workspace, _vm) = Start();
        await _vm.OpenSeriesCommand.ExecuteAsync(null);
    }

    private (SeriesWorkspace, MainViewModel) Start()
    {
        var workspace = RaceRecording.CreateWorkspace(_environment);
        var vm = new MainViewModel(workspace, new Dialogs(this), _clipboard, _points, recentSeriesStore: new RecentSeriesStore(_folder),
            timingPreferencesStore: new TimingPreferencesStore(_folder), reportDefaultsStore: new TimingReportDefaultsStore(_folder)) { TimingOperator = Operator };
        vm.LoadTimingPreferences();
        _ended = false;
        return (workspace, vm);
    }

    /// <summary>Closes the event the way the application does, so that everything is in the one event file.</summary>
    public async Task CloseAsync()
    {
        await _vm.ShowSeriesCommand.ExecuteAsync(null);
        await TimingEndsAsync();
        await _workspace.CloseAsync();
        await EndAsync();
    }

    private async Task EndAsync()
    {
        if (_ended) { return; }
        _ended = true;
        _vm.Dispose();
        await _workspace.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await EndAsync();
        _devices.Dispose();
    }

    // ---- What the operator sees

    private List<string> Seen()
    {
        var seen = new List<string>();
        if (_vm.StatusMessage.Length > 0) { seen.Add((_vm.IsError ? Error : "") + _vm.StatusMessage.Replace(_folder + Path.DirectorySeparatorChar, "", StringComparison.OrdinalIgnoreCase)); }
        if (_vm.IsTimingSection && _workspace.Timing is { IsActive: true } timing && timing.Snapshot is { } snapshot)
        {
            seen.Add($"next start {Bib(timing.ArmedStart)}, next finish {Bib(timing.ArmedFinish)}, on course {string.Join(' ', _vm.OnCourseRows.Select(x => x.Bib))}".TrimEnd());
            var held = Enumerable.Range(0, _vm.TimingCheckpoints.Count + 2).Where(timing.IsHeld).Select(x => x switch { 0 => "start", 1 => "finish", _ => "I" + Text(x - 1) }).ToArray();
            if (held.Length > 0) { seen.Add("HOLD " + string.Join(' ', held)); }
            if (snapshot.Unresolved > 0) { seen.Add($"to review {snapshot.Unresolved}"); }
            if (_vm.TimingAlarm.Length > 0) { seen.Add("alarm: " + _vm.TimingAlarm); }
        }
        if (_vm.IsTimingReportSection) { seen.AddRange(_vm.ReportValidation.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => "missing: " + x)); }
        return seen;
        static string Bib(int? bib) => bib is { } value ? Text(value) : "-";
    }

    private async Task SelectedAsync(int bib, Func<Task> action)
    {
        _vm.SelectTimingBibs([bib], bib);
        if (_vm.SelectedTimingRow?.Bib != bib) { throw new StepRefusedException($"Bib {bib} is not in this run."); }
        await action();
    }

    private CompetitionDetails Competition(string label) => _vm.Competitions.Single(x => x.Values.ShortLabel == label);

    /// <summary>The received and typed times on screen that can be named by their position and time alone.</summary>
    public IReadOnlyList<(string Position, string Time)> Times()
    {
        _vm.RefreshTiming();
        var cells = _vm.TimestampRows.SelectMany(x => x.Cells).OfType<TimingTimestampCell>().DistinctBy(x => x.Key).ToArray();
        return cells.Where(x => cells.Count(o => o.Channel == x.Channel && o.Time.StartsWith(x.Time, StringComparison.Ordinal)) == 1)
            .Select(x => (x.Channel switch { 0 => "start", 1 => "finish", _ => "intermediate:" + Text(x.Channel - 1) }, x.Time)).ToArray();
    }

    private TimingTimestampCell Cell(string position, string time)
    {
        _vm.RefreshTiming();
        return _vm.TimestampRows.SelectMany(x => x.Cells).OfType<TimingTimestampCell>().DistinctBy(x => x.Key)
            .Single(x => x.Channel == Channel(position) && x.Time.StartsWith(time, StringComparison.Ordinal));
    }

    private void Require(string action)
    {
        if (_vm.IsError) { throw new StepRefusedException($"{action}: {_vm.StatusMessage}"); }
    }

    private async Task UntilAsync(Func<bool> condition, string expectation)
    {
        var deadline = Environment.TickCount64 + 30_000;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) { throw new TimeoutException($"Waited 30 s until {expectation}. {_vm.StatusMessage} {_vm.TimingProblem}"); }
            await Task.Delay(2);
            _vm.RefreshTiming();
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static int Channel(string position) => position switch
    {
        "start" => 0, "finish" => 1,
        _ => int.Parse(position["intermediate:".Length..], NumberStyles.None, CultureInfo.InvariantCulture) + 1
    };
    private static string Text(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
    private static string Date(DateOnly value) => value.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    private sealed class Clipboard : IEntryExchange
    {
        public string? Text { get; set; }
        public Task<string?> ReadClipboardAsync() => Task.FromResult(Text);
        public Task WriteClipboardAsync(string text) { Text = text; return Task.CompletedTask; }
    }

    private sealed class NoCredentials : ICredentialStore
    {
        public bool Exists() => false;
        public string? Read() => null;
        public void Save(string key) { }
        public void Remove() { }
    }

    // Answers every question with yes and keeps files in the folder of the rehearsal.
    private sealed class Dialogs(DesktopRaceDriver driver) : IFileDialogs
    {
        public Task<string?> ChooseNewAsync(string suggestedName) => Task.FromResult<string?>(driver._file);
        public Task<string?> ChooseOpenAsync() => Task.FromResult<string?>(driver._file);
        public Task<string?> ChooseBackupAsync(string suggestedName) => Task.FromResult<string?>(Path.Combine(driver._folder, "backup.ost"));
        public Task<bool> ConfirmRemoveAsync(string competitionName) => Task.FromResult(true);
        public Task<bool> ConfirmDiscardChangesAsync(int changeCount) => Task.FromResult(true);
        public Task<bool> ConfirmReturnToStartAsync(string racer) => Task.FromResult(true);
        public Task<string?> ChooseStartListExportAsync(string suggestedName, bool print) => Export(suggestedName);
        public Task<string?> ChooseResultXmlExportAsync(string suggestedName) => Export(suggestedName);
        public Task<string?> ChoosePdfExportAsync(string title, string suggestedName) => Export(suggestedName);
        private Task<string?> Export(string name) => Task.FromResult<string?>(Path.Combine(driver._folder, name));
    }
}
