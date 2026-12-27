import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { assertChecks, judge, newestRun, reader, requiredJobs } from '../assert-checks.mjs';

const commit = 'a'.repeat(40);
const run = (run_number, values = {}) => ({ id: run_number * 10, run_number, head_sha: commit, event: 'push', status: 'completed', html_url: `https://example.test/${run_number}`, ...values });
const jobs = (product, changes = {}) => [...requiredJobs[product], 'Container security']
  .map(name => ({ name, status: 'completed', conclusion: 'success', ...changes[name] }))
  .filter(job => job.conclusion !== 'absent');

/** Each round is one answer of the API: the runs of the commit and the jobs of each run by its ID. */
function gate(rounds, options = {}) {
  let time = 0, round = -1;
  const log = [];
  const result = assertChecks({
    product: 'app', commit, repository: 'owner/name', tag: 'v1.2.3',
    now: () => time, sleep: async ms => { time += ms; }, log: line => log.push(line),
    get: async path => {
      if (path.includes('/workflows/ci.yml/runs')) { round = Math.min(round + 1, rounds.length - 1); return { workflow_runs: rounds[round].runs }; }
      return { jobs: rounds[round].jobs[path.match(/runs\/(\d+)\/jobs/)[1]] };
    },
    ...options
  });
  return { result, minutes: () => time / 60_000, log };
}

test('a green commit passes at once', async () => {
  const { result, minutes } = gate([{ runs: [run(1)], jobs: { 10: jobs('app') } }]);
  assert.equal((await result).id, 10);
  assert.equal(minutes(), 0);
});

test('a tag pushed right after the merge waits for the run to start and to finish', async () => {
  const { result, minutes } = gate([
    { runs: [] },
    { runs: [run(1, { status: 'queued' })] },
    { runs: [run(1, { status: 'in_progress' })] },
    { runs: [run(1)], jobs: { 10: jobs('app') } }
  ]);
  assert.equal((await result).id, 10);
  assert.equal(minutes(), 1.25);
});

test('waiting ends: two minutes without a run, sixty for an unfinished one', async () => {
  const none = gate([{ runs: [] }]);
  await assert.rejects(none.result, /has not been run[^]*gh workflow run ci\.yml --ref v1\.2\.3 --repo owner\/name/);
  assert.equal(none.minutes(), 2);
  const running = gate([{ runs: [run(1, { status: 'in_progress' })] }]);
  await assert.rejects(running.result, /not finished/);
  assert.equal(running.minutes(), 60);
});

test('a repeated check does not wait', async () => {
  for (const runs of [[], [run(1, { status: 'in_progress' })]]) {
    const { result, minutes } = gate([{ runs }], { wait: false });
    await assert.rejects(result, /not finished|has not been run/);
    assert.equal(minutes(), 0);
  }
});

test('a failed, cancelled, skipped or missing required job stops the release and names the job', async () => {
  for (const conclusion of ['failure', 'cancelled', 'skipped', 'timed_out', 'neutral']) {
    const { result } = gate([{ runs: [run(1)], jobs: { 10: jobs('app', { 'Windows tests': { conclusion } }) } }]);
    await assert.rejects(result, error => error.message.includes(`Windows tests (${conclusion})`) && error.message.includes('gh run rerun 10 --failed'));
  }
  const missing = gate([{ runs: [run(1)], jobs: { 10: jobs('app', { 'Installer check': { conclusion: 'absent' } }) } }]);
  await assert.rejects(missing.result, /Installer check \(missing\)/);
});

test('without a tag the instructions do not offer to start a run on one', async () => {
  const { result } = gate([{ runs: [] }], { tag: undefined });
  await assert.rejects(result, error => !error.message.includes('gh workflow run'));
});

test('a container finding alone stops neither product; a red installer stops only the application', async () => {
  const container = { 'Container security': { conclusion: 'failure' } };
  assert.equal(judge(run(1, { conclusion: 'failure' }), jobs('app', container), 'app').state, 'passed');
  assert.equal(judge(run(1, { conclusion: 'failure' }), jobs('live', container), 'live').state, 'passed');
  const installer = jobs('app', { 'Installer check': { conclusion: 'failure' }, 'Windows security': { conclusion: 'failure' } });
  assert.equal(judge(run(1), installer, 'app').state, 'failed');
  assert.equal(judge(run(1), installer, 'live').state, 'passed');
});

test('the newest run decides, whatever the older ones say', async () => {
  const older = run(1), newer = run(2, { event: 'workflow_dispatch' });
  const red = jobs('app', { Website: { conclusion: 'failure' } });
  assert.equal((await gate([{ runs: [older, newer], jobs: { 10: red, 20: jobs('app') } }]).result).id, 20);
  await assert.rejects(gate([{ runs: [newer, older], jobs: { 10: jobs('app'), 20: red } }]).result, /Website \(failure\)/);
});

test('pull request runs and runs of other commits never count', () => {
  assert.equal(newestRun([run(3, { event: 'pull_request' }), run(4, { head_sha: 'b'.repeat(40) })], commit), null);
  assert.equal(newestRun([run(3, { event: 'pull_request' }), run(2, { event: 'schedule' })], commit).run_number, 2);
});

test('a job that was started again after the run was read is waited for', async () => {
  const { result } = gate([
    { runs: [run(1)], jobs: { 10: jobs('app', { 'Linux tests': { status: 'in_progress', conclusion: null } }) } },
    { runs: [run(1)], jobs: { 10: jobs('app') } }
  ]);
  assert.equal((await result).id, 10);
});

test('an unknown product or a short commit is refused', async () => {
  await assert.rejects(gate([{ runs: [] }], { product: 'web' }).result, /app or live/);
  await assert.rejects(gate([{ runs: [] }], { commit: 'abc1234' }).result, /full commit/);
});

test('the API reader retries short failures and then stops', async () => {
  const answers = [() => { throw new Error('connection reset'); }, () => ({ ok: false, status: 502 }), () => ({ ok: true, json: async () => ({ fine: true }) })];
  let calls = 0;
  assert.deepEqual(await reader({ sleep: async () => {}, fetch: async () => answers[calls++]() })('/x'), { fine: true });
  calls = 0;
  const failing = reader({ sleep: async () => {}, fetch: async () => { calls++; return { ok: false, status: 500 }; } });
  await assert.rejects(failing('/x'), /Could not read[^]*HTTP 500/);
  assert.equal(calls, 5);
});

test('every required job exists in ci.yml under that exact name', () => {
  const workflow = readFileSync(new URL('../../.github/workflows/ci.yml', import.meta.url), 'utf8');
  for (const name of requiredJobs.app) {
    assert.ok(workflow.includes(`\n    name: ${name}\n`) || workflow.includes(`|| '${name}' }}\n`), name);
  }
});
