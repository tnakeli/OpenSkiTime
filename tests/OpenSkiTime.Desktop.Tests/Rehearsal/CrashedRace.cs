using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using OpenSkiTime.Application;
using OpenSkiTime.Desktop;
using OpenSkiTime.Devices;
using OpenSkiTime.Timing;

namespace OpenSkiTime.Tests.Rehearsal;

/// <summary>Where the application is killed: just before or just after the change with this number is saved.</summary>
internal sealed record CrashPlan(string Race, int Change, bool Saved)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Race}, {(Saved ? "after" : "before")} change {Change}");
}

/// <summary>
/// Runs a recorded race in a process of its own that is killed in the middle, opens the event file again and lets the race
/// go on to its end. Nothing that was saved may be missing, nothing may be half done or done twice, and the race must have
/// the same results as the one that was not interrupted. See docs/race-rehearsal.md.
/// </summary>
internal sealed partial class CrashedRace
{
    /// <summary>What the event file held after a step.</summary>
    internal sealed record Moment(int Changes, string Text, IReadOnlyList<RunState> Runs);
    internal sealed record RunState(string Competition, int Run, int Revision, IReadOnlyList<Placing> Results, IReadOnlyList<Assigned> Times);
    internal sealed record Placing(int Bib, TimingStatus Status, long? Hundredths, int? Rank);
    internal sealed record Assigned(int Channel, string Time, int Bib);

    private const string PlanFile = "plan.json", ProgressFile = "progress.txt", KilledFile = "killed.txt", RaceFolder = "race";
    private readonly RaceRecording _recording;
    private readonly IReadOnlyList<Moment> _moments;

    private CrashedRace(RaceRecording recording, IReadOnlyList<Moment> moments) => (_recording, _moments) = (recording, moments);

    /// <summary>How many times the whole race changes the event file.</summary>
    public int Changes => _moments[^1].Changes;

    /// <summary>The first change of the last step of this kind.</summary>
    public CrashPlan FirstChangeOfLast<TStep>(bool saved) where TStep : RaceStep
    {
        var steps = _recording.Script.Steps;
        var last = Enumerable.Range(0, steps.Count).Last(i => steps[i] is TStep && _moments[i + 1].Changes > _moments[i].Changes);
        return new(_recording.Name, _moments[last].Changes + 1, saved);
    }

