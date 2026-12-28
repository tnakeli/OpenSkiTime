using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Domain;
using OpenSkiTime.LiveTiming;
using OpenSkiTime.Persistence;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Tests;

public partial class DesktopWorkflowTests
{
    [AvaloniaFact]
    public async Task LateEntryDialogAuditsOfflinePointsWhenTheSavedDisciplineIsBlank()
    {
        var folder = Directory.CreateTempSubdirectory("ost-late-points-ui-").FullName;
        try
        {
            var date = new DateOnly(2026, 9, 27);
            var path = Path.Combine(folder, "points.ost");
            var decoders = new AlgeDecoderFactory();
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(decoders), decoders);
            var series = await workspace.CreateAsync(path,
                new("Synthetic", "Test", "Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null,
                new("Synthetic slalom", "SL", date, Discipline.Slalom, RaceType.Fis, 2, 0, "9989"), series.Revision);
            var race = Assert.Single(series.Competitions);
            var first = await workspace.SaveDeskRowAsync(null, new("Fixture", "Original", 2000, "990010", "FIN", "Club", Gender.Female),
                race.Id, true, null, series.Revision);
            var athlete = new CompetitorValues("EXTRA", "Synthetic", 2001, "990011", "FIN", "Club", Gender.Female);
            var registered = await workspace.SaveDeskRowAsync(null, athlete, race.Id, false, null, first.Revision);
            var official = new FisPointsListInfo("DRAW", "Draw edition", date, date);
            var savedPoints = new CompetitorFisPoints(official.Code, null, null, null, 82m, null);
            var registeredPoints = await workspace.ApplyDeskBatchAsync(new(series.Id, registered.Revision,
                [new(registered.Value.Id, athlete, [], savedPoints, true)], [], [official]));
            var plan = FisStartOrder.FirstRun(race.Id, race.Values, Gender.Female,
                [new(first.Value.Id, first.Value.Values, null)], official.ToSource(), new(), "fixed-seed");
            var startList = Assert.Single((await workspace.SaveStartListAsync(new(plan, registeredPoints.Revision,
                "Timer", "Initial draw", DateTimeOffset.UnixEpoch))).Revisions);
            var offlineAthlete = new FisAthlete("990011", "EXTRA", "Synthetic", 2001, Gender.Female, "FIN", "Club", null,
                new Dictionary<string, decimal> { ["SL"] = 62.5m });
            var archive = new FisPointsList("ARCHIVE", "Archive edition", date.AddDays(-7), date.AddDays(-7), date.AddDays(-1),
                new Dictionary<string, FisAthlete> { [offlineAthlete.Code] = offlineAthlete });
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" },
                fisStore: new FisLocalStore(folder), recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(race, 1));
            Assert.False(vm.Window.IsError, vm.Window.StatusMessage);
            await workspace.Timing!.CorrectAsync(new(DecisionKind.Time, CompetitorId: first.Value.Id, Hundredths: 5275),
                "Timer", "Synthetic result");
            vm.Live.LiveTimeZone = "UTC";
            await vm.Live.BuildLiveSnapshotAsync();
            var before = vm.Live.PublishedLiveSnapshot!;
            var owner = new Window();
            owner.Show();
            try
            {
                var dialog = new LateEntryDialog(startList, await workspace.ReadCompetitorDeskAsync(), archive, [], "Timer", false,
                    request => workspace.AddLateCompetitorAsync(request));
                var dialogResult = dialog.ShowDialog<DeskMutationResult<StartListRevision>?>(owner);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                async Task WaitUntil(Func<bool> predicate)
                {
                    while (!predicate()) { await Task.Delay(10, timeout.Token); }
                }
                dialog.FindControl<TextBox>("LateSearch")!.Text = offlineAthlete.Code;
                var results = dialog.FindControl<ListBox>("LateMatches")!;
                await WaitUntil(() => results.Items.Count == 2);
                // No separate manual mode: the found competitor fills fields that stay editable, and editing one turns the
                // entry into a typed competitor without the found record or its points.
                Assert.DoesNotContain(dialog.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Enter manually"));
                results.SelectedIndex = 1;
                var surname = dialog.FindControl<TextBox>("LateSurname")!;
                Assert.Equal("EXTRA", surname.Text);
                Assert.True(surname.IsEffectivelyEnabled);
                Assert.Contains("ARCHIVE", dialog.FindControl<TextBlock>("LatePointsStatus")!.Text, StringComparison.Ordinal);
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Same(results.Items[1], results.SelectedItem); // Filling the fields is no edit.
                surname.Text = "EXTRAS";
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Null(results.SelectedItem);
                Assert.Equal("EXTRAS", surname.Text);
                Assert.Equal("Synthetic", dialog.FindControl<TextBox>("LateFirstName")!.Text);
                Assert.Equal("No verified discipline points selected.", dialog.FindControl<TextBlock>("LatePointsStatus")!.Text);
                results.SelectedIndex = 0; // The existing registration precedes the matched offline record.
                Avalonia.Threading.Dispatcher.UIThread.RunJobs();
                Assert.Equal("EXTRA", surname.Text);
                Assert.Same(results.Items[0], results.SelectedItem);
                dialog.FindControl<TextBox>("LateReason")!.Text = "Omitted competitor";
                dialog.FindControl<TextBox>("LateJuryReference")!.Text = "Jury minute 8";
                var acknowledgement = dialog.FindControl<CheckBox>("LateMissingPoints")!;
                Assert.True(acknowledgement.IsVisible);
                Assert.Contains("ARCHIVE", dialog.FindControl<TextBlock>("LatePointsStatus")!.Text, StringComparison.Ordinal);
                var save = dialog.FindControl<Button>("SaveLateCompetitor")!;
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await WaitUntil(() => !string.IsNullOrEmpty(dialog.FindControl<TextBlock>("LateError")!.Text));
                Assert.Contains("acknowledge missing points", dialog.FindControl<TextBlock>("LateError")!.Text, StringComparison.Ordinal);
                Assert.False(dialogResult.IsCompleted);
                acknowledgement.IsChecked = true;
                save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.NotNull(await dialogResult.WaitAsync(timeout.Token));

                var stored = await workspace.ReadStartListsAsync(race.Id);
                var late = Assert.Single(Assert.Single(stored.Revisions).Plan.Changes!).LateEntry!;
                Assert.Equal(registered.Value.Id, late.Entrant.CompetitorId);
                Assert.Null(late.Entrant.Points);
                Assert.Equal(62.5m, late.OtherEditionPoints);
                Assert.Equal("ARCHIVE", late.PointsSource!.Code);
                Assert.Equal(savedPoints, (await workspace.ReadCompetitorDeskAsync()).FisPointsOf(registered.Value.Id));
                // The timing workspace has committed, but the view model has not received the dialog result.
                await vm.Live.BuildLiveSnapshotAsync();
                var published = vm.Live.PublishedLiveSnapshot!;
                Assert.Equal([1, 2], published.Competitors.Select(x => x.Bib).Order());
                published.Validate();
                var run = Assert.Single(published.Runs);
                Assert.Equal([1, 2], run.StartOrder);
                Assert.Equal(late.At, run.ListCreatedAt);
                Assert.NotEqual(Assert.Single(before.Runs).ListCreatedAt, run.ListCreatedAt);
                var competitor = Assert.Single(published.Competitors, x => x.Bib == 2);
                Assert.Equal(("EXTRA", "Synthetic", "990011"), (competitor.LastName, competitor.FirstName, competitor.FisCode));
                var waiting = Assert.Single(run.Results, x => x.Bib == 2);
                Assert.Equal(LiveStatus.Ready, waiting.Status);
                Assert.Null(waiting.Hundredths);
                var result = Assert.Single(run.Results, x => x.Bib == 1);
                Assert.Equal((LiveStatus.Finished, 5275L), (result.Status, result.Hundredths!.Value));
            }
            finally { owner.Close(); }
        }
        finally { Directory.Delete(folder, true); }
    }

