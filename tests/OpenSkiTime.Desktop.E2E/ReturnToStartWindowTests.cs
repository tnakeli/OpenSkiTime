using System.Drawing;
using System.Globalization;
using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using OpenSkiTime.Tests.FullRace;
using OpenSkiTime.Timing;
using Xunit;

namespace OpenSkiTime.Desktop.E2E;

public sealed class ReturnToStartWindowTests
{
    [DesktopE2EFact]
    public Task RunningRowsReturnToStart() => VerifyReturnsAsync("RunningGrid");

    [DesktopE2EFact]
    public Task RankingRowsReturnToStart() => VerifyReturnsAsync("RankingGrid");

    [DesktopE2EFact]
    public Task LatestFinishersReturnToStart() => VerifyReturnsAsync("LatestFinishersGrid");

    private static async Task VerifyReturnsAsync(string sourceGrid)
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-e2e", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, "Synthetic returns.ost");
        var race = new SyntheticRace();
        var finished = sourceGrid != "RunningGrid";
        int bib;
        int other;
        using (var app = DesktopApp.Launch(root, local => File.WriteAllBytes(Path.Combine(local, "fis-points-list.zip"), race.PointsListArchive())))
        {
            app.Maximize();
            var office = new RaceOffice(app, race) { OperatorName = "Test operator" };
            office.CreateSeries(file);
            office.CreateCompetition();
            TimingTutorial.Import(app, office, race, 2);
            office.DrawFirstRun();
            var order = SeriesFileEvidence.StartOrder(file, 1).OrderBy(x => x.Position).ToArray();
            bib = order[0].Bib;
            other = order[1].Bib;
            office.OpenRun("Timing", 1);
            office.ConnectSimulator();

            var start = new TimeOnly(12, 0);
            void BeginAttempt()
            {
                TimingTutorial.Impulse(app, "Test start", start);
                _ = app.Retry(() => FindBib(app, "RunningGrid", bib));
                if (!finished) { return; }
                TimingTutorial.Impulse(app, "Test finish", start.Add(TimeSpan.FromSeconds(12)));
                _ = app.Retry(() => FindBib(app, sourceGrid, bib));
            }

            for (var target = 0; target < 3; target++)
            {
                BeginAttempt();
                if (target == 2) { office.Classify("AtStartGrid", other, "DNS", 1); }
                var grid = app.ById("AtStartGrid").BoundingRectangle;
                var to = target == 0 ? app.Retry(() => FindBib(app, "AtStartGrid", other)).GetClickablePoint()
                    : new Point(grid.Left + grid.Width / 2, grid.Bottom - 30);
                Drag(app, app.Retry(() => FindBib(app, sourceGrid, bib)).GetClickablePoint(), to, bib);
                if (finished) { app.Click("Return to start", Confirmation(app)); }
                _ = app.Retry(() => FindBib(app, "AtStartGrid", bib));
                start = start.Add(TimeSpan.FromMinutes(1));
            }

            BeginAttempt();
            Mouse.MoveTo(app.Retry(() => FindBib(app, sourceGrid, bib)).GetClickablePoint());
            Mouse.Click(MouseButton.Right);
            DesktopApp.Invoke(ReturnMenu(app, enabled: true));
            if (finished)
            {
                app.Click("Cancel", Confirmation(app));
                app.WaitUntil(() => app.Window.ModalWindows.Length == 0, "return confirmation closed");
                var row = app.Retry(() => FindBib(app, sourceGrid, bib));
                Mouse.MoveTo(row.GetClickablePoint());
                Mouse.Click(MouseButton.Right);
                DesktopApp.Invoke(ReturnMenu(app, enabled: true));
                app.Click("Return to start", Confirmation(app));
            }
            _ = app.Retry(() => FindBib(app, "AtStartGrid", bib));
            Assert.Null(FindBib(app, sourceGrid, bib));

            start = start.Add(TimeSpan.FromMinutes(1));
            TimingTutorial.Impulse(app, "Test start", start.Add(TimeSpan.FromTicks(1234)));
            _ = app.Retry(() => FindBib(app, "RunningGrid", bib));
            TimingTutorial.Impulse(app, "Test finish", start.Add(TimeSpan.FromTicks(123_456_789)));
            _ = app.Retry(() => FindBib(app, "RankingGrid", bib));

            Mouse.MoveTo(app.Retry(() => FindBib(app, "RankingGrid", other)).GetClickablePoint());
            Mouse.Click(MouseButton.Right);
            Assert.False(ReturnMenu(app, enabled: false).IsEnabled);
            app.Press(VirtualKeyShort.ESCAPE);
        }

        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var series = await workspace.OpenAsync(file);
        var list = Assert.Single((await workspace.ReadStartListsAsync(Assert.Single(series.Competitions).Id)).Revisions);
        var data = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(finished ? 10 : 6, data.Packets.Count);
        Assert.Equal(finished ? 8 : 4, data.Audit.Count(x => x.After.Ignored));
        await workspace.Timing!.SelectRunAsync(list.Id);
        var snapshot = workspace.Timing.Snapshot!;
        Assert.Equal(1234, snapshot.Results.Single(x => x.Bib == bib).Hundredths);
        Assert.Equal(TimingStatus.DNS, snapshot.Results.Single(x => x.Bib == other).Status);
    }

    private static AutomationElement? FindBib(DesktopApp app, string grid, int bib)
    {
        var container = app.Window.FindFirstDescendant(app.By.ByAutomationId(grid));
        if (container is not { IsOffscreen: false }) { return null; }

        var column = grid is "RankingGrid" or "LatestFinishersGrid" ? 2 : 1;
        var text = bib.ToString(CultureInfo.InvariantCulture);
        return container.FindAllDescendants(app.By.ByControlType(ControlType.DataItem))
            .Select(row => row.FindAllDescendants(app.By.ByAutomationId("CellTextBlock")).ElementAtOrDefault(column))
            .FirstOrDefault(cell => cell is { IsOffscreen: false } && cell.Name == text);
    }

    private static Window Confirmation(DesktopApp app)
    {
        var dialog = app.Retry(() => app.Window.ModalWindows.FirstOrDefault(x => x.Title == "Return to start"));
        Assert.Contains(dialog.FindAllDescendants(app.By.ByControlType(ControlType.Text)), x =>
            x.Name.Contains("times for this run will be cleared", StringComparison.Ordinal)
            && x.Name.Contains("Raw captured impulses and correction history will remain", StringComparison.Ordinal));
        return dialog;
    }

    private static AutomationElement ReturnMenu(DesktopApp app, bool enabled) => app.Retry(() => app.Automation.GetDesktop()
        .FindAllChildren(app.By.ByProcessId(app.Window.Properties.ProcessId.Value))
        .SelectMany(x => x.FindAllDescendants(app.By.ByControlType(ControlType.MenuItem)))
        .FirstOrDefault(x => x.Name == "Return to start" && x.IsEnabled == enabled && !x.IsOffscreen));

    private static void Drag(DesktopApp app, Point from, Point to, int bib)
    {
        Mouse.MoveTo(from);
        Mouse.Down(MouseButton.Left);
        try
        {
            for (var step = 1; step <= 20; step++)
            {
                Mouse.MoveTo(new Point(from.X + (to.X - from.X) * step / 20, from.Y + (to.Y - from.Y) * step / 20));
                Thread.Sleep(20);
            }
            app.WaitUntil(() => app.TryByName($"Bib {bib} → next at start") is not null, "start pane shows the drop hint");
        }
        finally { Mouse.Up(MouseButton.Left); }
    }
}
