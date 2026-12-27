// Result of a required check that stands for several jobs. GitHub skips a job whose dependency failed and counts a
// skipped required check as passed, so ci.yml always runs this and passes only on real successes.
//
// Usage: NEEDS='${{ toJSON(needs) }}' node scripts/ci-summary.mjs <tests|installer>
import { pathToFileURL } from 'node:url';

/** @param needs the `needs` context: `scope` and the jobs that this check stands for. */
export function summarize(needs, output) {
  const { scope, ...jobs } = needs;
  const results = Object.entries(jobs).map(([name, job]) => [name, job.result]);
  if (!scope || results.length === 0) { return { ok: false, text: 'This check has no jobs to summarize.' }; }
  if (results.every(([, result]) => result === 'success')) { return { ok: true, text: 'All jobs succeeded.' }; }
  const notNeeded = scope.result === 'success' && scope.outputs?.[output] === 'false';
  if (notNeeded && results.every(([, result]) => result === 'skipped')) { return { ok: true, text: 'Not needed for this change.' }; }
  return { ok: false, text: `Not successful: ${[['scope', scope.result], ...results].filter(([, result]) => result !== 'success').map(([name, result]) => `${name} (${result})`).join(', ')}` };
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) {
  const { ok, text } = summarize(JSON.parse(process.env.NEEDS), process.argv[2]);
  console.log(ok ? text : `::error::${text}`);
  process.exitCode = ok ? 0 : 1;
}
