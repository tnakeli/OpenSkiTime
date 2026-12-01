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

public sealed class TimestampIgnoreWindowTests
{
    [DesktopE2EFact]
    public async Task OperatorIgnoresAndUndoesSelectedTimestampsDuringCapture()
    {
        var root = Path.Combine(Path.GetTempPath(), "openskitime-e2e", Guid.NewGuid().ToString("N"));
        var file = Path.Combine(root, "Synthetic timestamp ignore.ost");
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
            foreach (var name in new[] { "START", "I1", "FINISH" })
            {
                var input = app.Retry(() => app.Window.FindAllDescendants(app.By.ByName(name)).FirstOrDefault(x => x.Patterns.Toggle.IsSupported));
                DesktopApp.Invoke(input);
                app.WaitUntil(() => input.Patterns.Toggle.Pattern.ToggleState.Value == ToggleState.Off, $"{name} attribution held");
            }

            var start = new TimeOnly(12, 0, 0);
            TimingTutorial.Impulse(app, "Test start", start);
            TimingTutorial.Impulse(app, "Test I1", start.Add(TimeSpan.FromSeconds(1)));
            TimingTutorial.Impulse(app, "Test finish", start.Add(TimeSpan.FromSeconds(2)));
            AutomationElement Stamp(int seconds) => app.Retry(() => app.ById("TimestampsGrid")
                .FindAllDescendants(app.By.ByName($"12:00:0{seconds}.0000000"))
                .FirstOrDefault(x => !x.IsOffscreen && !x.BoundingRectangle.IsEmpty));
            Window Dialog() => app.Retry(() => app.Window.ModalWindows.FirstOrDefault(x => x.Title == "Ignore timestamps"));
            AutomationElement Menu(string name) => app.Retry(() => app.Automation.GetDesktop()
                .FindAllChildren(app.By.ByProcessId(app.Window.Properties.ProcessId.Value))
                .SelectMany(x => x.FindAllDescendants(app.By.ByControlType(ControlType.MenuItem)))
                .FirstOrDefault(x => x.Name.StartsWith(name, StringComparison.Ordinal) && x.IsEnabled && !x.IsOffscreen));
            void RightClick(AutomationElement element)
            {
                Mouse.MoveTo(element.GetClickablePoint());
                Mouse.Click(MouseButton.Right);
            }
            void WaitClosed() => app.WaitUntil(() => app.Window.ModalWindows.Length == 0, "timestamp confirmation closed");

            Mouse.Click(Stamp(2).GetClickablePoint());
            Keyboard.TypeSimultaneously(VirtualKeyShort.CONTROL, VirtualKeyShort.DELETE);
            var dialog = Dialog();
            Assert.Single(dialog.FindAllDescendants(app.By.ByControlType(ControlType.Text)),
                x => x.Name.StartsWith("Finish · 12:00:02.0000000 ·", StringComparison.Ordinal));
            app.Click("Ignore timestamps", dialog);
            Assert.NotNull(app.ByName("Enter an operator and a reason before confirming.", scope: dialog));
            app.Click("Cancel", dialog);
            WaitClosed();

            Mouse.Click(Stamp(2).GetClickablePoint());
            Keyboard.Press(VirtualKeyShort.CONTROL);
            try
            {
                Mouse.Click(Stamp(1).GetClickablePoint());
                Mouse.Click(Stamp(0).GetClickablePoint());
            }
            finally { Keyboard.Release(VirtualKeyShort.CONTROL); }
            RightClick(Stamp(1));
            DesktopApp.Invoke(Menu("Ignore selected timestamps"));
            dialog = Dialog();
            var labels = dialog.FindAllDescendants(app.By.ByControlType(ControlType.Text)).Select(x => x.Name).ToArray();
            foreach (var prefix in new[] { "Start · 12:00:00.0000000 ·", "Interm 1 · 12:00:01.0000000 ·", "Finish · 12:00:02.0000000 ·" })
            { Assert.Single(labels, x => x.StartsWith(prefix, StringComparison.Ordinal)); }
            app.SetText(app.ById("IgnoreTimestampReason", dialog), "Synthetic stray impulses");
            app.Click("Ignore timestamps", dialog);
            WaitClosed();
            app.WaitUntil(() => app.TryByName("Ignored 3 timestamps. Select an ignored row to undo the change.") is not null,
                "all three timestamps ignored");
            TimingTutorial.Impulse(app, "Test finish", start.Add(TimeSpan.FromSeconds(3)));
            _ = Stamp(3);
            Mouse.Click(Stamp(1).GetClickablePoint());
            RightClick(Stamp(1));
            DesktopApp.Invoke(Menu("Undo timestamp ignore"));
            app.WaitUntil(() => app.TryByName("Timestamp ignore undone. Original observations and audit history retained.") is not null,
                "one undo restores the entire batch");
        }

        await using var workspace = new SeriesWorkspace(new SqliteSeriesFileStore(), new AlgeDecoderFactory());
        var series = await workspace.OpenAsync(file);
        var list = Assert.Single((await workspace.ReadStartListsAsync(Assert.Single(series.Competitions).Id)).Revisions);
        var data = await workspace.ReadTimingAsync(list.Id);
        Assert.Equal(4, data.Packets.Count);
        Assert.Equal(6, data.Audit.Count);
        Assert.All(data.Audit.Take(3), x => Assert.True(x.After.Ignored));
        Assert.Equal(data.Audit.Take(3).Select(x => (long?)x.Id).Order(), data.Audit.Skip(3).Select(x => x.ReversesId).Order());
        await workspace.Timing!.SelectRunAsync(list.Id);
        Assert.Equal(4, workspace.Timing.Snapshot!.Observations.Count(x => x.State == "Unassigned"));
    }
}
