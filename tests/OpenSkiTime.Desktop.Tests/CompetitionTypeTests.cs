using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Avalonia;
using Avalonia.Media.Imaging;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task CategoryCanBeEditedThroughTheFormAndReopenedIndependentlyOfFisRules()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-category-edit-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost"); var date = new DateOnly(2026, 10, 2);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Test", "Test place", "Club", date, date, "FIN", "2026/27"));
            await workspace.SaveCompetitionAsync(null, new("Synthetic race", "SL1 W 2.10", date, Discipline.Slalom,
                RaceType.Fis, 2, 0, "0034", Calendar: new(2027, "Test place", "FIN", "NJR", "W", null)), series.Revision);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null); vm.Navigation.ShowCompetitionsCommand.Execute(null);
            vm.Competitions.SelectedCompetition = Assert.Single(vm.Series.Competitions);
            var window = new MainWindow { DataContext = vm, Width = 1280, Height = 900, WindowState = WindowState.Normal };
            window.Show(); window.UpdateLayout();
            var live = window.FindControl<Button>("CompetitionLiveTimingButton")!;
            Assert.True(live.IsEffectivelyVisible);
            vm.Competitions.SelectedCompetition = null;
            Assert.False(live.IsEffectivelyVisible);
            vm.Competitions.SelectedCompetition = Assert.Single(vm.Series.Competitions);
            Assert.True(live.IsEffectivelyVisible);
            var input = window.FindControl<ComboBox>("CompetitionCategoryInput")!;
            var rules = window.FindControl<CheckBox>("CompetitionFisCheckBox")!;
            // An editable choice: the FIS codes are offered, and a code that is not listed can still be typed.
            Assert.Equal("NJR", input.Text); Assert.True(input.IsEditable); Assert.True(input.IsEffectivelyVisible);
            Assert.Contains("NJR", input.Items.OfType<string>());
            foreach (var category in new[] { "FIS", "NC", "NJR" })
            {
                input.Text = category.ToLowerInvariant();
                Assert.Equal(category.ToLowerInvariant(), vm.Competitions.CompetitionCalendarCategory);
                await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
                Assert.False(vm.Window.IsError);
                var saved = Assert.Single((await workspace.ReadAsync()).Competitions).Values;
                Assert.Equal(category, saved.Calendar!.Category); Assert.Equal(RaceType.Fis, saved.RaceType);
                Assert.Equal(category, Assert.Single(vm.Series.Competitions).Values.Calendar!.Category);
            }
            rules.IsChecked = false; window.UpdateLayout();
            Assert.False(input.IsEffectivelyVisible); Assert.Equal("NJR", vm.Competitions.CompetitionCalendarCategory);
            rules.IsChecked = true; window.UpdateLayout();
            Assert.True(input.IsEffectivelyVisible); Assert.Equal("NJR", input.Text);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null); vm.Navigation.ShowCompetitionsCommand.Execute(null);
            vm.Competitions.SelectedCompetition = Assert.Single(vm.Series.Competitions); window.UpdateLayout();
            Assert.Equal("NJR", input.Text); Assert.True(rules.IsChecked);
            window.Close();
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task CompetitionCalendarFieldsAreSharedAndPersistFromTheCompetitionEditor()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-calendar-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost"); var date = new DateOnly(2026, 10, 2);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Test", "Default place", "Club", date, date, "FIN", "2026/27"));
            await workspace.SaveCompetitionAsync(null, new("Synthetic race", "SL W", date, Discipline.Slalom, RaceType.Fis, 1, 0, "0034"), series.Revision);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null); vm.Navigation.ShowCompetitionsCommand.Execute(null); vm.Competitions.SelectedCompetition = vm.Series.Competitions.Single();
            vm.Competitions.CompetitionLocation = "Competition place"; vm.Competitions.CompetitionNation = "SWE";
            vm.Competitions.CompetitionCalendarCategory = "NC"; vm.Competitions.CompetitionGender = "W";
            vm.Competitions.CompetitionTdLastName = "Testlastname"; vm.Competitions.CompetitionTdFirstName = "Testfirst"; vm.Competitions.CompetitionTdNation = "SWE"; vm.Competitions.CompetitionTdNumber = "1047";
            await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            var saved = (await workspace.ReadAsync()).Competitions.Single().Values.Calendar!;
            Assert.Equal("NC", saved.Category); Assert.Equal("Competition place", saved.Location); Assert.Equal("W", saved.Gender);
            Assert.Equal("TESTLASTNAME", saved.TechnicalDelegate!.LastName); Assert.Equal("1047", saved.TechnicalDelegate.Number);
            var window = new MainWindow { DataContext = vm, Width = 1366, Height = 900, WindowState = WindowState.Normal };
            window.Show(); window.UpdateLayout();
            Assert.Same(vm.Competitions.GetCompetitionDataCommand, window.FindControl<Button>("GetCompetitionDataButton")!.Command);
            var output = Environment.GetEnvironmentVariable("OPENSKITIME_M7_VISUAL_DIR");
            if (!string.IsNullOrWhiteSpace(output))
            {
                Directory.CreateDirectory(output);
                var scroll = window.FindControl<ScrollViewer>("WorkspaceScroll")!;
                scroll.Offset = new Vector(0, 250); window.UpdateLayout();
                using var bitmap = new RenderTargetBitmap(new PixelSize(1366, 900), new Vector(96, 96));
                bitmap.Render(window); bitmap.Save(Path.Combine(output, "competition-calendar.png"), PngBitmapEncoderOptions.Default);
            }
            await vm.Navigation.ShowResultsCommand.ExecuteAsync(null); await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            Assert.Equal("Competition place", vm.RaceSetup.WeatherLocation);
            Assert.Contains("TESTLASTNAME", vm.RaceSetup.ResultsTechnicalDelegateText); Assert.Contains("1047", vm.RaceSetup.ResultsTechnicalDelegateText);
            Assert.DoesNotContain(vm.RaceSetup.ResultsJury, x => x.Function == "TechnicalDelegate");
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Save race information") || Equals(x.Content, "Fetch FIS category"));
            window.Close();
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task CompetitionDefaultsToFisAndFieldsFollowTheCheckboxWithoutClearingValues()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-type-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 10, 2);
            var series = await workspace.CreateAsync(path, new("Test", "Test", "Club", date, date, "FIN", "2026/27"));
            await workspace.SaveCompetitionAsync(null, new("Club slalom", "SL", date, Discipline.Slalom, RaceType.Club, 2, 0), series.Revision);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            Assert.Equal(RaceType.Fis, vm.Competitions.CompetitionRaceType); Assert.True(vm.Competitions.IsCompetitionFis);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null); vm.Navigation.ShowCompetitionsCommand.Execute(null);
            vm.Competitions.SelectedCompetition = Assert.Single(vm.Series.Competitions);
            var window = new MainWindow { DataContext = vm, WindowState = WindowState.Normal, Width = 1280, Height = 820 };
            window.Show(); window.UpdateLayout();
            var picker = window.FindControl<CheckBox>("CompetitionFisCheckBox")!;
            Assert.Equal(false, picker.IsChecked); Assert.Equal("Use FIS rules", picker.Content);
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "LOCAL RACE CODE" || x.Text == "RACE TYPE");
            Assert.False(window.FindControl<StackPanel>("CompetitionFisCodeField")!.IsVisible);
            // A race without FIS rules has a regs-youth.fissi.fi registration codex in the same codex value.
            Assert.True(window.FindControl<StackPanel>("CompetitionCodexField")!.IsEffectivelyVisible);
            window.FindControl<TextBox>("CompetitionCodexInput")!.Text = "PS12";
            Assert.Equal("PS12", vm.Competitions.CompetitionFisCode);
            picker.IsChecked = true; window.UpdateLayout();
            Assert.False(window.FindControl<StackPanel>("CompetitionCodexField")!.IsEffectivelyVisible);
            Assert.True(vm.Competitions.IsCompetitionFis); Assert.True(window.FindControl<StackPanel>("CompetitionFisCodeField")!.IsVisible);
            vm.Competitions.CompetitionFisCode = "5573"; vm.Competitions.CompetitionHomologation = "123/10/26";
            await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.Equal(RaceType.Fis, Assert.Single((await workspace.ReadAsync()).Competitions).Values.RaceType);
            picker.IsChecked = false; window.UpdateLayout();
            // Without FIS rules only the FIS calendar fields go away; course, homologation, location and TD stay.
            Assert.False(window.FindControl<StackPanel>("CompetitionFisCodeField")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<ComboBox>("CompetitionSeasonInput")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<ComboBox>("CompetitionCategoryInput")!.IsEffectivelyVisible);
            Assert.False(window.FindControl<Button>("GetCompetitionDataButton")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<StackPanel>("CompetitionHomologationField")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<Button>("BrowseCompetitionHomologationsButton")!.IsEffectivelyVisible);
            Assert.True(window.FindControl<CheckBox>("SaveTdToAllRacesCheckBox")!.IsEffectivelyVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "LOCATION" && x.IsEffectivelyVisible);
            Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), x => x.Text == "FIRST NAME" && x.IsEffectivelyVisible);
            Assert.Equal("5573", vm.Competitions.CompetitionFisCode); Assert.Equal("123/10/26", vm.Competitions.CompetitionHomologation);
            await vm.Competitions.SaveCompetitionCommand.ExecuteAsync(null);
            Assert.Equal("5573", Assert.Single((await workspace.ReadAsync()).Competitions).Values.FisCode);
            vm.Competitions.NewCompetitionCommand.Execute(null); window.UpdateLayout();
            Assert.Equal(true, picker.IsChecked); Assert.True(vm.Competitions.IsCompetitionFis);
            await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(Assert.Single(vm.Series.Competitions), 1));
            window.UpdateLayout();
            Assert.False(window.GetVisualDescendants().OfType<DrawView>().Single().FindControl<DataGrid>("DrawStartListGrid")!.Columns.Single(x => Equals(x.Header, "FIS PTS")).IsVisible);
            await vm.Navigation.ShowResultsCommand.ExecuteAsync(null); await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            Assert.False(vm.Results.ResultsIsFis);
            var results = window.GetVisualDescendants().OfType<ResultsView>().Single();
            Assert.False(results.FindControl<TabControl>("ResultsTabs")!.IsVisible);
            window.Close();
        }
        finally { Directory.Delete(folder, true); }
    }
}
