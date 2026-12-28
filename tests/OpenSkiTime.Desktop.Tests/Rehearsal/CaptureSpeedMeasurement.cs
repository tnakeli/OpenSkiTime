using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Domain;
using OpenSkiTime.Tests.FullRace;
using Xunit;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>
/// Measures how long an impulse takes to the event file and to its racer on the screen in a run of one hundred racers, and how long the
/// queue of received input grows. It works only when a file for the report is given in OPENSKITIME_MEASURE_CAPTURE: the
/// numbers depend on the computer, so they are never a part of a normal test run. See docs/race-rehearsal.md.
/// </summary>
public sealed class CaptureSpeedMeasurement
{
    public const string ReportVariable = "OPENSKITIME_MEASURE_CAPTURE";

    [AvaloniaFact]
    public async Task MeasureOneHundredRacers()
    {
        if (Environment.GetEnvironmentVariable(ReportVariable) is not { Length: > 0 } target) { Assert.Skip($"Set {ReportVariable} to measure the capture."); return; }
        var folder = Directory.CreateTempSubdirectory("openskitime-measure-").FullName;
        try
        {
            await using var driver = new DesktopRaceDriver(folder);
            var office = new RaceOffice(driver);
            var racers = new SyntheticRace().Athletes.Select(Racer.From).ToArray();
            await office.PrepareFisRaceAsync("SLW", "Synthetic Women's Slalom", Discipline.Slalom, 2, racers, xml: false);
            await office.DoAsync(new Draw("SLW", 1));
            await office.DoAsync(new ChooseDevices(false, [2]));
            await office.DoAsync(new OpenTiming("SLW", 1));
            await office.InputsOnAsync(1);
            var window = new MainWindow { DataContext = driver.ViewModel, Width = 1600, Height = 900, WindowState = WindowState.Normal };
            window.Show();
            try
            {
                var timing = driver.Workspace.Timing!;
                var run = new RehearsedRun(office, "SLW", 1, 1, 48.1m, 40, 3);
                var passages = (await office.StartListAsync("SLW", 1)).Plan.Entries.OrderBy(x => x.Position).Select(run.Plan).ToArray();
                var impulses = passages.SelectMany(x => new[] { (Channel: 0, At: x.Start), (Channel: 2, At: x.Splits[0]), (Channel: 1, At: x.Finish) }).OrderBy(x => x.At).ToArray();
                var saved = new List<double>(); var shown = new List<double>();
                foreach (var (channel, at) in impulses)
                {
                    // The screen is refreshed at an interval, so the impulses must not follow its rhythm.
                    await Task.Delay(20 + saved.Count * 37 % 100);
                    var (save, show) = await ImpulseAsync(driver, window, timing, channel, at, office.Line(ScriptedTimingDevices.TimingA, channel, at));
                    saved.Add(save); shown.Add(show);
                }
                Assert.Equal(100, driver.ViewModel.Timing.TimingRows.Count(x => x.Status == "Finished"));
                var last = impulses[^1].At;
                // The whole memory printed at the speed of a Timy3, and five hundred packets that arrive at once.
                var printed = impulses.Select((x, i) => string.Create(CultureInfo.InvariantCulture, $" {i + 1:0000} C{x.Channel}  {RaceOffice.Clock(x.At)} 00\r"))
                    .Append("  ALGE-TIMING\r").ToArray();
                var printout = await FloodAsync(driver, timing, last + TimeSpan.FromSeconds(70).Ticks, printed, TimeSpan.FromMilliseconds(33));
                var next = last + TimeSpan.FromSeconds(140).Ticks;
                var burst = await FloodAsync(driver, timing, next, Enumerable.Range(0, 500)
                    .Select(i => office.Line(ScriptedTimingDevices.TimingA, 7, next + i * TimeSpan.FromMilliseconds(2).Ticks)).ToArray(), TimeSpan.Zero);
                await File.WriteAllTextAsync(target, Report(saved, shown, printout, burst));
            }
            finally { window.DataContext = null; window.Close(); }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static async Task<(double Saved, double Shown)> ImpulseAsync(DesktopRaceDriver driver, MainWindow window, TimingWorkspace timing, int channel, long at, string line)
    {
        var expected = timing.SavedPackets + 1;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Watched outside the window's thread, so the number does not include the drawing of the screen.
        var saving = Task.Factory.StartNew(() =>
        {
            ready.SetResult();
            var limit = Stopwatch.StartNew();
            while (timing.SavedPackets < expected && limit.Elapsed < TimeSpan.FromSeconds(30)) { Thread.SpinWait(50); }
            return Stopwatch.GetTimestamp();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        await ready.Task;
        var given = Stopwatch.GetTimestamp();
        await driver.DeliverAsync(RaceOffice.Arrival(at), [line]);
        var time = RaceOffice.Clock(at);
        // Shown means drawn in the list of timestamps in the row of its racer: the impulse itself can appear one refresh earlier.
        while (!IsDrawn(window, time))
        {
            if (Stopwatch.GetElapsedTime(given) > TimeSpan.FromSeconds(30)) { throw new TimeoutException($"The impulse {line.Trim()} of channel {channel} was not shown."); }
            await Task.Delay(1);
        }
        var screen = Stopwatch.GetElapsedTime(given).TotalMilliseconds;
        return (Stopwatch.GetElapsedTime(given, await saving).TotalMilliseconds, screen);
    }

    private static bool IsDrawn(MainWindow window, string time)
    {
        // The rows are looked up first, because drawing a frame for every look would slow the application down.
        if (window.DataContext is not DesktopViewModels vm || !vm.Timing.TimestampRows.Any(x => Has(x, time))) { return false; }
        using var frame = window.CaptureRenderedFrame();
        return frame is not null && window.GetVisualDescendants().OfType<DataGrid>().Single(x => x.Name == "TimestampsGrid").GetVisualDescendants().OfType<DataGridRow>()
            .Where(x => x.IsEffectivelyVisible && x.DataContext is TimingTimestampRow row && Has(row, time))
            .SelectMany(x => x.GetVisualDescendants().OfType<TextBlock>()).Any(x => x.IsEffectivelyVisible && x.Bounds.Width > 0 && x.Text?.StartsWith(time[..11], StringComparison.Ordinal) == true);
        static bool Has(TimingTimestampRow row, string time) => row.Bib is not null && row.Cells.Any(x => x?.Time.StartsWith(time, StringComparison.Ordinal) == true);
    }

    private static async Task<(int Packets, int Deepest, double Seconds)> FloodAsync(DesktopRaceDriver driver, TimingWorkspace timing, long at, string[] lines, TimeSpan interval)
    {
        var expected = timing.SavedPackets + lines.Length;
        var given = Stopwatch.GetTimestamp();
        var watching = Task.Factory.StartNew(() =>
        {
            var deepest = 0;
            while (timing.SavedPackets < expected && Stopwatch.GetElapsedTime(given) < TimeSpan.FromSeconds(60)) { deepest = Math.Max(deepest, timing.Pending); Thread.SpinWait(50); }
            return (deepest, Stopwatch.GetElapsedTime(given).TotalSeconds);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        if (interval == TimeSpan.Zero) { await driver.DeliverAsync(RaceOffice.Arrival(at), lines); }
        else
        {
            for (var i = 0; i < lines.Length; i++)
            {
                await driver.DeliverAsync(RaceOffice.Arrival(at + i * interval.Ticks), [lines[i]]);
                if (interval * (i + 1) - Stopwatch.GetElapsedTime(given) is { Ticks: > 0 } wait) { await Task.Delay(wait); }
            }
        }
        var (deep, seconds) = await watching;
        Assert.Equal((expected, 0), (timing.SavedPackets, timing.Pending));
        return (lines.Length, deep, seconds);
    }

    private static string Report(List<double> saved, List<double> shown, (int Packets, int Deepest, double Seconds) printout, (int Packets, int Deepest, double Seconds) burst)
    {
        var text = new StringBuilder();
        void Row(string name, IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            var median = (sorted[(sorted.Length - 1) / 2] + sorted[sorted.Length / 2]) / 2;
            var most = sorted[(sorted.Length * 95 + 99) / 100 - 1]; // at least 95 % took this long or less
            text.Append(CultureInfo.InvariantCulture, $"| {name} | {sorted.Length} | {median:0.0} | {most:0.0} | {sorted[^1]:0.0} |\n");
        }
        text.Append(CultureInfo.InvariantCulture, $"{RuntimeInformation.OSDescription}, {Environment.ProcessorCount} logical processors, {RuntimeInformation.FrameworkDescription}\n\n");
        text.Append("| Milliseconds from the device | Impulses | Median | 95 % | Longest |\n|---|---|---|---|---|\n");
        Row("Saved, first 100 impulses", saved.Take(100)); Row("Saved, last 100 impulses", saved.TakeLast(100));
        Row("Shown with the racer, first 100 impulses", shown.Take(100)); Row("Shown with the racer, last 100 impulses", shown.TakeLast(100));
        text.Append("\n| Input | Packets | Longest queue | Seconds until saved |\n|---|---|---|---|\n");
        text.Append(CultureInfo.InvariantCulture, $"| Memory printed at 30 records a second | {printout.Packets} | {printout.Deepest} | {printout.Seconds:0.0} |\n");
        text.Append(CultureInfo.InvariantCulture, $"| Impulses given at once | {burst.Packets} | {burst.Deepest} | {burst.Seconds:0.0} |\n");
        return text.ToString();
    }
}
