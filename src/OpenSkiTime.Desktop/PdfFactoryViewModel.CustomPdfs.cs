using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;

namespace OpenSkiTime.Desktop;

/// <summary>A scope the operator can give a custom PDF: the whole series or one competition.</summary>
public sealed record CustomPdfScopeChoice(string Label, CustomPdfScope Scope, Guid? CompetitionId);

public sealed class CustomPdfRow : ObservableObject
{
    public CustomPdfInfo Info { get; }
    public string Title => Info.Title;
    public string ScopeLabel { get; }
    public string FileLabel => Info.OriginalFileName;
    public string SizeLabel => CustomPdfRules.DescribeSize(Info.Length);
    public long Bytes => Info.Length;
    public IAsyncRelayCommand RenameCommand { get; }
    public IRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand RemoveCommand { get; }
    public IAsyncRelayCommand ToggleLiveCommand { get; }
    private string _pendingTitle;
    /// <summary>The title as typed in the grid; Rename saves it.</summary>
    public string PendingTitle { get => _pendingTitle; set => SetProperty(ref _pendingTitle, value); }
    private bool _live;
    public bool Live { get => _live; internal set => SetProperty(ref _live, value); }
    internal void RefreshLiveCheckBox() => OnPropertyChanged(nameof(Live));
    private string _liveStatus = "";
    public string LiveStatus { get => _liveStatus; internal set => SetProperty(ref _liveStatus, value); }
    private bool _confirmingRemove;
    /// <summary>The first Remove only asks for confirmation; the next one removes the PDF.</summary>
    public bool ConfirmingRemove { get => _confirmingRemove; internal set { if (SetProperty(ref _confirmingRemove, value)) { OnPropertyChanged(nameof(RemoveLabel)); } } }
    public string RemoveLabel => ConfirmingRemove ? "Confirm remove" : "Remove";
    public CustomPdfRow(CustomPdfInfo info, string scopeLabel, Func<CustomPdfRow, Task> rename, Action<CustomPdfRow> open,
        Func<CustomPdfRow, Task> remove, Func<CustomPdfRow, Task> toggleLive)
    {
        ArgumentNullException.ThrowIfNull(info);
        Info = info;
        ScopeLabel = scopeLabel;
        _pendingTitle = info.Title;
        _live = info.Live;
        RenameCommand = new AsyncRelayCommand(() => rename(this));
        OpenCommand = new RelayCommand(() => open(this));
        RemoveCommand = new AsyncRelayCommand(() => remove(this));
        ToggleLiveCommand = new AsyncRelayCommand(() => toggleLive(this));
    }
}

public sealed partial class PdfFactoryViewModel
{
    private readonly CustomPdfStaging _customPdfStaging = new();
    private string? _customPdfFile;
    public ObservableCollection<CustomPdfRow> CustomPdfs { get; } = [];
    public ObservableCollection<CustomPdfScopeChoice> CustomPdfScopes { get; } = [];
    [ObservableProperty] private string _customPdfTitle = "";
    [ObservableProperty] private CustomPdfScopeChoice? _selectedCustomPdfScope;
    [ObservableProperty] private string _customPdfNotice = "";

    internal bool HasPdfEdits => CurrentPdfProfile() != _pdfProfile || CustomPdfTitle.Length != 0 ||
        CustomPdfs.Any(row => row.PendingTitle != row.Title || row.ConfirmingRemove);

