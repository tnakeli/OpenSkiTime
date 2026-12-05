using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace OpenSkiTime.Desktop;

public sealed partial class PdfFactoryView : UserControl
{
    public PdfFactoryView()
    {
        InitializeComponent();
        // The view stays loaded while hidden. Each visit starts in the logical report order; a sort is for the visit only.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty || e.NewValue is not true) { return; }
            GridColumnFilters.ResetSort(PdfReportGrid);
            GridColumnFilters.ResetSort(CustomPdfGrid);
        };
    }
    private async void AddCustomPdf_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || !vm.CanChooseCustomPdf() || TopLevel.GetTopLevel(this) is not { } top) { return; }
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Choose a PDF to embed", AllowMultiple = false, FileTypeFilter = [new("PDF") { Patterns = ["*.pdf"] }] });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) { await vm.AddCustomPdfAsync(path); }
    }
    private async void ReplaceCustomPdf_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || (sender as Control)?.DataContext is not CustomPdfRow row || TopLevel.GetTopLevel(this) is not { } top) { return; }
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Choose the replacement PDF", AllowMultiple = false, FileTypeFilter = [new("PDF") { Patterns = ["*.pdf"] }] });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) { await vm.ReplaceCustomPdfAsync(row, path); }
    }
    private async void ChooseBackground_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || TopLevel.GetTopLevel(this) is not { } top) { return; }
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Choose A4 PDF background", AllowMultiple = false, FileTypeFilter = [new("PDF") { Patterns = ["*.pdf"] }] });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) { await vm.SetPdfTemplateAsync(path); }
    }
}
