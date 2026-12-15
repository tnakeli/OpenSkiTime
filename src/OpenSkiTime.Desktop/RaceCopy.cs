using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

/// <summary>One value a copy would change: shown in the preview, applied only when the operator accepts the preview.</summary>
public sealed record CopyField(string Field, string Current, string New, Action Apply);

/// <summary>
/// The fields a copy from another race changes in the editors of this race. Only values that differ are listed; a run
/// the source race does not have is left as it is. Applying writes the editors, which save as usual (race information
/// saves automatically; competition details on Save competition).
/// </summary>
public static class RaceCopy
{
    public static string Person(FisPerson person)
    {
        ArgumentNullException.ThrowIfNull(person);
        var name = $"{person.LastName} {person.FirstName}".Trim();
        return person.Nation.Length == 0 ? name : $"{name} ({person.Nation})".Trim();
    }

    private static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static string Forerunners(IEnumerable<RaceForerunner> runners)
        => string.Join("; ", runners.Select(x => (x.Letter + " " + Person(x.Person)).Trim()));

    private static void SetPerson(RacePersonEditor editor, FisPerson person)
    { editor.LastName = person.LastName; editor.FirstName = person.FirstName; editor.Nation = person.Nation; }

    // Jury (all functions but the technical delegate, which belongs to the competition details), course setters and
    // forerunners per run.
    public static IReadOnlyList<CopyField> Organization(RaceInformation source, IReadOnlyList<RacePersonEditor> jury, IReadOnlyList<RaceRunEditor> runs)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(jury); ArgumentNullException.ThrowIfNull(runs);
        var fields = new List<CopyField>();
        foreach (var member in jury)
        {
            var person = source.Jury.FirstOrDefault(x => x.Function == member.Function)?.Person ?? new("", "", "");
            fields.Add(new(member.Label, Person(member.Values), Person(person), () => SetPerson(member, person)));
        }
        foreach (var run in runs)
        {
            if (source.Runs.FirstOrDefault(x => x.Number == run.Number) is not { } from) { continue; }
            fields.Add(new($"Run {run.Number} course setter", Person(run.Setter.Values), Person(from.CourseSetter), () => SetPerson(run.Setter, from.CourseSetter)));
            var runners = from.Forerunners ?? [];
            fields.Add(new($"Run {run.Number} forerunners", Forerunners(run.Forerunners.Select(x => x.Values)), Forerunners(runners), () =>
            {
                run.SelectedForerunner = null;
                run.Forerunners.Clear();
                foreach (var runner in runners)
                {
                    run.Forerunners.Add(new() { Letter = runner.Letter, LastName = runner.Person.LastName,
                        FirstName = runner.Person.FirstName, Nation = runner.Person.Nation });
                }
            }));
        }
        return fields.Where(x => x.Current != x.New).ToArray();
    }

    // Course, gates and start time per run.
    public static IReadOnlyList<CopyField> Runs(RaceInformation source, IReadOnlyList<RaceRunEditor> runs)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(runs);
        var fields = new List<CopyField>();
        foreach (var run in runs)
        {
            if (source.Runs.FirstOrDefault(x => x.Number == run.Number) is not { } from) { continue; }
            void Add(string label, string current, string value, Action<string> set) => fields.Add(new($"Run {run.Number} {label}", current, value, () => set(value)));
            Add("start time", run.StartTime, from.StartTime, x => run.StartTime = x);
            Add("gates", run.Gates, Number(from.Gates), x => run.Gates = x);
            Add("turning gates", run.TurningGates, Number(from.TurningGates), x => run.TurningGates = x);
            Add("course", run.Course, from.Course, x => run.Course = x);
            Add("homologation", run.Homologation, from.Homologation, x => run.Homologation = x);
            Add("start altitude", run.StartAltitude, Number(from.StartAltitude), x => run.StartAltitude = x);
            Add("finish altitude", run.FinishAltitude, Number(from.FinishAltitude), x => run.FinishAltitude = x);
            Add("vertical drop", run.Drop, Number(from.Drop), x => run.Drop = x);
            Add("course length", run.Length, Number(from.Length), x => run.Length = x);
        }
        return fields.Where(x => x.Current.Trim() != x.New).ToArray();
    }

    public static string Rule(CategoryRuleValues rule)
    {
        ArgumentNullException.ThrowIfNull(rule);
        return $"{rule.BirthYearMin.ToString(CultureInfo.InvariantCulture)}–{rule.BirthYearMax.ToString(CultureInfo.InvariantCulture)}"
            + (rule.Gender is { } gender ? " · " + gender : "");
    }

    // Category rules are replaced as a whole; the preview lists each category as it is and as it will be.
    public static IReadOnlyList<CopyField> CategoryRules(IReadOnlyList<CategoryRuleValues> source, IReadOnlyList<CategoryRuleValues> current)
    {
        ArgumentNullException.ThrowIfNull(source); ArgumentNullException.ThrowIfNull(current);
        if (source.SequenceEqual(current)) { return []; }
        // The position shows the display order, so a reorder alone is visible in the preview too.
        static string Entry(IReadOnlyList<CategoryRuleValues> rules, string label)
        {
            var index = rules.ToList().FindIndex(x => x.Label == label);
            return index < 0 ? "" : $"{(index + 1).ToString(CultureInfo.InvariantCulture)}. {Rule(rules[index])}";
        }
        var labels = source.Select(x => x.Label).Concat(current.Select(x => x.Label)).Distinct(StringComparer.Ordinal);
        return labels.Select(label => new CopyField(label, Entry(current, label), Entry(source, label), () => { })).ToArray();
    }
}

