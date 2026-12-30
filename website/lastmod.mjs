import { execFileSync } from 'node:child_process';
import { offersAiControl } from './ai-control.mjs';

// Only track sources that supply page content. A template or checker change should not
// give the whole site a new date. Read history once, including in the release build.
export function contentDates(root) {
  const git = (...args) => execFileSync('git', args, { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'ignore'] }).trim();
  const dates = new Map();
  try {
    if (git('rev-parse', '--is-shallow-repository') !== 'false') return dates;
    const history = git('log', '--format=%cs', '--name-only', '--relative', '--', 'pages', 'faq.mjs', 'tutorials.mjs', 'live-api');
    let date;
    for (const line of history.split(/\r?\n/)) {
      if (/^\d{4}-\d{2}-\d{2}$/.test(line)) date = line;
      else if (line && date && !dates.has(line)) dates.set(line, date);
    }
    // Local edits do not have a publication date yet.
    for (const file of git('diff', '--name-only', '--relative', 'HEAD', '--', '.').split(/\r?\n/)) dates.delete(file);
    return dates;
  } catch {
    return new Map();
  }
}

export function pageDate(name, dates, release) {
  const sources = [`pages/${name}.html`];
  const home = name === 'index' || name === 'fi';
  if (home) sources.push('faq.mjs');
  if (name.endsWith('tutorials')) sources.push('tutorials.mjs');
  if (name === 'live-api') sources.push('live-api/live-reader.mjs', 'live-api/live-reader.cs', 'live-api/LiveReader.java');
  const changes = sources.map(file => dates.get(file));
  // The getting-started guides gained one optional paragraph when v0.8.0
  // shipped. Later installers do not change that text or show a new version.
  if ((name === 'guide' || name === 'fi-guide') && offersAiControl(release)) {
    changes.push('2026-12-29');
  }
  if (release && (home || name === 'download' || name === 'fi-download' || name === 'ai' || name === 'fi-ai')) {
    const published = release.published_at;
    if (typeof published !== 'string' || !/^\d{4}-\d{2}-\d{2}T/.test(published) || !Number.isFinite(Date.parse(published))) return null;
    changes.push(published.slice(0, 10));
  }
  return changes.every(Boolean) ? changes.sort().at(-1) : null;
}