    [AvaloniaTheory]
    [InlineData(RaceType.Club)]
    [InlineData(RaceType.Fis)]
    public async Task AddCompetitorUsesTheSameDialogFromStartListsAndActiveTiming(RaceType raceType)
    {
        var folder = Directory.CreateTempSubdirectory("ost-late-entry-ui-").FullName;
        try
        {
            var path = Path.Combine(folder, "synthetic.ost");
            var date = new DateOnly(2026, 9, 27);
            var cache = new FisLocalStore(folder);
            await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
            var series = await workspace.CreateAsync(path, new("Synthetic", "Test", "Club", date, date, "FIN", "2026/27"));
            series = await workspace.SaveCompetitionAsync(null,
                new("Synthetic slalom", "SL", date, Discipline.Slalom, raceType, 2, 0, "9989"), series.Revision);
            var competition = Assert.Single(series.Competitions);
            var saved = await workspace.SaveDeskRowAsync(null, new("Fixture", "Original", 2000, "990010", "FIN", "Club", Gender.Female),
                competition.Id, true, null, series.Revision);
            DrawEntrant[] entries = [new(saved.Value.Id, saved.Value.Values, null, raceType == RaceType.Club ? "All" : "")];
            var plan = raceType == RaceType.Fis
                ? FisStartOrder.FirstRun(competition.Id, competition.Values, Gender.Female, entries,
                    new("SYNTH", date, date), new(), "fixed-seed")
                : FlexStartOrder.FirstRun(competition.Id, competition.Values, null, entries,
                    PointsListSource.None, new(), new([new("All", ["All"], new(), new(), "fixed-seed")]));
            await workspace.SaveStartListAsync(new(plan, saved.Revision, "Timer", "Initial draw", DateTimeOffset.UnixEpoch));
            using var vm = new DesktopViewModels(workspace, new FileDialogsStub { OpenPath = path, NewPath = path, BackupPath = path + ".bak" },
                fisStore: cache, recentSeriesStore: new RecentSeriesStore(folder));
            await vm.Series.OpenSeriesCommand.ExecuteAsync(null);
            var window = new MainWindow { DataContext = vm, Width = 1366, Height = 900, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                async Task AddFrom(string buttonName, string athleteCode, string expectedBib)
                {
                    window.UpdateLayout();
                    var button = Assert.Single(window.GetVisualDescendants().OfType<Button>(), x => x.Name == buttonName);
                    Assert.True(button.IsVisible);
                    button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitTimingAsync(vm, () => window.OwnedWindows.OfType<LateEntryDialog>().Any());
                    var dialog = Assert.IsType<LateEntryDialog>(Assert.Single(window.OwnedWindows));
                    void Set(string name, string value) => dialog.FindControl<TextBox>(name)!.Text = value;
                    Assert.Equal(expectedBib, dialog.FindControl<TextBox>("LateBib")!.Text);
                    Set("LateSurname", "Extra" + expectedBib);
                    Set("LateFirstName", "Synthetic");
                    Set("LateYear", "2001");
                    Set("LateCode", athleteCode);
                    Set("LateNation", "FIN");
                    Set("LateOperator", "Jury secretary");
                    Set("LateReason", "Omitted competitor");
                    Set("LateJuryReference", "Minute 07");
                    dialog.FindControl<ComboBox>("LateGender")!.SelectedItem = Gender.Female;
                    dialog.FindControl<CheckBox>("LateMissingPoints")!.IsChecked = true;
                    dialog.FindControl<Button>("SaveLateCompetitor")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await WaitTimingAsync(vm, () => window.OwnedWindows.Count == 0);
                }

                await vm.Draw.OpenDrawRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                await AddFrom("DrawAddCompetitorButton", "990011", "2");
                await vm.Timing.OpenTimingRunCommand.ExecuteAsync(new DrawDestination(competition, 1));
                UseSimulatorTiming(vm, 2);
                await vm.Timing.StartTimingAsync();
                Assert.True(vm.Timing.IsTimingConnected, vm.Window.StatusMessage);
                await AddFrom("TimingAddCompetitorButton", "990012", "3");
                await WaitTimingAsync(vm, () => vm.Timing.AtStartRows.Count == 3);
                Assert.Equal(2, (await new SqliteAuditTrailReader().ReadAsync(path, new(Source: "ChangeLog", Operator: "Jury secretary"))).Records.Count);
                Assert.Equal([3, 2, 1], vm.Timing.AtStartRows.Select(x => x.Bib));
                await WaitTimingAsync(vm, () => vm.Competitors.VisibleCompetitors.Any(x => x.FederationCode == "990012"));
                Assert.True(workspace.Timing!.IsActive);
                await workspace.Timing.StopAsync();
            }
            finally { window.Close(); }
        }
        finally { Directory.Delete(folder, true); }
    }
}
