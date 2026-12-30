import assert from 'node:assert/strict';
import test from 'node:test';
import { execFileSync } from 'node:child_process';
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { guideText } from '../guide-text.mjs';
import { contentDates, pageDate } from '../lastmod.mjs';
import { tutorialGroups } from '../tutorials.mjs';

test('guide export keeps list order, code and links in the context of each page', () => {
  const html = `<h2>Start here</h2><p>First</p>
    <ul><li><b>PC Timer</b></li><li><a href="#install">Install</a></li></ul>
    <p>Then <a href="/ai/#practice" hreflang="en">practise</a></p>
    <ol class="steps"><li><a href="../fis-eet/">EET</a></li><li>Save</li></ol>
    <pre><code>one\ntwo</code></pre>`;
  assert.equal(guideText(html, 'https://openskiti.me/guide/alge-timy3-usb/'), [
    '### Start here', 'First', '- **PC Timer**\n- [Install](https://openskiti.me/guide/alge-timy3-usb/#install)',
    'Then [practise](https://openskiti.me/ai/#practice)', '1. [EET](https://openskiti.me/guide/fis-eet/)\n2. Save',
    '```\none\ntwo\n```'
  ].join('\n\n'));
});

test('different recordings of one tutorial keep their own publication times and public lengths', () => {
  const videos = tutorialGroups.flatMap(group => group.items);
  const event = videos.find(item => item.key === 'fis-event');
  assert.equal(event.en.uploaded, '2026-11-26T09:24:19+02:00');
  assert.equal(event.fi.uploaded, '2026-11-30T22:05:52+02:00');
  assert.equal(event.en.seconds, 230);
  assert.equal(event.fi.seconds, 241);
  const eet = videos.find(item => item.key === 'b-clock');
  assert.equal(eet.en.seconds, 125);
  assert.equal(eet.fi.id, 'Z22xDGmlb8Q');
  assert.equal(eet.fi.uploaded, '2026-11-30T22:05:49+02:00');
});

test('each recording description links back to the correct index and illustrated guide', async () => {
  const links = {
    settings: ['alge-timy3-usb', 'alge-timy3-usb'],
    'b-clock': ['fis-eet', 'fis-eet'],
    'timing-report': ['fis-timing-report', 'fis-ajanottoraportti']
  };
  for (const { key } of tutorialGroups.flatMap(group => group.items)) {
    const file = new URL(`../../scripts/tutorial-video/tutorials/${key}.json`, import.meta.url);
    const { youtube } = JSON.parse(await readFile(file, 'utf8'));
    assert(youtube.en.description.includes('https://openskiti.me/tutorials/'), key);
    assert(youtube.fi.description.includes('https://openskiti.me/fi/opetusvideot/'), key);
    for (const language of ['fi', 'en']) assert(!youtube[language].description.includes('live.openskiti.me'), key);
    if (links[key]) {
      const [en, fi] = links[key];
      assert(youtube.en.description.includes(`https://openskiti.me/guide/${en}/`), key);
      assert(youtube.fi.description.includes(`https://openskiti.me/fi/opas/${fi}/`), key);
    }
  }
});

test('lastmod follows the content used by a page, including actual release changes', () => {
  const dates = new Map([
    ['pages/index.html', '2026-10-10'], ['pages/fi.html', '2026-10-11'], ['pages/download.html', '2026-10-12'], ['pages/fi-download.html', '2026-10-13'],
    ['pages/tutorials.html', '2026-10-13'], ['pages/guide.html', '2026-10-14'], ['pages/privacy.html', '2026-10-15'],
    ['pages/ai.html', '2026-12-26'], ['pages/fi-ai.html', '2026-12-27'],
    ['tutorials.mjs', '2026-11-30'], ['faq.mjs', '2026-11-28'], ['build.mjs', '2026-12-30']
  ]);
  const release = { published_at: '2026-12-29T13:00:00Z' };
  for (const name of ['index', 'fi', 'download', 'fi-download', 'ai', 'fi-ai']) {
    assert.equal(pageDate(name, dates, release), '2026-12-29');
    assert.equal(pageDate(name, dates, {}), null);
  }
  assert.equal(pageDate('index', dates, null), '2026-11-28');
  assert.equal(pageDate('tutorials', dates, release), '2026-11-30');
  assert.equal(pageDate('privacy', dates, release), '2026-10-15');
  assert.equal(pageDate('guide', dates, release), '2026-10-14');
  assert.equal(pageDate('index', new Map(), release), null);
  dates.set('pages/fi.html', '2026-12-31');
  assert.equal(pageDate('fi', dates, release), '2026-12-31');
});

