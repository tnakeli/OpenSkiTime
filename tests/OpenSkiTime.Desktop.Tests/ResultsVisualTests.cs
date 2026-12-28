using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Persistence;
using Xunit;

namespace OpenSkiTime.Tests;

public sealed class ResultsVisualTests
{
    [AvaloniaFact]
    public async Task PenaltyReviewViewRendersAtLaptopWidth()
    {
        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore());
        var window = new Window { Width = 1366, Height = 900, WindowState = WindowState.Normal };
        using var vm = new DesktopViewModels(workspace, new AvaloniaFileDialogs(window));
        vm.Results.ResultsCompetition = new CompetitionDetails(Guid.NewGuid(),
            new("Northern Slalom", "SL Women", new(2026, 9, 28), Discipline.Slalom, RaceType.Fis, 2, 0, "1234"));
        vm.Series.Competitions.Add(vm.Results.ResultsCompetition);
        vm.Results.ResultsState = "10 classified · 2 not classified. Review penalty and race information with the TD.";
        vm.Results.ResultsPointsList = "FIS list 1327 · valid 2026-09-24 – 2026-09-30";
        vm.RaceSetup.ResultsPointsValidity = "Effective 2026-09-24–2026-09-30";
        foreach (var run in vm.RaceSetup.ResultsRuns)
        {
            run.Course = "Test slope"; run.StartAltitude = "498"; run.FinishAltitude = "317";
            run.Drop = "181"; run.Length = "640"; run.Homologation = "12345/11/26";
            run.Conditions = "Clear"; run.Snow = "Hard"; run.StartTemperature = "0.0"; run.FinishTemperature = "-1.0";
            run.AddForerunnerCommand.Execute(null);
            run.Forerunners[0].FirstName = "Test"; run.Forerunners[0].LastName = "RUNNER"; run.Forerunners[0].Nation = "FIN";
        }
        vm.Results.ResultsPenaltyFigures = new("85.00", "80.00", "62.00", "10.30", "23.00", "");
        vm.Results.ResultsRuleSource = "FIS list 1327 · FIS · race level 3 · Female · FIS Points Rules 2026/27";
        vm.Results.ResultsRuleFigures = new("730", "165.00", "0.00", "8.00", "23.00", "999.00");
        var approval = new ApprovedResult(Guid.NewGuid(), vm.Results.ResultsCompetition.Id, 1, Guid.NewGuid(), null,
            "synthetic-fingerprint", DateTimeOffset.UnixEpoch, "Synthetic TD", "FIN9991.xml", [1], 10m, 10m);
        vm.Results.ResultApprovals.Add(approval); vm.Results.SelectedResultApproval = approval;
        vm.Results.ResultSubmissionId = "00000000-0000-0000-0000-000000000123";
        vm.Results.ResultSubmissionOutcome = new FisUploadOutcome(FisUploadTone.Success, "Test passed · FIS processed the file", "Nothing was stored at FIS: this was a test.", "",
            true, "TEST · simulate success", vm.Results.ResultSubmissionId, "FIN9991.xml", "10:38:53", "1 file · 0 queued · 1 processed · 0 rejected",
            [new("FIN9991.xml", "Processed", FisUploadTone.Success, "Synthetic result", "AL 2027 · codex 9991", "10:39:53")], [],
            "{\"testMode\":true,\"summary\":{\"isComplete\":true},\"files\":[{\"status\":\"processed\",\"comments\":\"Synthetic result\"}]}");
        for (var i = 1; i <= 12; i++)
        {
            vm.Results.ResultRows.Add(new(i <= 10 ? i.ToString(System.Globalization.CultureInfo.InvariantCulture) : "—", i,
                (990000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), "RACER " + i,
                "0:52.31", i <= 10 ? "0:51.42" : "—", i <= 10 ? "1:43.73" : "—",
                i <= 10 ? "Finished" : "DNF 2", i <= 10 ? "37.12" : "") { Surname = "RACER", FirstName = "Test " + i });
            if (i <= 5)
            {
                vm.Results.ResultBestClassified.Add(new(i, "RACER " + i, "15.00", "15.00", "12.00", ""));
                vm.Results.ResultBestStarted.Add(new(i, "RACER " + i, "15.00", "15.00", "—", ""));
            }
            if (i <= 10) { vm.Results.ResultTopTen.Add(new(i, "RACER " + i, "15.00", i <= 5 ? "15.00" : "—", "12.00", i <= 5 ? "Best 5" : "", i.ToString(System.Globalization.CultureInfo.InvariantCulture), "990001", "2007", "FIN", "Finished", i <= 5 ? "12.00" : "—")); }
        }
        window.Content = new ResultsView { DataContext = vm.Results };
        window.Show(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        var tabs = window.GetVisualDescendants().OfType<TabControl>().Single(x => x.Name == "ResultsTabs");
        Assert.True(tabs.IsVisible);
        Assert.Equal(["Results", "Penalty", "Race information", "FIS XML"], tabs.Items.OfType<TabItem>().Select(x => x.Header as string));
        var output = Environment.GetEnvironmentVariable("OPENSKITIME_M7_VISUAL_DIR");
        void Show(int tab, string? screenshot)
        {
            tabs.SelectedIndex = tab; window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            if (string.IsNullOrWhiteSpace(output) || screenshot is null) { return; }
            Directory.CreateDirectory(output);
            using var bitmap = new RenderTargetBitmap(new PixelSize(1366, 900), new Vector(96, 96));
            bitmap.Render(window); bitmap.Save(Path.Combine(output, screenshot), PngBitmapEncoderOptions.Default);
        }
        Show(0, "results-review.png");
        Assert.Equal(12, window.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "ResultsGrid").ItemsSource!.Cast<object>().Count());
        Show(1, "results-penalty.png");
        var texts = window.GetVisualDescendants().OfType<TextBlock>().Where(x => x.IsEffectivelyVisible).Select(x => x.Text).ToArray();
        Assert.Contains("730", texts); Assert.Contains("999.00", texts);
        Assert.Equal("23.00", window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "AppliedPenaltyText").Text);
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Button>(), x => Equals(x.Content, "Calculate"));
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<TextBlock>(), x => x.Text?.StartsWith("Enter the category", StringComparison.Ordinal) == true);
        Show(2, "results-runs.png");
        Assert.Equal(vm.RaceSetup.ResultsRuns.Count, window.GetVisualDescendants().OfType<RaceRunView>().Count());
        Assert.DoesNotContain(window.GetVisualDescendants().OfType<Expander>(), x => x.Header?.ToString()?.StartsWith("FIS suggestions", StringComparison.Ordinal) == true);
        Show(3, "results-xml.png");
        var send = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SendToFisButton");
        Assert.Same(vm.Results.SendToFisCommand, send.Command); Assert.Equal("Send to FIS", send.Content);
        Assert.Same(vm.Results.SaveFisXmlCommand, window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "SaveFisXmlButton").Command);
        // The answer is a verdict with per-file results; the raw text appears only on request.
        Assert.Equal("Test passed · FIS processed the file", window.GetVisualDescendants().OfType<TextBlock>().Single(x => x.Name == "FisOutcomeTitle").Text);
        Assert.Contains("success", window.GetVisualDescendants().OfType<Border>().Single(x => x.Name == "FisOutcomeBanner").Classes);
        Assert.Contains("Processed", window.GetVisualDescendants().OfType<TextBlock>().Where(x => x.IsEffectivelyVisible).Select(x => x.Text));
        var raw = window.GetVisualDescendants().OfType<TextBox>().Single(x => x.Name == "FisSubmissionResponseBox");
        Assert.False(raw.IsEffectivelyVisible);
        var view = window.GetVisualDescendants().OfType<Button>().Single(x => x.Name == "ViewFisResponseButton");
        Assert.Equal("View FIS response", view.Content); Assert.True(view.IsEnabled);
        vm.Results.ToggleFisResponseCommand.Execute(null); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Assert.True(raw.IsEffectivelyVisible); Assert.Equal(vm.Results.ResultSubmissionOutcome!.RawResponse, raw.Text);
        Assert.Equal("Hide FIS response", view.Content);
        // Normal mode is the default; test mode reveals the simulation choices.
        var picker = window.GetVisualDescendants().OfType<ComboBox>().Single(x => x.Name == "FisTestScenarioPicker");
        Assert.False(vm.Results.FisUploadTestMode); Assert.False(picker.IsEffectivelyVisible);
        vm.Results.FisUploadTestMode = true; window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
        Assert.True(picker.IsEffectivelyVisible); Assert.Equal("Send to FIS · test", send.Content);
        Assert.Equal(["Simulate success", "Simulate no permission", "Validate the XML as it is"], picker.Items.OfType<FisTestScenarioChoice>().Select(x => x.Label));
        Assert.True(window.IsVisible);
        window.Close();
    }
}