/// <summary>
/// The Copy from dialog: choose the source (a race of this event file or of another one, or another file's category
/// rules), review the values that change, then apply. Nothing changes before Apply.
/// </summary>
public sealed partial class CopyFromViewModel : ObservableObject
{
    private readonly Func<Task<SeriesCopySource>> _openSeries;
    private readonly Func<string, Task<SeriesCopySource>> _otherFile;
    private readonly Func<Task<string?>> _chooseFile;
    private readonly Func<SeriesCopySource, CopySourceRace?, IReadOnlyList<CopyField>> _preview;
    private readonly Guid? _targetId;
    private SeriesCopySource? _source;

    public CopyFromViewModel(string title, bool choosesRace, Guid? targetId, Func<Task<SeriesCopySource>> openSeries,
        Func<string, Task<SeriesCopySource>> otherFile, Func<Task<string?>> chooseFile,
        Func<SeriesCopySource, CopySourceRace?, IReadOnlyList<CopyField>> preview)
    {
        Title = title; ChoosesRace = choosesRace; _targetId = targetId;
        _openSeries = openSeries; _otherFile = otherFile; _chooseFile = chooseFile; _preview = preview;
    }

    public string Title { get; }
    public bool ChoosesRace { get; }
    public ObservableCollection<CopySourceRace> Races { get; } = [];
    public ObservableCollection<CopyField> Changes { get; } = [];
    [ObservableProperty] private CopySourceRace? _selectedRace;
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canApply;
    public SeriesCopySource? Source => _source;

    [RelayCommand] private Task UseOpenSeriesAsync() => LoadAsync(_openSeries, "This event file");

    [RelayCommand]
    private async Task ChooseOtherFileAsync()
    {
        if (await _chooseFile() is not { } path) { return; }
        await LoadAsync(() => _otherFile(path), Path.GetFileName(path));
    }

    private async Task LoadAsync(Func<Task<SeriesCopySource>> read, string label)
    {
        if (IsBusy) { return; }
        IsBusy = true;
        try
        {
            Status = "Reading…";
            var source = await read();
            _source = source;
            SourceText = $"{label} · {source.SeriesName}";
            Races.Clear();
            var sameFile = string.Equals(source.FilePath, OpenFilePath, StringComparison.OrdinalIgnoreCase);
            foreach (var race in source.Races.Where(x => !sameFile || x.Competition.Id != _targetId)) { Races.Add(race); }
            SelectedRace = null;
            if (ChoosesRace) { SelectedRace = Races.FirstOrDefault(); }
            Refresh();
        }
        catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or IOException or UnauthorizedAccessException)
        {
            Status = ex.Message;
            Changes.Clear(); CanApply = false;
        }
        finally { IsBusy = false; }
    }

    /// <summary>The open event file, so its own race is not offered as a source.</summary>
    public string? OpenFilePath { get; init; }

    partial void OnSelectedRaceChanged(CopySourceRace? value) => Refresh();

    private void Refresh()
    {
        Changes.Clear();
        if (_source is null || (ChoosesRace && SelectedRace is null))
        {
            CanApply = false;
            Status = _source is null ? "" : Races.Count == 0 ? "The event file has no other race." : "Choose a race.";
            return;
        }
        foreach (var field in _preview(_source, SelectedRace)) { Changes.Add(field); }
        CanApply = Changes.Count > 0;
        Status = Changes.Count == 0 ? "Nothing to change: the values are already the same."
            : $"{Changes.Count} value{(Changes.Count == 1 ? "" : "s")} will be replaced.";
    }

    public void Apply()
    {
        foreach (var field in Changes) { field.Apply(); }
    }
}
