using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;

namespace OpenSkiTime.Desktop;

/// <summary>
/// Gives a grid's scroll bars space of their own. Avalonia lays the rows under the bars, which suits its thin bars; a bar of
/// full width would hide the last column and the last row even when scrolled to the end.
/// </summary>
public static class GridScrollBars
{
    public static readonly AttachedProperty<bool> OwnSpaceProperty =
        AvaloniaProperty.RegisterAttached<DataGrid, bool>("OwnSpace", typeof(GridScrollBars));

    static GridScrollBars()
    {
        OwnSpaceProperty.Changed.AddClassHandler<DataGrid>((grid, change) =>
        {
            grid.TemplateApplied -= OnTemplateApplied;
            if (change.GetNewValue<bool>()) { grid.TemplateApplied += OnTemplateApplied; }
        });
    }

    public static bool GetOwnSpace(DataGrid grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        return grid.GetValue(OwnSpaceProperty);
    }
    public static void SetOwnSpace(DataGrid grid, bool value)
    {
        ArgumentNullException.ThrowIfNull(grid);
        grid.SetValue(OwnSpaceProperty, value);
    }

    private static void OnTemplateApplied(object? sender, TemplateAppliedEventArgs e)
    {
        if (sender is not DataGrid grid || e.NameScope.Find<ScrollBar>("PART_VerticalScrollbar") is not { } bar
            || e.NameScope.Find<DataGridRowsPresenter>("PART_RowsPresenter") is not { } rows
            || e.NameScope.Find<DataGridColumnHeadersPresenter>("PART_ColumnHeadersPresenter") is not { } headers) { return; }
        // The template is a grid of header and rows by cells and bar. DataGrid reads these spans to know whether its bars
        // cover the cells or take space from them; the headers also size the filling columns.
        Grid.SetRowSpan(rows, 1);
        Grid.SetColumnSpan(rows, 2);
        Grid.SetColumnSpan(headers, 1);
        // The grid decides on its bars after it has measured the columns. Once the vertical bar has come or gone, the filling
        // columns have a new width, so the bars are decided again: no horizontal bar for the width the vertical one took.
        bar.PropertyChanged += (_, change) =>
        {
            if (change.Property == Visual.IsVisibleProperty) { Dispatcher.UIThread.Post(grid.InvalidateMeasure, DispatcherPriority.Loaded); }
        };
    }
}
