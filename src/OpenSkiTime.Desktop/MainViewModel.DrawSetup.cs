using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using static OpenSkiTime.Application.DrawPlanning;

namespace OpenSkiTime.Desktop;

/// <summary>One row of the start order setup grid: a start block with the options of its first and later runs.</summary>
public sealed partial class DrawBlockRow : ObservableObject
{
    public static IReadOnlyList<string> FirstRunChoices { get; } = ["Draw all", "By points"];
    public static IReadOnlyList<string> BetterPointsChoices { get; } = ["Lower", "Higher"];
    public static IReadOnlyList<string> LaterRunChoices { get; } = ["Reverse start order", "Reverse results", "Same order"];
    public static IReadOnlyList<string> NonFinisherChoices { get; } = ["Start last", "Do not start"];

    public DrawBlockRow(IEnumerable<string> classes, int starters, string seed = "")
    {
        Classes = [.. classes];
        Starters = starters;
        Seed = seed;
    }

    public IReadOnlyList<string> Classes { get; }
    public string Seed { get; set; }
    public int Starters { get; }
    public string ClassesText => string.Join(" + ", Classes);
    [ObservableProperty] private int _order;
    [ObservableProperty] private string _firstRun = FirstRunChoices[0];
    [ObservableProperty] private string _betterPoints = BetterPointsChoices[0];
    [ObservableProperty] private int _firstGroup = 15;
    [ObservableProperty] private bool _zeroIsNoPoints;
    [ObservableProperty] private string _laterRun = LaterRunChoices[0];
    // A number, or "All".
    [ObservableProperty] private string _reverseFirst = "30";
    [ObservableProperty] private string _nonFinishers = NonFinisherChoices[0];
    [ObservableProperty] private string _firstBib = string.Empty;
    // Worked out from the order, the starters of every block, the draw settings and the first bibs typed in other rows.
    [ObservableProperty] private string _autoFirstBib = string.Empty;
    [ObservableProperty] private string _bibRange = string.Empty;
    [ObservableProperty] private bool _bibConflict;

    public bool IsByPoints => FirstRun == FirstRunChoices[1];
    public bool IsReverseResults => LaterRun == LaterRunChoices[1];
    partial void OnFirstRunChanged(string value) => OnPropertyChanged(nameof(IsByPoints));
    partial void OnLaterRunChanged(string value) => OnPropertyChanged(nameof(IsReverseResults));

    public StartBlock ToBlock()
    {
        int? bib = null;
        if (FirstBib.Trim().Length > 0)
        {
            if (!int.TryParse(FirstBib.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed is < 1 or > 99999)
            { throw new DomainValidationException($"First bib of {ClassesText} must be a number from 1 to 99999, or empty."); }
            bib = parsed;
        }
        int? count = 30;
        var reverse = ReverseFirst.Trim();
        if (reverse.Equals("All", StringComparison.OrdinalIgnoreCase) || reverse.Length == 0) { count = null; }
        else if (!int.TryParse(reverse, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedCount) || parsedCount < 1)
        { throw new DomainValidationException($"Reverse first of {ClassesText} must be a number or All."); }
        else { count = parsedCount; }
        return new(ClassesText, Classes,
            new(IsByPoints ? FirstRunKind.ByPoints : FirstRunKind.DrawAll, Math.Max(1, FirstGroup),
                BetterPoints == BetterPointsChoices[1] ? PointsDirection.HigherIsBetter : PointsDirection.LowerIsBetter, ZeroIsNoPoints),
            new(LaterRun == LaterRunChoices[1] ? LaterRunKind.ReverseResults : LaterRun == LaterRunChoices[2] ? LaterRunKind.SameOrder : LaterRunKind.ReverseStartOrder,
                count, NonFinishers == NonFinisherChoices[1] ? OpenSkiTime.Domain.NonFinishers.DoNotStart : OpenSkiTime.Domain.NonFinishers.StartLast),
            Seed, bib);
    }

    public static DrawBlockRow From(StartBlock block, int starters) => new((block ?? throw new ArgumentNullException(nameof(block))).Classes, starters, block.Seed)
    {
        FirstRun = block.FirstRun.Kind == FirstRunKind.ByPoints ? FirstRunChoices[1] : FirstRunChoices[0],
        BetterPoints = block.FirstRun.Direction == PointsDirection.HigherIsBetter ? BetterPointsChoices[1] : BetterPointsChoices[0],
        FirstGroup = block.FirstRun.FirstGroupSize,
        ZeroIsNoPoints = block.FirstRun.ZeroIsNoPoints,
        LaterRun = block.LaterRun.Kind switch { LaterRunKind.ReverseResults => LaterRunChoices[1], LaterRunKind.SameOrder => LaterRunChoices[2], _ => LaterRunChoices[0] },
        ReverseFirst = block.LaterRun.ReverseCount?.ToString(CultureInfo.InvariantCulture) ?? "All",
        NonFinishers = block.LaterRun.NonFinishers == OpenSkiTime.Domain.NonFinishers.DoNotStart ? NonFinisherChoices[1] : NonFinisherChoices[0],
        FirstBib = block.FirstBib?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
    };
}

public sealed partial class MainViewModel
{
    public IReadOnlyList<string> DrawFieldChoices { get; } = ["All", "Men", "Women"];
    public ObservableCollection<DrawBlockRow> DrawBlocks { get; } = [];
    [ObservableProperty] private DrawBlockRow? _selectedDrawBlock;
    // Names the block that Draw again redraws, for example "Draw #2 again".
    public string DrawBlockAgainLabel => SelectedDrawBlock is { } row ? $"Draw #{row.Order} again" : "Draw block again";
    partial void OnSelectedDrawBlockChanged(DrawBlockRow? value) => OnPropertyChanged(nameof(DrawBlockAgainLabel));
    [ObservableProperty] private bool _isDrawSetupOpen = true;
    private string _drawField = "All";
    private StartListRevision? _runOneList;
    private Dictionary<Guid, string> _drawClasses = [];

