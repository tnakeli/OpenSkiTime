using Avalonia.Controls;
using Avalonia.Platform.Storage;
using OpenSkiTime.Application;

namespace OpenSkiTime.Desktop;

public interface IFileDialogs
{
    Task<string?> ChooseNewAsync(string suggestedName);
    Task<string?> ChooseOpenAsync();
    Task<string?> ChooseBackupAsync(string suggestedName);
    Task<string?> ChooseBackupFolderAsync() => Task.FromResult<string?>(null);
    Task<bool> ConfirmRemoveAsync(string competitionName);
    Task<bool> ConfirmDiscardChangesAsync(int changeCount);
    Task<string?> ChooseStartListExportAsync(string suggestedName, bool print);
    Task<string?> ChooseResultXmlExportAsync(string suggestedName);
    Task<string?> ChoosePdfExportAsync(string title, string suggestedName);
    Task<string?> ChooseDebugBundleAsync() => Task.FromResult<string?>(null);
    Task<string?> ChooseSkiAlpProFileAsync() => Task.FromResult<string?>(null);
    /// <summary>Confirms that a file of an earlier version is upgraded before it is opened.</summary>
    Task<bool> ConfirmUpgradeAsync(string fileName) => Task.FromResult(true);
    Task<bool> ConfirmRedrawAsync() => Task.FromResult(true);
    Task<bool> ConfirmRedrawBlockAsync() => Task.FromResult(true);
    Task<bool> ConfirmReplaceCategoryPresetAsync(string name) => Task.FromResult(false);
    Task<bool> ConfirmReplaceCategoryRulesFileAsync(string name) => Task.FromResult(false);
    Task<string?> ChooseCategoryRulesSaveAsync(string suggestedName) => Task.FromResult<string?>(null);
    Task<string?> ChooseCategoryRulesOpenAsync() => Task.FromResult<string?>(null);
    Task<bool> ReviewCategoryRulesAsync(CopyFromViewModel preview) => Task.FromResult(false);
    Task<bool> ConfirmReturnToStartAsync(string racer) => Task.FromResult(false);
    /// <summary>Confirms leaving Timing (or closing) while racers are on course.</summary>
    Task<bool> ConfirmLeaveTimingAsync(string warning) => Task.FromResult(true);
}

