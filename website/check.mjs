import assert from 'node:assert/strict';
import { readFile, readdir, stat } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { offersAiControl } from './ai-control.mjs';
const releaseData = process.env.OPENSKITIME_RELEASE_FILE ? JSON.parse(await readFile(process.env.OPENSKITIME_RELEASE_FILE, 'utf8')) : null;
const showAi = offersAiControl(releaseData);
const aiPages = ['ai/index.html', 'fi/tekoaly/index.html'];
const root = process.env.OPENSKITIME_WEBSITE_DIST ? path.resolve(process.env.OPENSKITIME_WEBSITE_DIST) + path.sep : fileURLToPath(new URL('./dist/', import.meta.url));
for (const page of ['index.html', 'fi/index.html', 'tutorials/index.html', 'fi/opetusvideot/index.html', 'download/index.html', 'guide/index.html', 'live-api/index.html', 'privacy/index.html', 'code-signing/index.html', '404.html', ...(showAi ? aiPages : [])]) {
  const html = await readFile(path.join(root, page), 'utf8');
  assert.match(html, page.startsWith('fi/') ? /<html lang="fi">/ : /<html lang="en">/);
  assert.match(html, /<main id="main">/);
  assert(!html.includes('{{'), `Unresolved template in ${page}`);
  assert.match(html, /<meta name="description" content="[^"]{30,}">/, `Missing description in ${page}`);
  // Search results cut longer descriptions short.
  assert(html.match(/<meta name="description" content="([^"]*)">/)[1].replace(/&\w+;|&#\d+;/g, '_').length <= 160, `Description too long in ${page}`);
  assert.match(html, /<meta property="og:image" content="https:\/\/openskiti\.me\/assets\/og-image\.png">/);
  // Structured data blocks are allowed; executable visitor-side scripts are not.
  const scripts = [...html.matchAll(/<script\b([^>]*)>([\s\S]*?)<\/script>/gi)];
  assert.equal(scripts.length, (html.match(/<script\b/gi) ?? []).length);
  for (const [, attrs, body] of scripts) {
    assert.equal(attrs.trim(), 'type="application/ld+json"', 'The static website should not need visitor-side scripts.');
    const types = JSON.parse(body)['@graph'].map(node => node['@type']);
    const landing = page === 'index.html' || page === 'fi/index.html';
    assert(types.includes(landing ? 'SoftwareApplication' : 'BreadcrumbList'), `Missing structured data type in ${page}`);
    if (page === 'guide/index.html') assert(types.includes('TechArticle'), 'Missing TechArticle in the guide.');
  }
  if (page !== '404.html') assert.equal(scripts.length, 1, `Missing structured data in ${page}`);
  if (page === 'index.html' || page === 'fi/index.html') {
    const graph = JSON.parse(scripts[0][2])['@graph'];
    const features = graph.find(node => node['@type'] === 'SoftwareApplication').featureList;
    assert.equal(features.some(item => item.includes('MCP')), showAi);
    const question = graph.find(node => node['@type'] === 'FAQPage').mainEntity.find(q => q.acceptedAnswer.text.includes('Settings → AI control'));
    assert.equal(Boolean(question), showAi);
    if (question) assert(html.slice(html.indexOf('<main')).includes(question.name));
    assert.match(html, /<link rel="alternate" hreflang="fi" href="https:\/\/openskiti\.me\/fi\/">/);
    assert.match(html, /<link rel="alternate" hreflang="x-default" href="https:\/\/openskiti\.me\/">/);
    // The demo and live timing videos link out to YouTube; the page itself loads no third-party frame.
    assert.equal([...html.matchAll(/<a class="video-link" href="https:\/\/www\.youtube\.com\/watch\?v=[\w-]{11}">/g)].length, 2, `Missing video links in ${page}`);
    assert(!/<iframe\b/i.test(html), `Unexpected iframe in ${page}`);
    assert.equal(graph.filter(node => node['@type'] === 'VideoObject').length, 2, `Missing VideoObject in ${page}`);
    assert.match(html, /href="https:\/\/wapice\.com\/insights\/ai-radio-hosts-live-event-commentary\/"/, `Missing race radio credit in ${page}`);
  }
  if (aiPages.includes(page)) {
    for (const [lang, route] of [['en', '/ai/'], ['fi', '/fi/tekoaly/']]) {
      assert(html.includes(`<link rel="alternate" hreflang="${lang}" href="https://openskiti.me${route}">`));
      if (page === route.slice(1) + 'index.html') continue;
      const header = html.slice(0, html.indexOf('</header>'));
      const switcher = header.match(/<a [^>]*hreflang="[^"]+"[^>]*>[^<]*<\/a>/)?.[0];
      assert(switcher?.includes(`href="${route}"`) && switcher.includes(`hreflang="${lang}"`), `Wrong translation link in ${page}`);
      const label = lang.toUpperCase();
      assert(switcher.includes(`aria-label="${label} `) && switcher.endsWith(`>${label}</a>`), `Missing language code in ${page}`);
    }
    const contents = html.match(/<nav class="guide-nav"[^>]*>([\s\S]*?)<\/nav>/)?.[1];
    for (const id of ['engine', 'examples', 'access', 'connect', 'practice', 'timing', 'history', 'privacy']) {
      assert(contents?.includes(`href="#${id}"`) && html.includes(`<article id="${id}">`), `Missing guide section or link #${id} in ${page}`);
    }
    const engine = html.match(/<article id="engine">([\s\S]*?)<\/article>/)?.[1];
    const limits = page.startsWith('fi/') ? ['B-järjestelmänä', 'vain ajanottokoneella'] : ['B system', 'only on the timing computer'];
    for (const limit of limits) assert(engine?.includes(limit), `Missing timing limitation "${limit}" in ${page}`);
    for (const fact of ['Use pseudonyms', 'Allow read access', 'Allow changes', 'Approve', 'Reject', 'Using more than one OpenSkiTime window?', 'ChangeLog',
      'Set up OpenSkiTime AI from github.com/tnakeli/openskitime-ai.', 'openskitime.mcpb', '/privacy/#ai-control',
      'Codex', 'Claude Code', 'Claude Desktop', '(CLI)', 'MCP', '/assets/14-ai-control.png',
      'PDF Factory', 'FIS Live Timing', 'Excel', 'Skip optional approvals']) {
      assert(html.includes(fact), `Missing ${fact} in ${page}`);
    }
  }
  if (page.endsWith('tutorials/index.html') || page.startsWith('fi/opetusvideot/')) {
    // A table of contents: grouped links to YouTube, each with a sentence on what it covers, no images and no
    // third-party frame.
    const links = [...html.matchAll(/<li><div><a href="https:\/\/www\.youtube\.com\/watch\?v=[\w-]{11}">[^<]+<\/a><p>[^<]+<\/p><\/div>/g)].length;
    assert(links >= 4, `Missing tutorial links in ${page}`);
    assert.match(html, /class="tutorial-notes"/, `Missing notes about the videos in ${page}`);
    assert(!/<iframe\b|<img\b/i.test(html.slice(html.indexOf('<main'))), `Unexpected media in ${page}`);
    const graph = JSON.parse(scripts[0][2])['@graph'];
    assert.equal(graph.find(node => node['@type'] === 'ItemList').itemListElement.length, links, `Missing VideoObject list in ${page}`);
    assert.match(html, /<link rel="alternate" hreflang="fi" href="https:\/\/openskiti\.me\/fi\/opetusvideot\/">/);
    assert.match(html, /<link rel="alternate" hreflang="en" href="https:\/\/openskiti\.me\/tutorials\/">/);
  }
  const ids = new Set([...html.matchAll(/\bid="([^"]+)"/g)].map(m => m[1]));
  for (const [, attr, value] of html.matchAll(/\b(href|src)="([^"]+)"/g)) {
    if (value.startsWith('#')) { assert(ids.has(value.slice(1)), `Missing anchor ${value} in ${page}`); continue; }
    if (!value.startsWith('/')) continue;
    const [pathname, fragment] = value.split('#');
    const target = path.join(root, pathname.endsWith('/') ? pathname + 'index.html' : pathname);
    assert((await stat(target)).isFile(), `Missing ${attr} target ${value}`);
    if (fragment) assert((await readFile(target, 'utf8')).includes(`id="${fragment}"`), `Missing cross-page anchor ${value}`);
  }
}
// The version on offer is visible in the download card and the landing-page download buttons.
if (releaseData) {
  const version = releaseData.tag_name.slice(1);
  const read = page => readFile(path.join(root, page), 'utf8');
  assert((await read('download/index.html')).includes(`<h2>OpenSkiTime ${version}</h2>`), 'The download page must show the version.');
  assert((await read('download/index.html')).includes(`Download ${version} for Windows`), 'The download button must show the version.');
  assert((await read('index.html')).includes(`Get OpenSkiTime ${version} <`), 'The landing page button must show the version.');
  assert((await read('fi/index.html')).includes(`Lataa OpenSkiTime ${version} <`), 'The Finnish landing page button must show the version.');
}
// The update manifest: exactly the stable release's version, installer size and SHA-256 and no URLs; none otherwise.
const exists = file => stat(file).then(() => true, () => false);
const manifestFile = path.join(root, 'updates', 'v1', 'latest.json');
if (releaseData && !releaseData.prerelease) {
  const version = releaseData.tag_name.slice(1);
  const installer = releaseData.assets.find(a => a.name === `OpenSkiTime-${version}-win-x64-setup.exe`);
  assert(await exists(manifestFile), 'A stable release must publish updates/v1/latest.json.');
  const text = await readFile(manifestFile, 'utf8');
  assert(!/:\/\/|https?:/i.test(text), 'The update manifest must not contain URLs.');
  const manifest = JSON.parse(text);
  assert.deepEqual(Object.keys(manifest).sort(), ['version', 'windowsInstaller']);
  assert.deepEqual(Object.keys(manifest.windowsInstaller).sort(), ['sha256', 'size']);
  assert.equal(manifest.version, version);
  assert(Number.isSafeInteger(manifest.windowsInstaller.size) && manifest.windowsInstaller.size > 0);
  assert.equal(manifest.windowsInstaller.size, installer.size);
  assert.match(manifest.windowsInstaller.sha256, /^[0-9a-f]{64}$/);
  assert.equal(`sha256:${manifest.windowsInstaller.sha256}`, installer.digest);
} else {
  assert(!(await exists(manifestFile)), 'Only a stable release may publish an update manifest.');
  assert(!(await exists(path.join(root, 'updates'))), 'No updates output is expected without a stable release.');
}
const guide = await readFile(path.join(root, 'guide', 'index.html'), 'utf8');
const guideSteps = [...guide.match(/<nav class="guide-nav"[^>]*>([\s\S]*?)<\/nav>/)[1].matchAll(/<a href="#[^"]+">(\d\d) (\S+) /g)];
assert(guideSteps.length > 0, 'Missing numbered guide navigation steps.');
for (const [, step, separator] of guideSteps) assert.equal(separator, '\u00B7', `Guide step ${step} must use the middle dot separator.`);
const security = await readFile(path.join(root, '.well-known', 'security.txt'), 'utf8');
assert.match(security, /^Contact: https:\/\/github\.com\/tnakeli\/OpenSkiTime\/security\/advisories\/new$/m);
assert.match(security, /^Contact: mailto:tniemi@gmail\.com$/m);
assert.match(security, /^Canonical: https:\/\/openskiti\.me\/\.well-known\/security\.txt$/m);
const expires = new Date(security.match(/^Expires: (.+)$/m)[1]);
assert(expires - Date.now() > 30 * 86400000 && expires - Date.now() <= 366 * 86400000, 'security.txt Expires must be within the next year.');
const llms = await readFile(path.join(root, 'llms.txt'), 'utf8');
assert.match(llms, /^# OpenSkiTime\n\n> /);
assert(!llms.includes('{{'), 'Unresolved template in llms.txt');
assert.match(llms, /^- Current release: /m);
const llmsFull = await readFile(path.join(root, 'llms-full.txt'), 'utf8');
assert(llmsFull.startsWith(llms.trimEnd()), 'llms-full.txt must start with llms.txt.');
for (const heading of ['## Frequently asked questions', '### Is OpenSkiTime ready for official races?', '## Getting started guide', '### Run from source.']) assert(llmsFull.includes(heading), `llms-full.txt is missing ${heading}`);
assert(!/<[a-z]/i.test(llmsFull), 'llms-full.txt must not contain HTML.');
assert.match(await readFile(path.join(root, 'indexnow-key.txt'), 'utf8'), /^[0-9a-f]{32}$/);
for (const [, url] of llms.matchAll(/\]\((https:\/\/openskiti\.me\/[^)]*)\)/g)) {
  const pathname = new URL(url).pathname;
  assert((await stat(path.join(root, pathname.endsWith('/') ? pathname + 'index.html' : pathname))).isFile(), `llms.txt links to missing ${url}`);
}
const sitemap = await readFile(path.join(root, 'sitemap.xml'), 'utf8');
assert(sitemap.includes('<loc>https://openskiti.me/fi/</loc>'));
assert(sitemap.includes('<loc>https://openskiti.me/fi/opetusvideot/</loc>'));
for (const [, date] of sitemap.matchAll(/<lastmod>([^<]*)<\/lastmod>/g)) assert.match(date, /^\d{4}-\d{2}-\d{2}$/);
for (const [route, referring] of [
  ['/ai/', ['index.html', 'guide/index.html', 'tutorials/index.html', 'privacy/index.html']],
  ['/fi/tekoaly/', ['fi/index.html', 'fi/opetusvideot/index.html']]
]) {
  const url = 'https://openskiti.me' + route;
  assert.equal(sitemap.includes(`<loc>${url}</loc>`), showAi);
  assert.equal(llms.includes(url), showAi);
  assert.equal(await exists(path.join(root, route, 'index.html')), showAi);
  for (const page of referring) {
    const html = await readFile(path.join(root, page), 'utf8');
    assert.equal(html.includes(`href="${route}`), showAi, `Unexpected AI link state in ${page}`);
  }
}
assert.equal(await exists(path.join(root, 'assets', '14-ai-control.png')), showAi);
assert.equal(llmsFull.includes('Settings → AI control'), showAi);
assert.equal((await readFile(path.join(root, 'privacy/index.html'), 'utf8')).includes('AI control is optional and off by default.'), showAi);
// The Live API: the OpenAPI document is complete, the page shows the published examples, and the text file has everything.
const openApi = JSON.parse(await readFile(path.join(root, 'live-api', 'openapi.json'), 'utf8'));
assert.equal(openApi.openapi, '3.1.0');
for (const [, ref] of JSON.stringify(openApi).matchAll(/"\$ref":"([^"]+)"/g)) {
  assert(ref.startsWith('#/') && ref.slice(2).split('/').reduce((node, key) => node?.[key], openApi), `Unresolved ${ref} in openapi.json`);
}
const apiPage = await readFile(path.join(root, 'live-api', 'index.html'), 'utf8');
const apiText = await readFile(path.join(root, 'live-api', 'live-api.txt'), 'utf8');
for (const heading of ['## Synchronization rules', '## From changes to events', '### Java']) assert(apiText.includes(heading), `live-api.txt is missing ${heading}`);
// Azure Static Web Apps answers 404 for source files such as .cs and .java.
for (const file of await readdir(path.join(root, 'live-api'))) assert.match(file, /\.(html|json|txt)$/, `${file} would not be served.`);
for (const file of ['live-api.schema.json', 'live-reader.mjs', 'live-reader.cs', 'LiveReader.java']) {
  const source = (await readFile(new URL(`./live-api/${file}`, import.meta.url), 'utf8')).replaceAll('\r\n', '\n');
  assert(apiText.includes(source.trimEnd()), `live-api.txt is missing ${file}`);
  const link = file.endsWith('.json') ? `/live-api/${file}` : `https://github.com/tnakeli/OpenSkiTime/blob/master/website/live-api/${file}`;
  assert(apiPage.includes(`href="${link}"`), `The Live API page does not link to ${file}`);
}
assert(!/<\/?[a-z]+>/.test(apiText.slice(0, apiText.indexOf('## File: '))), 'The text of live-api.txt must not contain HTML.');
const config = JSON.parse(await readFile(path.join(root, 'staticwebapp.config.json'), 'utf8'));
assert(config.globalHeaders['Content-Security-Policy'].includes("frame-ancestors 'none'"));
assert.equal(config.routes?.find(r => r.route === '/updates/*')?.headers?.['Cache-Control'], 'no-cache', '/updates/* must be served with Cache-Control: no-cache.');
console.log('Website checked: pages, assets, anchors, metadata and security headers.');
