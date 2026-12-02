using FlaUI.Core.AutomationElements;
using FlaUI.Core.Definitions;
using FlaUI.Core.Input;
using FlaUI.Core.WindowsAPI;
using OpenSkiTime.Application;
using OpenSkiTime.Devices;
using OpenSkiTime.Persistence;
using OpenSkiTime.Tests.FullRace;
using Xunit;

namespace OpenSkiTime.Desktop.E2E;

public sealed class ManualTimestampEntryWindowTests
{
    [DesktopE2EFact]
    public async Task OperatorEntersMissingTimesWithTheButtonAndTheContextMenu()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-e2e", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, "Synthetic manual timestamp entry.ost");
        var race = new SyntheticRace();
        using (var app = DesktopApp.Launch(root, local => File.WriteAllBytes(Path.Combine(local, "fis-points-list.zip"), race.PointsListArchive())))
        {
            app.Maximize();
            var office = new RaceOffice(app, race) { OperatorName = "Test operator" };
            office.CreateSeries(file);
            office.CreateCompetition();
            TimingTutorial.Import(app, office, race);
            office.DrawFirstRun();
            office.OpenRun("Timing", 1);
            office.ConnectSimulator();
            // Only the start impulse arrives; the finish impulse is missing.
            TimingTutorial.Impulse(app, "Test start", new TimeOnly(12, 0, 0));
            AutomationElement Stamp(string time) => app.Retry(() => app.ById("TimestampsGrid")
                .FindAllDescendants(app.By.ByName(time))
                .FirstOrDefault(x => !x.IsOffscreen && !x.BoundingRectangle.IsEmpty));
            AutomationElement Menu(string name) => app.Retry(() => app.Automation.GetDesktop()
                .FindAllChildren(app.By.ByProcessId(app.Window.Properties.ProcessId.Value))
                .SelectMany(x => x.FindAllDescendants(app.By.ByControlType(ControlType.MenuItem)))
                .FirstOrDefault(x => x.Name == name && x.IsEnabled && !x.IsOffscreen));
            void RightClick(AutomationElement element)
            {
                Mouse.MoveTo(element.GetClickablePoint());
                Mouse.Click(MouseButton.Right);
            }
            void Editor(string position)
            {
                app.WaitUntil(() => app.TryByName(position, scope: app.ById("ManualTimestampEditor")) is not null, $"{position} editor");
                _ = app.ById("ManualTimestampTime");
            }
            void Cancel()
            {
                app.Press(VirtualKeyShort.ESCAPE);
                app.WaitUntil(() => app.Window.FindFirstDescendant(app.By.ByAutomationId("ManualTimestampTime")) is null, "editor closed");
            }
            void Save(string time)
            {
                app.SetText(app.ById("ManualTimestampTime"), time);
                DesktopApp.Invoke(app.ById("SaveManualTimestamp"));
                app.WaitUntil(() => app.Window.FindFirstDescendant(app.By.ByAutomationId("ManualTimestampTime")) is null, "editor closed after saving");
            }

            // Dedicated button: the trigger and the submit button have different names and labels.
            var trigger = app.ById("EnterManualTimestamp");
            Assert.NotEqual(app.ById("SaveManualTimestamp").Name, trigger.Name);
            DesktopApp.Invoke(trigger);
            DesktopApp.Invoke(Menu("Finish"));
            Editor("Finish");
            Cancel();

            // Context menu on the START cell targets Start only; cancelling stores nothing.
            RightClick(Stamp("12:00:00.0000000"));
            DesktopApp.Invoke(Menu("Enter Start time…"));
            Editor("Start");
            Cancel();

            // Missing finish through the button, then a second finish through the context menu of that cell.
            DesktopApp.Invoke(trigger);
            DesktopApp.Invoke(Menu("Finish"));
            Editor("Finish");
            Save("12:00:41.23");
            _ = Stamp("12:00:41.2300000");
            RightClick(Stamp("12:00:41.2300000"));
            DesktopApp.Invoke(Menu("Enter Finish time…"));
            Editor("Finish");
            Save("12:01:20.00");
            _ = Stamp("12:01:20.0000000");
        }

        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var series = await workspace.OpenAsync(file);
        var list = Assert.Single((await workspace.ReadStartListsAsync(Assert.Single(series.Competitions).Id)).Revisions);
        var data = await workspace.ReadTimingAsync(list.Id);
        Assert.Single(data.Packets); // manual entries create no raw packet
        var manual = data.Audit.Where(x => x.After.Kind == OpenSkiTime.Timing.DecisionKind.ManualTime).ToArray();
        Assert.Equal(2, manual.Length); // the two cancelled entries wrote nothing
        Assert.Equal(data.Audit.Count, manual.Length);
    }
}
