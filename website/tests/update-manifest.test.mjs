import assert from 'node:assert/strict';
import { execFileSync } from 'node:child_process';
import { mkdtemp, mkdir, readFile, rm, stat, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath, pathToFileURL } from 'node:url';
import { release, sha } from './release-fixture.mjs';

const website = fileURLToPath(new URL('..', import.meta.url));
const preview = change => release({ tag: 'v1.3.0-preview.1', prerelease: true, ...change });

async function run(script, dist, releaseData, nodeArgs = []) {
  const env = { ...process.env, OPENSKITIME_WEBSITE_DIST: dist };
  delete env.OPENSKITIME_RELEASE_FILE;
  if (releaseData) {
    const file = path.join(path.dirname(dist), 'release.json');
    await writeFile(file, JSON.stringify(releaseData));
    env.OPENSKITIME_RELEASE_FILE = file;
  }
  try {
    execFileSync(process.execPath, [...nodeArgs, path.join(website, script)], { env, stdio: 'pipe' });
    return { ok: true, output: '' };
  } catch (error) {
    return { ok: false, output: `${error.stderr}${error.stdout}` };
  }
}

async function scratch(fn) {
  const dir = await mkdtemp(path.join(tmpdir(), 'ost-website-'));
  try { await fn(path.join(dir, 'dist')); } finally { await rm(dir, { recursive: true, force: true }); }
}

const manifestPath = dist => path.join(dist, 'updates', 'v1', 'latest.json');
const exists = file => stat(file).then(() => true, () => false);