    private void CustomPdfRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(CustomPdfRow.PendingTitle) or nameof(CustomPdfRow.ConfirmingRemove))
        { Views.Edits.PublishOpenEdits(); }
    }

    private void ClearCustomPdfRows()
    {
        foreach (var row in CustomPdfs) { row.PropertyChanged -= CustomPdfRowChanged; }
        CustomPdfs.Clear();
    }

    /// <summary>Forgets everything shown for the previous series file, so no stale row or notice can act on another file.</summary>
    internal void ClearCustomPdfs()
    {
        _customPdfFile = null;
        ClearCustomPdfRows();
        CustomPdfScopes.Clear();
        SelectedCustomPdfScope = null;
        CustomPdfTitle = "";
        CustomPdfNotice = "";
    }

    private void RebuildCustomPdfs(PdfFactorySettings settings, string file)
    {
        if (_customPdfFile != file) { ClearCustomPdfs(); _customPdfFile = file; }
        var selectedBefore = SelectedCustomPdfScope;
        var choices = new List<CustomPdfScopeChoice> { new("Whole series", CustomPdfScope.Series, null) };
        choices.AddRange(Views.Series.Competitions.Select(x => new CustomPdfScopeChoice(x.Values.ShortLabel, CustomPdfScope.Competition, x.Id)));
        CustomPdfScopes.Clear();
        foreach (var choice in choices) { CustomPdfScopes.Add(choice); }
        SelectedCustomPdfScope = CustomPdfScopes.FirstOrDefault(x => x == selectedBefore) ?? CustomPdfScopes[0];
        ClearCustomPdfRows();
        foreach (var info in settings.CustomPdfs)
        {
            var label = info.Scope == CustomPdfScope.Series ? "Whole series"
                : Views.Series.Competitions.FirstOrDefault(x => x.Id == info.CompetitionId)?.Values.ShortLabel ?? "Unknown competition";
            var item = new CustomPdfRow(info, label, row => RenameCustomPdfAsync(file, row), row => OpenCustomPdf(file, row),
                row => RemoveCustomPdfAsync(file, row), row => ToggleCustomPdfLiveAsync(file, row));
            item.PropertyChanged += CustomPdfRowChanged;
            CustomPdfs.Add(item);
        }
        Views.Edits.PublishOpenEdits();
    }

    /// <summary>Checks the title before the file picker opens, so the operator does not choose a file first and lose it to a missing title.</summary>
    public bool CanChooseCustomPdf()
    {
        if (!workspace.IsOpen || IsPdfBusy) { return false; }
        try { CustomPdfRules.NormalizeTitle(CustomPdfTitle); }
        catch (DomainValidationException ex) { CustomPdfNotice = ex.Message; Views.Window.SetStatus(ex.Message, true); return false; }
        return true;
    }

    /// <summary>Embeds the chosen PDF with the entered title and scope. It stays unchecked for Live.</summary>
    public async Task AddCustomPdfAsync(string path)
    {
        var scope = SelectedCustomPdfScope ?? new CustomPdfScopeChoice("Whole series", CustomPdfScope.Series, null);
        var title = CustomPdfTitle;
        await RunCustomPdfAsync(async file =>
        {
            var (name, bytes) = await ReadCustomPdfFileAsync(path);
            var info = await Task.Run(() => workspace.AddCustomPdfForFileAsync(file, workspace.Environment.NewId(), title, scope.Scope, scope.CompetitionId,
                name, bytes, Views.Window.Clock.GetLocalNow(), Views.Timing.Command()));
            CustomPdfTitle = "";
            return $"Added \"{info.Title}\" ({CustomPdfRules.DescribeSize(info.Length)}). Tick Live to share it on the live pages.";
        });
    }

    public Task ReplaceCustomPdfAsync(CustomPdfRow row, string path)
    {
        ArgumentNullException.ThrowIfNull(row);
        return RunCustomPdfAsync(async file =>
        {
            var (name, bytes) = await ReadCustomPdfFileAsync(path);
            var info = await Task.Run(() => workspace.ReplaceCustomPdfForFileAsync(file, row.Info.Id, name, bytes, Views.Window.Clock.GetLocalNow(), Views.Timing.Command()));
            return $"Replaced the PDF of \"{info.Title}\".";
        });
    }

    private Task RenameCustomPdfAsync(string file, CustomPdfRow row)
        => RunCustomPdfAsync(async _ =>
        {
            var info = await Task.Run(() => workspace.RenameCustomPdfForFileAsync(file, row.Info.Id, row.PendingTitle, Views.Window.Clock.GetLocalNow(), Views.Timing.Command()));
            return $"Renamed to \"{info.Title}\".";
        }, file);

    private Task RemoveCustomPdfAsync(string file, CustomPdfRow row)
    {
        if (!row.ConfirmingRemove)
        {
            foreach (var other in CustomPdfs) { other.ConfirmingRemove = false; }
            row.ConfirmingRemove = true;
            CustomPdfNotice = $"Select Confirm remove to delete \"{row.Title}\" from this series file.";
            return Task.CompletedTask;
        }
        return RunCustomPdfAsync(async _ =>
        {
            await Task.Run(() => workspace.RemoveCustomPdfForFileAsync(file, row.Info.Id, Views.Timing.Command()));
            return $"Removed \"{row.Title}\".";
        }, file);
    }

    private async Task ToggleCustomPdfLiveAsync(string file, CustomPdfRow row)
    {
        if (IsPdfBusy) { row.RefreshLiveCheckBox(); return; }
        try
        {
            var selected = !row.Live;
            await Task.Run(() => workspace.SetPdfLiveForFileAsync(file, row.Info.ReportId, selected, row.Info.Sha256, Views.Timing.Command()));
            if (workspace.FilePath != file) { return; }
            row.Live = selected;
            UpdatePdfLiveStatuses(Views.Live.LivePanel?.State);
            InvalidateLivePdfInputs();
        }
        catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or SeriesConflictException
            or IOException or UnauthorizedAccessException)
        {
            row.RefreshLiveCheckBox();
            row.LiveStatus = ex is DomainValidationException ? ex.Message : "Could not save Live selection. Check the series file and retry.";
            Views.Window.SetStatus(row.LiveStatus, true);
            await RefreshPdfFactoryAsync();
        }
    }

    private void OpenCustomPdf(string file, CustomPdfRow row)
    {
        if (!workspace.IsOpen || workspace.FilePath != file) { return; }
        _ = DesktopFailures.ObserveAsync(OpenCustomPdfAsync(file, row));
    }
    private async Task OpenCustomPdfAsync(string file, CustomPdfRow row)
    {
        try
        {
            var path = await Task.Run(() => _customPdfStaging.StageForOpenAsync(row.Info, async () =>
                (await workspace.ReadCustomPdfForFileAsync(file, row.Info.Id)).Bytes));
            PdfOpener.Open(path);
        }
        catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or SeriesConflictException)
        { Views.Window.SetStatus(ex.Message, true); CustomPdfNotice = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            Trace.TraceError("Opening custom PDF failed: {0}", ex.GetType().Name);
            Views.Window.SetStatus("Could not open the PDF. Check that a default PDF reader is installed.", true);
        }
    }

    private static async Task<(string Name, byte[] Bytes)> ReadCustomPdfFileAsync(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) { throw new DomainValidationException("The PDF file was not found. Choose it again."); }
            if (info.Length > CustomPdfRules.MaxDocumentBytes)
            { throw new DomainValidationException("The PDF is larger than 10 MiB. Use a smaller PDF; live pages accept at most 10 MiB per document."); }
            return (info.Name, await File.ReadAllBytesAsync(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new DomainValidationException("The PDF file could not be read. Check that it is not open elsewhere and retry."); }
    }

    /// <summary>One custom PDF operation: serialized with other PDF operations, saved durably, reported in the status line.</summary>
    private async Task RunCustomPdfAsync(Func<string, Task<string>> operation, string? file = null)
    {
        if (!workspace.IsOpen || IsPdfBusy) { return; }
        file ??= workspace.FilePath!;
        IsPdfBusy = true;
        try
        {
            var message = await operation(file);
            InvalidateLivePdfInputs();
            CustomPdfNotice = message;
            Views.Window.SetStatus(message);
        }
        catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or SeriesConflictException)
        { CustomPdfNotice = ex.Message; Views.Window.SetStatus(ex.Message, true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError("Custom PDF operation failed: {0}", ex.GetType().Name);
            CustomPdfNotice = "The series file could not be updated. Check the file and retry.";
            Views.Window.SetStatus(CustomPdfNotice, true);
        }
        finally
        {
            try { await RefreshPdfFactoryAsync(); }
            finally { IsPdfBusy = false; }
        }
    }

    /// <summary>The live names no custom PDF may take: every file name a generated report can have.</summary>
    private static IEnumerable<string> GeneratedLiveNames() =>
        Enum.GetValues<PdfReportType>().SelectMany(type => new[] { type + ".pdf" }.Concat(Enumerable.Range(1, 9).Select(run => type + "-" + run + ".pdf")));

    /// <summary>The custom PDFs a competition's live pages offer when selected, with their unique live file names.</summary>
    internal static IReadOnlyList<(CustomPdfInfo Info, string FileName)> LiveCustomPdfs(PdfFactorySettings settings, Guid competitionId)
    {
        var offered = settings.CustomPdfs.Where(x => x.Live && CustomPdfRules.IsOfferedTo(x, competitionId)).ToArray();
        var names = CustomPdfRules.LiveNames(offered, GeneratedLiveNames());
        return [.. offered.Select(x => (x, names[x.Id]))];
    }

    /// <summary>
    /// Adds the custom PDFs selected for Live to a selection. <paramref name="stagedPath"/> returns the file the worker reads for a
    /// PDF, or null when it could not be prepared (the PDF is then listed with a status instead of being dropped silently).
    /// </summary>
    internal static LivePdfSelection AddCustomPdfs(LivePdfSelection selection, PdfFactorySettings settings, Func<CustomPdfInfo, string?> stagedPath)
    {
        ArgumentNullException.ThrowIfNull(selection);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(stagedPath);
        var custom = LiveCustomPdfs(settings, selection.CompetitionId).Select(x =>
        {
            var path = stagedPath(x.Info);
            if (path?.Length > LiveDocuments.MaxLocalPath) { path = null; }
            return new LivePdfSource(x.FileName, x.Info.Title, path, path is null ? null : x.Info.Sha256, x.Info.UpdatedAt, Embedded: true);
        });
        return selection with { Reports = [.. selection.Reports.Concat(custom).Take(LiveDocuments.MaxReportSelections)] };
    }
}
