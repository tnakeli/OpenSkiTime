// Shows that the race rehearsal can fail: plants one fault at a time in a copy of the source and runs the rehearsal, which
// must notice every one. A fault that slips through means that a scenario is missing. See docs/race-rehearsal.md.
//
// Usage: node scripts/plant-faults.mjs [--workers 3] [--only <parts of names, separated by commas>] [--keep]
//
// The faults are planted in Git worktrees of the present commit in a new temporary folder, never in this working copy.
// The rehearsal first runs without a fault, and a fault counts as noticed only when a race failed.
// Run by hand: every fault needs a build and up to a minute and a half of races.
import { execFile, execFileSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
const timing = 'src/OpenSkiTime.Timing/', domain = 'src/OpenSkiTime.Domain/', application = 'src/OpenSkiTime.Application/';
const persistence = 'src/OpenSkiTime.Persistence/', desktop = 'src/OpenSkiTime.Desktop/';

/** Each fault is one or more [file, text, replacement]; the text must be in the file exactly once. */
export const faults = {
  'elapsed time rounded instead of truncated': [[timing + 'TimingEngine.cs',
    '? elapsed / TimingTime.TicksPerHundredth : null, problem)', '? (elapsed + TimingTime.TicksPerHundredth / 2) / TimingTime.TicksPerHundredth : null, problem)']],
  'equal times get a worse rank': [[domain + 'ResultOrder.cs', 'other < own) + 1 : null', 'other <= own) : null']],
  'equal results listed by the lower bib first': [[domain + 'ResultOrder.cs',
    'rows.OrderBy(x => rankValue(x) is null).ThenBy(x => rankValue(x) ?? 0)\n            .ThenByDescending(', 'rows.OrderBy(x => rankValue(x) is null).ThenBy(x => rankValue(x) ?? 0)\n            .ThenBy(']],
  'times of the two runs swapped': [[timing + 'FisRaceResults.cs', '2, firstRow.Hundredths, later.Hundredths,', '2, later.Hundredths, firstRow.Hundredths,']],
  'HOLD lost when the run changes': [[application + 'TimingCapture.cs', 'Array.Clear(_expected); Array.Fill(_held, true);', 'Array.Clear(_expected);']],
  'HOLD does not hold': [[application + 'TimingCapture.cs', 'if (observation.Channel is { } paused && IsHeld(paused)) { return; }\n', ''],
    [application + 'TimingCapture.cs', 'if (_held[channel]) { _expected[channel] = 0; continue; }\n', '']],
  'every seventh packet not decoded': [[application + 'TimingCapture.cs', '_observations.AddRange(decoded.Where(DeviceMemory.IsKept));', '_observations.AddRange(decoded.Where(x => DeviceMemory.IsKept(x) && (!live || packet.Sequence % 7 != 0)));']],
  'one byte of the raw input changed': [[persistence + 'TimingStore.cs', 'Stream = packet.Stream, Bytes = packet.Bytes.ToArray() });', 'Stream = packet.Stream, Bytes = [.. packet.Bytes.Take(packet.Bytes.Length - 1), (byte)\' \'] });']],
  'raw input of the B Clock changed': [[persistence + 'AuxiliaryTimingStore.cs', 'Stream = packet.Stream, Bytes = packet.Bytes.ToArray() });', 'Stream = packet.Stream, Bytes = [.. packet.Bytes, (byte)\' \'] });']],
  'last row of a joint change not in the audit': [[persistence + 'TimingStore.cs', 'foreach (var edit in edits)\n            {\n                var (before, after, reversesId) = edit;', 'foreach (var edit in edits.Take(Math.Max(1, edits.Count - 1)))\n            {\n                var (before, after, reversesId) = edit;']],
  'operator missing from the audit': [[persistence + 'TimingStore.cs', 'ListId = listId, At = at, Operator = operatorName.Trim(),', 'ListId = listId, At = at, Operator = "-",']],
  'reason missing from the audit': [[persistence + 'TimingStore.cs', 'Reason = reason.Trim(),\n                    BeforeJson', 'Reason = "Changed",\n                    BeforeJson']],
  'undo does not say what it reverses': [[persistence + 'TimingStore.cs', 'ReversesId = reversesId };', 'ReversesId = null };']],
  'DSQ saved as DNF': [[timing + 'TimingEngine.cs', '{ status = classified; time = null;', '{ status = classified == TimingStatus.DSQ ? TimingStatus.DNF : classified; time = null;']],
  'reversed group one racer too small': [[domain + 'StartLists.cs', 'var count = Math.Min(reversal, ranked.Length);', 'var count = Math.Min(reversal - 1, ranked.Length);']],
  'equal times start in the wrong order in run 2': [[domain + 'StartLists.cs', 'var reversed = ranked.Take(count).OrderByDescending(x => times[x.Entrant.CompetitorId]).ThenBy(x => x.Bib);', 'var reversed = ranked.Take(count).OrderByDescending(x => times[x.Entrant.CompetitorId]).ThenByDescending(x => x.Bib);']],
  'first group one racer too small': [[domain + 'StartLists.cs', 'Math.Min(options.FirstGroup, ranked.Length)', 'Math.Min(options.FirstGroup - 1, ranked.Length)']],
  'equal points at the end of the first group not drawn with it': [[domain + 'StartLists.cs', 'while (firstCount > 0 && firstCount < ranked.Length && ranked[firstCount].Points == ranked[firstCount - 1].Points) { firstCount++; }\n', '']],
  'skipped bibs given to racers': [[domain + 'StartLists.cs', 'if (!skip.Contains(bib)) { bibs.Add(bib); }', 'if (skip.Count >= 0) { bibs.Add(bib); }']],
  'Jury reason of a move lost': [[domain + 'StartLists.cs', 'change with { Reason = change.Reason.Trim(),', 'change with { Reason = "Moved",']],
  'late entry one place too early': [[domain + 'StartLists.cs', 'entries.Insert(insertion - 1, new(insertion, late.Bib,', 'entries.Insert(Math.Max(0, insertion - 2), new(insertion, late.Bib,']],
  'late entry gets the wrong bib': [[domain + 'StartLists.cs', 'Bibs((plan.Entries.Max(x => (int?)x.Bib) ?? 0) + 1,', 'Bibs((plan.Entries.Max(x => (int?)x.Bib) ?? 0) + 2,']],
  'every class block drawn with the seed of the first': [[domain + 'StartOrderSetup.cs', 'new FisStartOrder.DrawRandom(block.Seed)', 'new FisStartOrder.DrawRandom(setup.Blocks[0].Seed)']],
  'racers without a finish left out of the next run': [[domain + 'StartOrderSetup.cs', 'if (rule.NonFinishers == NonFinishers.StartLast)', 'if (rule.NonFinishers != NonFinishers.StartLast)']],
  'penalty cut instead of rounded': [[timing + 'FisPenalty.cs', 'decimal.Round((a + b - c) / 10m, 2, MidpointRounding.AwayFromZero)', 'decimal.Round((a + b - c) / 10m, 2, MidpointRounding.ToZero)']],
  'race points cut instead of rounded': [[timing + 'FisPenalty.cs', '* f) / winner, 2, MidpointRounding.AwayFromZero)', '* f) / winner, 2, MidpointRounding.ToZero)']],
  'typed time gets the precision of a device': [[timing + 'TimingEngine.cs', '                entry.Precision, null, !entry.IsSystemA', '                Math.Max(entry.Precision, 4), null, !entry.IsSystemA']],
  'EET correction cut instead of rounded': [[timing + 'EetCalculation.cs', 'RoundHalfAwayFromZero(sum, pairs.Count * unit) * unit', 'sum / (pairs.Count * unit) * unit']],
  'EET from nine racers': [[timing + 'EetCalculation.cs', 'RequiredPairs = 10', 'RequiredPairs = 9']],
  'impulse found in the device memory assigned by itself': [[application + 'TimingCapture.cs', 'observation.Kind != ObservationKind.Impulse || observation.Memory is not null) { return; }', 'observation.Kind != ObservationKind.Impulse) { return; }']],
  'impulse that arrives late given to the next racer': [[application + 'TimingCapture.cs', 'if (ArrivedLate(observation)) { return; }', 'if (ArrivedLate(observation) && observation.DeviceTicks < 0) { return; }']],
  'intermediate before the start accepted': [[application + 'TimingCapture.cs', 'return start is null || start.ClockId != observation.ClockId || start.DeviceTicks < ticks;', 'return start is null || start.ClockId != observation.ClockId || start.DeviceTicks != ticks;']],
  'repeated impulse counted twice': [[timing + 'TimingEngine.cs', 'var duplicate = seen.GetValueOrDefault(observation.Fingerprint);', 'var duplicate = observation.Fingerprint.Length == 0 ? seen.GetValueOrDefault(observation.Fingerprint) : null;']],
  'impulse that the device changed accepted as new': [[timing + 'TimingEngine.cs', '&& !physical.Add($"{observation.Source}:{observation.DeviceTicks}:{observation.Channel}");', '&& !physical.Add($"{observation.Key}:{observation.DeviceTicks}:{observation.Channel}");']],
  'interrupted capture not told': [[application + 'TimingReplay.cs', 'unit.Sessions.Where(x => !x.CleanStop && activeSessionIds', 'unit.Sessions.Where(x => !x.CleanStop && x.StoppedAt is not null && activeSessionIds']],
  'B Clock not moved to the next run': [[application + 'CaptureService.Runs.cs', '{ QueueLiveBackupRunSwitch(auxiliary, list.Id); }', '{ _ = auxiliary; }']],
  'intermediates in the wrong order': [[timing + 'TimingEngine.cs', 'var pulses = assigned.Where(x => x.Channel == number + 1).ToArray();', 'var pulses = assigned.Where(x => x.Channel == list.Plan.Competition.IntermediateCount - number + 2).ToArray();']],
  'next finisher expected in the start list order': [[timing + 'RaceFlow.cs', '.OrderBy(x => starts.GetValueOrDefault(x.StartKey!)).ThenBy(x => x.IsForerunner ? 0 : 1)', '.OrderBy(x => x.IsForerunner ? 0 : 1)']],
  'racers who did not start missing from the results XML': [[application + 'FisResultXml.cs', 'foreach (var row in race.Rows.Where(x => x.Status != TimingStatus.Finished)', 'foreach (var row in race.Rows.Where(x => x.Status is not (TimingStatus.Finished or TimingStatus.DNS))']],
  'last racer of the timing report is not the last finisher': [[application + 'TimingReportProjection.cs', 'Bib(complete[^1])', 'Bib(complete[complete.Length / 2])']],
  'live timing shows the drawn order after a change': [[desktop + 'LiveSnapshotMapper.cs', 'snapshot.StartOrder.Count > 0 ? snapshot.StartOrder.ToArray()', 'snapshot.StartOrder.Count < 0 ? snapshot.StartOrder.ToArray()']],
  'change log does not say who asked': [[persistence + 'CommandHistory.cs', '{origin.Channel.ToString()}, {origin.Client},', '{nameof(ChangeChannel.System)}, {origin.Client},']],
  'old values missing from the change log': [[persistence + 'ChangeRows.cs', 'Old: OldValues(x), New: NewValues(x)', 'Old: (JsonObject?)null, New: NewValues(x)']],
  'start of a run missing from the change log': [[persistence + 'ChangeRows.cs', 'if (HasOwnHistory(entry)) { log.Add(', 'if (HasOwnHistory(entry) && state == EntityState.Modified) { continue; }\n            if (HasOwnHistory(entry)) { log.Add(']],
};

export function plant(edits, read, write) {
  for (const [file, text, replacement] of edits) {
    const source = read(file);
    const count = source.split(text).length - 1;
    if (count !== 1) { throw new Error(`${file} has the text of the fault ${count} times: ${text}`); }
    write(file, source.replace(text, () => replacement));
  }
}

const run = (command, args, cwd, timeout = 900_000) => new Promise(resolve => execFile(command, args,
  { cwd, timeout, maxBuffer: 256 * 1024 * 1024, windowsHide: true }, (error, stdout, stderr) => resolve({ ok: !error, text: stdout + stderr })));

// The small checks first: most faults are found in seconds.
const layers = [
  ['tests/OpenSkiTime.Tests', ['*RaceBaselineTests']],
  ['tests/OpenSkiTime.Desktop.Tests', ['*RaceReplayTests']],
];

async function check(copy) {
  for (const project of layers.map(x => x[0])) {
    const build = await run('dotnet', ['build', project, '-c', 'Release', '-v', 'q'], copy);
    if (!build.ok) { return { result: 'does not compile', text: build.text.split('\n').filter(x => x.includes('error')).slice(0, 3).join('\n') }; }
  }
  for (const [project, filters] of layers) {
    const test = await run('dotnet', ['test', '--project', project, '-c', 'Release', '--no-build', '--filter-class', ...filters, '--stop-on-fail', 'on'], copy);
    if (!test.ok) { return { result: raceFailed(test.text) ? 'noticed' : 'TESTS BROKE', text: test.text }; }
  }
  return { result: 'NOT NOTICED', text: '' };
}

/** Whether a race failed, and not only the program that runs the races. */
export const raceFailed = output => /^failed OpenSkiTime\.Tests\.Rehearsal\./m.test(output);

async function main(args) {
  const option = name => { const i = args.indexOf(name); return i < 0 ? undefined : args[i + 1]; };
  const only = option('--only');
  const queue = Object.entries(faults).filter(([name]) => !only || only.split(',').some(x => name.includes(x)));
  const folder = mkdtempSync(path.join(tmpdir(), 'openskitime-faults-'));
  const logs = path.join(folder, 'logs');
  mkdirSync(logs);
  const commit = execFileSync('git', ['rev-parse', 'HEAD'], { cwd: root, encoding: 'utf8' }).trim();
  console.log(`${queue.length} faults in ${commit.slice(0, 7)}, one at a time. Logs: ${logs}`);
  const missed = [];
  let sound = true;
  // Without this, a rehearsal that always fails would seem to notice everything.
  const withoutFault = async copy => {
    const { result, text } = await check(copy);
    sound = result === 'NOT NOTICED';
    console.log(sound ? 'ok               without a fault' : `The rehearsal fails without a fault: ${result}\n${text}`);
  };
  let control;
  await Promise.all(Array.from({ length: Math.min(Number(option('--workers') ?? 3), queue.length) }, async (_, number) => {
    const copy = path.join(folder, `copy-${number + 1}`);
    execFileSync('git', ['worktree', 'add', '-q', '--detach', copy, commit], { cwd: root });
    try {
      await (control ??= withoutFault(copy));
      if (!sound) { return; }
      while (queue.length > 0) {
        const [name, edits] = queue.shift();
        const started = Date.now();
        plant(edits, file => readFileSync(path.join(copy, file), 'utf8'), (file, text) => writeFileSync(path.join(copy, file), text));
        const { result, text } = await check(copy);
        execFileSync('git', ['checkout', '-q', '--', 'src'], { cwd: copy });
        writeFileSync(path.join(logs, name.replaceAll(' ', '-') + '.txt'), text);
        console.log(`${result.padEnd(16)} ${name} (${Math.round((Date.now() - started) / 1000)} s)`);
        if (result !== 'noticed') { missed.push(name); if (text && result !== 'NOT NOTICED') { console.log(text); } }
      }
    } finally {
      if (!args.includes('--keep')) { execFileSync('git', ['worktree', 'remove', '--force', copy], { cwd: root }); }
    }
  }));
  if (!sound) { return 1; }
  console.log(missed.length === 0 ? 'The rehearsal noticed every fault.' : `Not noticed: ${missed.length}\n  ${missed.join('\n  ')}`);
  return missed.length === 0 ? 0 : 1;
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) { process.exitCode = await main(process.argv.slice(2)); }
