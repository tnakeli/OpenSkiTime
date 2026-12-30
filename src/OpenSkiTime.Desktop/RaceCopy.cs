using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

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
    public string OtherFileLabel { get; init; } = "Other event file…";
    public bool ChoosesRace { get; }
    public ObservableCollection<CopySourceRace> Races { get; } = [];
    public ObservableCollection<CopyField> Changes { get; } = [];
    [ObservableProperty] private CopySourceRace? _selectedRace;
    [ObservableProperty] private string _sourceText = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private bool _canApply;
    public SeriesCopySource? Source => _source;

    [RelayCommand] private Task UseOpenSeriesAsync() => LoadAsync(useOpenSeries: true);

    [RelayCommand] private Task ChooseOtherFileAsync() => LoadAsync(useOpenSeries: false);

    private async Task LoadAsync(bool useOpenSeries)
    {
        if (IsBusy) { return; }
        IsBusy = true;
        try
        {
            var path = useOpenSeries ? null : await _chooseFile();
            if (!useOpenSeries && path is null) { return; }
            CanApply = false;
            Status = "Reading…";
            var source = path is null ? await _openSeries() : await _otherFile(path);
            var label = path is null ? "This event file" : Path.GetFileName(path);
            _source = source;
            SourceText = $"{label} · {source.SeriesName}";
            Races.Clear();
            var sameFile = string.Equals(source.FilePath, OpenFilePath, StringComparison.OrdinalIgnoreCase);
            foreach (var race in source.Races.Where(x => !sameFile || x.Competition.Id != _targetId)) { Races.Add(race); }
            SelectedRace = null;
            if (ChoosesRace) { SelectedRace = Races.FirstOrDefault(); }
            Refresh();
        }
        catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            _source = null;
            SourceText = "";
            Races.Clear();
            SelectedRace = null;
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
