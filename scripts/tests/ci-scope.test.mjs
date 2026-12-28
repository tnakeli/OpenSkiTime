import test from 'node:test';
import assert from 'node:assert/strict';
import { execFileSync, spawnSync } from 'node:child_process';
import { mkdirSync, mkdtempSync, readFileSync, renameSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { classify, onlyVersionChanged } from '../ci-scope.mjs';

const script = fileURLToPath(new URL('../ci-scope.mjs', import.meta.url));
const light = { tests: false, installer: false };
const tests = { tests: true, installer: false };
const everything = { tests: true, installer: true };

test('documentation and the website need only the light checks', () => {
  assert.deepEqual(classify({ files: ['docs/timing.md', 'README.md', 'website/index.html', '.github/workflows/website.yml'] }), light);
});

test('application code needs the tests but not the installer', () => {
  assert.deepEqual(classify({ files: ['docs/ai-control.md'] }), tests);
  assert.deepEqual(classify({ files: ['docs/ai-control-commands.md'] }), tests);
  assert.deepEqual(classify({ files: ['docs/timing.md', 'src/OpenSkiTime.Timing/RaceFlow.cs'] }), tests);
  // Only Markdown in the root folder is documentation without exceptions.
  assert.deepEqual(classify({ files: ['src/OpenSkiTime.Desktop/AGENTS.md'] }), tests);
  assert.deepEqual(classify({ files: ['scripts/release-notes.mjs'] }), tests);
});

test('packaging inputs need the installer as well', () => {
  for (const file of ['deploy/windows/installer.iss', 'assets/icons/openskitime.ico', 'LICENSE', 'global.json', 'Directory.Packages.props',
    'Directory.Build.props', 'LiveTimingArtifacts.targets', 'src/OpenSkiTime.Desktop/OpenSkiTime.Desktop.csproj', '.github/workflows/ci.yml',
    '.github/actions/scan-windows/action.yml', 'src/OpenSkiTime.TimyUsbHost/Program.cs', 'scripts/Package-Windows.ps1', 'scripts/Test-WindowsInstaller.ps1',
    'scripts/WindowsSigning.psm1', 'scripts/Assert-InstallerVersion.ps1', 'scripts/AlgeComponents.ps1', 'scripts/Get-AlgeComponents.ps1', 'scripts/scan-security.sh',
    'scripts/verify-checksums.sh', 'scripts/live-smoke.mjs', 'scripts/ci-scope.mjs']) {
    assert.deepEqual(classify({ files: [file] }), everything, file);
  }
});

test('the packaging scripts named here exist', () => {
  // A renamed script must not silently leave the list.
  for (const name of ['Package-Windows.ps1', 'Test-WindowsInstaller.ps1', 'Test-WindowsPackage.ps1', 'Assert-InstallerVersion.ps1', 'AlgeComponents.ps1', 'scan-security.sh', 'verify-checksums.sh', 'live-smoke.mjs']) {
    assert.ok(readFileSync(new URL('../' + name, import.meta.url)).length > 0);
    assert.equal(classify({ files: ['scripts/' + name] }).installer, true, name);
  }
});

test('a version and changelog change needs only the light checks', () => {
  assert.deepEqual(classify({ files: ['CHANGELOG.md', 'Directory.Build.props'], versionOnly: true }), light);
  assert.deepEqual(classify({ files: ['Directory.Build.props', 'src/App.cs'], versionOnly: true }), tests);
});

test('a draft needs only the light checks and an empty change is not trusted', () => {
  assert.deepEqual(classify({ files: ['src/App.cs', 'deploy/windows/installer.iss'], draft: true }), light);
  assert.deepEqual(classify({ files: [] }), everything);
});

test('only the value of VersionPrefix may differ', () => {
  const props = (version, extra = '') => `<Project><VersionPrefix>${version}</VersionPrefix>${extra}</Project>`;
  assert.equal(onlyVersionChanged(props('0.7.2'), props('0.8.0')), true);
  assert.equal(onlyVersionChanged(props('0.7.2'), props('0.8.0', '<LangVersion>preview</LangVersion>')), false);
  assert.equal(onlyVersionChanged(props('0.7.2'), '<Project></Project>'), false);
  assert.equal(onlyVersionChanged(props('0.7.2'), props('0.8.0', '<VersionPrefix>1</VersionPrefix>')), false);
});

/** Runs the script on a merge commit like GitHub's pull request checkout and returns its output file. */
function run(change, environment = {}) {
  const root = mkdtempSync(join(tmpdir(), 'openskitime-ci-scope-'));
  try {
    const git = (...args) => execFileSync('git', ['-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', '-c', 'commit.gpgsign=false', ...args], { cwd: root, stdio: 'pipe' });
    git('init', '-q', '-b', 'master');
    mkdirSync(join(root, 'src')); mkdirSync(join(root, 'docs'));
    writeFileSync(join(root, 'src/App.cs'), 'class App { }\n'.repeat(20));
    writeFileSync(join(root, 'Directory.Build.props'), '<Project><VersionPrefix>0.7.2</VersionPrefix></Project>\n');
    git('add', '.'); git('commit', '-q', '-m', 'base');
    git('checkout', '-q', '-b', 'change');
    change(root); git('add', '-A'); git('commit', '-q', '-m', 'change');
    git('checkout', '-q', 'master'); git('merge', '-q', '--no-ff', '-m', 'merge', 'change');
    const output = join(root, '.git', 'output'); writeFileSync(output, '');
    const result = spawnSync(process.execPath, [script], { cwd: root, encoding: 'utf8', env: { ...process.env, EVENT: 'pull_request', DRAFT: 'false', GITHUB_OUTPUT: output, ...environment } });
    assert.equal(result.status, 0, result.stderr);
    return readFileSync(output, 'utf8').trim().split('\n');
  }
  finally { rmSync(root, { recursive: true, force: true }); }
}

test('a source file moved into the documentation still counts as code', () => {
  assert.deepEqual(run(root => renameSync(join(root, 'src/App.cs'), join(root, 'docs/App.cs'))), ['tests=true', 'installer=false']);
});

test('the script recognizes a version-only commit and a draft', () => {
  const version = root => writeFileSync(join(root, 'Directory.Build.props'), '<Project><VersionPrefix>0.8.0</VersionPrefix></Project>\n');
  assert.deepEqual(run(version), ['tests=false', 'installer=false']);
  assert.deepEqual(run(root => rmSync(join(root, 'Directory.Build.props'))), ['tests=true', 'installer=true']);
  assert.deepEqual(run(root => writeFileSync(join(root, 'src/App.cs'), ''), { DRAFT: 'true' }), ['tests=false', 'installer=false']);
});

test('every event except a pull request runs everything', () => {
  for (const event of ['push', 'schedule', 'workflow_dispatch']) {
    assert.deepEqual(run(root => writeFileSync(join(root, 'docs/a.md'), 'x'), { EVENT: event }), ['tests=true', 'installer=true']);
  }
});
