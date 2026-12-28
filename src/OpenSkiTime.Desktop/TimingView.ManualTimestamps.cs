using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace OpenSkiTime.Desktop;

// Manual time entry from the TIMESTAMPS grid: double-click a time cell, an INTERM header or the empty space below
// the rows (or press F2 in a time column) to type a missing time of day for that timing position.
public sealed partial class TimingView
{
    // Timing position (0 start, 1 finish, 2.. intermediates) of a TIMESTAMPS time cell, empty or not.
    public static readonly AttachedProperty<int?> TimestampChannelProperty =
        AvaloniaProperty.RegisterAttached<TimingView, Control, int?>("TimestampChannel");
    public static int? GetTimestampChannel(Control control)
    { ArgumentNullException.ThrowIfNull(control); return control.GetValue(TimestampChannelProperty); }
    public static void SetTimestampChannel(Control control, int? value)
    { ArgumentNullException.ThrowIfNull(control); control.SetValue(TimestampChannelProperty, value); }

    private TimingViewModel? _manualTimestampViewModel;

    // Grid cell index (0 start, 1–20 intermediates, 21 finish) to timing position.
    internal static int TimestampChannel(int cellIndex) => cellIndex == 0 ? 0 : cellIndex == 21 ? 1 : cellIndex + 1;

    private void ConfigureManualTimestamps()
    {
        var grid = this.FindControl<DataGrid>("TimestampsGrid")!;
        // Tunnel on the second press: column headers handle pointer presses themselves, so DoubleTapped would miss them.
        grid.AddHandler(PointerPressedEvent, BeginManualTimestampFromCell, RoutingStrategies.Tunnel);
        grid.AddHandler(KeyDownEvent, BeginManualTimestampFromKey, RoutingStrategies.Tunnel);
        // CaptureContextSelection handles row right-clicks first, so this must also see handled presses.
        grid.AddHandler(PointerPressedEvent, RememberContextTimestamp, RoutingStrategies.Tunnel, handledEventsToo: true);
        // A keyboard-opened menu (Shift+F10) must never reuse the target of an aborted right-click.
        grid.AddHandler(KeyDownEvent, ForgetContextTimestamp, RoutingStrategies.Tunnel, handledEventsToo: true);
        DataContextChanged += (_, _) => WatchManualTimestampEditor(DataContext as TimingViewModel);
    }

    private void WatchManualTimestampEditor(TimingViewModel? vm)
    {
        if (_manualTimestampViewModel is not null) { _manualTimestampViewModel.PropertyChanged -= OnManualTimestampEditorChanged; }
        _manualTimestampViewModel = vm;
        if (vm is not null) { vm.PropertyChanged += OnManualTimestampEditorChanged; }
    }

