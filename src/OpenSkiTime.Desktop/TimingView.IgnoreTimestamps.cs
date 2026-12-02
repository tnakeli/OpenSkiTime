using Avalonia.Controls;
using Avalonia.Input;

namespace OpenSkiTime.Desktop;

public sealed partial class TimingView
{
    private static readonly KeyGesture IgnoreTimestampGesture = KeyGesture.Parse("Ctrl+Delete");
    internal IgnoreTimestampsDialog? TimestampIgnoreDialog { get; private set; }

    private static TimingTimestampCell[]? UnassignedSelection(DataGrid grid)
    {
        var cells = new List<TimingTimestampCell>();
        foreach (var item in grid.SelectedItems)
        {
            if (item is not TimingTimestampRow { Bib: null } row
                || row.Cells.OfType<TimingTimestampCell>().ToArray() is not [var cell]
                || cell.Review.State != "Unassigned") { return null; }
            cells.Add(cell);
        }
        return cells.Count == 0 ? null : cells.ToArray();
    }

    private static TimingTimestampCell? IgnoredSelection(DataGrid grid)
    {
        if (grid.SelectedItems.Count != 1 || grid.SelectedItems[0] is not TimingTimestampRow row) { return null; }
        return row.Cells.OfType<TimingTimestampCell>().SingleOrDefault(x =>
            x.Review.Ignored && x.AssignmentAudit?.BatchId is not null);
    }

    private void AddTimestampActions(ContextMenu menu, DataGrid grid)
    {
        var ignore = new MenuItem { Header = "Ignore selected timestamps…", InputGesture = IgnoreTimestampGesture };
        var undo = new MenuItem { Header = "Undo timestamp ignore" };
        ignore.Click += (_, _) => BeginIgnoreTimestamps(grid);
        undo.Click += async (_, _) =>
        {
            if (_viewModel is { } vm && IgnoredSelection(grid) is { } cell)
            { await vm.UndoTimestampIgnoreAsync(cell); }
            grid.Focus();
        };
        menu.Opened += (_, _) =>
        {
            RebuildManualTimestampItems(menu);
            ignore.IsEnabled = UnassignedSelection(grid) is not null;
            undo.IsEnabled = IgnoredSelection(grid) is not null;
        };
        menu.Items.Add(ignore);
        menu.Items.Add(undo);
    }

    private async void BeginIgnoreTimestamps(DataGrid grid)
    {
        if (_viewModel is not { } vm || TimestampIgnoreDialog is not null
            || TopLevel.GetTopLevel(this) is not Window owner) { return; }
        if (UnassignedSelection(grid) is not { } cells)
        {
            vm.RefuseTimestampIgnore();
            return;
        }

        var commit = vm.PrepareTimestampIgnore(cells);
        var dialog = new IgnoreTimestampsDialog(cells, vm.TimingOperator);
        TimestampIgnoreDialog = dialog;
        try
        {
            if (await dialog.ShowDialog<(string Operator, string Reason)?>(owner) is { } confirmation)
            { await commit(confirmation.Operator, confirmation.Reason); }
            else { vm.CancelTimestampIgnore(); }
        }
        finally
        {
            TimestampIgnoreDialog = null;
            grid.Focus();
        }
    }
}