test('a stable release publishes the manifest with size and digest and no URLs', () => scratch(async dist => {
  const data = release();
  assert((await run('build.mjs', dist, data)).ok);
  const text = await readFile(manifestPath(dist), 'utf8');
  assert.deepEqual(JSON.parse(text), { version: '1.2.3', windowsInstaller: { size: 123456789, sha256: sha } });
  assert(!/https?:|\/\//.test(text));
  assert((await run('check.mjs', dist, data)).ok);
}));

test('AI guides follow the stable installer, including when reusing an output directory', () => scratch(async dist => {
  for (const [data, visible] of [
    [release({ tag: 'v0.7.2' }), false], [release({ tag: 'v0.8.0' }), true],
    [release({ tag: 'v0.10.0' }), true], [release({ tag: 'v0.7.9' }), false],
    [release({ tag: 'v1.0.0' }), true], [preview(), false], [release(), true], [null, false]
  ]) {
    for (const script of ['build.mjs', 'check.mjs']) {
      const result = await run(script, dist, data);
      assert(result.ok, result.output);
    }
    assert.equal(await exists(path.join(dist, 'ai', 'index.html')), visible);
    assert.equal(await exists(path.join(dist, 'fi', 'tekoaly', 'index.html')), visible);
    assert.equal((await readFile(path.join(dist, 'llms-full.txt'), 'utf8')).includes('openskitime-ai'), visible);
  }
}));

test('a missing recording removes only its language’s links and preserves the written guide', () => scratch(async dist => {
  const fixture = path.join(path.dirname(dist), 'unpublished.mjs');
  await writeFile(fixture, `import { tutorialGroups } from ${JSON.stringify(new URL('../tutorials.mjs', import.meta.url).href)};
    tutorialGroups.flatMap(g => g.items).find(t => t.key === 'settings').fi.id = null;`);
  for (const script of ['build.mjs', 'check.mjs']) {
    const result = await run(script, dist, release(), ['--import', pathToFileURL(fixture).href]);
    assert(result.ok, result.output);
  }
  const page = route => readFile(path.join(dist, route, 'index.html'), 'utf8');
  assert(!(await page('fi/opas/alge-timy3-usb')).includes('/fi/opetusvideot/#settings'));
  assert(!(await page('fi/opetusvideot')).includes('/fi/opas/alge-timy3-usb/'));
  assert((await page('fi/opas')).includes('/fi/opas/alge-timy3-usb/'));
  assert((await page('guide/alge-timy3-usb')).includes('/tutorials/#settings'));
}));

test('the checker rejects broken text links, omitted setup instructions and wrong video metadata', () => scratch(async dist => {
  const data = release({ tag: 'v0.8.0' });
  assert((await run('build.mjs', dist, data)).ok);
  for (const [file, before, after, error] of [
    ['llms-full.txt', '](https://openskiti.me/guide/#install)', '](#install)', 'Missing absolute guide link'],
    ['llms-full.txt', '](https://openskiti.me/guide/#start-list)', '](https://openskiti.me/guide/#absent)', 'Missing anchor'],
    ['llms-full.txt', 'the Timekeeper role', 'removed', 'Missing or misordered device'],
    ['fi/opetusvideot/index.html', '2026-11-30T22:05:52+02:00', '2026-11-26T09:24:19+02:00', '2026-11-30T22:05:52+02:00'],
    ['guide/index.html', '2026-10-25T11:33:14+02:00', '2026-10-25', '2026-10-25T11:33:14+02:00'],
    ['fi/index.html', '"inLanguage":"en"', '"inLanguage":"fi"', 'English application'],
    ['fi/opas/index.html', 'href="/fi/lataa/"', 'href="/download/"', 'Wrong navigation target'],
    ['fi/lataa/index.html', 'href="https://github.com/tnakeli/OpenSkiTime/releases/download/v0.8.0/', 'href="https://example.invalid/', 'Wrong installer'],
    ['index.html', 'href="/guide/#start-list"', 'href="https://live.openskiti.me/"', 'Do not direct visitors'],
    ['fi/opas/index.html', 'property="og:type" content="article"', 'property="og:type" content="website"', 'og:type']
  ]) {
    const target = path.join(dist, file);
    const original = await readFile(target, 'utf8');
    assert(original.includes(before), before);
    await writeFile(target, original.replace(before, after));
    const result = await run('check.mjs', dist, data);
    assert(!result.ok && result.output.includes(error), `${file} must reject the change to ${before}: ${result.output}`);
    await writeFile(target, original);
  }
}));

test('the Finnish download follows missing, preview, unsigned and signed releases', () => scratch(async dist => {
  for (const [data, expected, absent] of [
    [null, 'href="/fi/opas/#from-source"', 'win-x64-setup.exe'],
    [preview(), 'Esikatseluversio', 'Lataa 1.2.3 Windowsille'],
    [{ ...release(), body: '**Unsigned build:**' }, 'ei ole allekirjoitettu', 'on allekirjoittanut'],
    [release(), 'Lataa 1.2.3 Windowsille', 'Esikatseluversio']
  ]) {
    assert((await run('build.mjs', dist, data)).ok);
    const html = await readFile(path.join(dist, 'fi/lataa/index.html'), 'utf8');
    assert(html.includes(expected));
    assert(!html.includes(absent));
    if (data) assert(html.includes(`href="${data.assets[0].browser_download_url}"`));
  }
}));

test('a preview release publishes no manifest', () => scratch(async dist => {
  const data = preview();
  assert((await run('build.mjs', dist, data)).ok);
  assert(!(await exists(path.join(dist, 'updates'))));
  assert((await run('check.mjs', dist, data)).ok);
}));

test('a build without release metadata publishes no manifest', () => scratch(async dist => {
  assert((await run('build.mjs', dist, null)).ok);
  assert(!(await exists(path.join(dist, 'updates'))));
  assert((await run('check.mjs', dist, null)).ok);
}));

test('stale update output from an earlier build is removed', () => scratch(async dist => {
  assert((await run('build.mjs', dist, release())).ok);
  assert(await exists(manifestPath(dist)));
  assert((await run('build.mjs', dist, preview())).ok);
  assert(!(await exists(path.join(dist, 'updates'))));
  await mkdir(path.dirname(manifestPath(dist)), { recursive: true });
  await writeFile(manifestPath(dist), '{}');
  assert((await run('build.mjs', dist, null)).ok);
  assert(!(await exists(path.join(dist, 'updates'))));
}));

for (const [name, change] of [
  ['missing digest', { digest: undefined }],
  ['null digest', { digest: null }],
  ['non-SHA-256 digest', { digest: `sha512:${'a'.repeat(128)}` }],
  ['digest without algorithm', { digest: sha }],
  ['short digest', { digest: `sha256:${'a'.repeat(63)}` }],
  ['uppercase digest', { digest: `sha256:${'A'.repeat(64)}` }],
  ['non-hex digest', { digest: `sha256:${'g'.repeat(64)}` }],
  ['missing size', { size: undefined }],
  ['zero size', { size: 0 }],
  ['negative size', { size: -5 }],
  ['fractional size', { size: 1.5 }],
  ['string size', { size: '100' }],
  ['unsafe size', { size: 2 ** 60 }]
]) {
  test(`a stable release with ${name} fails the build and writes no manifest`, () => scratch(async dist => {
    assert((await run('build.mjs', dist, release())).ok);
    const result = await run('build.mjs', dist, release(change));
    assert(!result.ok);
    assert.match(result.output, /installer asset has no valid/);
    assert(!(await exists(manifestPath(dist))), 'A stale manifest must not survive a failed build.');
  }));
}

test('a preview release does not need a digest', () => scratch(async dist => {
  assert((await run('build.mjs', dist, preview({ digest: undefined, size: undefined }))).ok);
  assert(!(await exists(path.join(dist, 'updates'))));
}));

test('check.mjs rejects a manifest that disagrees with the release or has URLs or extra fields', () => scratch(async dist => {
  const data = release();
  assert((await run('build.mjs', dist, data)).ok);
  const good = JSON.parse(await readFile(manifestPath(dist), 'utf8'));
  const variants = [
    { ...good, version: '1.2.4' },
    { ...good, windowsInstaller: { ...good.windowsInstaller, size: 1 } },
    { ...good, windowsInstaller: { ...good.windowsInstaller, sha256: 'cd'.repeat(32) } },
    { ...good, url: 'https://example.invalid/setup.exe' },
    { ...good, windowsInstaller: { ...good.windowsInstaller, note: 'x' } },
    { ...good, windowsInstaller: { ...good.windowsInstaller, sha256: `https://${sha}` } }
  ];
  for (const variant of variants) {
    await writeFile(manifestPath(dist), JSON.stringify(variant));
    assert(!(await run('check.mjs', dist, data)).ok, JSON.stringify(variant));
  }
  await rm(manifestPath(dist));
  assert(!(await run('check.mjs', dist, data)).ok, 'A stable release needs its manifest.');
}));

test('check.mjs rejects a manifest for a preview or a build without release', () => scratch(async dist => {
  const data = preview();
  assert((await run('build.mjs', dist, data)).ok);
  await mkdir(path.dirname(manifestPath(dist)), { recursive: true });
  await writeFile(manifestPath(dist), JSON.stringify({ version: '1.3.0', windowsInstaller: { size: 1, sha256: sha } }));
  assert(!(await run('check.mjs', dist, data)).ok);
  assert(!(await run('check.mjs', dist, null)).ok);
}));

test('check.mjs requires the /updates/* no-cache rule in the built configuration', () => scratch(async dist => {
  assert((await run('build.mjs', dist, null)).ok);
  const file = path.join(dist, 'staticwebapp.config.json');
  const config = JSON.parse(await readFile(file, 'utf8'));
  assert((await run('check.mjs', dist, null)).ok);
  delete config.routes;
  await writeFile(file, JSON.stringify(config));
  assert(!(await run('check.mjs', dist, null)).ok);
}));

test('staticwebapp.config.json serves /updates/* with no-cache and keeps the existing configuration', async () => {
  const config = JSON.parse(await readFile(path.join(website, 'staticwebapp.config.json'), 'utf8'));
  assert.deepEqual(config.routes.filter(r => r.route === '/updates/*'), [{ route: '/updates/*', headers: { 'Cache-Control': 'no-cache' } }]);
  assert.equal(config.trailingSlash, 'auto');
  assert.deepEqual(config.responseOverrides, { 404: { rewrite: '/404.html' } });
  for (const header of ['Content-Security-Policy', 'X-Content-Type-Options', 'Referrer-Policy', 'Permissions-Policy', 'Strict-Transport-Security']) assert(config.globalHeaders[header], header);
  assert.equal(config.mimeTypes['.txt'], 'text/plain; charset=utf-8');
});

test('the test folder is not published', () => scratch(async dist => {
  assert((await run('build.mjs', dist, null)).ok);
  assert(!(await exists(path.join(dist, 'tests'))));
}));