    private void OnManualTimestampEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TimingViewModel.ShowManualTimestampEditor) || sender is not TimingViewModel vm) { return; }
        // Typing starts immediately; closing returns focus to the grid the operator came from.
        Dispatcher.UIThread.Post(() =>
        {
            if (vm.ShowManualTimestampEditor)
            { FocusManualTimestampEditor(); }
            else { this.FindControl<DataGrid>("TimestampsGrid")!.Focus(); }
        }, DispatcherPriority.Input);
    }

    // Also refocuses when the editor is already open: switching position then raises no ShowManualTimestampEditor change.
    private void BeginManual(TimingViewModel vm, int channel, TimingTimestampCell? cell = null)
    {
        if (vm.BeginManualTimestamp(channel, cell)) { Dispatcher.UIThread.Post(FocusManualTimestampEditor, DispatcherPriority.Input); }
    }

    private void FocusManualTimestampEditor()
    {
        var box = this.FindControl<TextBox>("ManualTimestampTime")!;
        box.Focus(NavigationMethod.Tab);
        box.SelectAll();
    }

    private void BeginManualTimestampFromCell(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel is not { } vm || sender is not DataGrid grid || e.ClickCount != 2
            || !e.GetCurrentPoint(grid).Properties.IsLeftButtonPressed) { return; }
        var ancestors = Ancestry(e.Source).OfType<Control>().ToArray();
        if (ancestors.OfType<DataGridColumnHeader>().Any(header => ChannelOf(header.Content) is 0 or 1)) { return; }
        var cell = ancestors.FirstOrDefault(x => GetTimestampChannel(x) is not null);
        // Before the first timestamp there are no cells: the column under the pointer (header or empty space) decides.
        var channel = cell is not null ? GetTimestampChannel(cell) : ChannelAt(grid, e.GetPosition(grid).X);
        if (channel is null) { return; }
        e.Handled = true;
        BeginManual(vm, channel.Value, cell?.Tag as TimingTimestampCell);
    }

    private static int? ChannelAt(DataGrid grid, double x) => grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
        .Where(header => header.IsVisible && header.Bounds.Width > 0 && header.TranslatePoint(new Point(0, 0), grid) is { } origin
            && x >= origin.X && x < origin.X + header.Bounds.Width)
        .Select(header => ChannelOf(header.Content)).FirstOrDefault(channel => channel is not null);

    private static int? ChannelOf(object? header) => header switch
    {
        "START" => 0,
        "FINISH" => 1,
        string text when text.StartsWith("INTERM ", StringComparison.Ordinal)
            && int.TryParse(text.AsSpan("INTERM ".Length), out var number) => number + 1,
        _ => null
    };

    // Right-click target: the time cell (or column header) under the pointer, forgotten after the menu closed.
    private int? _contextChannel;
    private TimingTimestampCell? _contextCell;
    private readonly List<Control> _manualMenuItems = [];
    internal ContextMenu? ManualTimestampMenu { get; private set; }

    private void RememberContextTimestamp(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not DataGrid grid || !e.GetCurrentPoint(grid).Properties.IsRightButtonPressed) { return; }
        _contextChannel = null;
        _contextCell = null;
        var ancestors = Ancestry(e.Source).OfType<Control>().ToArray();
        var cell = ancestors.FirstOrDefault(x => GetTimestampChannel(x) is not null);
        _contextCell = cell?.Tag as TimingTimestampCell;
        _contextChannel = cell is not null ? GetTimestampChannel(cell)
            : ancestors.OfType<DataGridColumnHeader>().Select(header => ChannelOf(header.Content)).FirstOrDefault(c => c is not null);
    }

    private int[] ManualTimestampChannels() =>
        _viewModel is not { } vm ? [] : [0, .. vm.TimingCheckpoints.Select(n => n + 1), 1];

    // Rebuilt on every open: intermediates follow the competition. A right-click on a time cell or time column offers
    // only that position; elsewhere (empty area, competitor columns, keyboard) every position is listed.
    private void RebuildManualTimestampItems(ContextMenu menu)
    {
        foreach (var old in _manualMenuItems) { menu.Items.Remove(old); }
        _manualMenuItems.Clear();
        if (_viewModel is not { } vm) { return; }
        var all = ManualTimestampChannels();
        // Consume the right-click target now: the click handlers below keep their own copy.
        var contextChannel = _contextChannel;
        var contextCell = _contextCell;
        ForgetContextTimestamp();
        var channels = contextChannel is { } one && all.Contains(one) ? [one] : all;
        _manualMenuItems.Add(new Separator());
        foreach (var channel in channels)
        {
            var cell = contextChannel == channel ? contextCell : null;
            var item = new MenuItem { Header = $"Enter {TimingViewModel.TimingPositionLabel(channel)} time…" };
            item.Click += (_, _) => BeginManual(vm, channel, cell);
            _manualMenuItems.Add(item);
        }
        foreach (var added in _manualMenuItems) { menu.Items.Add(added); }
    }

    private void ForgetContextTimestamp(object? sender, KeyEventArgs e) => ForgetContextTimestamp();

    private void ForgetContextTimestamp() { _contextChannel = null; _contextCell = null; }

    private void OpenManualTimestampMenu(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || _viewModel is not { } vm) { return; }
        var menu = new ContextMenu();
        foreach (var channel in ManualTimestampChannels())
        {
            var item = new MenuItem { Header = TimingViewModel.TimingPositionLabel(channel) };
            item.Click += (_, _) => BeginManual(vm, channel);
            menu.Items.Add(item);
        }
        ManualTimestampMenu = menu;
        menu.Open(button);
    }

    private void BeginManualTimestampFromKey(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.F2 || e.KeyModifiers != KeyModifiers.None || _viewModel is not { } vm
            || sender is not DataGrid grid || ChannelOf(grid.CurrentColumn?.Header) is not { } channel) { return; }
        e.Handled = true;
        var row = grid.SelectedItem as TimingTimestampRow;
        BeginManual(vm, channel, row?.Cells.ElementAtOrDefault(channel switch { 0 => 0, 1 => 21, _ => channel - 1 }));
    }
}
