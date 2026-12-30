import assert from 'node:assert/strict';
import { readFile, readdir, stat } from 'node:fs/promises';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import { tutorialGroups } from './tutorials.mjs';
import { offersAiControl } from './ai-control.mjs';
const releaseData = process.env.OPENSKITIME_RELEASE_FILE ? JSON.parse(await readFile(process.env.OPENSKITIME_RELEASE_FILE, 'utf8')) : null;
const showAi = offersAiControl(releaseData);
const aiPages = ['ai/index.html', 'fi/tekoaly/index.html'];
const root = process.env.OPENSKITIME_WEBSITE_DIST ? path.resolve(process.env.OPENSKITIME_WEBSITE_DIST) + path.sep : fileURLToPath(new URL('./dist/', import.meta.url));
const site = 'https://openskiti.me';
const tasks = [
  ['/guide/alge-timy3-usb/', '/fi/opas/alge-timy3-usb/', 'settings'],
  ['/guide/fis-eet/', '/fi/opas/fis-eet/', 'b-clock'],
  ['/guide/fis-timing-report/', '/fi/opas/fis-ajanottoraportti/', 'timing-report']
];
const translations = [['/', '/fi/'], ['/guide/', '/fi/opas/'], ['/download/', '/fi/lataa/'], ['/tutorials/', '/fi/opetusvideot/'], ...tasks,
  ...(showAi ? [['/ai/', '/fi/tekoaly/']] : [])];
