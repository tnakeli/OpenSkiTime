using Avalonia;
using Avalonia.Headless.XUnit;
using Avalonia.Controls;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task RaceInformationAutosavesPartialRowsAndInvalidValuesBlockFileChanges()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-information-autosave-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost"); var date = new DateOnly(2026, 10, 2);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var series = await workspace.CreateAsync(path, new("Test", "Test place", "Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("Test", "SL W", date, Discipline.Slalom, RaceType.Fis, 1, 0, "0034"), series.Revision);
            var id = series.Competitions[0].Id;
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null); await vm.Navigation.ShowResultsCommand.ExecuteAsync(null); await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            vm.RaceSetup.ResultsRuns[0].Snow = "Hard"; vm.RaceSetup.ResultsRuns[0].AddForerunnerCommand.Execute(null);
            SavedRaceInformation? saved = null;
            for (var i = 0; i < 30 && saved is null; i++) { await Task.Delay(100); saved = await workspace.ReadRaceInformationAsync(id); }
            Assert.NotNull(saved); Assert.Equal("Hard", saved.Values.Runs[0].Weather!.Snow);
            Assert.Equal("", Assert.Single(saved.Values.Runs[0].Forerunners!).Person.FirstName);
            vm.RaceSetup.ResultsRuns[0].Gates = "invalid"; vm.RaceSetup.ResultsRuns[0].Snow = "Soft";
            Assert.False(await vm.RaceSetup.FlushRaceInformationAsync()); Assert.Contains("Not saved", vm.RaceSetup.RaceInformationStatus);
            Assert.Equal("Hard", (await workspace.ReadRaceInformationAsync(id))!.Values.Runs[0].Weather!.Snow);
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            Assert.True(vm.Window.IsError); Assert.Equal("invalid", vm.RaceSetup.ResultsRuns[0].Gates);
            vm.RaceSetup.ResultsRuns[0].Gates = "45"; Assert.True(await vm.RaceSetup.FlushRaceInformationAsync());
            await workspace.BackupAsync(path + ".bak"); await workspace.CloseAsync(); await workspace.OpenAsync(path + ".bak");
            saved = await workspace.ReadRaceInformationAsync(id);
            Assert.Equal("Soft", saved!.Values.Runs[0].Weather!.Snow); Assert.Equal(45, saved.Values.Runs[0].Gates);
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public async Task SubmissionOutcomeAndResumeIdStayWithTheSelectedXmlRevision()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var window = new Window();
        using var vm = new DesktopViewModels(workspace, new AvaloniaFileDialogs(window));
        var first = new ApprovedResult(Guid.NewGuid(), Guid.NewGuid(), 1, Guid.NewGuid(), null,
            "synthetic", DateTimeOffset.UnixEpoch, "Synthetic TD", "FIN9991.xml", [1], 0m, 0m);
        var second = first with { Id = Guid.NewGuid(), CompetitionId = Guid.NewGuid(), XmlFileName = "FIN9992.xml" };
        Assert.False(vm.Results.CanSendToFis); Assert.True(vm.Results.NoSubmissionOutcome);
        vm.Results.SelectedResultApproval = first;
        vm.Results.ResultSubmissionId = "00000000-0000-0000-0000-000000000123";
        vm.Results.ResultSubmissionOutcome = new FisUploadOutcome(FisUploadTone.Progress, "First upload pending", "", "", true, "TEST", vm.Results.ResultSubmissionId,
            "FIN9991.xml", "10:00:00", "", [], [], "First response");
        Assert.True(vm.Results.CanCheckResultsSubmission); Assert.True(vm.Results.HasSubmissionOutcome);
        vm.Results.IsSubmissionBusy = true; Assert.False(vm.Results.CanCheckResultsSubmission);
        vm.Results.IsSubmissionBusy = false;
        vm.Results.SelectedResultApproval = second;
        Assert.Equal("", vm.Results.ResultSubmissionId); Assert.Null(vm.Results.ResultSubmissionOutcome);
        Assert.False(vm.Results.CanCheckResultsSubmission);
        vm.Results.SelectedResultApproval = first;
        Assert.Equal("First upload pending", vm.Results.ResultSubmissionOutcome!.Title); Assert.Equal("First response", vm.Results.ResultSubmissionOutcome.RawResponse);
        Assert.True(vm.Results.CanCheckResultsSubmission);
        vm.Results.SelectedResultApproval = null; Assert.Null(vm.Results.ResultSubmissionOutcome);
    }

    [AvaloniaFact]
    public async Task RaceInformationCanBePreparedBeforeTimingAndDraftsStayWithTheirCompetition()
    {
        var folder = Path.Combine(Path.GetTempPath(), "openskitime-race-information-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var path = Path.Combine(folder, "test.ost");
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
            var date = new DateOnly(2026, 10, 2);
            var series = await workspace.CreateAsync(path, new("Test", "Test location", "Test club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null, new("First", "SL1", date, Discipline.Slalom, RaceType.Fis, 2, 0, "0034", CourseName: "Existing course"), series.Revision);
            series = await workspace.SaveCompetitionAsync(null, new("Second", "SL2", date, Discipline.Slalom, RaceType.Fis, 1, 0, "0035"), series.Revision);
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null); await vm.Navigation.ShowResultsCommand.ExecuteAsync(null);
            await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            Assert.Equal(2, vm.RaceSetup.ResultsRuns.Count); Assert.Equal("Test location", vm.RaceSetup.WeatherLocation);
            var first = vm.Results.ResultsCompetition!;
            vm.Results.ResultsCategory = "FIS";
            var window = new Window { Width = 1366, Height = 900, Content = new ResultsView { DataContext = vm.Results } };
            window.Show(); window.UpdateLayout();
            window.GetVisualDescendants().OfType<TabControl>().Single(x => x.Name == "ResultsTabs").SelectedIndex = 2;
            window.UpdateLayout();
            var jury = window.GetVisualDescendants().OfType<DataGrid>().Single(x => ReferenceEquals(x.ItemsSource, vm.RaceSetup.ResultsJury));
            jury.SelectedIndex = 0; jury.CurrentColumn = jury.Columns.Single(x => Equals(x.Header, "SURNAME"));
            Assert.True(jury.BeginEdit()); window.UpdateLayout();
            jury.GetVisualDescendants().OfType<TextBox>().Single().Text = "Delegate";
            Assert.True(jury.CommitEdit()); Assert.Equal("Delegate", vm.RaceSetup.ResultsJury[0].LastName);
            window.Close();
            vm.RaceSetup.ResultsJury[0].FirstName = "Test"; vm.RaceSetup.ResultsJury[0].Nation = "FIN";
            vm.RaceSetup.ResultsRuns[0].AddForerunnerCommand.Execute(null);
            vm.RaceSetup.ResultsRuns[0].Forerunners[0].FirstName = "Test"; vm.RaceSetup.ResultsRuns[0].Forerunners[0].LastName = "RUNNER";
            vm.RaceSetup.ResultsRuns[0].Forerunners[0].Nation = "FIN";
            vm.RaceSetup.ResultsRuns[1].Snow = "Hard";
            vm.Results.ResultsCompetition = vm.Series.FisCompetitions.Single(x => x.Id != first.Id);
            await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            Assert.Single(vm.RaceSetup.ResultsRuns); Assert.Equal("", vm.RaceSetup.ResultsJury[0].LastName);
            vm.Results.ResultsCompetition = first; await vm.Results.LoadResultsCommand.ExecuteAsync(null);
            Assert.Equal("Delegate", vm.RaceSetup.ResultsJury[0].LastName); Assert.Equal("Hard", vm.RaceSetup.ResultsRuns[1].Snow);
            Assert.True(await vm.RaceSetup.FlushRaceInformationAsync());
            Assert.Contains("saved", vm.RaceSetup.RaceInformationStatus, StringComparison.OrdinalIgnoreCase);
            var saved = (await workspace.ReadRaceInformationAsync(first.Id))!;
            Assert.Single(saved.Values.Runs[0].Forerunners!); Assert.Equal("Existing course", saved.Values.Runs[0].Course);
            using var fresh = new DesktopViewModels(workspace, new FileDialogsStub { NewPath = path, OpenPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await fresh.Series.OpenSeriesCommand.ExecuteAsync(null); await fresh.Navigation.ShowResultsCommand.ExecuteAsync(null);
            await fresh.Results.LoadResultsCommand.ExecuteAsync(null);
            Assert.Equal("Hard", fresh.RaceSetup.ResultsRuns[1].Snow); Assert.Equal("DELEGATE", fresh.RaceSetup.ResultsJury[0].LastName);
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaFact]
    public void RaceInformationRunCardsWrapTwoPerRow()
    {
        // Four runs (the editor allows up to nine) stay readable: two cards per row, never squeezed onto one row.
        var runs = Enumerable.Range(1, 4).Select(n => new RaceRunEditor(new(n, new("", "", "")))).ToArray();
        var view = new RaceInformationView { DataContext = new { ResultsRuns = runs, ResultsJury = Array.Empty<object>() } };
        var window = new Window { Content = new ScrollViewer { Content = view, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }, Width = 1280, Height = 900 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var cards = view.GetVisualDescendants().OfType<RaceRunView>().ToArray();
            Assert.Equal(4, cards.Length);
            Assert.Equal(2, cards.Select(x => Math.Round(x.TranslatePoint(default, view)!.Value.Y)).Distinct().Count());
            Assert.All(cards, x => Assert.True(x.Bounds.Width > 500, $"Run card is only {x.Bounds.Width:0} px wide."));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void ForecastApplyButtonsWrapInsideTheWeatherCardForNineRuns()
    {
        var runs = Enumerable.Range(1, 9).Select(n => new RaceRunEditor(new(n, new("", "", "")))).ToArray();
        var view = new RaceInformationView { DataContext = new { ResultsRuns = runs, ResultsJury = Array.Empty<object>() } };
        var window = new Window { Content = new ScrollViewer { Content = view, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled }, Width = 980, Height = 900 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var list = view.FindControl<ItemsControl>("ApplyWeatherButtons")!;
            var right = list.TranslatePoint(new Point(list.Bounds.Width, 0), view)!.Value.X;
            var buttons = list.GetVisualDescendants().OfType<Button>().ToArray();
            Assert.Equal(9, buttons.Length);
            Assert.All(buttons, b => Assert.True(b.TranslatePoint(new Point(b.Bounds.Width, 0), view)!.Value.X <= right + 0.5, $"{b.Content} is cut off."));
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData("9:30", "09:30")]
    [InlineData(" 9.30 ", "09:30")]
    [InlineData("09:30", "09:30")]
    [InlineData("13.05", "13:05")]
    [InlineData("", "")]
    [InlineData("noon", "noon")]
    public void RunStartTimeAcceptsAOneDigitHour(string typed, string saved)
        => Assert.Equal(saved, new RaceRunEditor(new(1, new("", "", ""))) { StartTime = typed }.Values.StartTime);

    [AvaloniaFact]
    public void ForecastSelectionAndFisSuggestionsPreserveManualValues()
    {
        var run = new RaceRunEditor(new(1, new("Test", "Setter", "FIN"), Course: "Manual course", Weather: new("Manual condition", "Hard", 0m, -1m)));
        run.FillEmpty("Course", "Imported course"); run.FillEmpty("Start altitude", "498 m");
        run.ApplyForecast(new(new DateTime(2026, 10, 2, 10, 0, 0), "Europe/Helsinki", 3.5m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        Assert.Equal("Manual course", run.Course); Assert.Equal("498", run.StartAltitude);
        Assert.Equal("Manual condition", run.Conditions); Assert.Equal("Hard", run.Snow);
        Assert.Equal(0m, run.Values.Weather!.StartTemperature); Assert.Equal(-1m, run.Values.Weather.FinishTemperature);
        Assert.Contains("3.5 °C", run.WeatherSource, StringComparison.Ordinal);
        Assert.DoesNotContain("Synthetic source", run.WeatherSource, StringComparison.Ordinal);
        Assert.Equal(3.5m, run.Values.Weather.UnlocatedTemperature);
        run.ApplyForecast(new(new DateTime(2026, 10, 2, 11, 0, 0), "Europe/Helsinki", 4.0m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        Assert.Equal(4.0m, run.Values.Weather.UnlocatedTemperature);
        // Reopened from the saved values (4.0 comes back as 4): a new forecast still replaces the earlier forecast value.
        var reopened = new RaceRunEditor(run.Values with { Weather = run.Values.Weather with { UnlocatedTemperature = 4m } });
        reopened.ApplyForecast(new(new DateTime(2026, 10, 2, 13, 0, 0), "Europe/Helsinki", -1.5m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        Assert.Equal(-1.5m, reopened.Values.Weather!.UnlocatedTemperature);
        run.UnlocatedTemperature = "2";
        run.ApplyForecast(new(new DateTime(2026, 10, 2, 12, 0, 0), "Europe/Helsinki", 5.0m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        Assert.Equal(2m, run.Values.Weather.UnlocatedTemperature);
        // A typed value equal to a forecast is still the operator's: a later forecast never replaces it, also after reopening.
        var typed = new RaceRunEditor(new(2, new("", "", ""))) { UnlocatedTemperature = "3.5" };
        typed.ApplyForecast(new(new DateTime(2026, 10, 2, 10, 0, 0), "Europe/Helsinki", 3.5m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        typed.ApplyForecast(new(new DateTime(2026, 10, 2, 11, 0, 0), "Europe/Helsinki", 4.0m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        Assert.Equal(3.5m, typed.Values.Weather!.UnlocatedTemperature);
        var typedReopened = new RaceRunEditor(typed.Values);
        typedReopened.ApplyForecast(new(new DateTime(2026, 10, 2, 12, 0, 0), "Europe/Helsinki", 5.0m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        Assert.Equal(3.5m, typedReopened.Values.Weather!.UnlocatedTemperature);
        // Retyping a forecast-filled value makes it the operator's in the saved provenance too: after save and reopen a
        // later forecast leaves it alone.
        var retyped = new RaceRunEditor(new(3, new("", "", "")));
        retyped.ApplyForecast(new(new DateTime(2026, 10, 2, 10, 0, 0), "Europe/Helsinki", 4.0m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        retyped.UnlocatedTemperature = "4";
        var retypedReopened = new RaceRunEditor(retyped.Values);
        retypedReopened.ApplyForecast(new(new DateTime(2026, 10, 2, 11, 0, 0), "Europe/Helsinki", 5.0m, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        Assert.Equal(4m, retypedReopened.Values.Weather!.UnlocatedTemperature);
        // An hour without a temperature removes the earlier forecast's value instead of leaving it under new provenance.
        reopened.ApplyForecast(new(new DateTime(2026, 10, 2, 14, 0, 0), "Europe/Helsinki", null, 3, "Synthetic source", DateTimeOffset.UnixEpoch));
        Assert.Null(reopened.Values.Weather!.UnlocatedTemperature);
        run.AddForerunnerCommand.Execute(null); run.AddForerunnerCommand.Execute(null);
        Assert.Equal("A", run.Forerunners[0].Letter); Assert.Equal("B", run.Forerunners[1].Letter);
        run.SelectedForerunner = run.Forerunners[0]; run.RemoveForerunnerCommand.Execute(null);
        Assert.Equal("B", Assert.Single(run.Forerunners).Letter);
    }

    [AvaloniaFact]
    public async Task WeatherRunButtonUsesTheSelectedForecastHour()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var window = new Window { Width = 1366, Height = 900 };
        using var vm = new DesktopViewModels(workspace, new AvaloniaFileDialogs(window));
        var run = new RaceRunEditor(new(1, new("", "", "")));
        vm.RaceSetup.ResultsRuns.Add(run);
        vm.RaceSetup.SelectedWeatherHour = new(new DateTime(2026, 10, 2, 10, 0, 0), "Europe/Helsinki", 3.5m, 0, "Synthetic source", DateTimeOffset.UnixEpoch);
        window.Content = new RaceInformationView { DataContext = vm.RaceSetup };
        window.Show(); window.UpdateLayout();
        var button = window.GetVisualDescendants().OfType<Button>().Single(x => Equals(x.Content, "Apply to Run 1"));
        Assert.NotNull(button.Command); Assert.Same(run, button.CommandParameter); Assert.True(button.IsEnabled);
        button.Command.Execute(button.CommandParameter);
        Assert.Equal("Clear", run.Conditions); Assert.Contains("3.5 °C", run.WeatherSource, StringComparison.Ordinal);
        Assert.Equal("", run.StartTemperature); Assert.Equal("", run.FinishTemperature);
        window.Close();
    }
}
