// Runs whole races through the application and prints one line for each. See docs/race-rehearsal.md.
//   node scripts/rehearse.mjs              builds the tests and runs the races
//   node scripts/rehearse.mjs --no-build   uses the tests that are already built
//   node scripts/rehearse.mjs --report X   prints the races from the test results (.trx) in folder X, without running any
import { spawn } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, readdirSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { fileURLToPath, pathToFileURL } from 'node:url';

const root = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const recordings = path.join(root, 'tests/OpenSkiTime.Tests/Fixtures/race-baseline');

// The rehearsal of a pull request may take two minutes. Races are made smaller or moved to the night instead of raising it.
export const limitSeconds = 120;

export const layers = [
  { project: 'tests/OpenSkiTime.Tests', classes: ['RaceBaselineTests'] },
  { project: 'tests/OpenSkiTime.Desktop.Tests', classes: ['RaceReplayTests', 'RandomRaceTests', 'CrashTests', 'RaceEnvironmentTests'] },
];

const titles = {
  RaceBaselineTests: 'recorded', RaceReplayTests: 'run again', RandomRaceTests: 'random', CrashTests: 'killed', RaceEnvironmentTests: 'environment',
};

const plain = text => text.replace(/&#x([0-9a-f]+);/gi, (_, x) => String.fromCodePoint(parseInt(x, 16))).replace(/&#(\d+);/g, (_, x) => String.fromCodePoint(Number(x)))
  .replaceAll('&lt;', '<').replaceAll('&gt;', '>').replaceAll('&quot;', '"').replaceAll('&apos;', "'").replaceAll('&amp;', '&');

const seconds = duration => {
  const [hours, minutes, rest] = (duration ?? '0:0:0').split(':').map(Number);
  return hours * 3600 + minutes * 60 + rest;
};

/** The rehearsal's tests in the text of a .trx file. Tests that wait for a setting of their own are left out. */
export function read(trx) {
  return [...trx.matchAll(/<UnitTestResult\b([^>]*?)(?:\/>|>([\s\S]*?)<\/UnitTestResult>)/g)].flatMap(([, attributes, content]) => {
    const value = name => { const found = attributes.match(new RegExp(`\\b${name}="([^"]*)"`)); return found && plain(found[1]); };
    const name = value('testName') ?? '';
    const [, group, method, given] = name.match(/\.(\w+)\.(\w+)(?:\((.*)\))?$/s) ?? [];
    if (!(group in titles) || value('outcome') === 'NotExecuted') { return []; }
    const message = content?.match(/<Message>([\s\S]*?)<\/Message>/)?.[1];
    return [{
      group, method, race: given?.replace(/^\w+: /, '').replace(/^\\?"(.*?)\\?"$/s, '$1'), ok: value('outcome') === 'Passed', seconds: seconds(value('duration')),
      message: message === undefined ? undefined : plain(message),
    }];
  });
}

// ARaceGoesOnAfterTheApplicationWasKilled -> a race goes on after the application was killed
const words = method => method.replace(/([A-Z])/g, ' $1').trim().toLowerCase();

// A recorded race is checked by several tests, which are one line of the report.
function together(results) {
  const races = new Map();
  for (const x of results) {
    const key = x.race === undefined ? `${x.group}.${x.method}` : `${x.group} ${x.race}`;
    const race = races.get(key);
    if (!race) { races.set(key, { ...x }); continue; }
    race.seconds += x.seconds;
    if (!x.ok) { race.message = [race.ok ? undefined : race.message, x.message].filter(Boolean).join('\n'); race.ok = false; }
  }
  return [...races.values()];
}

/** One line for every race, and under a failed one the beginning of its message. */
export function lines(results, purposes = {}) {
  const order = Object.keys(titles);
  return together(results).sort((a, b) => order.indexOf(a.group) - order.indexOf(b.group) || a.method.localeCompare(b.method) || (a.race ?? '').localeCompare(b.race ?? '', 'en', { numeric: true }))
    .flatMap(x => {
      const what = x.race === undefined ? words(x.method) : x.race in purposes ? `${x.race}: ${purposes[x.race]}` : `${words(x.method)}: ${x.race}`;
      const line = `${x.ok ? 'ok    ' : 'FAILED'}  ${titles[x.group].padEnd(11)}  ${x.seconds.toFixed(1).padStart(5)} s  ${what}`;
      return x.ok || !x.message ? [line] : [line, ...x.message.trim().split(/\r?\n/).slice(0, 25).map(m => '          ' + m)];
    });
}

function purposesOfRaces() {
  return Object.fromEntries(readdirSync(recordings).filter(x => x.endsWith('.steps.json')).map(x => [x.slice(0, -'.steps.json'.length), JSON.parse(readFileSync(path.join(recordings, x), 'utf8')).purpose]));
}

function results(folder) {
  if (!existsSync(folder)) { return []; }
  return readdirSync(folder, { recursive: true }).filter(x => x.endsWith('.trx')).flatMap(x => read(readFileSync(path.join(folder, x), 'utf8')));
}

const run = args => new Promise((resolve, reject) => {
  let text = '';
  const child = spawn('dotnet', args, { cwd: root, windowsHide: true });
  child.stdout.on('data', x => { text += x; });
  child.stderr.on('data', x => { text += x; });
  child.on('error', reject);
  child.on('close', code => resolve({ code, text }));
});

async function main(args) {
  const report = args.indexOf('--report');
  if (report >= 0) {
    const found = results(args[report + 1] ?? '.');
    console.log(found.length === 0 ? 'No race of the rehearsal was run here.' : lines(found, purposesOfRaces()).join('\n'));
    return 0;
  }
  if (!args.includes('--no-build')) {
    for (const { project } of layers) {
      const build = await run(['build', project, '-c', 'Release', '-v', 'q']);
      if (build.code !== 0) { console.error(build.text); return 1; }
    }
  }
  const folder = mkdtempSync(path.join(tmpdir(), 'openskitime-rehearsal-'));
  try {
    const start = performance.now();
    const runs = await Promise.all(layers.map(({ project, classes }) => run(['test', '--project', project, '-c', 'Release', '--no-build', '--report-xunit-trx',
      '--results-directory', path.join(folder, path.basename(project)), '--filter-class', ...classes.map(x => '*' + x)])));
    const took = (performance.now() - start) / 1000;
    const found = results(folder);
    console.log(lines(found, purposesOfRaces()).join('\n'));
    const races = together(found);
    const failed = races.filter(x => !x.ok).length;
    const broken = runs.filter(x => x.code !== 0);
    // A test program that ended in another way than by a failed race has said why only in its own output.
    if (broken.length > 0 && failed === 0) { console.error(broken.map(x => x.text).join('\n')); console.error('FAILED  The tests ended with an error that belongs to no race. See their output above.'); }
    for (const [i, { project, classes }] of layers.entries()) {
      for (const missing of classes.filter(x => !found.some(y => y.group === x))) { console.error(`${missing} of ${project} ran no race.`); runs[i].code ||= 1; }
    }
    console.log(`${races.length - failed} of ${races.length} ok in ${took.toFixed(0)} s.${took > limitSeconds ? ` The limit is ${limitSeconds} s.` : ''}`);
    return runs.some(x => x.code !== 0) ? 1 : 0;
  } finally { rmSync(folder, { recursive: true, force: true }); }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) { process.exitCode = await main(process.argv.slice(2)); }