const routes = [...translations.flatMap(([en, fi]) => [en, fi]), '/field-tests/', '/live-api/', '/privacy/', '/code-signing/'];
const readRoute = route => readFile(path.join(root, route, 'index.html'), 'utf8');
const titles = new Set();
const descriptions = new Set();
function checkDemo(video, html, id, uploaded, duration, language) {
  const url = 'https://www.youtube.com/watch?v=' + id;
  assert.equal(video?.['@type'], 'VideoObject');
  assert.equal(video.url, url);
  assert(html.includes(`href="${url}"`));
  assert.equal(video.embedUrl, 'https://www.youtube-nocookie.com/embed/' + id);
  assert.equal(video.uploadDate, uploaded);
  assert.equal(video.duration, duration);
  assert.equal(video.inLanguage, language);
}
async function checkTarget(url, from) {
  if (url.origin !== site) return;
  const target = path.join(root, url.pathname, url.pathname.endsWith('/') ? 'index.html' : '');
  assert((await stat(target)).isFile(), `Missing target ${url} in ${from}`);
  if (url.hash) {
    const id = decodeURIComponent(url.hash.slice(1));
    assert((await readFile(target, 'utf8')).includes(`id="${id}"`), `Missing anchor ${url} in ${from}`);
  }
}
for (const route of [...routes, '/404.html']) {
  const page = route === '/404.html' ? '404.html' : route.slice(1) + 'index.html';
  const lang = route.startsWith('/fi/') ? 'fi' : 'en';
  const html = await readFile(path.join(root, page), 'utf8');
  assert.match(html, page.startsWith('fi/') ? /<html lang="fi">/ : /<html lang="en">/);
  assert.match(html, /<main id="main">/);
  assert.equal((html.match(/<h1\b/g) ?? []).length, 1, `Expected one heading in ${page}`);
  const title = html.match(/<title>([^<]+)<\/title>/)?.[1];
  assert(title && !titles.has(title), `Missing or duplicate title in ${page}`);
  titles.add(title);
  assert(html.includes(`<meta property="og:title" content="${title}">`));
  const description = html.match(/<meta name="description" content="([^"]+)">/)?.[1];
  assert(description && !descriptions.has(description), `Missing or duplicate description in ${page}`);
  descriptions.add(description);
  assert(html.includes(`<meta property="og:description" content="${description}">`));
  assert(html.includes(`<meta name="twitter:title" content="${title}">`));
  assert(html.includes(`<meta name="twitter:description" content="${description}">`));
  assert(html.includes(`<meta property="og:url" content="${site}${route}">`));
  assert(html.includes(`<meta property="og:locale" content="${lang === 'fi' ? 'fi_FI' : 'en_US'}">`));
  assert(html.includes(`<meta name="twitter:image" content="${site}/assets/og-image.png">`));
  const articlePage = route.startsWith('/guide/') || route.startsWith('/fi/opas/') || aiPages.includes(page);
  assert(html.includes(`<meta property="og:type" content="${articlePage ? 'article' : 'website'}">`));
  const nav = html.match(/<header\b[^>]*>([\s\S]*?)<\/header>/)?.[1];
  for (const url of lang === 'fi' ? ['/fi/opas/', '/fi/lataa/', '/fi/opetusvideot/'] : ['/guide/', '/download/', '/tutorials/']) {
    assert(nav?.includes(`href="${url}"`), `Wrong navigation target ${url} in ${page}`);
  }
  if (lang === 'fi') assert(!/href="\/(guide|download)\//.test(html.slice(html.indexOf('<main'))), `Untranslated guide or download link in ${page}`);
  if (page === '404.html') {
    assert(html.includes('name="robots" content="noindex"') && !html.includes('rel="canonical"'));
  } else {
    assert.equal(html.match(/<link rel="canonical" href="([^"]+)">/)?.[1], site + route);
    assert(!html.includes('noindex'), `Unexpected noindex in ${page}`);
  }
  const pair = translations.find(([en, fi]) => route === en || route === fi);
  if (pair) {
    const [en, fi] = pair;
    for (const [language, target] of [['en', en], ['fi', fi], ['x-default', en]]) {
      assert(html.includes(`<link rel="alternate" hreflang="${language}" href="${site}${target}">`), `Missing ${language} alternate in ${page}`);
    }
    const other = lang === 'en' ? 'fi' : 'en';
    const header = html.slice(0, html.indexOf('</header>'));
    const switcher = header.match(/<a [^>]*hreflang="[^"]+"[^>]*>[^<]*<\/a>/)?.[0];
    const label = other.toUpperCase();
    assert(switcher?.includes(`href="${other === 'fi' ? fi : en}" hreflang="${other}" lang="${other}"`), `Wrong translation link in ${page}`);
    assert(switcher.includes(`aria-label="${label} `) && switcher.endsWith(`>${label}</a>`), `Missing language code in ${page}`);
  }
  assert(!html.includes('live.openskiti.me'), `Do not direct visitors to the project’s own race server in ${page}`);
  assert(!html.includes('{{'), `Unresolved template in ${page}`);
  const length = description.replace(/&\w+;|&#\d+;/g, '_').length;
  assert(length >= 30 && length <= 160, `Invalid description length in ${page}`);
  assert.match(html, /<meta property="og:image" content="https:\/\/openskiti\.me\/assets\/og-image\.png">/);
  // Structured data blocks are allowed; executable visitor-side scripts are not.
  const scripts = [...html.matchAll(/<script\b([^>]*)>([\s\S]*?)<\/script>/gi)];
  assert.equal(scripts.length, (html.match(/<script\b/gi) ?? []).length);
  for (const [, attrs, body] of scripts) {
    assert.equal(attrs.trim(), 'type="application/ld+json"', 'The static website should not need visitor-side scripts.');
    const graph = JSON.parse(body)['@graph'];
    const types = graph.map(node => node['@type']);
    const landing = page === 'index.html' || page === 'fi/index.html';
    assert(types.includes(landing ? 'SoftwareApplication' : 'BreadcrumbList'), `Missing structured data type in ${page}`);
    if (articlePage) {
      const article = graph.find(node => node['@type'] === 'TechArticle');
      assert.equal(article?.url, site + route, `Missing or incorrect TechArticle in ${page}`);
      assert.equal(article.inLanguage, lang);
      await checkTarget(new URL(article.image), page);
      if (route === '/guide/' || route === '/fi/opas/') {
        checkDemo(article.video, html, 'IBvZwUvbqHo', '2026-10-25T11:33:14+02:00', 'PT2M48S', 'en');
      }
    }
  }
  if (page !== '404.html') assert.equal(scripts.length, 1, `Missing structured data in ${page}`);
  if (page === 'index.html' || page === 'fi/index.html') {
    const graph = JSON.parse(scripts[0][2])['@graph'];
    const software = graph.find(node => node['@type'] === 'SoftwareApplication');
    assert.equal(software.downloadUrl, site + (lang === 'fi' ? '/fi/lataa/' : '/download/'));
    assert.equal(software.inLanguage, 'en', 'Both pages describe the same English application.');
    const radio = graph.find(node => node.url?.endsWith('W4O_gWhQhyM'));
    const slalom = graph.find(node => node.url?.endsWith('5m10JrVdtv0'));
    checkDemo(slalom, html, '5m10JrVdtv0', '2026-10-25T08:40:50+02:00', 'PT2M31S', 'en');
    checkDemo(radio, html, 'W4O_gWhQhyM', '2026-10-25T08:42:08+02:00', 'PT1M', 'fi');
    assert.equal(radio.caption.inLanguage, 'en');
    assert(html.includes('href="/field-tests/"'));
    const features = software.featureList;
    assert.equal(features.some(item => item.includes('MCP')), showAi);
    const question = graph.find(node => node['@type'] === 'FAQPage').mainEntity.find(q => q.acceptedAnswer.text.includes('Settings → AI control'));
    assert.equal(Boolean(question), showAi);
    if (question) assert(html.slice(html.indexOf('<main')).includes(question.name));
    // The demo and live timing videos link out to YouTube; the page itself loads no third-party frame.
    assert.equal([...html.matchAll(/<a class="video-link" href="https:\/\/www\.youtube\.com\/watch\?v=[\w-]{11}">/g)].length, 2, `Missing video links in ${page}`);
    assert(!/<iframe\b/i.test(html), `Unexpected iframe in ${page}`);
    assert.equal(graph.filter(node => node['@type'] === 'VideoObject').length, 2, `Missing VideoObject in ${page}`);
    assert.match(html, /href="https:\/\/wapice\.com\/insights\/ai-radio-hosts-live-event-commentary\/"/, `Missing race radio credit in ${page}`);
  }
  if (aiPages.includes(page)) {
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
    assert.match(html, /class="tutorial-notes"/);
    const playlist = lang === 'fi' ? 'PLdMgbDZs5HbI' : 'PLLtaYGX_KWAQ';
    assert(html.includes(`href="https://www.youtube.com/playlist?list=${playlist}"`));
    assert(!/<iframe\b|<img\b/i.test(html.slice(html.indexOf('<main'))), `Unexpected media in ${page}`);
    const graph = JSON.parse(scripts[0][2])['@graph'];
    const entries = graph.find(node => node['@type'] === 'ItemList').itemListElement;
    const published = tutorialGroups.flatMap(group => group.items).filter(item => item[lang].id);
    const rows = [...html.matchAll(/<li id="([^"]+)">([\s\S]*?)<\/li>/g)];
    assert.equal(rows.length, published.length);
    assert.equal(entries.length, published.length);
    const ids = new Set();
    for (const [i, { key, [lang]: video }] of published.entries()) {
      const { id, seconds, uploaded, title } = video;
      assert.match(id, /^[\w-]{11}$/);
      assert(!ids.has(id), `Duplicate video ${id}`);
      ids.add(id);
      assert.match(uploaded, /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:Z|[+-]\d{2}:\d{2})$/);
      assert(Number.isFinite(Date.parse(uploaded)) && Number.isInteger(seconds) && seconds > 0);
      const url = 'https://www.youtube.com/watch?v=' + id;
      const [, anchor, row] = rows[i];
      assert.equal(anchor, key);
      assert(row.includes(`href="${url}"`) && row.includes(`<span>${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}</span>`));
      const { item, position } = entries[i];
      assert.equal(position, i + 1);
      assert.equal(item['@type'], 'VideoObject');
      assert.equal(item['@id'], site + route + '#' + key);
      assert.equal(item.name, title);
      assert.equal(item.url, url);
      assert.equal(item.inLanguage, lang);
      assert.equal(item.uploadDate, uploaded);
      assert.equal(item.duration, `PT${Math.floor(seconds / 60)}M${seconds % 60}S`);
    }
  }
  const ids = [...html.matchAll(/\bid="([^"]+)"/g)].map(m => m[1]);
  assert.equal(new Set(ids).size, ids.length, `Duplicate id in ${page}`);
  for (const [, value] of html.matchAll(/\b(?:href|src)="([^"]+)"/g)) {
    await checkTarget(new URL(value, site + route), page);
  }
}
for (const [en, fi, key] of tasks) {
  assert((await readRoute('/guide/')).includes(`href="${en}"`));
  assert((await readRoute('/fi/opas/')).includes(`href="${fi}"`));
  const recording = tutorialGroups.flatMap(group => group.items).find(item => item.key === key);
  for (const [lang, route, home, index] of [['en', en, '/', '/tutorials/'], ['fi', fi, '/fi/', '/fi/opetusvideot/']]) {
    const task = await readRoute(route);
    assert(task.includes('0.8.0') && task.includes('<figure>'), `Incomplete guide ${route}`);
    assert((await readRoute(home)).includes(`href="${route}"`), `${home} should link to ${route}`);
    const available = Boolean(recording[lang].id);
    assert.equal(task.includes(`href="${index}#${key}"`), available, `Wrong recording link in ${route}`);
    assert.equal((await readRoute(index)).includes(`href="${route}"`), available, `Wrong link to ${route} in ${index}`);
  }
}
// The version on offer is visible in the download card and the landing-page download buttons.
if (releaseData) {
  const version = releaseData.tag_name.slice(1);
  const read = page => readFile(path.join(root, page), 'utf8');
  const installer = releaseData.assets.find(a => a.name === `OpenSkiTime-${version}-win-x64-setup.exe`);
  for (const route of ['/download/', '/fi/lataa/']) {
    const html = await readRoute(route);
    assert(html.includes(`<h2>OpenSkiTime ${version}</h2>`), `Missing version in ${route}`);
    assert(html.includes(`href="${installer.browser_download_url}"`), `Wrong installer in ${route}`);
  }
  assert((await readRoute('/fi/lataa/')).includes(`Lataa ${version} Windowsille`), 'Missing Finnish download action.');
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
for (const id of ['5m10JrVdtv0', 'IBvZwUvbqHo', 'W4O_gWhQhyM']) {
  assert(llms.includes(`https://www.youtube.com/watch?v=${id}`), `Missing demonstration ${id} in llms.txt`);
}
const llmsFull = await readFile(path.join(root, 'llms-full.txt'), 'utf8');
assert(!llmsFull.includes('live.openskiti.me'));
assert(llmsFull.startsWith(llms.trimEnd()), 'llms-full.txt must start with llms.txt.');
for (const heading of ['## Frequently asked questions', '## Alppihiihdon ajanotto OpenSkiTimella', '### Is OpenSkiTime ready for official races?', '## Getting started guide', '### Run from source.']) assert(llmsFull.includes(heading), `llms-full.txt is missing ${heading}`);
assert(!/<[a-z]/i.test(llmsFull), 'llms-full.txt must not contain HTML.');
assert.match(await readFile(path.join(root, 'indexnow-key.txt'), 'utf8'), /^[0-9a-f]{32}$/);
const gettingStarted = llmsFull.split('## Getting started guide')[1]?.split('\n## ')[0] ?? '';
const install = gettingStarted.split('### Install what your timing needs.')[1]?.split('### ')[0] ?? '';
const bullets = install.split('\n').filter(line => line.startsWith('- '));
for (const [i, term] of ['PC Timer', 'COM port', 'Timekeeper', 'Simulator'].entries()) {
  assert(bullets[i]?.includes(term), `Missing or misordered device setup detail ${term}`);
}
for (const target of ['/guide/#install', '/live-api/', ...(showAi ? ['/ai/', '/ai/#practice'] : [])]) {
  assert(gettingStarted.includes(`](${site}${target})`), `Missing absolute guide link ${target}`);
}
for (const [, href] of llmsFull.matchAll(/\]\(([^)]+)\)/g)) {
  assert.match(href, /^https:\/\//, `Non-absolute link in llms-full.txt: ${href}`);
  await checkTarget(new URL(href), 'llms-full.txt');
}
const sitemap = await readFile(path.join(root, 'sitemap.xml'), 'utf8');
const locations = [...sitemap.matchAll(/<loc>([^<]+)<\/loc>/g)].map(m => m[1]);
assert.deepEqual(locations.sort(), routes.map(route => site + route).sort(), 'Sitemap must contain each canonical page exactly once.');
for (const [, date] of sitemap.matchAll(/<lastmod>([^<]*)<\/lastmod>/g)) assert.match(date, /^\d{4}-\d{2}-\d{2}$/);
for (const [route, referring] of [
  ['/ai/', ['index.html', 'guide/index.html', 'tutorials/index.html', 'privacy/index.html']],
  ['/fi/tekoaly/', ['fi/index.html', 'fi/opas/index.html', 'fi/opetusvideot/index.html']]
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
assert.equal(openApi.servers[0].url, 'http://localhost:5078');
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
// Azure also matches /index.html against /. The explicit root rule must win first.
assert.deepEqual(config.routes[0], { route: '/', allowedRoles: ['anonymous'] });
for (const route of ['/index', '/index.html']) {
  assert.deepEqual(config.routes.find(rule => rule.route === route), { route, redirect: '/', statusCode: 301 });
}
console.log('Website checked: pages, assets, anchors, metadata and security headers.');
