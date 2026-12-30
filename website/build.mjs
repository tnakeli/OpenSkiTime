import { mkdir, readFile, rm, writeFile, copyFile } from 'node:fs/promises';
import { guideText, inlineText } from './guide-text.mjs';
import { contentDates, pageDate } from './lastmod.mjs';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
import { questions } from './faq.mjs';
import { tutorialGroups } from './tutorials.mjs';
import { offersAiControl } from './ai-control.mjs';

const root = fileURLToPath(new URL('.', import.meta.url));
// OPENSKITIME_WEBSITE_DIST lets the tests build into a temporary folder instead of website/dist.
const output = process.env.OPENSKITIME_WEBSITE_DIST ? path.resolve(process.env.OPENSKITIME_WEBSITE_DIST) : path.join(root, 'dist');
const site = 'https://openskiti.me';
const repo = 'https://github.com/tnakeli/OpenSkiTime';
// The maintainer is named on every page and in the structured data so that the project's publisher can be identified.
const maintainer = { name: 'Teemu Niemi', email: 'tniemi@gmail.com', github: 'https://github.com/tnakeli' };
// The project's own social profiles: linked in every footer and listed in the software's sameAs.
const social = [{ name: 'YouTube', url: 'https://www.youtube.com/@OpenSkiTime' }, { name: 'Instagram', url: 'https://www.instagram.com/openskitime/' }];
const image = `${site}/assets/overview.png`;
// Sharing previews use a 1.91:1 card; the structured data keeps the full application screenshot.
const shareImage = `${site}/assets/og-image.png`;
// The videos play on YouTube. The page shows a local poster and links out, so no third-party content loads with the site.
const video = { id: '5m10JrVdtv0', url: 'https://www.youtube.com/watch?v=5m10JrVdtv0', poster: 'demo-video.jpg', uploadDate: '2026-10-25T08:40:50+02:00', duration: 'PT2M31S', length: '2:31', name: 'OpenSkiTime demo: a two-run FIS slalom from entries to results', description: 'A complete two-run alpine slalom with 100 synthetic athletes, recorded from the running application: FIS calendar, Excel entries, FIS draw, simulated timing, a referee DSQ, Run 2 start order, live results, FIS XML and PDF reports.' };
const editingVideo = { id: 'IBvZwUvbqHo', url: 'https://www.youtube.com/watch?v=IBvZwUvbqHo', poster: 'editing-video.jpg', uploadDate: '2026-10-25T11:33:14+02:00', duration: 'PT2M48S', length: '2:48', name: 'Editing competitors: copy & paste from a spreadsheet, undo, multi-edit and PDF | OpenSkiTime', description: 'Entry lists copied from LibreOffice Calc and pasted into the competitor grid with every new or changed value highlighted, a one-column club update, race entries, editing in the grid, undo, multi-row edits and entry-list PDFs. Synthetic athletes and clubs.' };
const liveVideo = { id: 'W4O_gWhQhyM', url: 'https://www.youtube.com/watch?v=W4O_gWhQhyM', poster: 'live-radio-video.jpg', uploadDate: '2026-10-25T08:42:08+02:00', duration: 'PT1M', length: '1:00', name: 'OpenSkiTime live timing with AI race radio', description: 'The live timing control panel and radio settings, then the live race page with the course banner, a DNF and the first finish while two AI hosts comment in Finnish. Four synthetic racers and simulated timing.' };
const radioCredit = 'https://wapice.com/insights/ai-radio-hosts-live-event-commentary/';
const watchUrl = id => `https://www.youtube.com/watch?v=${id}`;
const clock = seconds => `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
const published = lang => tutorialGroups.map(group => ({ ...group, items: group.items.filter(item => item[lang].id) })).filter(group => group.items.length > 0);
const taskRoutes = {
  settings: { en: '/guide/alge-timy3-usb/', fi: '/fi/opas/alge-timy3-usb/' },
  'b-clock': { en: '/guide/fis-eet/', fi: '/fi/opas/fis-eet/' },
  'timing-report': { en: '/guide/fis-timing-report/', fi: '/fi/opas/fis-ajanottoraportti/' }
};
const tutorialEntry = (item, lang) => {
  const { id, title, about, seconds } = item[lang];
  const guide = taskRoutes[item.key]?.[lang];
  const label = lang === 'fi' ? 'Kuvallinen ohje' : 'Illustrated guide';
  const link = guide ? ` <a href="${guide}" aria-label="${label} · ${escape(title)}">${label}</a>` : '';
  return `<li id="${item.key}"><div><a href="${watchUrl(id)}">${escape(title)}</a><p>${escape(about)}${link}</p></div><span>${clock(seconds)}</span></li>`;
};
const tutorialsHtml = lang => `<div class="tutorial-index">${published(lang).map((group, i) =>
  `<section id="${group.key}"><h2><span class="feature-number">${String(i + 1).padStart(2, '0')}</span>${escape(group[lang])}</h2><ol class="tutorial-list">${group.items.map(item => tutorialEntry(item, lang)).join('')}</ol></section>`
).join('')}</div>`;
// Structured data names YouTube's own thumbnail: a JSON-LD value, never loaded by the page.
const tutorialVideos = (lang, route) => published(lang).flatMap(group => group.items).map(item => {
  const { id, title, about, seconds, uploaded } = item[lang];
  return {
    '@type': 'VideoObject', '@id': `${site}${route}#${item.key}`, name: title,
    description: `${about} OpenSkiTime tutorial, narrated in ${lang === 'fi' ? 'Finnish' : 'English'}.`, inLanguage: lang,
    thumbnailUrl: `https://i.ytimg.com/vi/${id}/hqdefault.jpg`, uploadDate: uploaded,
    duration: `PT${Math.floor(seconds / 60)}M${seconds % 60}S`, url: watchUrl(id),
    embedUrl: `https://www.youtube-nocookie.com/embed/${id}`, about: { '@id': `${site}/#software` }
  };
});
// [source, route, language, full title, description]. Descriptions stay under 160 characters so search results show them whole.
const pages = [
  ['index', '/', 'en', 'OpenSkiTime – Free alpine ski race timing software', 'Free, open-source alpine ski race timing software for Windows: start lists, ALGE timing, FIS XML results, PDF reports and live results. Works offline.'],
  ['fi', '/fi/', 'fi', 'OpenSkiTime – Ilmainen alppihiihdon ajanotto-ohjelma', 'Ilmainen avoimen lähdekoodin ajanotto-ohjelma alppihiihtokilpailuihin: lähtölistat, ALGE-ajanotto, FIS-pisteet ja XML-tulokset, PDF-raportit ja live-tulokset.'],
  ['download', '/download/', 'en', 'Download OpenSkiTime ski race timing software for Windows', 'Windows downloads, release notes and installation requirements for OpenSkiTime, the free open-source alpine ski race timing software.'],
  ['fi-download', '/fi/lataa/', 'fi', 'Lataa OpenSkiTime – alppihiihdon ajanotto-ohjelma Windowsille', 'Lataa maksuton OpenSkiTime 64-bittiselle Windows 11 -koneelle. Tarkista järjestelmävaatimukset, TIMY-ajuri ja asennuspaketin allekirjoitus.'],
  ['guide', '/guide/', 'en', 'Your first ski race with OpenSkiTime · Getting started', 'Get started with alpine ski race timing: event series, competitors, start lists, timing, results and optional live publishing.'],
  ['fi-guide', '/fi/opas/', 'fi', 'Alppihiihdon ajanotto OpenSkiTimella – suomenkielinen aloitusopas', 'Harjoittele alppikilpailun ajanottoa Windowsissa. Tuo kilpailijat, tee seurakilpailun tai FIS-kilpailun lähtölista, kirjaa ajat ja tulosta tulokset.'],
  ['alge-timy3-usb', taskRoutes.settings.en, 'en', 'Connect ALGE TIMY3 to Windows 11 via USB · OpenSkiTime', 'Set up TIMY3 or TIMY2 in PC Timer mode, install the ALGE USB driver if needed, test the start and finish channels and trace missing impulses.'],
  ['fi-alge-timy3-usb', taskRoutes.settings.fi, 'fi', 'ALGE TIMY3 ja Windows 11 – USB-kytkentä · OpenSkiTime', 'Kytke TIMY3 tai TIMY2 USB-kaapelilla, asenna ajuri tarvittaessa, valitse PC Timer ja testaa lähtö- ja maalikanavat. Näin selvität puuttuvan impulssin.'],
  ['fis-eet', taskRoutes['b-clock'].en, 'en', 'How to calculate EET for a missing finish · OpenSkiTime', 'Work through a missing system A finish with ten paired times. Check the B clock correction, verify the run time and save the FIS EET calculation as a PDF.'],
  ['fi-fis-eet', taskRoutes['b-clock'].fi, 'fi', 'EET-laskenta puuttuvalle maaliajalle · OpenSkiTime', 'Laske A-järjestelmältä puuttuva maaliaika B-kellon ja kymmenen vertailuparin avulla. Tarkista korjaus ja tallenna EET-laskelma PDF-tiedostona.'],
  ['fis-timing-report', taskRoutes['timing-report'].en, 'en', 'How to prepare a FIS alpine timing report · OpenSkiTime', 'Review equipment, synchronization, A, B and hand times. Save the timing report XML, check it in test mode or send it to FIS separately from results.'],
  ['fi-fis-timing-report', taskRoutes['timing-report'].fi, 'fi', 'Näin teet FIS-ajanottoraportin · OpenSkiTime', 'Tarkista laitteet, synkronointi, A- ja B-ajat sekä käsiajat. Tallenna ajanottoraportin XML ja valitse testilähetys tai varsinainen lähetys FISille.'],
  ['field-tests', '/field-tests/', 'en', 'Parallel timing at Finnish FIS races in 2026/27 · OpenSkiTime', 'What the timing team tested with OpenSkiTime as system B at Levi and Pyhätunturi in December 2026, how XML submission works and why main timing stays in place.'],
  ['tutorials', '/tutorials/', 'en', 'Tutorial videos: OpenSkiTime video manual', 'OpenSkiTime video manual: short narrated tutorials on preparing a race, timing and reports, grouped by task. In English and Finnish.'],
  ['fi-tutorials', '/fi/opetusvideot/', 'fi', 'Opetusvideot: OpenSkiTimen videokäyttöohje', 'OpenSkiTimen videokäyttöohje: lyhyet opetusvideot kilpailun valmistelusta, ajanotosta ja raporteista aiheittain ryhmiteltynä.'],
  ['live-api', '/live-api/', 'en', 'Live API: ski race results in real time · OpenSkiTime', 'Read live ski race results in real time: HTTP and SignalR API with OpenAPI, JSON Schema and JavaScript, .NET and Java examples. No key needed.'],
  ['privacy', '/privacy/', 'en', 'Privacy & your race data · OpenSkiTime', 'How local race data and optional online integrations work in OpenSkiTime.'],
  ['code-signing', '/code-signing/', 'en', 'Code signing policy · OpenSkiTime', 'How OpenSkiTime Windows releases are built, approved and signed.'],
  ['404', '/404.html', 'en', 'Page not found · OpenSkiTime', 'Find your way back to OpenSkiTime.']
];
const alternates = { en: '/', fi: '/fi/' };
// Pages with a translation: each declares both languages. The landing pages also carry the software's structured data.
const guideRoutes = { en: '/guide/', fi: '/fi/opas/' };
const downloadRoutes = { en: '/download/', fi: '/fi/lataa/' };
const translations = [alternates, guideRoutes, downloadRoutes, ...Object.values(taskRoutes), { en: '/tutorials/', fi: '/fi/opetusvideot/' }, { en: '/ai/', fi: '/fi/tekoaly/' }];
const crumbs = {
  'alge-timy3-usb': 'TIMY3 USB setup', 'fi-alge-timy3-usb': 'TIMY3:n USB-kytkentä',
  'fis-eet': 'EET calculation', 'fi-fis-eet': 'EET-laskenta',
  'fis-timing-report': 'FIS timing report', 'fi-fis-timing-report': 'FIS-ajanottoraportti',
  'field-tests': 'Parallel testing', 'fi-download': 'Lataa', 'fi-guide': 'Aloitusopas',
  ai: 'OpenSkiTime AI', 'fi-ai': 'OpenSkiTime AI', tutorials: 'Tutorials', 'fi-tutorials': 'Opetusvideot', download: 'Download', guide: 'Getting started', 'live-api': 'Live API', privacy: 'Privacy', 'code-signing': 'Code signing policy'
};
const articleImages = {
  guide: '05-timing.png', ai: '14-ai-control.png', 'alge-timy3-usb': 'timy-usb.jpg',
  'fis-eet': 'eet-finish.jpg', 'fis-timing-report': 'report-times.jpg'
};
const text = {
  en: { skip: 'Skip to content', home: 'OpenSkiTime home', nav: 'Main navigation', features: ['/#workflow', 'Features'], guide: 'Get started', tutorials: ['/tutorials/', 'Tutorials'], download: 'Download', other: ['/fi/', 'fi', 'FI', 'Suomeksi'], tagline: 'Made for the people behind the race.', license: 'Open source · MIT license', maintainedBy: 'Maintained by', liveApi: 'Live API', privacy: 'Privacy', signing: 'Code signing', licenseLink: 'License', issue: 'Report an issue', vulnerability: 'Report a vulnerability', source: 'Source code' },
  fi: { skip: 'Siirry sisältöön', home: 'OpenSkiTime etusivu', nav: 'Päävalikko', features: ['/fi/#ominaisuudet', 'Ominaisuudet'], guide: 'Opas', tutorials: ['/fi/opetusvideot/', 'Opetusvideot'], download: 'Lataa', other: ['/', 'en', 'EN', 'In English'], tagline: 'Tehty kilpailujen tekijöille.', license: 'Avoin lähdekoodi · MIT-lisenssi', maintainedBy: 'Ylläpitäjä', liveApi: 'Live API (en)', privacy: 'Tietosuoja (en)', signing: 'Koodin allekirjoitus (en)', licenseLink: 'Lisenssi', issue: 'Ilmoita ongelmasta', vulnerability: 'Ilmoita haavoittuvuudesta', source: 'Lähdekoodi' }
};
const header = (t, lang, translation) => `<a class="skip" href="#main">${t.skip}</a>
<header class="site-header"><div class="shell header-inner"><a class="brand" href="${t === text.fi ? '/fi/' : '/'}" aria-label="${t.home}"><img src="/favicon.svg" width="34" height="34" alt="">OpenSkiTime<span class="brand-dot">.</span></a><nav aria-label="${t.nav}"><a href="${t.features[0]}">${t.features[1]}</a><a href="${guideRoutes[lang]}">${t.guide}</a><a href="${t.tutorials[0]}">${t.tutorials[1]}</a><a href="${repo}">GitHub <span aria-hidden="true">↗</span></a><a href="${translation?.[t.other[1]] ?? t.other[0]}" hreflang="${t.other[1]}" lang="${t.other[1]}" title="${t.other[3]}" aria-label="${t.other[2]} · ${t.other[3]}">${t.other[2]}</a><a class="nav-download" href="${downloadRoutes[lang]}">${t.download} <span aria-hidden="true">↓</span></a></nav></div></header>`;
const footer = t => `<footer class="site-footer"><div class="shell footer-top"><a class="brand" href="${t === text.fi ? '/fi/' : '/'}">OpenSkiTime<span class="brand-dot">.</span></a><p>${t.tagline}</p></div><div class="shell footer-bottom"><span>${t.license} · ${t.maintainedBy} ${maintainer.name}, <a href="mailto:${maintainer.email}">${maintainer.email}</a></span><nav aria-label="${t === text.fi ? 'Alatunniste' : 'Footer'}"><a href="/live-api/">${t.liveApi}</a><a href="/privacy/">${t.privacy}</a><a href="/code-signing/">${t.signing}</a><a href="${repo}/blob/master/LICENSE">${t.licenseLink}</a><a href="${repo}/issues">${t.issue} ↗</a><a href="${repo}/security/advisories/new">${t.vulnerability} ↗</a><a href="${repo}">${t.source} ↗</a>${social.map(s => `<a href="${s.url}">${s.name} ↗</a>`).join('')}</nav></div></footer>`;

