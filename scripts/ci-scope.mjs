// Decides which checks of .github/workflows/ci.yml a pull request needs. Every other event runs everything. A missing
// answer also means "needed", so a failure here can only run too much, never too little.
import { execFileSync } from 'node:child_process';
import { appendFileSync } from 'node:fs';
import { pathToFileURL } from 'node:url';

const versionFile = 'Directory.Build.props';

// The control inventory and generated command reference are checked against the compiled application.
const documentation = [/^website\//, /^docs\/(?!ai-control(?:-commands)?\.md$)/, /^[^/]+\.md$/, /^\.github\/workflows\/website\.yml$/];

// Files that decide how the Windows package is built, installed, signed or scanned. The list is short on purpose:
// other changes can break the package too, and master, which always runs everything, finds those.
const packaging = [
  /^(deploy\/windows|assets\/icons|\.github|src\/OpenSkiTime\.TimyUsbHost)\//,
  /^(LICENSE|global\.json|Directory\.[^/]+\.props)$/,
  /\.(csproj|targets)$/,
  /^scripts\/([^/]*Windows[^/]*|[^/]*Installer[^/]*|[^/]*Alge[^/]*|scan-security\.sh|verify-checksums\.sh|live-smoke\.mjs|ci-[^/]+\.mjs)$/
];

const matches = (patterns, file) => patterns.some(pattern => pattern.test(file));

/** True when two versions of Directory.Build.props differ only in the value of VersionPrefix. */
export function onlyVersionChanged(before, after) {
  const version = /<VersionPrefix>[^<]*<\/VersionPrefix>/g;
  if (before.match(version)?.length !== 1 || after.match(version)?.length !== 1) { return false; }
  return before.replace(version, '') === after.replace(version, '');
}

/** @returns {{tests: boolean, installer: boolean}} what the pull request needs besides the light checks. */
export function classify({ files, draft = false, versionOnly = false }) {
  if (draft) { return { tests: false, installer: false }; }
  // No files at all is not an answer to trust.
  if (files.length === 0) { return { tests: true, installer: true }; }
  const code = files.filter(file => !matches(documentation, file) && !(versionOnly && file === versionFile));
  return { tests: code.length > 0, installer: code.some(file => matches(packaging, file)) };
}

// The pull request checkout is a merge commit, so its first parent is the target branch. Renames are off: a source file
// moved into docs/ must still count as a changed source file.
function changedFiles() {
  return execFileSync('git', ['diff', '--name-only', '--no-renames', '-z', 'HEAD^1', 'HEAD'], { encoding: 'utf8' }).split('\0').filter(Boolean);
}

function versionOnlyChange(files) {
  if (!files.includes(versionFile)) { return false; }
  const show = commit => execFileSync('git', ['show', `${commit}:${versionFile}`], { encoding: 'utf8' });
  try { return onlyVersionChanged(show('HEAD^1'), show('HEAD')); }
  catch { return false; } // the file was added or removed
}

function main() {
  let scope = { tests: true, installer: true };
  if (process.env.EVENT === 'pull_request') {
    const files = changedFiles();
    scope = classify({ files, draft: process.env.DRAFT === 'true', versionOnly: versionOnlyChange(files) });
    console.log(files.join('\n'));
  }
  const lines = Object.entries(scope).map(([name, needed]) => `${name}=${needed}`).join('\n') + '\n';
  console.log(lines);
  if (process.env.GITHUB_OUTPUT) { appendFileSync(process.env.GITHUB_OUTPUT, lines); }
}

if (process.argv[1] && import.meta.url === pathToFileURL(process.argv[1]).href) { main(); }
