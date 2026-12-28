using CommunityToolkit.Mvvm.ComponentModel;
using OpenSkiTime.Application;
using OpenSkiTime.Domain;

namespace OpenSkiTime.Desktop;

public sealed partial class WindowViewModel(DesktopViewModels views, SeriesWorkspace workspace,
    IFileDialogs dialogs, TimeProvider? timeProvider, AutomaticBackupPreferencesStore? backupPreferencesStore)
    : WorkspaceViewModel(views)
{
    // The time that is saved or published with a change.
    internal TimeProvider Clock => timeProvider ?? workspace.Environment.Clock;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    private string _fileLabel = "No series file open";
    partial void OnFileLabelChanged(string value) => Views.AuditTrail.ResetForNewFile();

    public string ProductLabel { get; } = ProductInfo.DisplayName + " · " + ProductInfo.FisRulesLabel;
    public string ProductVersionLabel { get; } = ProductInfo.Version + " · " + ProductInfo.FisRulesLabel;
    public string ProductInfoName { get; } = ProductInfo.Name;
    public string ProductInfoVersionLine { get; } = "Version " + ProductInfo.Version + " · Implements " + ProductInfo.FisRulesLabel + " (FIS season " + ProductInfo.FisRulesSeason + ")";
    public string WindowTitle => FileLabel == "No series file open" ? ProductLabel : FileLabel + " — " + ProductLabel;
    internal static string CompetitionCodexLabel(CompetitionValues competition)
        => competition.RaceType == RaceType.Fis ? $" · Codex {competition.FisCode ?? "—"}" : "";
    [ObservableProperty] private string _statusMessage = "Create a series file or open an existing one.";
    [ObservableProperty] private bool _isError;

    internal async Task GuardAsync(Func<Task> action)
    {
        Views.Edits.ActiveOperations++;
        Views.Edits.PublishOpenEdits();
        try { await action(); }
        catch (Exception ex) when (ex is DomainValidationException or SeriesFileException or SeriesConflictException)
        {
            SetStatus(ex.Message, error: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus("The operation failed. Your edits remain on screen; check the file and try again.", error: true);
        }
        finally { Views.Edits.ActiveOperations--; Views.Edits.PublishOpenEdits(); }
    }

    internal void SetStatus(string text, bool error = false)
    {
        StatusMessage = text;
        IsError = error;
    }
}