let release = null;
// A manifest from an earlier build must never survive: only a stable release can publish one below.
await rm(path.join(output, 'updates'), { recursive: true, force: true });
if (process.env.OPENSKITIME_RELEASE_FILE) {
  release = JSON.parse(await readFile(process.env.OPENSKITIME_RELEASE_FILE, 'utf8'));
  // Stable vX.Y.Z, or a vX.Y.Z-preview.N prerelease while no stable release exists (scripts/read-release.mjs).
  const tag = release.prerelease ? /^v\d+\.\d+\.\d+-[0-9A-Za-z.-]+$/ : /^v\d+\.\d+\.\d+$/;
  if (release.draft || !tag.test(release.tag_name ?? '')) {
    throw new Error('The website only links to a published application release.');
  }
}
const asset = release?.assets?.find(a => a.name === `OpenSkiTime-${release.tag_name.slice(1)}-win-x64-setup.exe`);
if (release && !asset) throw new Error('Release has no Windows installer.');
const preview = release?.prerelease === true;
const showAi = offersAiControl(release);
const faq = questions(showAi);
const releaseContent = source => source.replace(/\{\{#ai\}\}([\s\S]*?)\{\{\/ai\}\}/g, showAi ? '$1' : '');
if (showAi) {
  pages.push(
    ['ai', '/ai/', 'en', 'OpenSkiTime AI – CLI and MCP setup for ski race timing', 'Connect a CLI or MCP client to OpenSkiTime 0.8.0 or later. Try read access on a practice race and review changes before approving them.'],
    ['fi-ai', '/fi/tekoaly/', 'fi', 'OpenSkiTime AI – CLI- ja MCP-asetukset alppihiihdon ajanottoon', 'OpenSkiTime hoitaa ajanoton ilman tekoälyä ja internetiä. Katso, miten avustaja voi helpottaa ilmoittautumisia, kilpailun valmistelua ja tulosten tarkistusta.']
  );
}
// The update manifest (docs/automatic-updates-plan.md) is offered only for a stable release and carries no URLs.
let updateManifest = null;
if (asset && !preview) {
  const { size, digest } = asset;
  if (!Number.isSafeInteger(size) || size <= 0) throw new Error('The Windows installer asset has no valid size.');
  const match = /^sha256:([0-9a-f]{64})$/.exec(typeof digest === 'string' ? digest : '');
  if (!match) throw new Error('The Windows installer asset has no valid SHA-256 digest.');
  updateManifest = { version: release.tag_name.slice(1), windowsInstaller: { size, sha256: match[1] } };
}
// Releases made before signing was enabled say so in their notes; the notice must describe the file actually offered.
const unsigned = /\*\*Unsigned build:\*\*/.test(release?.body ?? '');
if (asset && !asset.browser_download_url.startsWith(`${repo}/releases/download/${release.tag_name}/`)) {
  throw new Error('Unexpected release asset origin.');
}
const dates = contentDates(root);
const pageDates = new Map();
const escape = value => String(value).replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
// The download, landing pages and AI guides show the version currently on offer.
const version = asset ? release.tag_name.slice(1) : null;
const released = release?.published_at?.slice(0, 10);
const download = lang => {
  const fi = lang === 'fi';
  if (!asset) {
    return fi
      ? `<p class="eyebrow">Kehitysversio</p><h2>Asennuspakettia ei ole saatavilla.</h2><p>Voit käynnistää ohjelman lähdekoodista ja seurata julkaisuja GitHubissa.</p><a class="button" href="${repo}/releases">Katso julkaisut ↗</a><p class="small"><a href="/fi/opas/#from-source">Käynnistä lähdekoodista →</a></p>`
      : `<p class="eyebrow">Pre-release development</p><h2>The first installer is on its way.</h2><p>There is no published Windows installer yet. You can run the current development version from source and follow progress on GitHub.</p><a class="button" href="${repo}/releases">View releases <span aria-hidden="true">↗</span></a><p class="small"><a href="/guide/#from-source">Run from source →</a></p>`;
  }
  const date = released ? ` · ${fi ? 'Julkaistu' : 'Released'} ${escape(released)}` : '';
  const label = preview ? (fi ? ' · Esikatseluversio' : ' · Preview') : '';
  const purpose = fi
    ? (preview ? 'Esikatseluversio on tarkoitettu arviointiin ja harjoitteluun.' : 'Käytä ohjelmaa varsinaisen ajanoton rinnalla.')
    : (preview ? 'A development preview for evaluation and rehearsals.' : 'For parallel testing alongside your main timing system.');
  const signing = fi
    ? (unsigned ? 'Tätä asennuspakettia ei ole allekirjoitettu. Windows voi varoittaa tuntemattomasta julkaisijasta.' : 'Asennuspaketin on allekirjoittanut Teemu Niemi (Certum). Windows SmartScreen voi silti varoittaa uudesta latauksesta.')
    : (unsigned ? 'This installer is unsigned. Windows may display an unknown-publisher warning.' : 'The installer is digitally signed by Teemu Niemi (Certum code signing certificate). Windows SmartScreen may still warn about a new download until it has built a reputation.');
  const action = fi ? `Lataa ${escape(version)} Windowsille` : `Download ${escape(version)} for Windows`;
  return `<p class="eyebrow">Windows x64${date}${label}</p><h2>OpenSkiTime ${escape(version)}</h2><p>${purpose} ${fi ? 'Paketti sisältää .NET-ajoympäristön ja paikallisen live-tulospalvelun.' : 'The installer includes the .NET runtime and the local live timing tools.'}</p>
    <a class="button" href="${escape(asset.browser_download_url)}">${action} <span aria-hidden="true">↓</span></a>
    <p class="small"><a href="${repo}/releases/tag/${escape(release.tag_name)}">${fi ? 'Julkaisutiedot ja SHA-256-tarkistussummat (englanniksi)' : 'Release notes and SHA-256 checksums'} ↗</a></p>
    <p class="notice">${signing} ${fi ? 'Lataa vain projektin omista GitHub-julkaisuista.' : 'Download only from this project’s GitHub Releases.'}</p>`;
};
const videoText = {
  en: { eyebrow: 'SEE A WHOLE RACE', heading: 'How to time a two-run slalom', intro: 'From the FIS calendar and an Excel entry list to the draw, timing, a referee DSQ, live results, FIS XML and PDF reports. Recorded from the running application; captions explain each step.', bar: 'OpenSkiTime / Demo', watch: 'Watch on YouTube', alt: 'Play the OpenSkiTime demo video on YouTube: combined Run 2 ranking of a fictional women’s slalom', caption: 'Opens YouTube. 100 synthetic athletes and simulated timing; no sound.' },
  fi: { eyebrow: 'KATSO KOKO KILPAILU', heading: 'Kahden kierroksen pujottelun ajanotto', intro: 'FIS-kalenterista ja Excelin osallistujalistasta arvontaan, ajanottoon, tuomarin hylkäykseen, live-tuloksiin, FIS XML:ään ja PDF-raportteihin. Tallennettu käynnissä olevasta ohjelmasta; englanninkieliset tekstit selittävät vaiheet.', bar: 'OpenSkiTime / Esittely', watch: 'Katso YouTubessa', alt: 'Toista OpenSkiTime-esittelyvideo YouTubessa: kuvitteellisen naisten pujottelun yhdistetyt tulokset toisen kierroksen jälkeen', caption: 'Avautuu YouTubeen. 100 kuvitteellista urheilijaa ja simuloitu ajanotto; ei ääntä.' }
};
const liveVideoText = {
  en: { eyebrow: 'LIVE TIMING WITH RACE RADIO', heading: 'Live results and Finnish race commentary', intro: 'Viewers follow the race in any browser: the next racers, everyone on course and the latest finish. Press Radio and two AI hosts comment on starts, finishes and DNFs in Finnish within seconds. The organizer turns the radio on in the live timing control panel.', bar: 'OpenSkiTime / Live timing', watch: 'Watch on YouTube', alt: 'Play the OpenSkiTime live timing video on YouTube: live race page with the course banner, a DNF and the first finish of a fictional slalom', caption: 'Opens YouTube. Four synthetic racers and simulated timing; Finnish commentary with English captions.', credit: `Race radio: thanks &amp; inspired by Lassi — <a href="${radioCredit}">AI radio hosts for live event commentary ↗</a>` },
  fi: { eyebrow: 'LIVE-TULOKSET JA KILPAILURADIO', heading: 'Live-tulokset ja suomenkielinen kisaradio', intro: 'Yleisö seuraa kilpailua selaimessa: seuraavat lähtijät, radalla olevat ja viimeisin maaliintulo. Radio-painikkeesta kaksi tekoälyjuontajaa kommentoi lähdöt, maaliintulot ja keskeytykset suomeksi sekunneissa. Järjestäjä kytkee radion päälle live timingin ohjauspaneelista.', bar: 'OpenSkiTime / Live-tulokset', watch: 'Katso YouTubessa', alt: 'Toista OpenSkiTimen live-tulosvideo YouTubessa: kuvitteellisen pujottelun live-sivu, keskeytys ja ensimmäinen maaliintulo', caption: 'Avautuu YouTubeen. Neljä kuvitteellista laskijaa ja simuloitu ajanotto; suomenkielinen selostus ja englanninkielinen tekstitys.', credit: `Kilpailuradio: kiitos ja inspiraatio Lassille — <a href="${radioCredit}">AI radio hosts for live event commentary ↗</a>` }
};
const videoSection = (item, v) => `<div class="section-heading"><div><p class="eyebrow">${v.eyebrow}</p><h2>${v.heading}</h2></div><p>${v.intro}</p></div><figure class="product-shot"><div class="window-bar"><span></span><span></span><span></span><p>${v.bar}</p><b>${item.length}</b></div><a class="video-link" href="${item.url}"><img src="/assets/${item.poster}" width="1440" height="810" alt="${escape(v.alt)}" loading="lazy"><span class="play-button">${v.watch} <span aria-hidden="true">▶</span></span></a><figcaption>${v.caption}</figcaption></figure>${v.credit ? `<p class="small">${v.credit}</p>` : ''}`;
const videoHtml = lang => videoSection(video, videoText[lang]);
// The guide shows the editing tutorial as one of its figures, linking out to YouTube like the home page videos.
const editingVideoHtml = lang => `<figure><a class="video-link" href="${editingVideo.url}"><img src="/assets/${editingVideo.poster}" width="1440" height="810" alt="${lang === 'fi' ? 'Katso kilpailijoiden muokkaus YouTubessa. Taulukosta liitetyt rivit näkyvät keltaisina.' : 'Play the competitor editing video on YouTube: pasted fictional entries highlighted in yellow in the competitor grid'}" loading="lazy"><span class="play-button">${lang === 'fi' ? 'Katso YouTubessa' : 'Watch on YouTube'} <span aria-hidden="true">▶</span></span></a><figcaption><b>Video · ${editingVideo.length}</b><span>${lang === 'fi' ? 'Taulukon liittäminen, tietojen muokkaus, kumoaminen ja osallistujalistan tulostus. Äänetön video avautuu YouTubeen.' : 'Paste from a spreadsheet, edit, undo, multi-edit and entry-list PDFs. Opens YouTube without sound.'}</span></figcaption></figure>`;
const liveVideoHtml = lang => videoSection(liveVideo, liveVideoText[lang]);
const faqHtml = lang => `<div class="faq">${faq[lang].map(([q, a]) => `<details><summary>${escape(q)}</summary><p>${escape(a)}</p></details>`).join('')}</div>`;
// JSON-LD is a data block, not a script: browsers do not execute it and the CSP needs no script-src.
const jsonLd = value => `<script type="application/ld+json">${JSON.stringify(value).replace(/</g, '\\u003c')}</script>`;
const software = lang => ({
  '@context': 'https://schema.org',
  '@graph': [
    { '@type': 'WebSite', '@id': `${site}/#website`, url: `${site}/`, name: 'OpenSkiTime', inLanguage: ['en', 'fi'] },
    {
      '@type': 'SoftwareApplication', '@id': `${site}/#software`, name: 'OpenSkiTime', url: `${site}/`,
      description: faq[lang][0][1], inLanguage: 'en',
      applicationCategory: 'SportsApplication', applicationSubCategory: 'Alpine ski race timing and results',
      operatingSystem: 'Windows 11', isAccessibleForFree: true, license: `${repo}/blob/master/LICENSE`,
      offers: { '@type': 'Offer', price: '0', priceCurrency: 'EUR' },
      downloadUrl: site + downloadRoutes[lang], screenshot: image, image,
      ...(release ? { softwareVersion: release.tag_name.slice(1) } : {}),
      featureList: ['Competitor registration and Excel paste', 'FIS points list lookup', 'Start list draw', 'ALGE Timy, MT1 and ALGE Results timing input', 'Classification with audit history', 'Race points and FIS penalty calculation', 'FIS XML results and timing report', 'PDF start lists and results', 'Live results in the browser', 'Offline race operation',
        ...(showAi ? ['Optional local AI control through CLI and MCP with operator approvals'] : [])],
      keywords: 'ski race timing software, alpine ski timing, ski racing results, FIS timing, ALGE timing, live results',
      author: { '@id': `${site}/#maintainer` }, maintainer: { '@id': `${site}/#maintainer` },
      sameAs: [repo, ...social.map(s => s.url)]
    },
    { '@type': 'Person', '@id': `${site}/#maintainer`, name: maintainer.name, email: `mailto:${maintainer.email}`, url: maintainer.github, sameAs: [maintainer.github] },
    { '@type': 'SoftwareSourceCode', codeRepository: repo, programmingLanguage: 'C#', runtimePlatform: '.NET 10', license: `${repo}/blob/master/LICENSE`, targetProduct: { '@id': `${site}/#software` } },
    ...[[video, 'demo-video'], [liveVideo, 'live-video']].map(([v, id]) => ({ '@type': 'VideoObject', '@id': `${site}/#${id}`, name: v.name, description: v.description, inLanguage: v === liveVideo ? 'fi' : 'en', caption: { '@type': 'MediaObject', name: 'English captions', inLanguage: 'en' }, thumbnailUrl: `${site}/assets/${v.poster}`, uploadDate: v.uploadDate, duration: v.duration, url: v.url, embedUrl: `https://www.youtube-nocookie.com/embed/${v.id}`, about: { '@id': `${site}/#software` } })),
    { '@type': 'FAQPage', mainEntity: faq[lang].map(([q, a]) => ({ '@type': 'Question', name: q, acceptedAnswer: { '@type': 'Answer', text: a } })) }
  ]
});
const subpage = (name, route, title, description, lang) => {
  const articleImage = articleImages[name.replace(/^fi-/, '')];
  const dateModified = pageDates.get(name);
  return {
    '@context': 'https://schema.org',
    '@graph': [
      { '@type': 'BreadcrumbList', itemListElement: [
        { '@type': 'ListItem', position: 1, name: 'OpenSkiTime', item: `${site}${alternates[lang]}` },
        { '@type': 'ListItem', position: 2, name: crumbs[name], item: `${site}${route}` }
      ] },
      ...(name.endsWith('tutorials') ? [{ '@type': 'ItemList', '@id': `${site}${route}#${lang === 'fi' ? 'videot' : 'videos'}`, name: title, itemListElement: tutorialVideos(lang, route).map((video, i) => ({ '@type': 'ListItem', position: i + 1, item: video })) }] : []),
      ...(articleImage ? [{
        '@type': 'TechArticle', '@id': `${site}${route}#article`, headline: title, description, inLanguage: lang, url: `${site}${route}`,
        image: `${site}/assets/${articleImage}`,
        ...(route === guideRoutes[lang] ? { video: { '@type': 'VideoObject', '@id': `${site}${route}#editing-video`, name: editingVideo.name, description: editingVideo.description, inLanguage: 'en', thumbnailUrl: `${site}/assets/${editingVideo.poster}`, uploadDate: editingVideo.uploadDate, duration: editingVideo.duration, url: editingVideo.url, embedUrl: `https://www.youtube-nocookie.com/embed/${editingVideo.id}` } } : {}),
        author: { '@type': 'Person', name: maintainer.name, url: maintainer.github },
        about: { '@type': 'SoftwareApplication', '@id': `${site}/#software`, name: 'OpenSkiTime' },
        ...(dateModified ? { dateModified } : {})
      }] : [])
    ]
  };
};

await mkdir(path.join(output, 'assets'), { recursive: true });
const aiImage = '14-ai-control.png';
if (showAi) {
  await copyFile(path.join(root, '..', 'docs', 'screenshots', aiImage), path.join(output, 'assets', aiImage));
} else {
  // A local rebuild can switch back from a new release to an older one in the same folder.
  for (const file of ['ai/index.html', 'fi/tekoaly/index.html', 'assets/' + aiImage]) {
    await rm(path.join(output, file), { force: true });
  }
}
for (const name of ['site.css', 'favicon.svg', 'favicon.ico', 'apple-touch-icon.png', 'robots.txt', 'staticwebapp.config.json', 'indexnow-key.txt']) {
  await copyFile(path.join(root, name), path.join(output, name));
}
for (const name of [video.poster, liveVideo.poster, editingVideo.poster, 'timy-usb.jpg', 'eet-start.jpg', 'eet-finish.jpg', 'report-times.jpg', 'og-image.png', 'overview.png', '02-competitions.png', '03-competitors.png', '04-start-lists.png', '05-timing.png', '06-classification.png', '07-race-information.png', '08-timing-report.png', '09-receipt-ocr.png', '10-live-timing.png', '11-pdf-factory.png', '12-referee-report.png', '13-club-start-order.png']) {
  await copyFile(path.join(root, '..', 'docs', 'screenshots', name), path.join(output, 'assets', name));
}
// The Live API: the schema is one source for the published JSON Schema and for the components of the OpenAPI document, and
// the example readers are shown on the page exactly as they are in the repository (and tested by tests/live-api).
const api = path.join(root, 'live-api'), apiOutput = path.join(output, 'live-api');
const apiFiles = ['live-api.schema.json', 'live-reader.mjs', 'live-reader.cs', 'LiveReader.java'];
await rm(apiOutput, { recursive: true, force: true });
await mkdir(apiOutput, { recursive: true });
const apiSource = Object.fromEntries(await Promise.all(apiFiles.map(async file => [file, (await readFile(path.join(api, file), 'utf8')).replaceAll('\r\n', '\n')])));
// The readers themselves are on GitHub: Azure Static Web Apps does not serve .cs and .java files.
await writeFile(path.join(apiOutput, 'live-api.schema.json'), apiSource['live-api.schema.json']);
const openApi = JSON.parse(await readFile(path.join(api, 'openapi.json'), 'utf8'));
openApi.components.schemas = JSON.parse(JSON.stringify(JSON.parse(apiSource['live-api.schema.json']).$defs).replaceAll('"#/$defs/', '"#/components/schemas/'));
await writeFile(path.join(apiOutput, 'openapi.json'), `${JSON.stringify(openApi, null, 2)}\n`);
const example = file => `<details class="example"><summary>Show ${file}</summary><pre><code>${escape(apiSource[file].trimEnd())}</code></pre></details><p><a href="${repo}/blob/master/website/live-api/${file}">${file} on GitHub ↗</a></p>`;
const guideChapters = [];
for (const [name, route, lang, title, description] of pages) {
  const t = text[lang];
  const content = releaseContent(await readFile(path.join(root, 'pages', `${name}.html`), 'utf8')).replace('{{download}}', download(lang)).replace('{{faq}}', faqHtml(lang)).replace('{{video}}', videoHtml(lang)).replace('{{liveVideo}}', liveVideoHtml(lang)).replace('{{editingVideo}}', editingVideoHtml(lang)).replace('{{tutorials}}', tutorialsHtml(lang))
    .replaceAll('{{version}}', version ? ' ' + escape(version) : '')
    .replace(/\{\{#recording:([\w-]+)\}\}([\s\S]*?)\{\{\/recording\}\}/g, (_, key, link) =>
      published(lang).some(group => group.items.some(item => item.key === key)) ? link : '')
    .replace(/\{\{example:([\w.-]+)\}\}/g, (_, file) => example(file));
  if (name === 'guide' || name === 'field-tests' || route.startsWith('/guide/') || route.startsWith('/fi/opas/')) {
    const url = site + route;
    const heading = name === 'guide' ? 'Getting started guide' : title;
    guideChapters.push(`## ${heading}\n\nSource: ${url}\n\n${guideText(content, url)}`);
  }
  pageDates.set(name, pageDate(name, dates, release, content));
  const landing = Object.values(alternates).includes(route);
  const translation = translations.find(x => Object.values(x).includes(route));
  const head = [
    `<title>${escape(title)}</title>`,
    `<meta name="description" content="${escape(description)}">`,
    name === '404' ? `<meta name="robots" content="noindex">` : `<link rel="canonical" href="${site}${route}">`,
    ...(translation ? [...Object.entries(translation).map(([l, r]) => `<link rel="alternate" hreflang="${l}" href="${site}${r}">`), `<link rel="alternate" hreflang="x-default" href="${site}${translation.en}">`] : []),
    `<meta name="theme-color" content="#14234a">`,
    `<meta property="og:site_name" content="OpenSkiTime">`,
    `<meta property="og:title" content="${escape(title)}">`,
    `<meta property="og:description" content="${escape(description)}">`,
    `<meta property="og:type" content="${articleImages[name.replace(/^fi-/, '')] ? 'article' : 'website'}">`,
    `<meta property="og:url" content="${site}${route}">`,
    `<meta property="og:locale" content="${lang === 'fi' ? 'fi_FI' : 'en_US'}">`,
    ...(translation ? [`<meta property="og:locale:alternate" content="${lang === 'fi' ? 'en_US' : 'fi_FI'}">`] : []),
    `<meta property="og:image" content="${shareImage}">`,
    `<meta property="og:image:width" content="1200"><meta property="og:image:height" content="630">`,
    `<meta property="og:image:alt" content="${lang === 'fi' ? 'OpenSkiTime-ajanotto-ohjelman kilpailunäkymä' : 'OpenSkiTime, free alpine ski race timing software, with its race control screen'}">`,
    `<meta name="twitter:card" content="summary_large_image">`,
    `<meta name="twitter:title" content="${escape(title)}">`,
    `<meta name="twitter:description" content="${escape(description)}">`,
    `<meta name="twitter:image" content="${shareImage}">`,
    `<link rel="icon" href="/favicon.ico" sizes="32x32"><link rel="icon" href="/favicon.svg" type="image/svg+xml"><link rel="apple-touch-icon" href="/apple-touch-icon.png">`,
    `<link rel="stylesheet" href="/site.css">`,
    ...(landing ? [jsonLd(software(lang))] : crumbs[name] ? [jsonLd(subpage(name, route, title, description, lang))] : [])
  ].join('');
  const html = `<!doctype html>\n<html lang="${lang}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">${head}</head><body>${header(t, lang, translation)}<main id="main">${content}</main>${footer(t)}</body></html>\n`;
  const target = name === 'index' || name === '404' ? output : path.join(output, ...route.split('/').filter(Boolean));
  await mkdir(target, { recursive: true });
  await writeFile(path.join(target, name === '404' ? '404.html' : 'index.html'), html);
}
// RFC 9116. Each deployment renews the expiry; contacts in order of preference: GitHub private vulnerability reporting, then the maintainer's email.
const expires = new Date(Date.UTC(new Date().getUTCFullYear() + 1, new Date().getUTCMonth(), new Date().getUTCDate()));
await mkdir(path.join(output, '.well-known'), { recursive: true });
await writeFile(path.join(output, '.well-known', 'security.txt'), `Contact: ${repo}/security/advisories/new\nContact: mailto:${maintainer.email}\nExpires: ${expires.toISOString().replace('.000Z', 'Z')}\nPolicy: ${repo}/blob/master/SECURITY.md\nPreferred-Languages: en, fi\nCanonical: ${site}/.well-known/security.txt\n`);
const sitemapEntries = pages.filter(p => p[0] !== '404').map(([name, route]) => {
  const modified = pageDates.get(name);
  return `<url><loc>${site}${route}</loc>${modified ? `<lastmod>${modified}</lastmod>` : ''}</url>`;
});
await writeFile(path.join(output, 'sitemap.xml'), `<?xml version="1.0" encoding="UTF-8"?><urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">${sitemapEntries.join('')}</urlset>\n`);
// llms-full.txt adds the FAQs, guides and field tests to the release summary.
const releaseLine = asset
  ? `- Current release: ${release.tag_name}${preview ? ' (development preview)' : ''}; Windows installer: ${asset.browser_download_url}`
  : '- Current release: no published Windows installer yet; run from source (https://openskiti.me/guide/#from-source)';
const llms = releaseContent(await readFile(path.join(root, 'llms.txt'), 'utf8')).replace('{{release}}', releaseLine);
await writeFile(path.join(output, 'llms.txt'), llms);
const faqText = lang => faq[lang].map(([q, a]) => `### ${q}\n\n${a}`).join('\n\n');
await writeFile(path.join(output, 'llms-full.txt'), `${llms.trimEnd()}\n\n## Frequently asked questions\n\n${faqText('en')}\n\n## Usein kysytyt kysymykset (suomeksi)\n\n${faqText('fi')}\n\n${guideChapters.join('\n\n')}\n`);
// The Live API in one Markdown text: the page, the schema and the example readers.
const inline = html => inlineText(html, site + '/live-api/');
const apiPage = await readFile(path.join(root, 'pages', 'live-api.html'), 'utf8');
const apiText = [...apiPage.matchAll(/<(h[123]|p|pre|li|tr)>([\s\S]*?)<\/\1>/g)].map(([, tag, body]) => {
  if (tag === 'pre') return `\n\`\`\`\n${body.replace(/<[^>]+>/g, '').replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&amp;/g, '&')}\n\`\`\`\n`;
  if (tag === 'tr') {
    const cells = [...body.matchAll(/<t[hd]>([\s\S]*?)<\/t[hd]>/g)].map(m => inline(m[1]));
    return `${body.includes('<th>') ? '\n' : ''}| ${cells.join(' | ')} |${body.includes('<th>') ? `\n|${cells.map(() => ' --- |').join('')}` : ''}`;
  }
  if (tag === 'li') return `- ${inline(body)}`;
  return tag === 'h1' ? null : `\n${tag === 'h2' ? '## ' : tag === 'h3' ? '### ' : ''}${inline(body)}\n`;
}).filter(x => x !== null).join('\n').replace(/\n{3,}/g, '\n\n').trim();
const languages = { 'live-api.schema.json': 'json', 'live-reader.mjs': 'js', 'live-reader.cs': 'csharp', 'LiveReader.java': 'java' };
await writeFile(path.join(apiOutput, 'live-api.txt'), `# OpenSkiTime Live API\n\nSource: ${site}/live-api/\n\n${apiText}\n\n${apiFiles.map(file => `## File: ${file}\n\n\`\`\`${languages[file]}\n${apiSource[file].trimEnd()}\n\`\`\``).join('\n\n')}\n`);
if (updateManifest) {
  await mkdir(path.join(output, 'updates', 'v1'), { recursive: true });
  await writeFile(path.join(output, 'updates', 'v1', 'latest.json'), `${JSON.stringify(updateManifest, null, 2)}\n`);
}
console.log(`Built ${pages.length} pages in ${output}; download: ${asset ? release.tag_name : 'pre-release'}.`);