    public string DrawField
    {
        get => _drawField;
        set
        {
            if (value == _drawField || value is null) { return; }
            if (!_settingDraw && !CanLeaveDrawInput()) { OnPropertyChanged(); return; }
            SetProperty(ref _drawField, value);
            if (!_settingDraw) { _ = LoadDrawAsync(); }
        }
    }

    // Club races use the flexible start order; FIS competitions keep the FIS draw, and so does a race that was a FIS
    // competition when its lists were drawn.
    private bool _drawFlex;
    public bool IsFlexDraw => _drawFlex;
    public bool IsFisDrawLayout => !IsFlexDraw;
    public bool CanEditDrawSetup => IsFlexDraw && !IsDrawBusy && !DrawRunStarted && DrawRevision?.HasCapture != true;
    public bool ShowFisDrawPoints => !IsFlexDraw && ShowDrawPoints;
    public bool ShowFlexDrawPoints => IsFlexDraw && ShowDrawPoints;
    public bool ShowDrawClass => IsFlexDraw;
    // Always available while not busy: after a Men list is saved the operator can still choose Women for the other list.
    public bool CanChooseDrawField => IsFlexDraw && IsFirstDrawRun && !IsDrawBusy;
    public string DrawSettingsHeader => IsFlexDraw ? "Draw settings" : "Draw settings · FIS standard";
    public bool ShowFisReversePicker => IsLaterDrawRun && IsFisDrawLayout;
    public string DrawInputButtonText => $"Run {DrawRun - 1} input";
    public string DrawSetupTitle => DrawRun == 1 ? "Start order · first run" : $"Start order · run {DrawRun}";
    private Gender? DrawFieldGender => _drawField switch { "Men" => Gender.Male, "Women" => Gender.Female, _ => null };

    private bool DraftIgnoresResults => IsFlexDraw && DrawBlocks.Count > 0 && !DrawBlocks.Any(x => x.IsReverseResults);

    private string FlexDrawBlockReason => DrawBlocks.Count == 0 ? "There are no starters to order."
        : DrawRun > 1 && _sourceRun is null ? $"Draw Run {DrawRun - 1} before preparing Run {DrawRun}."
        : DrawRun > 1 && !IsRunAvailable(_drawDesk ?? new(0, []), DrawRun) ? $"Run {DrawRun - 1} has not started yet."
        : DrawRun > 1 && _sourceTiming is { Complete: false } flexIncomplete && DrawBlocks.Any(x => x.IsReverseResults)
            ? LaterRunSource.Incomplete(flexIncomplete, DrawRun - 1, DrawRun).Message + " Or order the blocks by start order."
        : string.Empty;

