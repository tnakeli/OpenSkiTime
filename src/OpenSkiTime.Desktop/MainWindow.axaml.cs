using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application.Updates;

namespace OpenSkiTime.Desktop;

public partial class MainWindow : Window
{
    private MainViewModel? _gridViewModel;
    private DataGridColumn? _sortedCompetitorColumn;
    private string? _sortedCompetitorHeader;
    private bool _competitorSortDescending;
    private CompetitorGridRow? _entryClickedRow;
    private CompetitorGridRow[] _entrySelectionBeforeClick = [];
    private bool _timingCloseReady;
    private bool _preparingClose;

    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
        UpdateCaptionButtonSpace();
        DataContextChanged += (_, _) => BindCompetitionColumns();
        Closing += OnClosing;
        Opened += (_, _) => _ = (DataContext as MainViewModel)?.ScheduleStartupUpdateCheck();
        Opened += (_, _) => _gridViewModel?.StartObservingChanges();
        Closed += (_, _) => _gridViewModel?.StopObservingChanges();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsEffectivelyEnabledProperty) { _gridViewModel?.SetDialogOpen(!IsEffectivelyEnabled); }
        };
        AddHandler(KeyDownEvent, OnGridKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);
        AddHandler(TextInputEvent, OnGridTextInput, handledEventsToo: true);
        AddHandler(PointerPressedEvent, OnGridPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    internal void CloseForUpdate(UpdateManifest offer)
    {
        if (DataContext is not MainViewModel vm || vm.UpdateRestartHandler is not { } restart) { return; }
        if (!UpdateDownloader.SameInstaller(offer, vm.CurrentUpdateOffer))
        {
            vm.FinishUpdateClose("The update offer changed. Check for updates again.");
            return;
        }
        if (_preparingClose || _timingCloseReady)
        {
            vm.FinishUpdateClose("A window close is already in progress. Try again if the window stays open.");
            return;
        }

        try { restart.Begin(offer, vm.IsUpdateRehearsal, vm.CurrentSeriesPath); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or UpdateDownloadException)
        {
            vm.FinishUpdateClose($"Could not prepare the update restart. {ex.Message}");
            return;
        }
        Close();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (DataContext is not MainViewModel vm || _timingCloseReady) { return; }
        e.Cancel = true;
        if (_preparingClose) { return; }
        _preparingClose = true;
        var ready = false;
        try
        {
            ready = await vm.PrepareWindowCloseAsync();
        }
        finally
        {
            _preparingClose = false;
            if (!ready && vm.UpdateRestartHandler is { HasPendingRestart: true } restart)
            {
                RefuseUpdateClose(vm, restart);
            }
        }

        if (!ready) { return; }
        _timingCloseReady = true;
        vm.UpdateRestartHandler?.AcceptClose();
        Close();
        if (IsVisible)
        {
            _timingCloseReady = false;
            if (vm.UpdateRestartHandler is { HasPendingRestart: true } restart) { RefuseUpdateClose(vm, restart); }
        }
    }

    private static void RefuseUpdateClose(MainViewModel vm, UpdateRestart restart)
    {
        try
        {
            restart.RefuseClose();
            vm.FinishUpdateClose();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            vm.FinishUpdateClose($"Could not clear the pending update. {ex.Message}");
        }
    }

    private void BindCompetitionColumns()
    {
        if (_gridViewModel is not null)
        {
            _gridViewModel.StopObservingChanges();
            _gridViewModel.IsEditingText = null;
            _gridViewModel.Competitions.CollectionChanged -= OnCompetitionsChanged;
            _gridViewModel.RecentFiles.CollectionChanged -= OnRecentFilesChanged;
            _gridViewModel.PropertyChanged -= OnGridViewModelPropertyChanged;
            _gridViewModel.CompetitorRowRevealRequested -= OnCompetitorRowRevealRequested;
        }
        _gridViewModel = DataContext as MainViewModel;
        if (_gridViewModel is not null)
        {
            if (IsVisible) { _gridViewModel.StartObservingChanges(); }
            _gridViewModel.IsEditingText = () => FocusManager?.GetFocusedElement() is TextBox { IsReadOnly: false };
            _gridViewModel.Competitions.CollectionChanged += OnCompetitionsChanged;
            _gridViewModel.RecentFiles.CollectionChanged += OnRecentFilesChanged;
            _gridViewModel.PropertyChanged += OnGridViewModelPropertyChanged;
            _gridViewModel.CompetitorRowRevealRequested += OnCompetitorRowRevealRequested;
        }
        RebuildCompetitionColumns();
        BuildTitleMenus();
        RebuildRecentMenu();
        InstallCompetitionColumnControls();
        InstallCalendarHeaders();
        UpdateCalendarHeaders();
    }

    private void OnCompetitionsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => RebuildCompetitionColumns();

    private void OnRecentFilesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        => RebuildRecentMenu();

    // The tabs of SettingsView in their order; About is always the last one.
    internal static readonly string[] SettingsTabs = ["API keys", "Timing devices", "Timing report", "Live timing", "Backups", "AI control", "About"];

    // File and Settings menus of the title bar. Recent files are a submenu of File.
    private void BuildTitleMenus()
    {
        if (_gridViewModel is not { } vm) { return; }
        MenuItem Item(string header, System.Windows.Input.ICommand command, string? name = null) => new() { Header = header, Command = command, Name = name };
        var file = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        file.Items.Add(Item("New series", vm.NewSeriesCommand));
        file.Items.Add(Item("Open file", vm.OpenSeriesCommand));
        file.Items.Add(new MenuItem { Header = "Open recent", Name = "RecentFilesMenu" });
        file.Items.Add(new Separator());
        var backup = Item("Backup / transfer", vm.BackupCommand);
        backup.Bind(IsEnabledProperty, new Binding(nameof(MainViewModel.IsOpen)) { Source = vm });
        file.Items.Add(backup);
        var close = Item("Close file", vm.CloseSeriesCommand);
        close.Bind(IsEnabledProperty, new Binding(nameof(MainViewModel.IsOpen)) { Source = vm });
        file.Items.Add(close);
        this.FindControl<DropDownButton>("FileMenuButton")!.Flyout = file;
        var settings = new MenuFlyout { Placement = PlacementMode.BottomEdgeAlignedRight };
        for (var i = 0; i < SettingsTabs.Length; i++)
        {
            var tab = i;
            var item = new MenuItem { Header = SettingsTabs[i] };
            item.Click += (_, _) => { vm.SelectedSettingsTab = tab; vm.ShowSettingsCommand.Execute(null); };
            settings.Items.Add(item);
        }
        this.FindControl<DropDownButton>("SettingsMenuButton")!.Flyout = settings;
    }

    // Settings opens the settings view; its menu goes straight to a settings tab.
    private void SettingsMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm) { vm.ShowSettingsCommand.Execute(null); }
    }

    // The empty title bar moves the window like a native caption; a double-click maximizes or restores.
    private void TitleBar_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Source is Visual source && (source as Control)?.FindAncestorOfType<Button>(includeSelf: true) is not null) { return; }
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) { return; }
        if (e.ClickCount == 2) { WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; }
        else { BeginMoveDrag(e); }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        ArgumentNullException.ThrowIfNull(change);
        base.OnPropertyChanged(change);
        // Windows draws its minimize, maximize and close buttons over the right end of the extended title bar.
        if (change.Property == IsExtendedIntoWindowDecorationsProperty) { UpdateCaptionButtonSpace(); }
    }

    // Avalonia 12 can report the extended title bar while the window is still being constructed, before the XAML
    // name scope exists, so the space is updated again once the content has loaded.
    private void UpdateCaptionButtonSpace()
    {
        if (NameScope.GetNameScope(this)?.Find<Border>("CaptionButtonSpace") is { } space)
        { space.Width = IsExtendedIntoWindowDecorations ? 140 : 0; }
    }

    private async void ResultsMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel vm || vm.IsDrawBusy) { return; }
        await vm.ShowResultsCommand.ExecuteAsync(null);
        if (vm.IsResultsSection) { ShowCompetitionMenu(button, vm); }
    }

    private async void TimingReportMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel vm || vm.IsDrawBusy) { return; }
        await vm.ShowTimingReportCommand.ExecuteAsync(null);
        if (vm.IsTimingReportSection) { ShowCompetitionMenu(button, vm); }
    }

    private static void ShowCompetitionMenu(Button button, MainViewModel vm)
    {
        var menu = new MenuFlyout { Placement = Avalonia.Controls.PlacementMode.Bottom };
        foreach (var competition in vm.IsPdfFactorySection || vm.IsTimingReportSection ? vm.Competitions : vm.FisCompetitions)
        {
            var item = new MenuItem { Header = competition.Values.ShortLabel,
                Command = vm.SelectActiveCompetitionCommand, CommandParameter = competition };
            if (vm.ActiveRaceDestination?.Competition.Id == competition.Id)
            {
                item.Header = $"{competition.Values.ShortLabel}  ·  ACTIVE";
                item.Icon = new TextBlock { Text = "●", Foreground = ThemeBrushes.Accent };
                item.FontWeight = Avalonia.Media.FontWeight.SemiBold;
            }
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0)
        { menu.Items.Add(new MenuItem { Header = vm.IsPdfFactorySection || vm.IsTimingReportSection ? "Add a competition first" : "Add a FIS competition first", IsEnabled = false }); }
        ShowRaceMenu(button, menu, null);
    }

    private async void PdfFactoryMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel vm || vm.IsDrawBusy || vm.IsPdfBusy) { return; }
        await vm.ShowPdfFactoryCommand.ExecuteAsync(null);
        if (vm.IsPdfFactorySection) { ShowCompetitionMenu(button, vm); }
    }

    private async void DrawMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel vm || vm.IsDrawBusy) { return; }
        await vm.RefreshDrawMenuCommand.ExecuteAsync(null);
        if (vm.ActiveRaceDestination is { } selected
            && vm.DrawMenu.Any(c => c.Competition.Id == selected.Competition.Id && c.Runs.Contains(selected.Run)))
        { await vm.OpenDrawRunCommand.ExecuteAsync(selected); }
        var menu = new MenuFlyout { Placement = Avalonia.Controls.PlacementMode.Bottom };
        MenuItem? activeItem = null;
        foreach (var competition in vm.DrawMenu)
        {
            var item = new MenuItem { Header = competition.Competition.Values.ShortLabel };
            if (vm.ActiveRaceDestination?.Competition.Id == competition.Competition.Id)
            { item.Header = $"{competition.Competition.Values.ShortLabel}  ·  ACTIVE";
              item.Icon = new TextBlock { Text = "●", Foreground = ThemeBrushes.Accent }; item.FontWeight = Avalonia.Media.FontWeight.SemiBold;
              activeItem = item; }
            foreach (var run in competition.Runs)
            {
                var runItem = new MenuItem { Header = $"Run {run}", Command = vm.OpenDrawRunCommand,
                    CommandParameter = new DrawDestination(competition.Competition, run) };
                if (vm.IsActiveRaceDestination(competition.Competition.Id, run, WorkspaceSection.Draw))
                { runItem.Header = $"Run {run}  ·  OPEN";
                  runItem.Icon = new TextBlock { Text = "✓", Foreground = ThemeBrushes.Accent }; runItem.FontWeight = Avalonia.Media.FontWeight.SemiBold; }
                item.Items.Add(runItem);
            }
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) { menu.Items.Add(new MenuItem { Header = "Add a competition first", IsEnabled = false }); }
        ShowRaceMenu(button, menu, activeItem);
    }

    private void RebuildRecentMenu()
    {
        if ((this.FindControl<DropDownButton>("FileMenuButton")?.Flyout as MenuFlyout)?.Items.OfType<MenuItem>()
            .FirstOrDefault(x => x.Name == "RecentFilesMenu") is not { } flyout) { return; }
        flyout.Items.Clear();
        if (_gridViewModel is null || _gridViewModel.RecentFiles.Count == 0)
        {
            flyout.Items.Add(new MenuItem { Header = "No recent files", IsEnabled = false });
            return;
        }
        foreach (var path in _gridViewModel.RecentFiles)
        {
            var header = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 10 };
            header.Children.Add(new TextBlock { Text = Path.GetFileName(path), FontWeight = Avalonia.Media.FontWeight.SemiBold });
            var directory = new TextBlock
            {
                Text = Path.GetDirectoryName(path), MaxWidth = 300,
                TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis,
            };
            directory.Classes.Add("supportingText");
            header.Children.Add(directory);
            var item = new MenuItem
            {
                Header = header, Command = _gridViewModel.OpenRecentSeriesCommand, CommandParameter = path,
            };
            ToolTip.SetTip(item, path);
            flyout.Items.Add(item);
        }
    }

    private async void TimingMenu_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel vm || vm.IsTimingBusy) { return; }
        await vm.RefreshTimingMenuCommand.ExecuteAsync(null);
        if (vm.ActiveRaceDestination is { } selected
            && vm.TimingMenu.Any(c => c.Competition.Id == selected.Competition.Id && c.Runs.Contains(selected.Run)))
        { await vm.OpenTimingRunCommand.ExecuteAsync(selected); }
        var menu = new MenuFlyout { Placement = Avalonia.Controls.PlacementMode.Bottom };
        MenuItem? activeItem = null;
        foreach (var competition in vm.TimingMenu)
        {
            var item = new MenuItem { Header = competition.Competition.Values.ShortLabel };
            if (vm.ActiveRaceDestination?.Competition.Id == competition.Competition.Id)
            { item.Header = $"{competition.Competition.Values.ShortLabel}  ·  ACTIVE";
              item.Icon = new TextBlock { Text = "●", Foreground = ThemeBrushes.Accent }; item.FontWeight = Avalonia.Media.FontWeight.SemiBold;
              activeItem = item; }
            foreach (var run in competition.Runs)
            {
                var runItem = new MenuItem { Header = $"Run {run}", Command = vm.OpenTimingRunCommand,
                    CommandParameter = new DrawDestination(competition.Competition, run) };
                if (vm.IsActiveRaceDestination(competition.Competition.Id, run, WorkspaceSection.Timing))
                { runItem.Header = $"Run {run}  ·  OPEN";
                  runItem.Icon = new TextBlock { Text = "✓", Foreground = ThemeBrushes.Accent }; runItem.FontWeight = Avalonia.Media.FontWeight.SemiBold; }
                item.Items.Add(runItem);
            }
            menu.Items.Add(item);
        }
        if (menu.Items.Count == 0) { menu.Items.Add(new MenuItem { Header = "Prepare a start list in Draw first", IsEnabled = false }); }
        ShowRaceMenu(button, menu, activeItem);
    }

    private static void ShowRaceMenu(Button button, MenuFlyout menu, MenuItem? activeItem)
    {
        button.Flyout = menu;
        menu.ShowAt(button);
        if (activeItem is not null)
        { Dispatcher.UIThread.Post(() => { if (menu.IsOpen) { activeItem.IsSubMenuOpen = true; } }, DispatcherPriority.Loaded); }
    }

    private void OnGridViewModelPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.CalendarFiltersVersion)) { UpdateCalendarHeaders(); }
        if (e.PropertyName == nameof(MainViewModel.Approval) && _gridViewModel?.Approval is not null &&
            !IsActive && OperatingSystem.IsWindows() && TryGetPlatformHandle() is { HandleDescriptor: "HWND" } window)
        { TaskbarAttention.Flash(window.Handle); }
    }

    private void ClearCompetitorSortHeader()
    {
        if (_sortedCompetitorColumn is not null) { _sortedCompetitorColumn.Header = _sortedCompetitorHeader; }
        _sortedCompetitorColumn = null;
        _sortedCompetitorHeader = null;
        _competitorSortDescending = false;
    }

    private void RebuildCompetitionColumns()
    {
        var grid = this.FindControl<DataGrid>("CompetitorGrid");
        if (grid is null) { return; }
        if (_sortedCompetitorColumn?.Tag is string sortedTag && sortedTag == "competition-entry") { ClearCompetitorSortHeader(); }
        var items = grid.ItemsSource;
        grid.SetCurrentValue(DataGrid.ItemsSourceProperty, null);
        for (var i = grid.Columns.Count - 1; i >= 0; i--)
        {
            if (grid.Columns[i].Tag is string tag && tag == "competition-entry") { grid.Columns.RemoveAt(i); }
        }
        if (_gridViewModel is null) { return; }
        for (var index = 0; index < _gridViewModel.Competitions.Count; index++)
        {
            var position = index;
            var competition = _gridViewModel.Competitions[index];
            grid.Columns.Insert(8 + index, new DataGridTemplateColumn
            {
                Header = competition.Values.ShortLabel,
                Width = new DataGridLength(80),
                MinWidth = 72,
                Tag = "competition-entry",
                SortMemberPath = $"entry:{competition.Id}",
                IsReadOnly = true,
                CellTemplate = new FuncDataTemplate<CompetitorGridRow>((row, _) =>
                {
                    var check = new CheckBox { HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center };
                    if (row is not null && position < row.GridEntries.Count)
                    {
                        var choice = row.GridEntries[position];
                        check.Classes.Add("entryCell");
                        UpdateEntryHighlight(check, choice);
                        choice.PropertyChanged += (_, args) =>
                        {
                            if (args.PropertyName == nameof(CompetitionEntryChoice.IsChanged))
                            {
                                UpdateEntryHighlight(check, choice);
                            }
                        };
                        check.Bind(CheckBox.IsCheckedProperty,
                            new Binding($"GridEntries[{position}].IsParticipating") { Mode = BindingMode.TwoWay });
                        check.Click += async (_, _) =>
                        {
                            if (_gridViewModel is not null && position < row.GridEntries.Count)
                            {
                                var selected = ReferenceEquals(_entryClickedRow, row)
                                    ? _entrySelectionBeforeClick
                                    : grid.SelectedItems.OfType<CompetitorGridRow>().ToArray();
                                _entryClickedRow = null;
                                _entrySelectionBeforeClick = [];
                                await _gridViewModel.StageGridEntryAsync(row, row.GridEntries[position], selected);
                                if (selected.Length > 1 && selected.Contains(row))
                                {
                                    // DataGrid's pointer handling can collapse an extended selection before Click.
                                    RestoreCompetitorSelection(grid, selected);
                                }
                            }
                        };
                    }
                    return check;
                }),
            });
        }
        grid.SetCurrentValue(DataGrid.ItemsSourceProperty, items);
        UpdatePointsColumns(grid, _gridViewModel);
        InstallCompetitorHeaders(grid);
    }

    private static readonly Dictionary<string, Domain.Discipline> s_pointsColumns = new(StringComparer.Ordinal)
    {
        ["FisDh"] = Domain.Discipline.Downhill, ["FisSg"] = Domain.Discipline.SuperG, ["FisSl"] = Domain.Discipline.Slalom,
        ["FisGs"] = Domain.Discipline.GiantSlalom, ["FisAc"] = Domain.Discipline.AlpineCombined,
    };

    // FIS points columns of disciplines the series has no competition in are hidden (all show without competitions):
    // the grid stays narrow. The points stay with the competitors.
    private void UpdatePointsColumns(DataGrid grid, MainViewModel vm)
    {
        var disciplines = vm.Competitions.Select(x => x.Values.Discipline).ToHashSet();
        foreach (var column in grid.Columns)
        {
            if (column.SortMemberPath is not { } path || !s_pointsColumns.TryGetValue(path, out var discipline)) { continue; }
            column.IsVisible = disciplines.Count == 0 || disciplines.Contains(discipline);
        }
        // A filter of a hidden column is cleared, because its funnel is the only way to clear it. Deferred: competitions
        // are reloaded one at a time, so a column hidden halfway through a reload shows again at its end.
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(_gridViewModel, vm)) { return; }
            foreach (var column in grid.Columns.Where(x => !x.IsVisible))
            {
                if (column.SortMemberPath is { } path && s_pointsColumns.ContainsKey(path) && vm.CompetitorColumnFilter(path).Length > 0)
                { vm.SetCompetitorColumnFilter(path, ""); }
            }
        }, DispatcherPriority.Background);
    }

    private static void RestoreCompetitorSelection(DataGrid grid, IReadOnlyList<CompetitorGridRow> selected)
    {
        var visible = grid.ItemsSource?.OfType<CompetitorGridRow>().ToHashSet() ?? [];
        foreach (var row in selected.Where(visible.Contains))
        { if (!grid.SelectedItems.Contains(row)) { grid.SelectedItems.Add(row); } }
    }

    private static void UpdateEntryHighlight(CheckBox check, CompetitionEntryChoice choice)
    {
        if (choice.IsChanged) { check.Classes.Add("changed"); }
        else { check.Classes.Remove("changed"); }
    }

    // Height kept for the save bar and the row note (at most three lines) with their gaps.
    private const double CompetitorFixedPartsHeight = 140;

    private void CompetitorsWorkspace_SizeChanged(object? sender, SizeChangedEventArgs e) => BudgetCompetitorPanels();

    private void CopyFrom_Click(object? sender, RoutedEventArgs e) => CopyFromButton.Click(sender, e);

    private void CompetitorPanels_SizeChanged(object? sender, SizeChangedEventArgs e) => BudgetCompetitorPanels();

    // The optional parts share what the save bar, the row note and the grid's minimum height leave: Undo and the
    // warnings above the grid take at most 40 %, the tools below it the rest. So the grid with its scroll bar, the note
    // with Match checked and the tools always stay inside the window; a part that does not fit scrolls on its own.
    private void BudgetCompetitorPanels()
    {
        if (this.FindControl<Grid>("CompetitorsWorkspace") is not { } workspace
            || this.FindControl<ScrollViewer>("CompetitorPanelsScroll") is not { } panels
            || this.FindControl<ScrollViewer>("CompetitorToolsScroll") is not { } tools
            || this.FindControl<DataGrid>("CompetitorGrid") is not { } grid) { return; }
        var free = Math.Max(0, workspace.Bounds.Height - CompetitorFixedPartsHeight - grid.MinHeight);
        panels.MaxHeight = free * 0.4;
        tools.MaxHeight = Math.Max(0, free - Math.Min(panels.Bounds.Height, panels.MaxHeight));
    }

    private void OnCompetitorRowRevealRequested(object? sender, CompetitorGridRow row)
    {
        if (this.FindControl<DataGrid>("CompetitorGrid") is not { } grid) { return; }
        InstallCompetitorHeaders(grid); // the filter icons follow filters cleared to show the row
        grid.SelectedItems.Clear();
        grid.SelectedItem = row;
        grid.ScrollIntoView(row, null);
    }

    // One tool below the competitor grid is open at a time, so the grid keeps its height.
    private void CompetitorTool_Expanded(object? sender, RoutedEventArgs e)
    {
        if (sender is not Expander opened || opened.Parent is not Panel tools) { return; }
        foreach (var other in tools.Children.OfType<Expander>().Where(x => !ReferenceEquals(x, opened))) { other.IsExpanded = false; }
    }

    private void CompetitorGrid_Sorting(object? sender, DataGridColumnEventArgs e)
    {
        e.Handled = true;
        if (sender is DataGrid grid) { SortCompetitorColumn(grid, e.Column); }
    }
    private void SortCompetitorColumn(DataGrid grid, DataGridColumn column)
    {
        if (DataContext is not MainViewModel vm || string.IsNullOrEmpty(column.SortMemberPath)) { return; }
        if (!grid.CommitEdit(DataGridEditingUnit.Cell, true) || !grid.CommitEdit(DataGridEditingUnit.Row, true)) { return; }
        var selected = grid.SelectedItems.OfType<CompetitorGridRow>().ToArray();
        var descending = ReferenceEquals(_sortedCompetitorColumn, column) && !_competitorSortDescending;
        ClearCompetitorSortHeader();
        _sortedCompetitorColumn = column;
        _sortedCompetitorHeader = column.Header?.ToString();
        _competitorSortDescending = descending;
        column.Header = _sortedCompetitorHeader + (descending ? " ↓" : " ↑");
        vm.SortCompetitors(column.SortMemberPath, descending);
        RestoreCompetitorSelection(grid, selected);
    }

    private void OnGridKeyDown(object? sender, KeyEventArgs e)
    {
        // Grid shortcuts (paste, copy, delete) act only while the competitor grid is shown.
        if (DataContext is not MainViewModel vm || !vm.IsCompetitorsSection
            || this.FindControl<DataGrid>("CompetitorGrid") is not { } grid) { return; }
        if (e.Source is Visual headerSource && headerSource.GetVisualAncestors().OfType<DataGridColumnHeader>().Any()) { return; }
        if (e.KeyModifiers == KeyModifiers.Control && e.Source is not TextBox)
        {
            if (e.Key == Key.V) { vm.PasteFromExcelCommand.Execute(null); e.Handled = true; }
            else if (e.Key == Key.C) { vm.CopySelectedCompetitorCommand.Execute(null); e.Handled = true; }
            else if (e.Key == Key.A && IsInsideGrid(e.Source, grid))
            {
                SelectAllCompetitors(grid);
                e.Handled = true;
            }
            return;
        }
        if (e.KeyModifiers != KeyModifiers.None || !IsInsideGrid(e.Source, grid)) { return; }
        if (e.Key == Key.Delete && e.Source is not TextBox and not ComboBox)
        {
            RemoveSelectedCompetitors(grid, vm);
            e.Handled = true;
            return;
        }
        var editingText = e.Source is TextBox;
        if (e.Key == Key.Enter)
        {
            if (editingText || e.Source is ComboBox) { MoveGridCell(grid, 0, 1); }
            else { grid.BeginEdit(); }
            e.Handled = true;
        }
        else if (editingText && e.Key is Key.Tab or Key.Up or Key.Down or Key.Left or Key.Right)
        {
            var columnStep = e.Key switch { Key.Tab or Key.Right => 1, Key.Left => -1, _ => 0 };
            var rowStep = e.Key switch { Key.Up => -1, Key.Down => 1, _ => 0 };
            MoveGridCell(grid, columnStep, rowStep);
            e.Handled = true;
        }
    }

    private static bool IsInsideGrid(object? source, DataGrid grid)
        => source is Visual visual && (ReferenceEquals(visual, grid)
            || visual.GetVisualAncestors().Contains(grid));

    private void OnGridPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (this.FindControl<DataGrid>("CompetitorGrid") is not { } grid
            || !IsInsideGrid(e.Source, grid) || e.Source is not Visual visual) { return; }
        var ancestors = visual.GetVisualAncestors().Prepend(visual).ToArray();
        if (ancestors.OfType<DataGridRow>().FirstOrDefault() is not { DataContext: CompetitorGridRow row }) { return; }
        var point = e.GetCurrentPoint(this).Properties;
        if (point.IsLeftButtonPressed && ancestors.OfType<CheckBox>().Any()
            && grid.SelectedItems.Contains(row) && grid.SelectedItems.Count > 1)
        {
            _entryClickedRow = row;
            _entrySelectionBeforeClick = grid.SelectedItems.OfType<CompetitorGridRow>().ToArray();
        }
        if (point.IsRightButtonPressed)
        {
            if (!grid.SelectedItems.Contains(row)) { grid.SelectedItem = row; }
        }
    }

    private static void MoveGridCell(DataGrid grid, int columnStep, int rowStep)
    {
        var column = grid.CurrentColumn;
        grid.CommitEdit(DataGridEditingUnit.Cell, true);
        if (columnStep != 0 && column is not null)
        {
            var target = grid.Columns.IndexOf(column) + columnStep;
            while (target >= 1 && target < grid.Columns.Count && grid.Columns[target].IsReadOnly)
            {
                target += columnStep;
            }
            if (target < 1 || target >= grid.Columns.Count)
            {
                rowStep += columnStep;
                target = columnStep > 0 ? 1 : grid.Columns.Count - 1;
                while (target >= 1 && target < grid.Columns.Count && grid.Columns[target].IsReadOnly)
                {
                    target -= columnStep;
                }
            }
            if (target >= 1 && target < grid.Columns.Count) { grid.CurrentColumn = grid.Columns[target]; }
        }
        if (rowStep != 0)
        {
            grid.SelectedIndex = Math.Clamp(grid.SelectedIndex + rowStep, 0,
                (grid.ItemsSource?.Cast<object>().Count() ?? 1) - 1);
        }
        grid.Focus();
    }

    private void OnGridTextInput(object? sender, TextInputEventArgs e)
    {
        if (this.FindControl<DataGrid>("CompetitorGrid") is not { } grid
            || DataContext is not MainViewModel { IsCompetitorsSection: true }
            || !IsInsideGrid(e.Source, grid) || e.Source is TextBox or ComboBox
            || e.Source is Visual headerSource && headerSource.GetVisualAncestors().OfType<DataGridColumnHeader>().Any()
            || string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) { return; }
        if (!grid.BeginEdit()) { return; }
        var typed = e.Text;
        Dispatcher.UIThread.Post(() =>
        {
            var editor = grid.GetVisualDescendants().OfType<TextBox>()
                .FirstOrDefault(x => x.IsVisible && ReferenceEquals(x.DataContext, grid.SelectedItem));
            if (editor is not null)
            {
                editor.Text = typed;
                editor.CaretIndex = typed.Length;
                editor.Focus();
            }
            else
            {
                var combo = grid.GetVisualDescendants().OfType<ComboBox>()
                    .FirstOrDefault(x => x.IsVisible && ReferenceEquals(x.DataContext, grid.SelectedItem));
                if (combo is not null)
                {
                    combo.SelectedItem = CompetitorGridRow.GenderOptions.FirstOrDefault(x =>
                        x.StartsWith(typed, StringComparison.OrdinalIgnoreCase));
                    combo.Focus();
                }
            }
        });
        e.Handled = true;
    }

    private void Navigation_Click(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<ScrollViewer>("WorkspaceScroll") is { } scroll)
        {
            scroll.Offset = Vector.Zero;
        }
    }

    private void RestoreDeskChange_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DeskChangeLogEntry entry }
            && DataContext is MainViewModel viewModel)
        {
            viewModel.RestoreDeskChangeCommand.Execute(entry);
        }
    }

    private void PasteContext_Click(object? sender, RoutedEventArgs e)
        => (DataContext as MainViewModel)?.PasteFromExcelCommand.Execute(null);

    private void SelectAllContext_Click(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<DataGrid>("CompetitorGrid") is { } grid) { SelectAllCompetitors(grid); }
    }

    private static void SelectAllCompetitors(DataGrid grid)
    {
        grid.SelectedItems.Clear();
        if (grid.ItemsSource is null) { return; }
        foreach (var row in grid.ItemsSource.OfType<CompetitorGridRow>().Where(x => !x.IsPlaceholder))
        {
            grid.SelectedItems.Add(row);
        }
        grid.Focus();
    }

    private void CopyContext_Click(object? sender, RoutedEventArgs e)
        => (DataContext as MainViewModel)?.CopySelectedCompetitorCommand.Execute(null);

    private void DeleteContext_Click(object? sender, RoutedEventArgs e)
    {
        if (this.FindControl<DataGrid>("CompetitorGrid") is { } grid && DataContext is MainViewModel vm)
        {
            RemoveSelectedCompetitors(grid, vm);
        }
    }

    private static void RemoveSelectedCompetitors(DataGrid grid, MainViewModel vm)
    {
        var rows = grid.SelectedItems.OfType<CompetitorGridRow>().Where(x => !x.IsPlaceholder).ToArray();
        if (rows.Length == 0 && vm.SelectedCompetitorRow is { IsPlaceholder: false } selected)
        {
            rows = [selected];
        }
        vm.RemoveCompetitors(rows);
    }

    private void FocusFisSearch_Click(object? sender, RoutedEventArgs e)
        => this.FindControl<TextBox>("FisSearchInput")?.Focus();

    private void FisSearchResults_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is ListBox list && DataContext is MainViewModel vm)
        {
            vm.SetSelectedFisSearchResults(list.SelectedItems?.OfType<FisSearchResult>() ?? []);
        }
    }

    private void CompetitorGrid_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid grid && DataContext is MainViewModel viewModel)
        {
            viewModel.SetSelectedExportRows(grid.SelectedItems.OfType<CompetitorGridRow>());
        }
    }

    private void DatePickerButton_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
        {
            return;
        }

        var inputName = button.Name switch
        {
            "SeriesStartDatePickerButton" => "SeriesStartDateInput",
            "SeriesEndDatePickerButton" => "SeriesEndDateInput",
            "CompetitionDatePickerButton" => "CompetitionDateInput",
            "FisDatePickerButton" => "FisEffectiveDateInput",
            _ => null
        };
        if (inputName is null || this.FindControl<TextBox>(inputName) is not { } input)
        {
            return;
        }

        var calendar = new Avalonia.Controls.Calendar { MinWidth = 290, FirstDayOfWeek = DayOfWeek.Monday };
        var monthLabel = new TextBlock { Name = "DatePickerMonthLabel", Margin = new Thickness(10, 8, 10, 0), FontWeight = Avalonia.Media.FontWeight.SemiBold };
        var format = button.Name == "FisDatePickerButton" ? "yyyy-MM-dd" : "dd.MM.yyyy";
        if (DateTime.TryParseExact(input.Text, button.Name == "FisDatePickerButton"
                ? ["yyyy-MM-dd"] : ["dd.MM.yyyy", "d.M.yyyy"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            calendar.DisplayDate = date;
            calendar.SelectedDate = date;
        }
        monthLabel.Text = calendar.DisplayDate.ToString("MM MMMM yyyy", CultureInfo.CurrentCulture);
        calendar.DisplayDateChanged += (_, _) =>
            monthLabel.Text = calendar.DisplayDate.ToString("MM MMMM yyyy", CultureInfo.CurrentCulture);
        var flyout = new Flyout { Content = new StackPanel { Children = { monthLabel, calendar } } };
        button.Flyout = flyout;
        calendar.SelectedDatesChanged += (_, _) =>
        {
            if (calendar.SelectedDate is { } selected)
            {
                input.Text = selected.ToString(format, CultureInfo.InvariantCulture);
                flyout.Hide();
            }
        };
        flyout.ShowAt(button);
    }
}
