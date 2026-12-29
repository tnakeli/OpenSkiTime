import { mkdir, readFile, rm, writeFile, copyFile } from 'node:fs/promises';
import { execFileSync } from 'node:child_process';
import { fileURLToPath } from 'node:url';
import path from 'node:path';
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
const video = { id: '5m10JrVdtv0', url: 'https://www.youtube.com/watch?v=5m10JrVdtv0', poster: 'demo-video.jpg', uploadDate: '2026-10-25', duration: 'PT2M31S', length: '2:31', name: 'OpenSkiTime demo: a two-run FIS slalom from entries to results', description: 'A complete two-run alpine slalom with 100 synthetic athletes, recorded from the running application: FIS calendar, Excel entries, FIS draw, simulated timing, a referee DSQ, Run 2 start order, live results, FIS XML and PDF reports.' };
const editingVideo = { id: 'IBvZwUvbqHo', url: 'https://www.youtube.com/watch?v=IBvZwUvbqHo', poster: 'editing-video.jpg', uploadDate: '2026-10-25', duration: 'PT2M47S', length: '2:47', name: 'Editing competitors: copy & paste from a spreadsheet, undo, multi-edit and PDF | OpenSkiTime', description: 'Entry lists copied from LibreOffice Calc and pasted into the competitor grid with every new or changed value highlighted, a one-column club update, race entries, editing in the grid, undo, multi-row edits and entry-list PDFs. Synthetic athletes and clubs.' };
const liveVideo = { id: 'W4O_gWhQhyM', url: 'https://www.youtube.com/watch?v=W4O_gWhQhyM', poster: 'live-radio-video.jpg', uploadDate: '2026-10-25', duration: 'PT1M', length: '1:00', name: 'OpenSkiTime live timing with AI race radio', description: 'The live timing control panel and radio settings, then the live race page with the course banner, a DNF and the first finish while two AI hosts comment in Finnish. Four synthetic racers and simulated timing.' };
const radioCredit = 'https://wapice.com/insights/ai-radio-hosts-live-event-commentary/';
// The narrated tutorials (scripts/tutorial-video, docs/tutorial-videos.md), one YouTube video per language, grouped like
// the chapters of a manual. The pages are a plain table of contents: a link and the length of each video. A tutorial whose
// video in that language is not on YouTube yet (id null) is left out. seconds: the length of that language's video;
// uploaded: the upload date when it is not tutorialsUploaded; about: one sentence on what the video covers.
const tutorialGroups = [
  { key: 'prepare', en: 'Prepare the race', fi: 'Kilpailun valmistelu', items: [
    { key: 'fis-event', en: { id: '-c5oGkU6y0I', seconds: 229, title: 'Setting up a FIS event', about: 'Event and races from the FIS calendar, the course from the FIS homologations, the FIS points list, and entries from regs.fissi.fi or pasted from a spreadsheet.' }, fi: { id: 'qDWB8bJhQio', seconds: 241, title: 'FIS-kilpailutapahtuman perustaminen', about: 'Tapahtuma ja kilpailut FISin kalenterista, rata FISin homologoinneista, FIS-pistelista sekä ilmoittautumiset regs.fissi.fi-palvelusta tai taulukosta liittämällä.' } },
    { key: 'start-lists', uploaded: '2026-11-27', en: { id: 'cBE6D7gNb4k', seconds: 82, title: 'Start list and draw', about: 'The FIS standard draw of the first run, draw settings, bibs and moving a racer with a reason.' }, fi: { id: 'rQhUGUpr3v0', seconds: 87, title: 'Lähtölista ja arvonta', about: 'Ensimmäisen kierroksen FIS-arvonta, arvonnan asetukset, numerot ja kilpailijan siirto syyn kanssa.' } },
    { key: 'settings', en: { id: 'nCa06dRtr5I', seconds: 93, title: 'Settings', about: 'API keys, timing devices, the B clock, timing report defaults and live timing keys.' }, fi: { id: 'jTfEiwt4NlY', seconds: 100, title: 'Asetukset', about: 'API-avaimet, ajanottolaitteet, B-kello, ajanottoraportin oletukset ja live timingin avaimet.' } }
  ] },
  { key: 'timing', en: 'Timing', fi: 'Ajanotto', items: [
    { key: 'timing-basics', uploaded: '2026-11-27', en: { id: 'H1rEywN_pYQ', seconds: 144, title: 'Timing: the basics', about: 'Timing the first run: inputs, forerunners, automatic assignment of impulses, DNS and DNF.' }, fi: { id: 'Fmpl9L_Va7s', seconds: 154, title: 'Timing-näkymän peruskäyttö', about: 'Ensimmäisen kierroksen ajanotto: tulot, esiajajat, impulssien automaattinen kohdistus, DNS ja DNF.' } },
    { key: 'timing-errors', uploaded: '2026-11-27', en: { id: 'CVRVT_a6BGg', seconds: 111, title: 'Handling timing errors', about: 'A false or missing finish impulse, a racer passing another, holding the finish and a rerun.' }, fi: { id: 'rZMhXyiiyj4', seconds: 120, title: 'Ajanoton virhetilanteet', about: 'Väärä tai puuttuva maaliimpulssi, ohitus radalla, maalin pito ja uusintalasku.' } },
    { key: 'disqualification', uploaded: '2026-12-21', en: { id: 'RQ19301mLlE', seconds: 81, title: 'Disqualification (DSQ)', about: 'Disqualifying a racer, cancelling it after a protest, and the gate, reason and gate judge for the referee report.' }, fi: { id: '21OYeYilkA0', seconds: 85, title: 'Hylkäys (DSQ)', about: 'Kilpailijan hylkääminen, hylkäyksen peruminen vastalauseen jälkeen sekä portti, syy ja porttituomari tuomarin raporttiin.' } },
    { key: 'second-run', uploaded: '2026-12-21', en: { id: 'nI2Uu2pggxY', seconds: 89, title: 'Second run: start list and timing', about: 'The second run start list by the FIS rules (reversed best 30), timing the run and the final results.' }, fi: { id: 'U710TyYoxeY', seconds: 99, title: 'Toinen kierros: lähtölista ja ajanotto', about: 'Toisen kierroksen lähtölista FISin sääntöjen mukaan (30 parasta käännetyssä järjestyksessä), kierroksen ajanotto ja lopulliset tulokset.' } },
    { key: 'timing-training', uploaded: '2026-11-27', en: { id: 'd4PFHg1gsI0', seconds: 111, title: 'Training without a timing device', about: 'Practising with the simulator, without a timing device, and setting training times aside.' }, fi: { id: 'ne-Huqso__s', seconds: 119, title: 'Harjoittelu ilman ajanottolaitetta', about: 'Harjoittelu simulaattorilla ilman ajanottolaitetta ja harjoitusaikojen siirto sivuun.' } },
    { key: 'b-clock', uploaded: '2026-11-28', en: { id: 'NYK9ZK8aE40', seconds: 124, title: 'B clock and EET calculation', about: 'The B clock as backup system and the FIS EET for a time missing from system A.' }, fi: { id: 'Z22xDGmlb8Q', seconds: 132, title: 'B-kello ja EET-laskenta', about: 'B-kello varajärjestelmänä ja FISin EET-aika, kun A-järjestelmältä puuttuu aika.' } }
  ] },
  { key: 'live', en: 'Live timing', fi: 'Live timing', items: [
    { key: 'live-timing', uploaded: '2026-11-28', en: { id: 'sco1jvrR-0Y', seconds: 101, title: 'Setting up live timing', about: 'Live timing for the announcer, the audience on the internet and FIS Live Timing.' }, fi: { id: 'nEeX0Xw74rM', seconds: 108, title: 'Live timingin asetukset', about: 'Live timing kuuluttajalle, yleisölle internetissä ja FIS Live Timingiin.' } },
    { key: 'live-page', uploaded: '2026-11-28', en: { id: 'KUbSHtiNdco', seconds: 79, title: 'Using the live page', about: 'What the audience sees on the live page, on a computer and on a phone.' }, fi: { id: 'VSQVke1_1As', seconds: 82, title: 'Live-sivun käyttö', about: 'Mitä yleisö näkee live-sivulla tietokoneella ja puhelimella.' } }
  ] },
  { key: 'reports', en: 'Reports', fi: 'Raportit', items: [
    { key: 'timing-report', uploaded: '2026-11-27', en: { id: 'ddPNOl3G4R4', seconds: 89, title: 'FIS timing report', about: 'The FIS timing report: equipment, officials, synchronization, system B and hand times, and sending it to FIS.' }, fi: { id: 'm9HXeFZaSKg', seconds: 99, title: 'FISin ajanottoraportti', about: 'FISin ajanottoraportti: laitteet, toimitsijat, synkronointi, B- ja käsiajat sekä lähetys FISiin.' } },
    { key: 'race-reports', uploaded: '2026-11-28', en: { id: '657K2vm7lMY', seconds: 82, title: 'Race reports and PDF Factory', about: 'Results, race points and penalty, race information, FIS XML and the PDF reports.' }, fi: { id: 'N7RS4A-TL4M', seconds: 88, title: 'Kilpailuraportit ja PDF Factory', about: 'Tulokset, kilpailupisteet ja penalty, kilpailun tiedot, FIS XML ja PDF-raportit.' } }
  ] }
];
const tutorialsUploaded = '2026-11-26';
const watchUrl = id => `https://www.youtube.com/watch?v=${id}`;
const clock = seconds => `${Math.floor(seconds / 60)}:${String(seconds % 60).padStart(2, '0')}`;
const published = lang => tutorialGroups.map(group => ({ ...group, items: group.items.filter(item => item[lang].id) })).filter(group => group.items.length > 0);
const tutorialsHtml = lang => `<div class="tutorial-index">${published(lang).map((group, i) => `<section id="${group.key}"><h2><span class="feature-number">${String(i + 1).padStart(2, '0')}</span>${escape(group[lang])}</h2><ol class="tutorial-list">${group.items.map(item => `<li><div><a href="${watchUrl(item[lang].id)}">${escape(item[lang].title)}</a><p>${escape(item[lang].about)}</p></div><span>${clock(item[lang].seconds)}</span></li>`).join('')}</ol></section>`).join('')}</div>`;
// Structured data names YouTube's own thumbnail: a JSON-LD value, never loaded by the page.
const tutorialVideos = (lang, route) => published(lang).flatMap(group => group.items).map(item => ({ '@type': 'VideoObject', '@id': `${site}${route}#${item.key}`, name: item[lang].title, description: `${item[lang].about} OpenSkiTime tutorial, narrated in ${lang === 'fi' ? 'Finnish' : 'English'}.`, inLanguage: lang, thumbnailUrl: `https://i.ytimg.com/vi/${item[lang].id}/hqdefault.jpg`, uploadDate: item.uploaded ?? tutorialsUploaded, duration: `PT${Math.floor(item[lang].seconds / 60)}M${item[lang].seconds % 60}S`, url: watchUrl(item[lang].id), embedUrl: `https://www.youtube-nocookie.com/embed/${item[lang].id}`, about: { '@id': `${site}/#software` } }));
// [source, route, language, full title, description]. Descriptions stay under 160 characters so search results show them whole.
const pages = [
  ['index', '/', 'en', 'OpenSkiTime – Free alpine ski race timing software', 'Free, open-source alpine ski race timing software for Windows: start lists, ALGE timing, FIS XML results, PDF reports and live results. Works offline.'],
  ['fi', '/fi/', 'fi', 'OpenSkiTime – Ilmainen alppihiihdon ajanotto-ohjelma', 'Ilmainen avoimen lähdekoodin ajanotto-ohjelma alppihiihtokilpailuihin: lähtölistat, ALGE-ajanotto, FIS-pisteet ja XML-tulokset, PDF-raportit ja live-tulokset.'],
  ['download', '/download/', 'en', 'Download OpenSkiTime ski race timing software for Windows', 'Windows downloads, release notes and installation requirements for OpenSkiTime, the free open-source alpine ski race timing software.'],
  ['guide', '/guide/', 'en', 'Your first ski race with OpenSkiTime · Getting started', 'Get started with alpine ski race timing: event series, competitors, start lists, timing, results and optional live publishing.'],
  ['tutorials', '/tutorials/', 'en', 'Tutorial videos: OpenSkiTime video manual', 'OpenSkiTime video manual: short narrated tutorials on preparing a race, timing and reports, grouped by task. In English and Finnish.'],
  ['fi-tutorials', '/fi/opetusvideot/', 'fi', 'Opetusvideot: OpenSkiTimen videokäyttöohje', 'OpenSkiTimen videokäyttöohje: lyhyet opetusvideot kilpailun valmistelusta, ajanotosta ja raporteista aiheittain ryhmiteltynä.'],
  ['live-api', '/live-api/', 'en', 'Live API: ski race results in real time · OpenSkiTime', 'Read live ski race results in real time: HTTP and SignalR API with OpenAPI, JSON Schema and JavaScript, .NET and Java examples. No key needed.'],
  ['privacy', '/privacy/', 'en', 'Privacy & your race data · OpenSkiTime', 'How local race data and optional online integrations work in OpenSkiTime.'],
  ['code-signing', '/code-signing/', 'en', 'Code signing policy · OpenSkiTime', 'How OpenSkiTime Windows releases are built, approved and signed.'],
  ['404', '/404.html', 'en', 'Page not found · OpenSkiTime', 'Find your way back to OpenSkiTime.']
];
const alternates = { en: '/', fi: '/fi/' };
// Pages with a translation: each declares both languages. The landing pages also carry the software's structured data.
const translations = [alternates, { en: '/tutorials/', fi: '/fi/opetusvideot/' }, { en: '/ai/', fi: '/fi/tekoaly/' }];
// Breadcrumb names for the pages below the English home page.
const crumbs = { ai: 'AI control', 'fi-ai': 'Tekoäly', tutorials: 'Tutorials', 'fi-tutorials': 'Opetusvideot', download: 'Download', guide: 'Getting started', 'live-api': 'Live API', privacy: 'Privacy', 'code-signing': 'Code signing policy' };
const text = {
  en: { skip: 'Skip to content', home: 'OpenSkiTime home', nav: 'Main navigation', features: ['/#workflow', 'Features'], guide: 'Get started', tutorials: ['/tutorials/', 'Tutorials'], download: 'Download', other: ['/fi/', 'fi', 'FI', 'Suomeksi'], tagline: 'Made for the people behind the race.', license: 'Open source · MIT license', maintainedBy: 'Maintained by', liveApi: 'Live API', privacy: 'Privacy', signing: 'Code signing', licenseLink: 'License', issue: 'Report an issue', vulnerability: 'Report a vulnerability', source: 'Source code' },
  fi: { skip: 'Siirry sisältöön', home: 'OpenSkiTime etusivu', nav: 'Päävalikko', features: ['/fi/#ominaisuudet', 'Ominaisuudet'], guide: 'Opas', tutorials: ['/fi/opetusvideot/', 'Opetusvideot'], download: 'Lataa', other: ['/', 'en', 'EN', 'In English'], tagline: 'Tehty kilpailujen tekijöille.', license: 'Avoin lähdekoodi · MIT-lisenssi', maintainedBy: 'Ylläpitäjä', liveApi: 'Live API (en)', privacy: 'Tietosuoja (en)', signing: 'Koodin allekirjoitus (en)', licenseLink: 'Lisenssi', issue: 'Ilmoita ongelmasta', vulnerability: 'Ilmoita haavoittuvuudesta', source: 'Lähdekoodi' }
};
const header = (t, translation) => `<a class="skip" href="#main">${t.skip}</a>
<header class="site-header"><div class="shell header-inner"><a class="brand" href="${t === text.fi ? '/fi/' : '/'}" aria-label="${t.home}"><img src="/favicon.svg" width="34" height="34" alt="">OpenSkiTime<span class="brand-dot">.</span></a><nav aria-label="${t.nav}"><a href="${t.features[0]}">${t.features[1]}</a><a href="/guide/">${t.guide}</a><a href="${t.tutorials[0]}">${t.tutorials[1]}</a><a href="${repo}">GitHub <span aria-hidden="true">↗</span></a><a href="${translation?.[t.other[1]] ?? t.other[0]}" hreflang="${t.other[1]}" lang="${t.other[1]}" title="${t.other[3]}" aria-label="${t.other[2]} · ${t.other[3]}">${t.other[2]}</a><a class="nav-download" href="/download/">${t.download} <span aria-hidden="true">↓</span></a></nav></div></header>`;
const footer = t => `<footer class="site-footer"><div class="shell footer-top"><a class="brand" href="${t === text.fi ? '/fi/' : '/'}">OpenSkiTime<span class="brand-dot">.</span></a><p>${t.tagline}</p></div><div class="shell footer-bottom"><span>${t.license} · ${t.maintainedBy} ${maintainer.name}, <a href="mailto:${maintainer.email}">${maintainer.email}</a></span><nav aria-label="Footer"><a href="/live-api/">${t.liveApi}</a><a href="/privacy/">${t.privacy}</a><a href="/code-signing/">${t.signing}</a><a href="${repo}/blob/master/LICENSE">${t.licenseLink}</a><a href="${repo}/issues">${t.issue} ↗</a><a href="${repo}/security/advisories/new">${t.vulnerability} ↗</a><a href="${repo}">${t.source} ↗</a>${social.map(s => `<a href="${s.url}">${s.name} ↗</a>`).join('')}</nav></div></footer>`;

