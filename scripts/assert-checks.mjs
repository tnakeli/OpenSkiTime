// Stops a release unless the Checks workflow (.github/workflows/ci.yml) has passed for exactly the released commit.
// It only reads results; it never starts or repeats tests.
//
// Usage: GH_TOKEN=... node scripts/assert-checks.mjs <app|live> <commit> [--tag <tag>] [--no-wait]
//   --tag      the released tag, so that the printed instructions can name it
//   --no-wait  for a repeated check directly before signing, deploying or publishing: an unfinished run stops
import { pathToFileURL } from 'node:url';

const minute = 60_000;
const longestWait = 60 * minute;
const waitForRun = 2 * minute;

// Pull request runs never count: they test a merge that may differ from the released commit, and may skip checks.
const acceptedEvents = ['push', 'schedule', 'workflow_dispatch'];

const common = ['Secrets', 'Website', 'Infrastructure', 'Live API', 'Windows tests', 'Linux tests'];

/** Job names of ci.yml that must have succeeded. `Container security` is left out on purpose: the container is not in
 * the Windows package, and live deployment scans the exact image that it deploys. */
export const requiredJobs = {
  app: [...common, 'Installer check', 'Windows security'],
  live: common
};

/** The run that decides: the newest one that tested this commit outside a pull request. */
export function newestRun(runs, commit) {
  return runs
    .filter(run => run.head_sha === commit && acceptedEvents.includes(run.event))
    .sort((a, b) => b.run_number - a.run_number)[0] ?? null;
}

/** @returns {{state: 'none'|'running'|'passed'|'failed', problems: string[]}} */
export function judge(run, jobs, product) {
  if (!run) { return { state: 'none', problems: [] }; }
  // A job can be running again although the run was still finished when it was read a moment earlier.
  if (run.status !== 'completed' || jobs.some(job => job.status !== 'completed')) { return { state: 'running', problems: [] }; }
  const problems = requiredJobs[product].flatMap(name => {
    const results = jobs.filter(job => job.name === name).map(job => job.conclusion);
    if (results.length === 0) { return [`${name} (missing)`]; }
    return results.filter(result => result !== 'success').map(result => `${name} (${result})`);
  });
  return { state: problems.length === 0 ? 'passed' : 'failed', problems };
}

function instructions(run, repository, tag) {
  const lines = [];
  if (run) { lines.push(`Repeat its failed jobs: gh run rerun ${run.id} --failed --repo ${repository}`); }
  if (tag) { lines.push(`Test the commit again:  gh workflow run ci.yml --ref ${tag} --repo ${repository}`); }
  return lines.length === 0 ? '' : `\n${lines.join('\n')}\nThen repeat this job.`;
}

/**
 * Resolves with the passed run, or throws an error that says what to do.
 * @param get reads one GitHub API path and returns its JSON
 */
export async function assertChecks({ product, commit, repository, tag, wait = true, get, now = Date.now, sleep, log = console.log }) {
  if (!requiredJobs[product]) { throw new Error('The product must be app or live.'); }
  if (!/^[0-9a-f]{40}$/.test(commit ?? '')) { throw new Error('A full commit SHA is required.'); }
  const started = now();
  for (;;) {
    // Everything is read again on every round: a newer run may have started while waiting.
    const { workflow_runs: runs } = await get(`/repos/${repository}/actions/workflows/ci.yml/runs?head_sha=${commit}&per_page=100`);
    const run = newestRun(runs, commit);
    const jobs = run?.status === 'completed' ? (await get(`/repos/${repository}/actions/runs/${run.id}/jobs?filter=latest&per_page=100`)).jobs : [];
    const { state, problems } = judge(run, jobs, product);
    if (state === 'passed') { return run; }
    if (state === 'failed') { throw new Error(`Checks did not pass for ${commit}: ${problems.join(', ')}\n${run.html_url}${instructions(run, repository, tag)}`); }
    const waited = now() - started;
    if (state === 'none' && (!wait || waited >= waitForRun)) {
      throw new Error(`Checks has not been run for ${commit}.${instructions(null, repository, tag)}`);
    }
    if (state === 'running' && (!wait || waited >= longestWait)) {
      throw new Error(`Checks is not finished for ${commit}: ${run.html_url}\nRepeat this job when it is.`);
    }
    log(state === 'none' ? 'Waiting for a Checks run to start.' : `Waiting for ${run.html_url}`);
    await sleep(state === 'none' ? minute / 4 : minute / 2);
  }
}

/** Reads the GitHub API. Short failures are retried; anything else stops the release. */
export function reader({ token, fetch: request = fetch, sleep, attempts = 5 }) {
  return async path => {
    for (let attempt = 1; ; attempt++) {
      let failure;
      try {
        const response = await request(`https://api.github.com${path}`, {
          headers: { Accept: 'application/vnd.github+json', ...(token ? { Authorization: `Bearer ${token}` } : {}) },
          signal: AbortSignal.timeout(30_000)
        });
        if (response.ok) { return await response.json(); }
        failure = `HTTP ${response.status}`;
      } catch (error) { failure = error.message; }
      if (attempt === attempts) { throw new Error(`Could not read the Checks result from GitHub: ${failure}`); }
      await sleep(attempt * 5_000);
    }
  };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const [product, commit, ...options] = process.argv.slice(2);
  const sleep = ms => new Promise(resolve => setTimeout(resolve, ms));
  const tag = options.includes('--tag') ? options[options.indexOf('--tag') + 1] : undefined;
  try {
    const run = await assertChecks({
      product, commit, tag, sleep,
      repository: process.env.GITHUB_REPOSITORY ?? 'tnakeli/OpenSkiTime',
      wait: !options.includes('--no-wait'),
      get: reader({ token: process.env.GH_TOKEN, sleep })
    });
    console.log(`Checks passed for ${commit}: ${run.html_url}`);
  } catch (error) {
    // An annotation shows only its first line, so the whole message is also printed.
    console.error(error.message);
    console.log(`::error::${error.message.split('\n')[0]}`);
    process.exitCode = 1;
  }
}