    // The setup grid: the saved setup of this list, else the setup of the run before it, else one block per class.
    private void BuildDrawSetup(IReadOnlyCollection<CompetitorDetails> entrants, CompetitorDeskDetails desk, StartListRevision? saved)
    {
        DrawBlocks.Clear();
        foreach (var (block, count) in DrawPlanning.Blocks(entrants, desk, _drawClasses, saved, DrawRun > 1 ? _sourceRun : null))
        { DrawBlocks.Add(DrawBlockRow.From(block, count)); }
        RenumberDrawBlocks();
    }

    private readonly HashSet<DrawBlockRow> _trackedDrawBlocks = [];

    private void RenumberDrawBlocks()
    {
        for (var i = 0; i < DrawBlocks.Count; i++)
        {
            DrawBlocks[i].Order = i + 1;
            OnPropertyChanged(nameof(DrawBlockAgainLabel));
            if (_trackedDrawBlocks.Add(DrawBlocks[i]))
            {
                DrawBlocks[i].PropertyChanged += (_, e) =>
                {
                    if (e.PropertyName is nameof(DrawBlockRow.FirstRun) or nameof(DrawBlockRow.BetterPoints)
                        or nameof(DrawBlockRow.FirstGroup) or nameof(DrawBlockRow.ZeroIsNoPoints) or nameof(DrawBlockRow.LaterRun)
                        or nameof(DrawBlockRow.ReverseFirst) or nameof(DrawBlockRow.NonFinishers) or nameof(DrawBlockRow.FirstBib))
                    { MarkDrawSetupEdited(); }
                    if (e.PropertyName == nameof(DrawBlockRow.FirstBib)) { RecomputeDrawBibs(); }
                    // Changed options of a saved later-run list are unsaved input until the list is created again or discarded.
                    if (e.PropertyName is nameof(DrawBlockRow.LaterRun) or nameof(DrawBlockRow.ReverseFirst) or nameof(DrawBlockRow.NonFinishers)
                        && IsLaterDrawRun && DrawRevision is not null && !IsDrawBusy) { HasUnsavedRunInput = true; }
                };
            }
        }
        RecomputeDrawBibs();
        OnPropertyChanged(nameof(CanPrepareDraw)); OnPropertyChanged(nameof(DrawBlockReason));
    }

    partial void OnDrawFirstBibChanged(int value) => RecomputeDrawBibs();
    partial void OnDrawSkippedBibsTextChanged(string value) => RecomputeDrawBibs();

    // Shows the bib range of every block. A block starts after the one before it, at the first bib of the draw settings
    // for the first block, leaving out the skipped bibs; a first bib typed in a row moves that row and all after it.
    private void RecomputeDrawBibs()
    {
        IReadOnlyCollection<int> skipped;
        try { skipped = FisStartOrder.ParseBibList(DrawSkippedBibsText); }
        catch (DomainValidationException) { skipped = []; }
        var next = Math.Max(1, DrawFirstBib);
        foreach (var row in DrawBlocks)
        {
            row.BibConflict = false;
            if (row.Starters == 0) { row.AutoFirstBib = string.Empty; row.BibRange = string.Empty; continue; }
            var start = next;
            if (int.TryParse(row.FirstBib.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var own) && own >= 1)
            {
                row.BibConflict = own < next;
                start = own;
            }
            try
            {
                var bibs = FisStartOrder.Bibs(start, skipped, row.Starters);
                row.AutoFirstBib = FisStartOrder.Bibs(next, skipped, 1)[0].ToString(CultureInfo.InvariantCulture);
                row.BibRange = row.BibConflict ? $"{bibs[0]}–{bibs[^1]} overlaps" : $"{bibs[0]}–{bibs[^1]}";
                next = Math.Max(next, bibs[^1] + 1);
            }
            catch (DomainValidationException) { row.AutoFirstBib = string.Empty; row.BibRange = "Over 99999"; row.BibConflict = true; }
        }
    }

    [RelayCommand]
    private void MoveDrawBlockUp() => MoveDrawBlock(-1);
    [RelayCommand]
    private void MoveDrawBlockDown() => MoveDrawBlock(1);