    /// <summary>Runs the race without an interruption and keeps what the event file held after every step.</summary>
    public static async Task<CrashedRace> PrepareAsync(string name)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var recording = RaceRecording.Read(name);
        var folder = Directory.CreateTempSubdirectory("openskitime-whole-").FullName;
        try
        {
            var changes = 0;
            SqliteCommits.Watch((file, saved) => { if (saved && IsRace(file, folder)) { Interlocked.Increment(ref changes); } });
            var moments = new List<Moment> { new(0, "", []) };
            await PerformAsync(recording, folder, async driver => moments.Add(new(Volatile.Read(ref changes), Text(driver.EventFile), await RunsAsync(driver.Workspace))));
            return new(recording, moments);
        }
        finally { SqliteCommits.Watch(null); Directory.Delete(folder, recursive: true); }
    }

    private static bool IsRace(string file, string folder) => file.StartsWith(folder, StringComparison.OrdinalIgnoreCase) && file.EndsWith(".ost", StringComparison.OrdinalIgnoreCase);

    private static async Task PerformAsync(RaceRecording recording, string folder, Func<DesktopRaceDriver, Task> afterStep, DesktopSession? session = null)
    {
        var recorded = await RecordedEnvironment.ReadAsync(recording);
        await using var driver = new DesktopRaceDriver(folder, recorded.Environment);
        foreach (var step in recording.Script.Steps)
        {
            await recorded.BeforeAsync(step, driver.Workspace);
            await driver.PerformAsync(step);
            session?.Heartbeat(DateTimeOffset.Now, driver.Workspace.Timing?.IsActive == true || driver.Workspace.Auxiliary?.IsActive == true);
            await afterStep(driver);
        }
    }

    // ---- The process that is killed

    /// <summary>
    /// Runs in the process that is killed. Every finished step is written down before the next one begins, with the number of
    /// changes of the event file until then.
    /// </summary>
    public static async Task RunUntilKilledAsync(string folder)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var plan = JsonSerializer.Deserialize<CrashPlan>(await File.ReadAllTextAsync(Path.Combine(folder, PlanFile)))!;
        var race = Path.Combine(folder, RaceFolder);
        var begun = 0;
        SqliteCommits.Watch((file, saved) =>
        {
            if (!IsRace(file, race)) { return; }
            if (!saved) { begun++; }
            if (begun != plan.Change || saved != plan.Saved) { return; }
            File.WriteAllText(Path.Combine(folder, KilledFile), plan.ToString());
            Process.GetCurrentProcess().Kill();
            Thread.Sleep(Timeout.Infinite);
        });
        await using var progress = new StreamWriter(Path.Combine(folder, ProgressFile)) { AutoFlush = true };
        using var session = new DesktopSession(folder);
        session.Start(DateTimeOffset.Now);
        await PerformAsync(RaceRecording.Read(plan.Race), race, async _ => await progress.WriteLineAsync(Number(begun)), session);
    }

    // ---- The one that goes on

    /// <summary>Returns which step was interrupted. Throws when something is lost, half done or done twice.</summary>
    public async Task<string> RunAsync(CrashPlan plan)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var folder = Directory.CreateTempSubdirectory("openskitime-crash-").FullName;
        var race = Path.Combine(folder, RaceFolder);
        Directory.CreateDirectory(race);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(folder, PlanFile), JsonSerializer.Serialize(plan));
            await KillAsync(folder);
            using var restart = new DesktopSession(folder);
            var notice = restart.Start(DateTimeOffset.Now);
            if (!notice.Contains("closed unexpectedly", StringComparison.Ordinal)) { throw new InvalidOperationException("No warning after the killed race."); }
            restart.End();
            var changes = await File.ReadAllLinesAsync(Path.Combine(folder, ProgressFile));
            var done = changes.Length;
            if (done == _recording.Script.Steps.Count) { throw new RaceDiffersException("The race ended before the change came."); }
            var interrupted = _recording.Script.Steps[done];
            // The number says where the application was killed, so it must be the same change in every run of the race.
            var other = Enumerable.Range(0, done).Where(i => changes[i] != Number(_moments[i + 1].Changes)).Select(i => $" (step {i + 1} ended with change {changes[i]}, not {_moments[i + 1].Changes})").FirstOrDefault();
            try { return $"step {done + 1} {Name(interrupted)}{other}: {await GoOnAsync(race, done)}"; }
            catch (Exception ex) when (ex is not OutOfMemoryException) { throw new RaceDiffersException($"{plan}, in step {done + 1} {Name(interrupted)}\n{ex.Message}", ex); }
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    private static async Task KillAsync(string folder)
    {
        var assembly = typeof(CrashedRace).Assembly.Location;
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? Path.ChangeExtension(assembly, ".exe") : Path.ChangeExtension(assembly, null))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(CrashTests).FullName}.{nameof(CrashTests.RunUntilKilled)}");
        start.Environment[CrashTests.FolderVariable] = folder;
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        var late = false;
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
        catch (TimeoutException) { late = true; process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
        if (late || !File.Exists(Path.Combine(folder, KilledFile)))
        { throw new RaceDiffersException($"The application {(late ? "was still running after two minutes" : "ended before the planned moment")}.\n{await output}\n{await errors}"); }
    }

    private async Task<string> GoOnAsync(string folder, int done)
    {
        var steps = _recording.Script.Steps;
        var step = steps[done];
        var file = Path.Combine(folder, "race.ost");
        if (step is CreateEvent) { return await CreatedOrNotAsync(folder, file); }

        var (text, journal) = Recovered(file, Path.Combine(folder, "copy"));
        CheckJournal(journal, done);
        var before = text == _moments[done].Text;
        var after = text == _moments[done + 1].Text;
        var wasTiming = done > 0 && IsTiming(steps[done - 1]);
        // Leaving Timing ends the capture of every device, one after another, before the decision is made.
        var nothingDecided = before || (wasTiming && Leaves(step) && WithoutCaptureEnds(text) == WithoutCaptureEnds(_moments[done].Text));
        if (IsDecision(step) && !nothingDecided && !after) { throw new RaceDiffersException("The step was left half done:\n" + RaceReference.Differences(_moments[done].Text, text)); }

        var recorded = await RecordedEnvironment.ReadAsync(_recording, mark: 0x06);
        recorded.Now = step.Clock!.Value;
        await using var driver = new DesktopRaceDriver(folder, recorded.Environment);
        await driver.OpenAsync();
        async Task DoAsync(RaceStep x)
        {
            await recorded.BeforeAsync(x with { Clock = x.Clock ?? step.Clock }, driver.Workspace);
            var result = await driver.PerformAsync(x);
            if (DesktopRaceDriver.Refusal(result) is { } refused) { throw new RaceDiffersException($"{Name(x)} after the interruption: {refused}"); }
        }

        var how = before ? "nothing of it was saved" : after ? "all of it was saved" : "a part of it was saved";
        if (wasTiming && !Leaves(step))
        {
            await DoAsync(steps.Take(done).OfType<OpenTiming>().Last() with { Clock = null, Meanwhile = null });
            if (!driver.Workspace.Timing!.Snapshot!.Observations.Any(x => x.Observation.Key.EndsWith(":interrupted", StringComparison.Ordinal)))
            { throw new RaceDiffersException("The operator is not told that the capture was interrupted."); }
            await PutInputsOnAsync(driver, DoAsync, steps[done - 1]);
        }
        if (step.Sent() is { } sent)
        {
            // After an interruption no capture changes from one run to another.
            if (step is OpenTiming open) { await DoAsync(open with { Meanwhile = null }); }
            if (Missing(journal, done, sent) is { } missing)
            {
                // The racers expected before the step are the right ones only when nothing of it had come.
                if (step is DeviceSends && missing == sent) { await ExpectAsync(driver, DoAsync, steps[done - 1]); }
                await DoAsync(missing);
            }
            await AssignAgainAsync(driver, DoAsync, _moments[done], _moments[done + 1], sent.Packets.Sum(x => x.Count(c => c == '\r')));
        }
        // The application refuses the results XML of a run whose capture was interrupted.
        else if (step is SaveResultsXml && text.Contains("StoppedAt: null", StringComparison.Ordinal)) { how += ", and its capture has no end"; }
        else if (!after || step is OpenTiming or SetInput or ExpectNext or ChooseDevices)
        {
            if (wasTiming && !Leaves(step)) { await ExpectAsync(driver, DoAsync, steps[done - 1]); }
            await DoAsync(step);
        }
        if (IsTiming(step)) { await ExpectAsync(driver, DoAsync, step); }

        foreach (var x in steps.Skip(done + 1))
        {
            if (x is SaveResultsXml) { continue; }
            await DoAsync(x);
        }
        await driver.CloseAsync();
        await CheckEndAsync(file);
        return how;
    }

    // An event that was being created either is not there or can be opened.
    private static async Task<string> CreatedOrNotAsync(string folder, string file)
    {
        if (!File.Exists(file)) { return "there is no event file"; }
        await using var driver = new DesktopRaceDriver(folder);
        await driver.OpenAsync();
        await driver.CloseAsync();
        return "the event file can be opened";
    }

    // ---- What the event file must hold

    // Reads a copy: the application opens the file as the crash left it.
    private static (string Text, IReadOnlyDictionary<string, IReadOnlyList<string>> Journal) Recovered(string file, string folder)
    {
        Directory.CreateDirectory(folder);
        var copy = Path.Combine(folder, "race.ost");
        foreach (var suffix in (string[])["", "-wal"]) { if (File.Exists(file + suffix)) { File.Copy(file + suffix, copy + suffix, overwrite: true); } }
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ConnectionString);
        connection.Open();
        if (RaceRecording.Rows(connection, "PRAGMA integrity_check").Single()[0].Value is not "ok") { throw new RaceDiffersException("The event file is damaged."); }
        if (RaceRecording.Rows(connection, "PRAGMA foreign_key_check").Any()) { throw new RaceDiffersException("A row of the event file belongs to nothing."); }
        return (Text(connection), s_devices.ToDictionary(x => x, x => RandomRace.Journal(connection, x)));
    }

    private static string WithoutCaptureEnds(string text) => string.Join('\n', text.Split('\n').Where(x => !x.TrimStart().StartsWith("StoppedAt: ", StringComparison.Ordinal) && !x.TrimStart().StartsWith("CleanStop: ", StringComparison.Ordinal)));

    private static readonly string[] s_devices = [ScriptedTimingDevices.TimingA, ScriptedTimingDevices.BClock, ScriptedTimingDevices.HandStart, ScriptedTimingDevices.HandFinish];

    private string[] Sent(string device, int steps) => _recording.Script.Steps.Take(steps).Select(x => x.Sent()).OfType<DeviceSends>().Where(x => x.Device == device).SelectMany(x => x.Packets).Select(ScriptedTimingDevices.Envelope).ToArray();

    // What had not reached the file is read from the memory of the device and given again, in whole lines. A line that was
    // saved is not given again, not even one that the device had sent twice: its memory holds the record once, and when the
    // record number does not rise, the application rightly doubts the clock.
    private DeviceSends? Missing(IReadOnlyDictionary<string, IReadOnlyList<string>> journal, int done, DeviceSends sent)
    {
        var count = Math.Max(0, journal[sent.Device].Count - Sent(sent.Device, done).Length);
        if (count == 0) { return sent; }
        static string[] Lines(IEnumerable<string> packets) => string.Concat(packets).Split('\r').SkipLast(1).ToArray();
        var saved = Lines(sent.Packets.Take(count));
        var missing = Lines(sent.Packets).Where(x => !saved.Contains(x)).ToArray();
        return missing.Length == 0 ? null : sent with { Packets = missing.Select(x => x + "\r").ToArray() };
    }

    // Everything the operator saw as saved, then at most the input of the interrupted step, in order and without a gap.
    private void CheckJournal(IReadOnlyDictionary<string, IReadOnlyList<string>> journal, int done)
    {
        if (_recording.Script.Steps.OfType<ChooseDevices>().Any(x => x.Training)) { return; }
        foreach (var device in s_devices)
        {
            var saved = journal[device]; var before = Sent(device, done); var possible = Sent(device, done + 1);
            if (saved.Count < before.Length) { throw new RaceDiffersException($"{before.Length - saved.Count} packets of device {device} that were saved are missing."); }
            if (!possible.Take(saved.Count).SequenceEqual(saved, StringComparer.Ordinal)) { throw new RaceDiffersException($"The packets of device {device} are not the ones that it sent."); }
        }
    }

    private async Task CheckEndAsync(string file)
    {
        var bytes = await File.ReadAllBytesAsync(file);
        var runs = await RaceRecording.WithCopyAsync(bytes, async workspace =>
        {
            if ((await RaceRecalculation.CheckAsync(workspace)).Differences is { Count: > 0 } wrong) { throw new RaceDiffersException("Calculated again:\n" + string.Join("\n", wrong)); }
            return await RunsAsync(workspace);
        });
        string Lines(IEnumerable<RunState> states) => string.Join('\n', states.SelectMany(x => x.Results.Select(r => $"{x.Competition} run {x.Run} list {x.Revision} {r}").Concat(x.Times.Select(t => $"{x.Competition} run {x.Run} list {x.Revision} {t}"))));
        if (RaceReference.Differences(Lines(_moments[^1].Runs), Lines(runs)) is { Length: > 0 } differences) { throw new RaceDiffersException("The race has other results than without the interruption:\n" + differences); }
    }

    private static async Task<IReadOnlyList<RunState>> RunsAsync(SeriesWorkspace workspace)
    {
        var result = new List<RunState>();
        if (!workspace.IsOpen) { return result; }
        foreach (var competition in (await workspace.ReadAsync()).Competitions)
        {
            foreach (var list in (await workspace.ReadStartListsAsync(competition.Id)).Revisions.OrderBy(x => x.Plan.RunNumber).ThenBy(x => x.Revision))
            {
                var timing = TimingReplay.Restore(await workspace.ReadTimingAsync(list.Id), new AlgeDecoderFactory());
                result.Add(new(competition.Values.ShortLabel, list.Plan.RunNumber, list.Revision, timing.Results.OrderBy(x => x.Bib).Select(x => new Placing(x.Bib, x.Status, x.Hundredths, x.Rank)).ToArray(),
                    timing.Observations.Where(x => x is { State: "Assigned", Bib: not null, Observation: { Channel: not null, DeviceTicks: not null } })
                        .Select(x => new Assigned(x.Observation.Channel!.Value, TimingTime.FormatTimeOfDay(x.Observation.DeviceTicks), x.Bib!.Value)).OrderBy(x => x.Time, StringComparer.Ordinal).ThenBy(x => x.Channel).ToArray()));
            }
        }
        return result;
    }

    private static string Text(string file)
    {
        if (!File.Exists(file)) { return ""; }
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ConnectionString);
        connection.Open();
        return Text(connection);
    }

    // With who asked for each change: a change and its record are saved together.
    private static string Text(SqliteConnection connection)
    {
        var file = EventFileText.Read(connection);
        return file.Text + file.History();
    }

    // ---- What the operator does after the interruption

    private static bool IsTiming(RaceStep done) => done.Saw!.Any(x => x.StartsWith("next start ", StringComparison.Ordinal));
    private static bool Leaves(RaceStep x) => x is OpenTiming or LeaveTiming or ReopenEvent or PowerFailure or SaveResultsXml or Draw or ArrangeBlocks or DrawBlockAgain or MoveInStartList or AssignBibs;
    // One decision of the operator is saved as a whole or not at all.
    private static bool IsDecision(RaceStep x) => x is Classify or Disqualify or AssignTime or EnterTime or IgnoreTime or IgnoreLastFinish or ReturnToStart or MoveInQueue
        or NextDoesNotStart or UndoLast or ReplaceByEet or AddLateEntry or Draw or DrawBlockAgain or MoveInStartList or AssignBibs or PasteEntries or UpdatePoints or AddCompetition;

    private static async Task PutInputsOnAsync(DesktopRaceDriver driver, Func<RaceStep, Task> doAsync, RaceStep last)
    {
        var held = last.Saw!.FirstOrDefault(x => x.StartsWith("HOLD ", StringComparison.Ordinal))?.Split(' ')[1..] ?? [];
        var intermediates = driver.ViewModel.Timing.TimingCheckpoints.Count;
        foreach (var (shown, position) in (IEnumerable<(string, string)>)[("start", "start"), ("finish", "finish"), .. Enumerable.Range(1, intermediates).Select(i => ("I" + Number(i), "intermediate:" + Number(i)))])
        { if (!held.Contains(shown)) { await doAsync(new SetInput(position, true)); } }
    }

    // The expected racers start again from the start list. The operator corrects them when the course says otherwise.
    private static async Task ExpectAsync(DesktopRaceDriver driver, Func<RaceStep, Task> doAsync, RaceStep last)
    {
        var expected = Expected().Match(last.Saw!.Single(x => x.StartsWith("next start ", StringComparison.Ordinal)));
        async Task SetAsync(string position, string bib, int? now)
        { if (bib != "-" && bib != (now is { } x ? Number(x) : "-")) { await doAsync(new ExpectNext(position, int.Parse(bib, CultureInfo.InvariantCulture))); } }
        await SetAsync("start", expected.Groups[1].Value, driver.Workspace.Timing!.ArmedStart);
        await SetAsync("finish", expected.Groups[2].Value, driver.Workspace.Timing!.ArmedFinish);
    }

    // The last input may have been saved without its racer. The operator sees it among the times to review. Earlier times
    // must still have theirs.
    private static async Task AssignAgainAsync(DesktopRaceDriver driver, Func<RaceStep, Task> doAsync, Moment before, Moment wanted, int most)
    {
        var now = (await RunsAsync(driver.Workspace)).SelectMany(x => x.Times).ToHashSet();
        Assigned[] Missing(Moment moment) => moment.Runs.SelectMany(x => x.Times).Where(x => !now.Contains(x)).ToArray();
        var missing = Missing(wanted);
        if (Missing(before) is { Length: > 0 } lost || (lost = missing).Length > most)
        { throw new RaceDiffersException($"{lost.Length} times have lost their racer: {string.Join(", ", lost.Take(5).Select(x => x.ToString()))}"); }
        foreach (var x in missing) { await doAsync(new AssignTime(x.Channel switch { 0 => "start", 1 => "finish", _ => "intermediate:" + Number(x.Channel - 1) }, x.Time, x.Bib)); }
    }

    private static string Name(RaceStep step) => step.GetType().Name;
    private static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);
    [GeneratedRegex(@"^next start (\S+), next finish (\S+),")] private static partial Regex Expected();
}
