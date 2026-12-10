using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace OpenSkiTime.Desktop;

/// <summary>
/// Sort, filter and resize for a read-only list grid, with the header buttons of the Competitors grid:
/// <c>local:GridColumnFilters.IsEnabled="True"</c>. Every column with a sort member (a bound column, or a template column with
/// <c>SortMemberPath</c>) gets a sort button and a filter funnel; a column whose <c>Tag</c> is <c>filter:Path</c> filters on
/// that property instead of its sort member (for example a size sorted by bytes and filtered by its label).
/// Filters keep only rows that contain every typed term, ignoring case; clicking an active funnel clears it.
/// </summary>
public static class GridColumnFilters
{
    public static readonly AttachedProperty<bool> IsEnabledProperty =
        AvaloniaProperty.RegisterAttached<DataGrid, bool>("IsEnabled", typeof(GridColumnFilters));

    public static bool GetIsEnabled(DataGrid grid) { ArgumentNullException.ThrowIfNull(grid); return grid.GetValue(IsEnabledProperty); }
    public static void SetIsEnabled(DataGrid grid, bool value) { ArgumentNullException.ThrowIfNull(grid); grid.SetValue(IsEnabledProperty, value); }

    private sealed class State
    {
        public readonly Dictionary<string, string> Filters = new(StringComparer.Ordinal);
        public readonly List<Action> Indicators = [];
        public readonly HashSet<INotifyPropertyChanged> Watched = [];
        public INotifyCollectionChanged? Collection;
        public bool Installed;
        public bool RefreshQueued;
    }

    private static readonly ConditionalWeakTable<DataGrid, State> s_states = new();

    static GridColumnFilters()
    {
        IsEnabledProperty.Changed.AddClassHandler<DataGrid>((grid, e) =>
        {
            if (e.NewValue is not true || s_states.TryGetValue(grid, out _)) { return; }
            var state = new State();
            s_states.Add(grid, state);
            grid.CanUserSortColumns = true;
            grid.CanUserResizeColumns = true;
            // XAML sets the columns after the attributes; install the headers once the grid is in the tree.
            grid.AttachedToVisualTree += (_, _) => Install(grid, state);
            grid.PropertyChanged += (_, args) =>
            {
                if (args.Property != DataGrid.ItemsSourceProperty) { return; }
                Watch(grid, state);
                ApplyFilter(grid, state);
            };
            grid.Sorting += (_, _) => Dispatcher.UIThread.Post(() => state.Indicators.ForEach(update => update()));
        });
    }

    /// <summary>Returns the grid to the order of its items source, as when the view opens.</summary>
    public static void ResetSort(DataGrid grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        if (grid.CollectionView is DataGridCollectionView { SortDescriptions.Count: > 0 } view) { view.SortDescriptions.Clear(); }
        if (s_states.TryGetValue(grid, out var state)) { state.Indicators.ForEach(update => update()); }
    }

    /// <summary>The active filter text of a column (tests and automation).</summary>
    public static string GetFilter(DataGrid grid, string key)
        => s_states.TryGetValue(grid, out var state) ? state.Filters.GetValueOrDefault(key, "") : "";

    /// <summary>Sets or (with blank text) clears the filter of a column.</summary>
    public static void SetFilter(DataGrid grid, string key, string text)
    {
        ArgumentNullException.ThrowIfNull(grid); ArgumentNullException.ThrowIfNull(key); ArgumentNullException.ThrowIfNull(text);
        if (!s_states.TryGetValue(grid, out var state)) { return; }
        if (string.IsNullOrWhiteSpace(text)) { state.Filters.Remove(key); } else { state.Filters[key] = text.Trim(); }
        ApplyFilter(grid, state);
        state.Indicators.ForEach(update => update());
    }

