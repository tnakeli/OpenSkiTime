using System.Collections.Specialized;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace OpenSkiTime.Desktop;

public sealed partial class PdfFactoryView : UserControl
{
    private INotifyCollectionChanged? _reports;
    private bool _groupRestoreQueued;

    public PdfFactoryView()
    {
        InitializeComponent();
        // The view stays loaded while hidden. Each visit starts in the logical report order; a sort is for the visit only.
        PropertyChanged += (_, e) =>
        {
            if (e.Property != IsVisibleProperty || e.NewValue is not true) { return; }
            GridColumnFilters.ResetSort(PdfReportGrid);
            GridColumnFilters.ResetSort(CustomPdfGrid);
            QueueGroupRestore();
        };
        // The report groups fold like the timing categories, and the view model remembers which ones the operator folded.
        // The grid opens every group it builds (another competition, a refresh, a sort or a filter), so the remembered state is
        // applied after each rebuild; only the operator's own toggles change what is remembered.
        PdfReportGrid.PropertyChanged += (_, e) =>
        {
            if (e.Property != DataGrid.ItemsSourceProperty) { return; }
            if (_reports is not null) { _reports.CollectionChanged -= OnReportsChanged; }
            _reports = e.NewValue as INotifyCollectionChanged;
            if (_reports is not null) { _reports.CollectionChanged += OnReportsChanged; }
            QueueGroupRestore();
        };
        // The expander (mouse, Space or Enter), a double click on the header and the arrow keys on a current header fold a group.
        PdfReportGrid.AddHandler(Button.ClickEvent, (_, e) => RememberGroup(e.Source), RoutingStrategies.Bubble, handledEventsToo: true);
        PdfReportGrid.AddHandler(PointerPressedEvent, (_, e) => { if (e.ClickCount == 2) { RememberGroup(e.Source); } },
            RoutingStrategies.Bubble, handledEventsToo: true);
        PdfReportGrid.AddHandler(KeyUpEvent, (_, _) =>
        {
            foreach (var header in GroupHeaders().Where(x => x.Classes.Contains(":current"))) { RememberGroup(header); }
        }, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private void OnReportsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueGroupRestore();

    private void QueueGroupRestore()
    {
        if (_groupRestoreQueued) { return; }
        _groupRestoreQueued = true;
        // After the grid has rebuilt and laid out its groups.
        Dispatcher.UIThread.Post(RestoreGroups, DispatcherPriority.Background);
    }

    /// <summary>Folds or opens every report group as the view model remembers it.</summary>
    internal void RestoreGroups()
    {
        _groupRestoreQueued = false;
        if (DataContext is not PdfFactoryViewModel vm || PdfReportGrid.CollectionView is not DataGridCollectionView { Groups: { } groups }) { return; }
        foreach (var group in groups.OfType<DataGridCollectionViewGroup>())
        {
            if (group.Key is not PdfReportGroup key) { continue; }
            var expanded = vm.IsPdfGroupExpanded(key);
            if (ShownExpanded(group) == expanded) { continue; }
            if (expanded) { PdfReportGrid.ExpandRowGroup(group, false); } else { PdfReportGrid.CollapseRowGroup(group, false); }
        }
    }

    private void RememberGroup(object? source)
    {
        if ((source as Visual)?.FindAncestorOfType<DataGridRowGroupHeader>(includeSelf: true) is not { } header) { return; }
        // Read the state the operator sees once the header has updated its expander.
        Dispatcher.UIThread.Post(() =>
        {
            if (DataContext is PdfFactoryViewModel vm && header.DataContext is DataGridCollectionViewGroup { Key: PdfReportGroup key }
                && Expander(header) is { IsChecked: { } expanded })
            { vm.RememberPdfGroupExpanded(key, expanded); }
        });
    }

    private IEnumerable<DataGridRowGroupHeader> GroupHeaders()
        => PdfReportGrid.GetVisualDescendants().OfType<DataGridRowGroupHeader>().Where(x => x.IsVisible);

    private static ToggleButton? Expander(DataGridRowGroupHeader header)
        => header.GetVisualDescendants().OfType<ToggleButton>().FirstOrDefault(x => x.Name == "PART_ExpanderButton");

    // The expander of a group's header on screen; null when the group has no header on screen.
    private bool? ShownExpanded(DataGridCollectionViewGroup group)
        => GroupHeaders().FirstOrDefault(x => ReferenceEquals(x.DataContext, group)) is { } header ? Expander(header)?.IsChecked : null;

    private async void AddCustomPdf_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PdfFactoryViewModel vm || !vm.CanChooseCustomPdf() || TopLevel.GetTopLevel(this) is not { } top) { return; }
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Choose a PDF to embed", AllowMultiple = false, FileTypeFilter = [new("PDF") { Patterns = ["*.pdf"] }] });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) { await vm.AddCustomPdfAsync(path); }
    }
    private async void ReplaceCustomPdf_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PdfFactoryViewModel vm || (sender as Control)?.DataContext is not CustomPdfRow row || TopLevel.GetTopLevel(this) is not { } top) { return; }
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Choose the replacement PDF", AllowMultiple = false, FileTypeFilter = [new("PDF") { Patterns = ["*.pdf"] }] });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) { await vm.ReplaceCustomPdfAsync(row, path); }
    }
    private async void ChooseBackground_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not PdfFactoryViewModel vm || TopLevel.GetTopLevel(this) is not { } top) { return; }
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        { Title = "Choose A4 PDF background", AllowMultiple = false, FileTypeFilter = [new("PDF") { Patterns = ["*.pdf"] }] });
        if (files.Count > 0 && files[0].TryGetLocalPath() is { } path) { await vm.SetPdfTemplateAsync(path); }
    }
}