// One source for the visible FAQ and its FAQPage structured data, so search and answer engines read the same text visitors do.
const faq = {
  en: [
    ['What is OpenSkiTime?', 'OpenSkiTime is free, open-source timing and results software for alpine ski races. It runs on Windows and covers the race office from registration and start lists to timing, classification, FIS results, PDF reports and live results.'],
    ['Is OpenSkiTime free?', 'Yes. OpenSkiTime is released under the MIT license. The application, the live timing server and the source code are free to use, change and share.'],
    ['Which timing devices does OpenSkiTime support?', 'OpenSkiTime reads impulses from ALGE Timy over USB, ALGE MT1 over a serial connection and ALGE Results sources. B timing and hand-timing evidence can be collected for the timing report.'],
    ['Does OpenSkiTime work without an internet connection?', 'Yes. Registration, start lists, timing and result preparation work offline on the race computer. FIS lookups, weather and cloud live publishing are optional online features.'],
    ['Can OpenSkiTime produce FIS results?', 'OpenSkiTime calculates run times, rankings, race points and the FIS penalty, and exports TD-approved FIS XML results and the alpine timing report. Results and timing reports are sent to FIS from the application, with a test mode for checks.'],
    ['Can spectators follow results live?', 'Yes. OpenSkiTime publishes unofficial live results to a browser view, either from a self-hosted live timing server or from the hosted live.openskiti.me service. Timing capture continues if the connection fails.'],
    ['Is OpenSkiTime ready for official races?', 'Ready for testing. OpenSkiTime is ready to be tested at real races as a B system. The race-day workflows are complete and have been tested on the test bench with simulated timing. During the 2026/27 season it runs next to the main timing at FIS and club races; do not use it as the only timing system yet.']
  ],
  fi: [
    ['Mikä OpenSkiTime on?', 'OpenSkiTime on ilmainen avoimen lähdekoodin ajanotto- ja tulospalveluohjelma alppihiihtokilpailuihin. Se toimii Windowsissa ja kattaa kilpailutoimiston työt ilmoittautumisista ja lähtölistoista ajanottoon, tuloksiin, FIS-raportointiin, PDF-tulosteisiin ja live-tuloksiin.'],
    ['Onko OpenSkiTime ilmainen?', 'Kyllä. OpenSkiTime on julkaistu MIT-lisenssillä. Ohjelmaa, live-tulospalvelinta ja lähdekoodia saa käyttää, muokata ja jakaa vapaasti.'],
    ['Mitä ajanottolaitteita OpenSkiTime tukee?', 'OpenSkiTime lukee impulssit ALGE Timy -laitteesta USB:n kautta, ALGE MT1:stä sarjaportin kautta sekä ALGE Results -lähteistä. B-ajanoton ja käsiajanoton tiedot voi kerätä ajanottoraporttiin.'],
    ['Toimiiko OpenSkiTime ilman internetyhteyttä?', 'Kyllä. Ilmoittautumiset, lähtölistat, ajanotto ja tulosten valmistelu toimivat kilpailukoneella ilman verkkoyhteyttä. FIS-haut, sääennusteet ja live-tulosten julkaisu pilveen ovat valinnaisia.'],
    ['Tuottaako OpenSkiTime FIS-tulokset?', 'OpenSkiTime laskee laskuajat, sijoitukset, kilpailupisteet ja FIS-penaltyn sekä vie TD:n hyväksymät FIS XML -tulokset ja alppiajanoton raportin. Tulokset ja ajanottoraportti lähetetään FIS:lle ohjelmasta, ja testitilassa FIS tarkistaa tiedoston tallentamatta sitä.'],
    ['Voiko kilpailua seurata livenä?', 'Kyllä. OpenSkiTime julkaisee epäviralliset live-tulokset selaimeen joko omalta palvelimelta tai live.openskiti.me-palvelun kautta. Ajanotto jatkuu, vaikka yhteys katkeaisi.'],
    ['Onko OpenSkiTime valmis virallisiin kilpailuihin?', 'Testattavaksi. OpenSkiTime on valmis testattavaksi oikeissa kilpailuissa B-järjestelmänä. Kilpailupäivän työvaiheet ovat valmiita, ja ne on testattu testipenkissä simuloidulla ajanotolla. Kaudella 2026/27 sitä käytetään FIS- ja seurakilpailuissa varsinaisen ajanoton rinnalla; älä vielä käytä sitä ainoana ajanottona.']
  ]
};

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
const releaseContent = source => source.replace(/\{\{#ai\}\}([\s\S]*?)\{\{\/ai\}\}/g, showAi ? '$1' : '');
if (showAi) {
  pages.push(
    ['ai', '/ai/', 'en', 'AI control for alpine ski races · OpenSkiTime', 'OpenSkiTime runs offline without AI. See how an optional assistant can set up races, combine entry lists and help you check results.'],
    ['fi-ai', '/fi/tekoaly/', 'fi', 'Tekoäly ajanottajan apuna · OpenSkiTime', 'OpenSkiTime hoitaa ajanoton ilman tekoälyä ja internetiä. Katso, miten avustaja voi helpottaa ilmoittautumisia, kilpailun valmistelua ja tulosten tarkistusta.']
  );
  faq.en.push(['Can I use an AI assistant during a race?', 'Yes. In Settings → AI control you can let a local client read the open race. Changes require separate access. While a racer is on course, only the operator in OpenSkiTime can leave Timing, stop capture or change runs. A cloud assistant needs internet access. You can run the race offline without AI.']);
  faq.fi.push(['Voinko käyttää tekoälyä kilpailun aikana?', 'Kyllä. Voit antaa samalla koneella toimivalle ohjelmalle lukuoikeuden kohdassa Settings → AI control. Muutoksiin tarvitaan erillinen lupa. Kun laskija on radalla, vain ajanottaja voi poistua ajanotosta, pysäyttää sen tai vaihtaa kierrosta OpenSkiTimessa. Pilvipalvelua käyttävä avustaja tarvitsee verkkoyhteyden. Kilpailun voi hoitaa ilman tekoälyä ja verkkoyhteyttä.']);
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
// A page changes when its source, the shared builder or (for the download page) the offered release changes.
// The website workflow checks out full history; without git the sitemap omits lastmod rather than guessing.
const gitDate = file => { try { return execFileSync('git', ['log', '-1', '--format=%cs', '--', file], { cwd: root, encoding: 'utf8' }).trim() || null; } catch { return null; } };
const builderDate = gitDate('build.mjs');
const lastmod = name => {
  const dates = [gitDate(`pages/${name}.html`), builderDate, name === 'download' ? release?.published_at?.slice(0, 10) : null].filter(Boolean);
  return builderDate ? dates.sort().at(-1) : null;
};
const escape = value => String(value).replace(/[&<>"']/g, c => ({'&':'&amp;','<':'&lt;','>':'&gt;','"':'&quot;',"'":'&#39;'}[c]));
// The version on offer is shown in the download card and the landing-page download buttons.
const version = asset ? release.tag_name.slice(1) : null;
const released = release?.published_at?.slice(0, 10);
const download = asset
  ? `<p class="eyebrow">Windows x64${released ? ` · Released ${escape(released)}` : ''}${preview ? ' · Preview' : ''}</p><h2>OpenSkiTime ${escape(version)}</h2><p>${preview ? 'A development preview for evaluation and rehearsals. OpenSkiTime is still in development and is not yet intended for timing real races. It will be tested at real competitions during the 2026/27 season. Always use independent backup timing. ' : 'Ready to be tested at your next race as a B system. '}The installer includes the .NET runtime and the local live timing tools.</p><a class="button" href="${escape(asset.browser_download_url)}">Download ${escape(version)} for Windows <span aria-hidden="true">↓</span></a><p class="small"><a href="${repo}/releases/tag/${escape(release.tag_name)}">Release notes and SHA-256 checksums ↗</a></p><p class="notice">${unsigned ? 'This installer is unsigned. Windows may display an unknown-publisher warning.' : 'The installer is digitally signed by Teemu Niemi (Certum code signing certificate). Windows SmartScreen may still warn about a new download until it has built a reputation.'} Download only from this project’s GitHub Releases.</p>`
  : `<p class="eyebrow">Pre-release development</p><h2>The first installer is on its way.</h2><p>There is no published Windows installer yet. You can run the current development version from source and follow progress on GitHub.</p><a class="button" href="${repo}/releases">View releases <span aria-hidden="true">↗</span></a><p class="small"><a href="/guide/#from-source">Run from source →</a></p>`;
const videoText = {
  en: { eyebrow: 'SEE A WHOLE RACE', heading: 'A two-run slalom.<br>In two and a half minutes.', intro: 'From the FIS calendar and an Excel entry list to the draw, timing, a referee DSQ, live results, FIS XML and PDF reports. Recorded from the running application; captions explain each step.', bar: 'OpenSkiTime / Demo', watch: 'Watch on YouTube', alt: 'Play the OpenSkiTime demo video on YouTube: combined Run 2 ranking of a fictional women’s slalom', caption: 'Opens YouTube. 100 synthetic athletes and simulated timing; no sound.' },
  fi: { eyebrow: 'KATSO KOKO KILPAILU', heading: 'Kahden kierroksen pujottelu<br>kahdessa ja puolessa minuutissa.', intro: 'FIS-kalenterista ja Excelin osallistujalistasta arvontaan, ajanottoon, tuomarin hylkäykseen, live-tuloksiin, FIS XML:ään ja PDF-raportteihin. Tallennettu käynnissä olevasta ohjelmasta; englanninkieliset tekstit selittävät vaiheet.', bar: 'OpenSkiTime / Esittely', watch: 'Katso YouTubessa', alt: 'Toista OpenSkiTime-esittelyvideo YouTubessa: kuvitteellisen naisten pujottelun yhdistetyt tulokset toisen kierroksen jälkeen', caption: 'Avautuu YouTubeen. 100 kuvitteellista urheilijaa ja simuloitu ajanotto; ei ääntä.' }
};
const liveVideoText = {
  en: { eyebrow: 'LIVE TIMING WITH RACE RADIO', heading: 'Live results.<br>With a voice.', intro: 'Viewers follow the race in any browser: the next racers, everyone on course and the latest finish. Press Radio and two AI hosts comment on starts, finishes and DNFs in Finnish within seconds. The organizer turns the radio on in the live timing control panel.', bar: 'OpenSkiTime / Live timing', watch: 'Watch on YouTube', alt: 'Play the OpenSkiTime live timing video on YouTube: live race page with the course banner, a DNF and the first finish of a fictional slalom', caption: 'Opens YouTube. Four synthetic racers and simulated timing; AI-generated commentary in Finnish, with sound.', credit: `Race radio: thanks &amp; inspired by Lassi — <a href="${radioCredit}">AI radio hosts for live event commentary ↗</a>` },
  fi: { eyebrow: 'LIVE-TULOKSET JA KILPAILURADIO', heading: 'Live-tulokset.<br>Äänen kanssa.', intro: 'Yleisö seuraa kilpailua selaimessa: seuraavat lähtijät, radalla olevat ja viimeisin maaliintulo. Radio-painikkeesta kaksi tekoälyjuontajaa kommentoi lähdöt, maaliintulot ja keskeytykset suomeksi sekunneissa. Järjestäjä kytkee radion päälle live timingin ohjauspaneelista.', bar: 'OpenSkiTime / Live-tulokset', watch: 'Katso YouTubessa', alt: 'Toista OpenSkiTimen live-tulosvideo YouTubessa: kuvitteellisen pujottelun live-sivu, keskeytys ja ensimmäinen maaliintulo', caption: 'Avautuu YouTubeen. Neljä kuvitteellista laskijaa ja simuloitu ajanotto; tekoälyn suomenkielinen selostus, äänellä.', credit: `Kilpailuradio: kiitos ja inspiraatio Lassille — <a href="${radioCredit}">AI radio hosts for live event commentary ↗</a>` }
};
const videoSection = (item, v) => `<div class="section-heading"><div><p class="eyebrow">${v.eyebrow}</p><h2>${v.heading}</h2></div><p>${v.intro}</p></div><figure class="product-shot"><div class="window-bar"><span></span><span></span><span></span><p>${v.bar}</p><b>${item.length}</b></div><a class="video-link" href="${item.url}"><img src="/assets/${item.poster}" width="1440" height="810" alt="${escape(v.alt)}" loading="lazy"><span class="play-button">${v.watch} <span aria-hidden="true">▶</span></span></a><figcaption>${v.caption}</figcaption></figure>${v.credit ? `<p class="small">${v.credit}</p>` : ''}`;
const videoHtml = lang => videoSection(video, videoText[lang]);
// The guide shows the editing tutorial as one of its figures, linking out to YouTube like the home page videos.
const editingVideoHtml = `<figure><a class="video-link" href="${editingVideo.url}"><img src="/assets/${editingVideo.poster}" width="1440" height="810" alt="Play the competitor editing video on YouTube: pasted fictional entries highlighted in yellow in the competitor grid" loading="lazy"><span class="play-button">Watch on YouTube <span aria-hidden="true">▶</span></span></a><figcaption><b>Video · ${editingVideo.length}</b><span>Paste from a spreadsheet, edit, undo, multi-edit and entry-list PDFs. Opens YouTube; no sound.</span></figcaption></figure>`;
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
      description: faq[lang][0][1], inLanguage: lang,
      applicationCategory: 'SportsApplication', applicationSubCategory: 'Alpine ski race timing and results',
      operatingSystem: 'Windows 11', isAccessibleForFree: true, license: `${repo}/blob/master/LICENSE`,
      offers: { '@type': 'Offer', price: '0', priceCurrency: 'EUR' },
      downloadUrl: `${site}/download/`, screenshot: image, image,
      ...(release ? { softwareVersion: release.tag_name.slice(1) } : {}),
      featureList: ['Competitor registration and Excel paste', 'FIS points list lookup', 'Start list draw', 'ALGE Timy, MT1 and ALGE Results timing input', 'Classification with audit history', 'Race points and FIS penalty calculation', 'FIS XML results and timing report', 'PDF start lists and results', 'Live results in the browser', 'Offline race operation',
        ...(showAi ? ['Optional local AI control through CLI and MCP with operator approvals'] : [])],
      keywords: 'ski race timing software, alpine ski timing, ski racing results, FIS timing, ALGE timing, live results',
      author: { '@id': `${site}/#maintainer` }, maintainer: { '@id': `${site}/#maintainer` },
      sameAs: [repo, ...social.map(s => s.url)]
    },
    { '@type': 'Person', '@id': `${site}/#maintainer`, name: maintainer.name, email: `mailto:${maintainer.email}`, url: maintainer.github, sameAs: [maintainer.github] },
    { '@type': 'SoftwareSourceCode', codeRepository: repo, programmingLanguage: 'C#', runtimePlatform: '.NET 10', license: `${repo}/blob/master/LICENSE`, targetProduct: { '@id': `${site}/#software` } },
    ...[[video, 'demo-video'], [liveVideo, 'live-video']].map(([v, id]) => ({ '@type': 'VideoObject', '@id': `${site}/#${id}`, name: v.name, description: v.description, inLanguage: 'en', thumbnailUrl: `${site}/assets/${v.poster}`, uploadDate: v.uploadDate, duration: v.duration, url: v.url, embedUrl: `https://www.youtube-nocookie.com/embed/${v.id}`, about: { '@id': `${site}/#software` } })),
    { '@type': 'FAQPage', mainEntity: faq[lang].map(([q, a]) => ({ '@type': 'Question', name: q, acceptedAnswer: { '@type': 'Answer', text: a } })) }
  ]
});
const subpage = (name, route, title, description, lang) => ({
  '@context': 'https://schema.org',
  '@graph': [
    { '@type': 'BreadcrumbList', itemListElement: [
      { '@type': 'ListItem', position: 1, name: 'OpenSkiTime', item: `${site}${alternates[lang]}` },
      { '@type': 'ListItem', position: 2, name: crumbs[name], item: `${site}${route}` }
    ] },
    ...(name.endsWith('tutorials') ? [{ '@type': 'ItemList', '@id': `${site}${route}#videos`, name: title, itemListElement: tutorialVideos(lang, route).map((video, i) => ({ '@type': 'ListItem', position: i + 1, item: video })) }] : []),
    ...(name === 'guide' ? [{
      '@type': 'TechArticle', '@id': `${site}${route}#article`, headline: title, description, inLanguage: 'en', url: `${site}${route}`,
      image: `${site}/assets/05-timing.png`,
      video: { '@type': 'VideoObject', '@id': `${site}${route}#editing-video`, name: editingVideo.name, description: editingVideo.description, inLanguage: 'en', thumbnailUrl: `${site}/assets/${editingVideo.poster}`, uploadDate: editingVideo.uploadDate, duration: editingVideo.duration, url: editingVideo.url, embedUrl: `https://www.youtube-nocookie.com/embed/${editingVideo.id}` },
      author: { '@type': 'Person', name: maintainer.name, url: maintainer.github },
      about: { '@type': 'SoftwareApplication', '@id': `${site}/#software`, name: 'OpenSkiTime' },
      ...(lastmod(name) ? { dateModified: lastmod(name) } : {})
    }] : [])
  ]
});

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
for (const name of [video.poster, liveVideo.poster, editingVideo.poster, 'og-image.png', 'overview.png', '02-competitions.png', '03-competitors.png', '04-start-lists.png', '05-timing.png', '06-classification.png', '07-race-information.png', '08-timing-report.png', '09-receipt-ocr.png', '10-live-timing.png', '11-pdf-factory.png', '12-referee-report.png', '13-club-start-order.png']) {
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
for (const [name, route, lang, title, description] of pages) {
  const t = text[lang];
  const content = releaseContent(await readFile(path.join(root, 'pages', `${name}.html`), 'utf8')).replace('{{download}}', download).replace('{{faq}}', faqHtml(lang)).replace('{{video}}', videoHtml(lang)).replace('{{liveVideo}}', liveVideoHtml(lang)).replace('{{editingVideo}}', editingVideoHtml).replace('{{tutorials}}', tutorialsHtml(lang))
    .replaceAll('{{version}}', version ? ' ' + escape(version) : '')
    .replace(/\{\{example:([\w.-]+)\}\}/g, (_, file) => example(file));
  const translated = Object.values(alternates).includes(route);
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
    `<meta property="og:type" content="website">`,
    `<meta property="og:url" content="${site}${route}">`,
    `<meta property="og:locale" content="${lang === 'fi' ? 'fi_FI' : 'en_US'}">`,
    ...(translation ? [`<meta property="og:locale:alternate" content="${lang === 'fi' ? 'en_US' : 'fi_FI'}">`] : []),
    `<meta property="og:image" content="${shareImage}">`,
    `<meta property="og:image:width" content="1200"><meta property="og:image:height" content="630">`,
    `<meta property="og:image:alt" content="OpenSkiTime, free alpine ski race timing software, with its race control screen">`,
    `<meta name="twitter:card" content="summary_large_image">`,
    `<link rel="icon" href="/favicon.ico" sizes="32x32"><link rel="icon" href="/favicon.svg" type="image/svg+xml"><link rel="apple-touch-icon" href="/apple-touch-icon.png">`,
    `<link rel="stylesheet" href="/site.css">`,
    ...(translated ? [jsonLd(software(lang))] : crumbs[name] ? [jsonLd(subpage(name, route, title, description, lang))] : [])
  ].join('');
  const html = `<!doctype html>\n<html lang="${lang}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">${head}</head><body>${header(t, translation)}<main id="main">${content}</main>${footer(t)}</body></html>\n`;
  const target = name === 'index' || name === '404' ? output : path.join(output, ...route.split('/').filter(Boolean));
  await mkdir(target, { recursive: true });
  await writeFile(path.join(target, name === '404' ? '404.html' : 'index.html'), html);
}
// RFC 9116. Each deployment renews the expiry; contacts in order of preference: GitHub private vulnerability reporting, then the maintainer's email.
const expires = new Date(Date.UTC(new Date().getUTCFullYear() + 1, new Date().getUTCMonth(), new Date().getUTCDate()));
await mkdir(path.join(output, '.well-known'), { recursive: true });
await writeFile(path.join(output, '.well-known', 'security.txt'), `Contact: ${repo}/security/advisories/new\nContact: mailto:${maintainer.email}\nExpires: ${expires.toISOString().replace('.000Z', 'Z')}\nPolicy: ${repo}/blob/master/SECURITY.md\nPreferred-Languages: en, fi\nCanonical: ${site}/.well-known/security.txt\n`);
await writeFile(path.join(output, 'sitemap.xml'), `<?xml version="1.0" encoding="UTF-8"?><urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">${pages.filter(p => p[0] !== '404').map(([name, route]) => `<url><loc>${site}${route}</loc>${lastmod(name) ? `<lastmod>${lastmod(name)}</lastmod>` : ''}</url>`).join('')}</urlset>\n`);
// llms.txt states the release the website currently offers; llms-full.txt adds the FAQ and guide text for tools that read one file.
const releaseLine = asset
  ? `- Current release: ${release.tag_name}${preview ? ' (development preview)' : ''}; Windows installer: ${asset.browser_download_url}`
  : '- Current release: no published Windows installer yet; run from source (https://openskiti.me/guide/#from-source)';
const llms = releaseContent(await readFile(path.join(root, 'llms.txt'), 'utf8')).replace('{{release}}', releaseLine);
await writeFile(path.join(output, 'llms.txt'), llms);
const plain = html => html.replace(/<pre><code>([\s\S]*?)<\/code><\/pre>/g, (_, code) => `\n\`\`\`\n${code}\n\`\`\`\n`).replace(/<a href="([^"]+)">([^<]*)<\/a>/g, '[$2]($1)').replace(/<[^>]+>/g, '').replace(/&amp;/g, '&').replace(/&lt;/g, '<').replace(/&gt;/g, '>').trim();
const guideSource = releaseContent(await readFile(path.join(root, 'pages', 'guide.html'), 'utf8'));
const guideText = [...guideSource.matchAll(/<article id="[^"]+">[\s\S]*?<h2>([\s\S]*?)<\/h2>([\s\S]*?)<\/article>/g)]
  .map(([, heading, body]) => `### ${plain(heading)}\n\n${[...body.matchAll(/<p>([\s\S]*?)<\/p>|<pre>[\s\S]*?<\/pre>/g)].map(m => plain(m[1] ?? m[0])).join('\n\n')}`).join('\n\n');
const faqText = lang => faq[lang].map(([q, a]) => `### ${q}\n\n${a}`).join('\n\n');
await writeFile(path.join(output, 'llms-full.txt'), `${llms.trimEnd()}\n\n## Frequently asked questions\n\n${faqText('en')}\n\n## Usein kysytyt kysymykset (suomeksi)\n\n${faqText('fi')}\n\n## Getting started guide\n\nSource: https://openskiti.me/guide/\n\n${guideText}\n`);
// The Live API in one Markdown text: the page, the schema and the example readers.
const inline = html => html.replace(/<a href="([^"]+)">([\s\S]*?)<\/a>/g, (_, href, label) => `[${label}](${href.startsWith('#') ? `${site}/live-api/${href}` : href.startsWith('/') ? site + href : href})`)
  .replace(/<code>([\s\S]*?)<\/code>/g, '`$1`').replace(/<\/?b>/g, '**').replace(/<[^>]+>/g, '').replace(/\s+/g, ' ').replace(/&amp;/g, '&').replace(/&lt;/g, '<').replace(/&gt;/g, '>').trim();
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
