import assert from 'node:assert/strict';
import { readdirSync } from 'node:fs';
import test from 'node:test';
import { layers, limitSeconds, lines, read } from '../rehearse.mjs';

const root = new URL('../../', import.meta.url);
const result = (name, outcome, content = '') => `<UnitTestResult executionId="1" testName="${name}" computerName="x" duration="00:00:03.5210000" outcome="${outcome}">${content}</UnitTestResult>`;
const again = race => `OpenSkiTime.Tests.Rehearsal.RaceReplayTests.ARecordedRaceHasTheSameOutcomeWhenItIsRunAgain(name: \\&quot;${race}\\&quot;)`;
const recorded = (method, race) => `OpenSkiTime.Tests.Rehearsal.RaceBaselineTests.${method}(name: &quot;${race}&quot;)`;

test('a race is one line with its purpose and time', () => {
  assert.deepEqual(lines(read(result(again('fis-slalom'), 'Passed')), { 'fis-slalom': 'Two runs' }), ['ok      run again      3.5 s  fis-slalom: Two runs']);
});

test('the tests of a recorded race are one line, which fails when one of them fails', () => {
  const trx = result(recorded('KeepsItsOutcome', 'training'), 'Passed') + result(recorded('TellsNothing', 'training'), 'Failed', '<Output><ErrorInfo><Message>a &lt; b&#xD;\nsecond</Message></ErrorInfo></Output>')
    + result(recorded('Another', 'training'), 'Passed');
  assert.deepEqual(lines(read(trx), { training: 'With the simulator' }), ['FAILED  recorded      10.6 s  training: With the simulator', '          a < b', '          second']);
});

test('random races and tests without a race are named by what they check', () => {
  const trx = result('OpenSkiTime.Tests.Rehearsal.RandomRaceTests.ARandomRaceFollowsTheRules(seed: 3)', 'Passed') + result('OpenSkiTime.Tests.Rehearsal.CrashTests.ARaceGoesOn', 'Passed');
  assert.deepEqual(lines(read(trx)).map(x => x.slice(30)), ['a random race follows the rules: 3', 'a race goes on']);
});

test('other tests and tests that wait for a setting are left out', () => {
  assert.deepEqual(read(result('OpenSkiTime.Tests.Rehearsal.CrashTests.RunUntilKilled', 'NotExecuted') + result('OpenSkiTime.Tests.TimingTests.Rounds', 'Failed')), []);
});

test('the rehearsal names test classes that exist and keeps its limit', () => {
  for (const { project, classes } of layers) {
    const files = readdirSync(new URL(project, root), { recursive: true }).map(x => x.replaceAll('\\', '/'));
    for (const name of classes) { assert.ok(files.some(x => x.endsWith(`/${name}.cs`)), name); }
  }
  assert.equal(limitSeconds, 120);
});