    // A filtered row whose value changes (a status, a Live check box) is filtered again: the collection view only filters
    // rows when they are added. Rows are watched while the grid has an items source; refreshes are batched per UI turn.
    // A grid bound to a collection view (grouped rows) watches the view's source: the view itself lists only the rows
    // that pass the filter.
    private static void Watch(DataGrid grid, State state)
    {
        var source = grid.ItemsSource is DataGridCollectionView view ? view.SourceCollection : grid.ItemsSource;
        foreach (var item in state.Watched) { item.PropertyChanged -= OnItemChanged; }
        state.Watched.Clear();
        if (state.Collection is { } old) { old.CollectionChanged -= OnCollectionChanged; }
        state.Collection = source as INotifyCollectionChanged;
        if (state.Collection is { } current) { current.CollectionChanged += OnCollectionChanged; }
        AddItems(source);

        void AddItems(System.Collections.IEnumerable? items)
        {
            foreach (var item in items?.OfType<INotifyPropertyChanged>() ?? [])
            {
                if (state.Watched.Add(item)) { item.PropertyChanged += OnItemChanged; }
            }
        }
        void OnCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == NotifyCollectionChangedAction.Reset)
            {
                foreach (var item in state.Watched) { item.PropertyChanged -= OnItemChanged; }
                state.Watched.Clear();
                AddItems(source);
                return;
            }
            foreach (var item in e.OldItems?.OfType<INotifyPropertyChanged>() ?? [])
            {
                if (state.Watched.Remove(item)) { item.PropertyChanged -= OnItemChanged; }
            }
            AddItems(e.NewItems);
        }
        void OnItemChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (state.Filters.Count == 0 || state.RefreshQueued
                || (e.PropertyName is { Length: > 0 } name && !state.Filters.Keys.Any(key => key.Split('.')[0] == name))) { return; }
            state.RefreshQueued = true;
            Dispatcher.UIThread.Post(() =>
            {
                state.RefreshQueued = false;
                if (state.Filters.Count > 0 && grid.CollectionView is DataGridCollectionView view) { view.Refresh(); }
            });
        }
    }

    private static string? SortKey(DataGridColumn column)
        => !string.IsNullOrEmpty(column.SortMemberPath) ? column.SortMemberPath
            // Reflection and compiled bindings both expose their path as Path.
            : column is DataGridBoundColumn { Binding: { } binding }
                && binding.GetType().GetProperty("Path")?.GetValue(binding)?.ToString() is { Length: > 0 } path ? path : null;

    private static string FilterKey(DataGridColumn column, string sortKey)
        => column.Tag is string tag && tag.StartsWith("filter:", StringComparison.Ordinal) ? tag[7..] : sortKey;

    private static void Install(DataGrid grid, State state)
    {
        if (state.Installed) { return; }
        state.Installed = true;
        foreach (var column in grid.Columns)
        {
            if (!column.CanUserSort || SortKey(column) is not { } key) { continue; }
            column.SortMemberPath = key;
            var captured = column;
            column.HeaderTemplate = new FuncDataTemplate<object>((header, _) => CreateHeader(grid, state, captured, key, header?.ToString() ?? ""));
        }
        ApplyFilter(grid, state);
    }

    private static void ApplyFilter(DataGrid grid, State state)
    {
        if (grid.CollectionView is not DataGridCollectionView view) { return; }
        if (state.Filters.Count == 0) { view.Filter = null; return; }
        var filters = state.Filters.ToArray();
        view.Filter = item => filters.All(filter => filter.Value
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .All(term => Text(item, filter.Key).Contains(term, StringComparison.OrdinalIgnoreCase)));
    }

    // The text a filter matches: the property value, with Yes/No for check boxes.
    internal static string Text(object? item, string path)
    {
        object? value = item;
        foreach (var part in path.Split('.'))
        {
            if (value is null) { return ""; }
            value = value.GetType().GetProperty(part)?.GetValue(value);
        }
        return value switch { null => "", bool flag => flag ? "Yes" : "No", IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.CurrentCulture), _ => value.ToString() ?? "" };
    }

    private static Grid CreateHeader(DataGrid grid, State state, DataGridColumn column, string sortKey, string label)
    {
        var key = FilterKey(column, sortKey);
        var root = new Grid { ColumnDefinitions = ColumnDefinitions.Parse("*,14,14") };
        var title = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.NoWrap };
        root.Children.Add(title);
        Button Icon(string name, int position)
        {
            var button = new Button { Name = name + key, Width = 14, Height = 24, MinWidth = 0, MinHeight = 0,
                Padding = new Thickness(0), Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(button, position); root.Children.Add(button); return button;
        }
        var sort = Icon("GridSort_", 1);
        var arrow = new TextBlock { FontSize = 12 };
        sort.Content = arrow;
        ToolTip.SetTip(sort, "Sort " + label + " ascending / descending");
        sort.Click += (_, args) =>
        {
            args.Handled = true;
            if (grid.CollectionView is not DataGridCollectionView view) { return; }
            var next = Direction(grid, sortKey) == ListSortDirection.Ascending ? ListSortDirection.Descending : ListSortDirection.Ascending;
            // One sort column at a time, like a header click.
            view.SortDescriptions.Clear();
            view.SortDescriptions.Add(DataGridSortDescription.FromPath(sortKey, next));
            state.Indicators.ForEach(update => update());
        };
        var filter = Icon("GridFilterButton_", 2);
        var funnel = new Avalonia.Controls.Shapes.Path { Data = Geometry.Parse("M1,1 L11,1 L7,6 L7,10 L5,11 L5,6 Z"), Width = 12, Height = 12,
            StrokeThickness = 1, Stroke = ThemeBrushes.MutedText };
        filter.Content = funnel;
        void Update()
        {
            var direction = Direction(grid, sortKey);
            arrow.Text = direction switch { ListSortDirection.Ascending => "↑", ListSortDirection.Descending => "↓", _ => "↕" };
            var value = GetFilter(grid, key);
            var active = value.Length > 0;
            title.FontStyle = active ? FontStyle.Italic : FontStyle.Normal;
            funnel.Fill = active ? ThemeBrushes.Accent : Brushes.Transparent;
            funnel.Stroke = active ? ThemeBrushes.Accent : ThemeBrushes.MutedText;
            ToolTip.SetTip(filter, active ? $"Filter: {value} — click to clear" : "Filter " + label);
        }
        state.Indicators.Add(Update);
        filter.Click += (_, args) =>
        {
            args.Handled = true;
            if (GetFilter(grid, key).Length > 0) { SetFilter(grid, key, ""); return; }
            var menu = new Flyout { Placement = PlacementMode.Bottom };
            var panel = new StackPanel { Width = 210, Spacing = 6 };
            panel.Children.Add(new TextBlock { Text = "Filter " + label });
            var editor = new TextBox { Name = "GridFilter_" + key, PlaceholderText = "Search text" };
            panel.Children.Add(editor);
            void Submit() { SetFilter(grid, key, editor.Text ?? ""); menu.Hide(); filter.Focus(); }
            editor.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) { e.Handled = true; Submit(); }
                else if (e.Key == Key.Escape) { e.Handled = true; menu.Hide(); filter.Focus(); }
            };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            var apply = new Button { Content = "Apply", Name = "GridFilterApply", Classes = { "primaryAction" } };
            var cancel = new Button { Content = "Cancel", Name = "GridFilterCancel", Classes = { "secondaryAction" } };
            apply.Click += (_, e) => { e.Handled = true; Submit(); };
            cancel.Click += (_, e) => { e.Handled = true; menu.Hide(); filter.Focus(); };
            actions.Children.Add(apply); actions.Children.Add(cancel); panel.Children.Add(actions);
            menu.Content = panel; menu.ShowAt(filter);
            Dispatcher.UIThread.Post(() => editor.Focus());
        };
        Update();
        return root;
    }

    private static ListSortDirection? Direction(DataGrid grid, string key)
        => grid.CollectionView is DataGridCollectionView view
            && view.SortDescriptions.FirstOrDefault(x => x.PropertyPath == key) is { } sort ? sort.Direction : null;
}