    private void MoveDrawBlock(int step)
    {
        if (SelectedDrawBlock is not { } row || !CanEditDrawSetup) { return; }
        var index = DrawBlocks.IndexOf(row);
        var target = index + step;
        if (index < 0 || target < 0 || target >= DrawBlocks.Count) { return; }
        // Remove and insert rather than Move: the grid does not follow a moved item, so the rows looked unchanged.
        DrawBlocks.RemoveAt(index);
        DrawBlocks.Insert(target, row);
        MarkDrawSetupEdited();
        SelectedDrawBlock = row;
        RenumberDrawBlocks();
        if (DrawRevision is not null) { SetStatus($"Block order changed. {DrawActionLabel} to apply it to the start list."); }
    }

    // Gives every block the options of the selected block.
    [RelayCommand]
    private void ApplyDrawBlockToAll()
    {
        if (SelectedDrawBlock is not { } row || !CanEditDrawSetup) { return; }
        foreach (var other in DrawBlocks.Where(x => !ReferenceEquals(x, row)))
        {
            other.FirstRun = row.FirstRun; other.BetterPoints = row.BetterPoints; other.FirstGroup = row.FirstGroup;
            other.ZeroIsNoPoints = row.ZeroIsNoPoints; other.LaterRun = row.LaterRun; other.ReverseFirst = row.ReverseFirst;
            other.NonFinishers = row.NonFinishers;
        }
        SetStatus("Options of the selected block applied to every block.");
    }

    // Draws only the selected block again; the other blocks keep their seeds and so their order.
    [RelayCommand]
    private async Task DrawSelectedBlockAgainAsync()
    {
        if (SelectedDrawBlock is not { } row) { SetStatus("Select a block first.", error: true); return; }
        if (DrawRun != 1 || DrawRevision is null) { SetStatus("Draw the first run before drawing one block again.", error: true); return; }
        if (DrawBlockReason is { Length: > 0 } reason) { SetStatus(reason, error: true); return; }
        if (!await dialogs.ConfirmRedrawBlockAsync()) { return; }
        foreach (var other in DrawBlocks.Where(x => !ReferenceEquals(x, row)).Where(x => x.Seed.Length == 0)) { other.Seed = NewDrawSeed(); }
        row.Seed = NewDrawSeed();
        _keepDrawSeeds = true;
        // The flag only tells PrepareDrawAsync that this block redraw has already asked; it never outlives this call.
        try { await PrepareDrawAsync(); }
        finally { _keepDrawSeeds = false; }
    }

    private string NewDrawSeed() => workspace.Environment.NewDrawSeed();

    private StartOrderSetup ReadDrawSetup(bool newSeeds)
    {
        var blocks = new List<StartBlock>();
        foreach (var row in DrawBlocks)
        {
            if (newSeeds || (DrawRun == 1 && row.Seed.Length == 0)) { row.Seed = NewDrawSeed(); }
            blocks.Add(row.ToBlock());
        }
        return new(blocks);
    }

    private async Task PrepareFlexDrawAsync(CompetitionDetails competition, bool drawAllAgain)
    {
        var desk = await workspace.ReadCompetitorDeskAsync();
        if (desk.Revision != _drawDesk!.SeriesRevision) { throw new SeriesConflictException(); }
        var setup = ReadDrawSetup(drawAllAgain && DrawRun == 1);
        StartListPlan plan;
        if (DrawRun == 1)
        {
            plan = DrawPlanning.FirstRun(competition, desk, DrawFieldGender,
                new(15, 30, DrawFirstBib, SkippedBibsOrNull()), "", setup);
        }
        else
        {
            var source = _sourceRun ?? throw new DomainValidationException($"Draw Run {DrawRun - 1} before preparing Run {DrawRun}.");
            IReadOnlyList<RunFinish> results = [];
            if (_sourceTiming is { Complete: true } timing) { results = timing.ToRunFinishes(); }
            else if (setup.UsesResults(DrawRun)) { results = DrawResults.Select(x => x.Read()).ToArray(); }
            plan = ConfirmManualMoves(DrawPlanning.LaterRun(source, DrawRevision, results, DrawReverseCount, setup));
        }
        await workspace.SaveStartListAsync(new(plan, _drawDesk.SeriesRevision, Operator,
            DrawPlanning.Reason(DrawRun, DrawRevision), Clock.GetUtcNow(), plan.SourceResults.Count > 0 ? _sourceTimingVersion : null), Command());
        await LoadDrawAsync();
        SetStatus("Start list saved.");
    }
}
