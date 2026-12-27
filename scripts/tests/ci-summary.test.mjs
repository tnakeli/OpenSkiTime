import test from 'node:test';
import assert from 'node:assert/strict';
import { spawnSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import { summarize } from '../ci-summary.mjs';

const needs = (scope, tests, ...results) => ({
  scope: { result: scope, outputs: tests === undefined ? {} : { tests } },
  ...Object.fromEntries(results.map((result, index) => ['job' + index, { result, outputs: {} }]))
});

test('passes when every job succeeded, also after a failed classification', () => {
  assert.equal(summarize(needs('success', 'true', 'success', 'success'), 'tests').ok, true);
  assert.equal(summarize(needs('failure', undefined, 'success'), 'tests').ok, true);
});

test('passes a skipped job only when the classification said it was not needed', () => {
  assert.equal(summarize(needs('success', 'false', 'skipped', 'skipped'), 'tests').ok, true);
  assert.equal(summarize(needs('success', 'true', 'skipped'), 'tests').ok, false);
  assert.equal(summarize(needs('failure', undefined, 'skipped'), 'tests').ok, false);
  assert.equal(summarize(needs('cancelled', 'false', 'skipped'), 'tests').ok, false);
  // The answer for another output does not count.
  assert.equal(summarize(needs('success', 'false', 'skipped'), 'installer').ok, false);
});

test('fails when any job failed, was cancelled or was skipped after a failure', () => {
  for (const results of [['failure'], ['cancelled'], ['success', 'failure'], ['failure', 'skipped'], ['success', 'skipped']]) {
    assert.equal(summarize(needs('success', 'true', ...results), 'tests').ok, false, results.join());
    assert.equal(summarize(needs('success', 'false', ...results), 'tests').ok, false, results.join());
  }
});

test('fails when nothing is summarized', () => {
  assert.equal(summarize({ scope: { result: 'success', outputs: { tests: 'false' } } }, 'tests').ok, false);
  assert.equal(summarize({ job: { result: 'success' } }, 'tests').ok, false);
});

test('the command line names the failed job and sets the exit code', () => {
  const run = value => spawnSync(process.execPath, [fileURLToPath(new URL('../ci-summary.mjs', import.meta.url)), 'tests'], { encoding: 'utf8', env: { ...process.env, NEEDS: JSON.stringify(value) } });
  assert.equal(run(needs('success', 'true', 'success')).status, 0);
  const failed = run(needs('success', 'true', 'success', 'cancelled'));
  assert.equal(failed.status, 1);
  assert.match(failed.stdout, /::error::Not successful: job1 \(cancelled\)/);
});