public sealed class AvaloniaFileDialogs(Window owner) : IFileDialogs
{
    public async Task<string?> ChooseBackupFolderAsync()
    {
        var folders = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        { Title = "Choose automatic backup folder", AllowMultiple = false });
        return folders.Count == 0 ? null : folders[0].TryGetLocalPath()
            ?? throw new IOException("Choose a local folder.");
    }

    public async Task<string?> ChooseDebugBundleAsync()
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save debug bundle", SuggestedFileName = "debug-bundle.zip", DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType("Support ZIP") { Patterns = ["*.zip"] }]
        });
        return file is null ? null : file.TryGetLocalPath()
            ?? throw new IOException("The selected destination is not a local file. Choose a local folder.");
    }

    public async Task<string?> ChooseSkiAlpProFileAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Ski-Alp-Pro event (test use only)", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Ski-Alp-Pro event") { Patterns = ["*.scdb"] }],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath()
            ?? throw new IOException("The selected file is not a local file. Copy it to a local folder first.");
    }

    private static readonly FilePickerFileType s_seriesType = new("OpenSkiTime event series")
    {
        Patterns = ["*.ost"],
    };

    public async Task<string?> ChooseNewAsync(string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Create event series file", SuggestedFileName = suggestedName + ".ost",
            DefaultExtension = "ost", FileTypeChoices = [s_seriesType],
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> ChooseOpenAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open event series file", AllowMultiple = false,
            FileTypeFilter = [s_seriesType],
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath();
    }

    public async Task<string?> ChooseBackupAsync(string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save portable backup", SuggestedFileName = suggestedName + "-backup.ost",
            DefaultExtension = "ost", FileTypeChoices = [s_seriesType],
        });
        return file?.TryGetLocalPath();
    }

    public Task<bool> ConfirmRemoveAsync(string competitionName)
        => ConfirmAsync("Remove competition", $"Remove competition '{competitionName}' from this series?",
            "Remove", "Cancel");

    public Task<bool> ConfirmReplaceCategoryPresetAsync(string name)
        => ConfirmAsync("Replace saved category set", $"Replace '{name}' on this computer with the current event's rules?",
            "Replace", "Cancel");

    private static readonly FilePickerFileType s_rulesType = new("OpenSkiTime category rules")
    { Patterns = ["*" + CategoryRuleFile.Extension] };

    public Task<bool> ConfirmReplaceCategoryRulesFileAsync(string name)
        => ConfirmAsync("Replace category rules file", $"Replace '{name}' with the current event's rules?",
            "Replace", "Cancel");

    public async Task<string?> ChooseCategoryRulesSaveAsync(string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            // Confirm the specific file contents after the picker returns.
            Title = "Save category rules", SuggestedFileName = suggestedName, ShowOverwritePrompt = false,
            DefaultExtension = CategoryRuleFile.Extension[1..], FileTypeChoices = [s_rulesType]
        });
        return file is null ? null : file.TryGetLocalPath() ?? throw new IOException("Choose a local file.");
    }

    public async Task<string?> ChooseCategoryRulesOpenAsync()
    {
        var files = await owner.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Load category rules", AllowMultiple = false, FileTypeFilter = [s_rulesType]
        });
        return files.Count == 0 ? null : files[0].TryGetLocalPath() ?? throw new IOException("Choose a local file.");
    }

    public Task<bool> ReviewCategoryRulesAsync(CopyFromViewModel preview) => new CopyFromDialog(preview).ShowDialog<bool>(owner);

    public async Task<string?> ChooseStartListExportAsync(string suggestedName, bool print)
    {
        var extension = print ? "html" : "tsv";
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = print ? "Save printable start list (open in a browser to print)" : "Export start list",
            SuggestedFileName = suggestedName + "." + extension, DefaultExtension = extension,
            FileTypeChoices = [new FilePickerFileType(print ? "Printable HTML" : "Tab-separated values") { Patterns = ["*." + extension] }],
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> ChooseResultXmlExportAsync(string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save FIS Alpine results XML", SuggestedFileName = suggestedName,
            DefaultExtension = "xml", FileTypeChoices = [new FilePickerFileType("FIS results XML") { Patterns = ["*.xml"] }],
        });
        return file?.TryGetLocalPath();
    }

    public async Task<string?> ChoosePdfExportAsync(string title, string suggestedName)
    {
        var file = await owner.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title, SuggestedFileName = suggestedName,
            DefaultExtension = "pdf", FileTypeChoices = [new FilePickerFileType("PDF") { Patterns = ["*.pdf"] }],
        });
        return file?.TryGetLocalPath();
    }

    public Task<bool> ConfirmDiscardChangesAsync(int changeCount)
        => ConfirmAsync("Discard all changes",
            $"Discard all {changeCount} unsaved changes? This includes edits and pasted data made since the last save.",
            "Discard all", "Keep changes");

    public Task<bool> ConfirmUpgradeAsync(string fileName)
        => ConfirmAsync("Upgrade event series",
            $"'{fileName}' was saved by an earlier version of OpenSkiTime, which cannot open it after the upgrade. "
            + "A copy of the file is saved next to it first. Close the file in all other OpenSkiTime windows before you continue.",
            "Upgrade and open", "Cancel");

    public Task<bool> ConfirmRedrawAsync()
        => ConfirmAsync("Draw again",
            "Draw again replaces the saved Run 1 start list with a new draw. Bibs and the start order will change, "
            + "and all recorded moves and bib changes are lost.",
            "Draw again", "Keep start list");

    public Task<bool> ConfirmRedrawBlockAsync()
        => ConfirmAsync("Draw block again",
            "Draw block again replaces the selected block with a new draw. Bibs and the start order of that block will change, "
            + "and all recorded moves and bib changes are lost.",
            "Draw block again", "Keep start list");

    public Task<bool> ConfirmReturnToStartAsync(string racer)
        => ConfirmAsync("Return to start",
            $"Return {racer} for a new attempt? The recorded start, split, finish and result times for this run will be cleared. Raw captured impulses and correction history will remain in the journal and audit.",
            "Return to start", "Cancel");

    public Task<bool> ConfirmLeaveTimingAsync(string warning)
        => ConfirmAsync("Racers on course", warning + " Are you sure?", "Leave Timing", "Stay in Timing");

    private async Task<bool> ConfirmAsync(string title, string message, string actionLabel, string cancelLabel)
    {
        var prompt = new Window
        {
            Title = title, Width = 440, Height = 200,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };
        var action = new Button { Content = actionLabel, Classes = { "dangerAction" } };
        var cancel = new Button { Content = cancelLabel, Classes = { "secondaryAction" } };
        action.Click += (_, _) => prompt.Close(true);
        cancel.Click += (_, _) => prompt.Close(false);
        prompt.Content = new StackPanel
        {
            Margin = new Avalonia.Thickness(18), Spacing = 16,
            Children =
            {
                new TextBlock { Text = message, TextWrapping = Avalonia.Media.TextWrapping.Wrap },
                new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 8,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Children = { cancel, action } },
            },
        };
        return await prompt.ShowDialog<bool>(owner);
    }
}