test('the first stable AI release dates all pages with conditional AI sections just once', () => {
  for (const name of ['guide', 'fi-guide', 'tutorials', 'fi-tutorials', 'privacy']) {
    const source = `pages/${name}.html`;
    const dates = new Map([[source, '2026-12-20'], ['tutorials.mjs', '2026-12-21']]);
    const original = name.endsWith('tutorials') ? '2026-12-21' : '2026-12-20';
    assert.equal(pageDate(name, dates, { tag_name: 'v0.7.2' }), original);
    assert.equal(pageDate(name, dates, { tag_name: 'v0.8.0', prerelease: true }), original);
    assert.equal(pageDate(name, dates, { tag_name: 'v0.8.0' }), '2026-12-29');
    const later = { tag_name: 'v0.8.1', published_at: '2027-01-03T08:30:00Z' };
    assert.equal(pageDate(name, dates, later), '2026-12-29');
    dates.set(source, '2026-12-31');
    assert.equal(pageDate(name, dates, later), '2026-12-31');
    assert.equal(pageDate(name, new Map(), later), null);
  }
});

test('only pages showing a changed screenshot inherit its date', () => {
  const dates = new Map([
    ['pages/fis-eet.html', '2026-10-10'], ['pages/fi-fis-eet.html', '2026-11-20'],
    ['docs/screenshots/eet-start.jpg', '2026-10-09'], ['docs/screenshots/eet-finish.jpg', '2026-12-30']
  ]);
  const start = '<img src="/assets/eet-start.jpg">';
  const finish = '<img width="1920" src="/assets/eet-finish.jpg">';
  assert.equal(pageDate('fis-eet', dates, null, start), '2026-10-10');
  for (const page of ['fis-eet', 'fi-fis-eet']) {
    assert.equal(pageDate(page, dates, null, start + finish), '2026-12-30');
  }
  dates.delete('docs/screenshots/eet-finish.jpg');
  assert.equal(pageDate('fis-eet', dates, null, start + finish), null);
});

test('content history excludes uncommitted changes and is optional outside a checkout', async () => {
  const temp = await mkdtemp(path.join(tmpdir(), 'ost-sitemap-'));
  const root = path.join(temp, 'website');
  const git = (...args) => execFileSync('git', args, { cwd: temp, stdio: 'pipe',
    env: { ...process.env, GIT_AUTHOR_DATE: '2026-10-10T12:00:00Z', GIT_COMMITTER_DATE: '2026-10-10T12:00:00Z' } });
  try {
    await mkdir(path.join(root, 'pages'), { recursive: true });
    assert.equal(contentDates(root).size, 0);
    git('init', '--quiet');
    const page = path.join(root, 'pages', 'guide.html');
    await writeFile(page, '<p>Original</p>\n');
    const image = path.join(temp, 'docs', 'screenshots', 'guide.jpg');
    await mkdir(path.dirname(image), { recursive: true });
    await writeFile(image, 'First');
    git('add', 'website/pages/guide.html', 'docs/screenshots/guide.jpg');
    git('-c', 'user.name=Test', '-c', 'user.email=test@example.invalid', '-c', 'commit.gpgsign=false', 'commit', '-m', 'Page');
    assert.equal(pageDate('guide', contentDates(root), null), '2026-10-10');
    const figure = '<img src="/assets/guide.jpg">';
    assert.equal(pageDate('guide', contentDates(root), null, figure), '2026-10-10');
    await writeFile(image, 'Draft');
    assert.equal(pageDate('guide', contentDates(root), null, figure), null);
    assert.equal(pageDate('guide', contentDates(root), null), '2026-10-10');
    await writeFile(page, '<p>Draft</p>\n');
    assert.equal(pageDate('guide', contentDates(root), null), null);
  } finally {
    await rm(temp, { recursive: true, force: true });
  }
});
