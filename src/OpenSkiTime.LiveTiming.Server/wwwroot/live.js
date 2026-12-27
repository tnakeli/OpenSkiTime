/* Minimal SignalR JSON protocol client. All assets work offline; no CDN dependency. */
(() => {
  const id = location.pathname.split('/')[2];
  const get = name => document.getElementById(name);
  // sync: what the current connection has shown so far (live-sync.js); stale: the server has no state and the last results
  // stay; ended: the session was deleted.
  let state, selectedRun, followedRun, socket, retry, attempt = 0, waiting = false, stale = false, ended = false, sync = null, lastResync = 0;
  let resyncId = 0, pendingResync;
  let preDraw = null, entriesHidden = false, preDrawDisconnected = false;
  // The latest finisher (or DNF/DSQ) is highlighted for ten seconds when it changes, not on the first view.
  const flashMs = 10000;
  let latestKey = null, flashUntil = 0, flashTimer;
  const seenOnCourse = new Map();
  // The server pings every 15 s; longer silence means a dead or half-open connection (e.g. replaced revision).
  const serverTimeout = 35000, pingInterval = 15000;
  const time = value => value == null ? '—' : `${Math.floor(value / 6000)}:${String(Math.floor(value / 100) % 60).padStart(2, '0')}.${String(value % 100).padStart(2, '0')}`;
  // The viewer's choice of intermediate or sector times is remembered in this browser only; storage may be unavailable.
  const splitModeKey = 'openskitime.live.splitMode';
  let splitMode = (() => { try { return localStorage.getItem(splitModeKey) === 'sector' ? 'sector' : 'intermediate'; } catch { return 'intermediate'; } })();
  // Favorite racers stay in this browser's local storage only (see live-favorites.js); the results filter lasts for this page.
  const favoritesKey = 'openskitime.live.favorites';
  const loadFavorites = () => { try { return liveFavoritesParse(localStorage.getItem(favoritesKey)); } catch { return []; } };
  let favorites = loadFavorites();
  const saveFavorites = list => { favorites = list; try { localStorage.setItem(favoritesKey, JSON.stringify(list)); } catch { /* Kept for this page only. */ } };
  const isFavorite = c => favorites.some(f => liveIsFavorite(f, c));
  const filter = {text: '', chips: [], favorites: false};
  const gender = value => ({M:'Men', L:'Women', W:'Women', A:'Mixed'})[value] || '';
  // The connection state is shown in the race bar (and on the race list); a dot marks a live connection.
  const connection = text => document.querySelectorAll('[data-connection]').forEach(e => { e.textContent = text; e.dataset.state = text === 'Live' ? 'live' : 'waiting'; });
  const title = name => { document.title = name ? `${name} · OpenSkiTime Live` : 'OpenSkiTime Live Timing'; };
  let listRequest;
  const refresh = liveFavoriteRefresh(), preDrawMatches = new Map(), raceVersions = new Map();
  const supportsV2 = response => (response.headers.get('X-OpenSkiTime-Live-Api') ?? '').split(',').some(v => v.trim() === '2');
  const fetchOptions = signal => ({cache: 'no-store', signal: AbortSignal.any([signal, AbortSignal.timeout(15000)])});
  function clearPreDrawMatches() {
    refresh.begin();
    preDrawMatches.clear();
    showFavorites();
  }
  async function list() {
    clearTimeout(retry);
    retry = setTimeout(list, 30000);
    listRequest?.abort();
    const request = listRequest = new AbortController();
    const epoch = refresh.begin();
    try {
      const response = await fetch('/api/sessions?api=2', fetchOptions(request.signal));
      if (!response.ok) throw Error('List failed');
      const races = await response.json();
      if (request.signal.aborted) return;
      const version2 = supportsV2(response);
      if (!version2) preDrawMatches.clear();
      const current = new Set(races.filter(r => version2 && r.status === 'PreDraw').map(r => r.sessionId));
      for (const id of preDrawMatches.keys()) if (!current.has(id)) preDrawMatches.delete(id);
      connection('Live');
      get('races').replaceChildren(...races.map(r => {
        const li = document.createElement('li'), a = document.createElement('a'), meta = document.createElement('span');
        a.href = `/r/${encodeURIComponent(r.sessionId)}`; a.textContent = r.name;
        meta.textContent = [r.date, r.place, r.discipline, gender(r.gender), r.isFis && r.codex ? `Codex ${r.codex}` : '', r.paused ? 'Publishing stopped' : ''].filter(Boolean).join(' · ');
        li.append(a, meta); return li;
      }));
      get('empty').hidden = races.length > 0;
      const listed = new Set(races.map(r => r.sessionId));
      for (const id of raceStates.keys()) if (!listed.has(id)) raceStates.delete(id);
      for (const id of raceVersions.keys()) if (!listed.has(id)) raceVersions.delete(id);
      listedRaces = races; showFavorites();
      await loadFavoriteStates(epoch, version2);
    } catch {
      if (request.signal.aborted) return;
      connection('Reconnecting');
      clearPreDrawMatches();
    }
  }
  // Race states are read only while there are favorites, with the race list every 30 seconds.
  let listedRaces = [], raceStates = new Map();
  async function loadFavoriteStates(epoch, version2) {
    if (favorites.length === 0) { raceStates.clear(); preDrawMatches.clear(); return; }
    await Promise.all(listedRaces.map(async race => {
      const id = race.sessionId, isCurrent = refresh.track(id, epoch);
      try {
        const response = await fetch(`/api/sessions/${encodeURIComponent(id)}/state${version2 ? '?api=2' : ''}`, fetchOptions(isCurrent.signal));
        if (!isCurrent()) return;
        if (version2 && !supportsV2(response)) { clearPreDrawMatches(); return; }
        if (!response.ok) throw Error('State read failed');
        const value = await response.json();
        if (!isCurrent()) return;
        if (version2 && value.generation != null) {
          const previous = raceVersions.get(id);
          if (previous?.generation === value.generation && previous.revision > value.revision) return;
          raceVersions.set(id, {generation: value.generation, revision: value.revision});
        }
        raceStates.set(id, version2 ? value.status === 'Live' ? value.state : null : value?.runs ? value : null);
        if (version2 && value.status === 'PreDraw' && value.preDraw?.entriesPublished) {
          const match = {entries: value.preDraw.entries, expires: Date.now() + 60000};
          preDrawMatches.set(id, match);
          setTimeout(() => {
            if (preDrawMatches.get(id) !== match) return;
            preDrawMatches.delete(id);
            showFavorites();
          }, 60000);
        } else {
          refresh.invalidate(id);
          preDrawMatches.delete(id);
        }
      } catch {
        if (!isCurrent()) return;
        refresh.invalidate(id);
        raceStates.delete(id);
        preDrawMatches.delete(id);
      }
      showFavorites();
    }));
  }
  const outcome = r => r.status === 'Finished' ? time(r.hundredths) : ({Ready:'to start', OnCourse:'on course', Review:'checking'})[r.status] || r.status;
  function showFavorites(focusIndex) {
    get('favorites').hidden = favorites.length === 0;
    get('favoriteList').replaceChildren(...favorites.map(f => {
      const li = element('li'), who = element('div', 'who'), remove = element('button', 'star', '★');
      remove.type = 'button'; remove.title = 'Remove from favorites'; remove.setAttribute('aria-pressed', 'true');
      remove.setAttribute('aria-label', `Remove ${f.lastName} ${f.firstName} from favorites`);
      remove.onclick = () => {
        const index = favorites.findIndex(x => x.code === f.code && x.lastName === f.lastName && x.firstName === f.firstName);
        saveFavorites(favorites.filter((_, i) => i !== index)); showFavorites(index);
      };
      who.append(remove, personName(f));
      const details = [f.nation, f.club].filter(Boolean).join(' · ');
      if (details) who.append(element('span', 'muted', details));
      const entries = listedRaces.map(race => {
        const match = preDrawMatches.get(race.sessionId);
        const preDrawCount = livePreDrawFavoriteCount(match, f, Date.now());
        return {race, preDrawCount, result: liveFavoriteResults(raceStates.get(race.sessionId), f)};
      }).filter(e => e.preDrawCount || e.result);
      const races = element('ul', 'entries');
      races.replaceChildren(...entries.map(({race, result, preDrawCount}) => {
        const entry = element('li'), a = element('a', '', race.name);
        a.href = `/r/${encodeURIComponent(race.sessionId)}`;
        if (preDrawCount) {
          const notice = preDrawCount > 1 ? `Entered (${preDrawCount} entries share this name), start list not drawn yet`
            : 'Entered, start list not drawn yet';
          entry.append(a, element('span', 'muted', notice));
          return entry;
        }
        const runs = result.runs.map(r => `Run ${r.number} ${outcome(r)}${r.status === 'Finished' && r.rank ? ` #${r.rank}` : ''}`);
        if (result.total) runs.push(`Total ${time(result.total.hundredths)}${result.total.rank ? ` #${result.total.rank}` : ''}`);
        entry.append(a, element('span', 'muted', [race.date, race.discipline, `Bib ${result.competitor.bib}`].filter(Boolean).join(' · ')),
          element('span', 'runs', runs.join(' · ') || 'No runs yet'));
        return entry;
      }));
      li.append(who, entries.length ? races : element('p', 'note', 'Not in a race published here right now.'));
      return li;
    }));
    // After a removal, focus stays in the list: on the next favorite, or the previous one at the end.
    if (focusIndex != null) { const stars = get('favoriteList').querySelectorAll('button.star'); stars[Math.min(focusIndex, stars.length - 1)]?.focus(); }
  }
  // One element with optional class and text.
  const element = (tag, className, text) => { const e = document.createElement(tag); if (className) e.className = className; if (text != null) e.textContent = text; return e; };
  let documentRequest;
  // Shared documents have their own view, chosen with a Documents button beside the Run buttons (Entries before the draw).
  let documentCount = 0, documentsShown = false;
  function documentsView() {
    const shown = documentsShown && documentCount > 0;
    document.body.classList.toggle('documents-view', shown);
    get('documents').hidden = !shown;
  }
  function viewButton(label, pressed, onclick, documents) {
    const b = element('button', '', label);
    b.setAttribute('aria-pressed', pressed);
    if (documents) b.dataset.documents = '';
    b.onclick = onclick;
    get('runs').append(b);
  }
  function documentsButton() {
    if (documentCount > 0) viewButton('Documents', documentsShown, () => { documentsShown = true; render(state); }, true);
  }
  function hideDocuments() {
    documentRequest?.abort();
    documentCount = 0; documentsShown = false;
    get('runs').querySelector('[data-documents]')?.remove();
    documentsView();
  }
  async function refreshDocuments() {
    documentRequest?.abort();
    const request = documentRequest = new AbortController();
    try {
      const base = `/api/sessions/${encodeURIComponent(id)}/documents`;
      const response = await fetch(base, {cache:'no-store', signal:request.signal});
      if (!response.ok && response.status !== 404) return;
      const {documents} = response.ok ? await response.json() : {documents:[]};
      if (request.signal.aborted || ended) return;
      get('documentList').replaceChildren(...documents.map(d => {
        const row = element('li'), link = element('a', '', d.title);
        link.href = `${base}/${encodeURIComponent(d.id)}`;
        link.target = '_blank'; link.rel = 'noopener';
        const bytes = d.bytes;
        const size = bytes < 1024 ? `${bytes} B` : bytes < 1048576 ? `${(bytes / 1024).toFixed(1)} KiB` : `${(bytes / 1048576).toFixed(1)} MiB`;
        const details = element('span', 'muted', size);
        if (d.updatedAt) {
          const updated = element('time', '', new Date(d.updatedAt).toLocaleString());
          updated.dateTime = d.updatedAt;
          details.append(' · ', updated);
        }
        row.append(link, details);
        return row;
      }));
      documentCount = documents.length;
      if (documentCount === 0) documentsShown = false;
      render(state);
    } catch { /* The next subscription or change will refresh the list. */ }
  }
  // The person name rule of OpenSkiTime: surname in bold capitals, then the first name ("KORPI Sofia").
  const personName = p => { const e = element('span', 'person'); e.append(element('span', 'last', (p.lastName || '').toLocaleUpperCase()), ' ', p.firstName || ''); return e; };
  // Flags are Unicode regional-indicator pairs. Where the platform draws them as two letters (Windows desktops), the page
  // draws them with the bundled Twemoji Country Flags font instead: a drawn flag has coloured pixels, letters do not.
  const nativeFlags = (() => {
    try {
      const canvas = document.createElement('canvas'); canvas.width = canvas.height = 20;
      const context = canvas.getContext('2d', {willReadFrequently: true}); context.textBaseline = 'top';
      context.font = '16px "Apple Color Emoji", "Segoe UI Emoji", "Noto Color Emoji", sans-serif';
      context.fillText(liveNation('FIN').flag, 0, 0);
      const pixels = context.getImageData(0, 0, 20, 20).data;
      for (let i = 0; i < pixels.length; i += 4) if (pixels[i + 3] > 0 && (pixels[i] !== pixels[i + 1] || pixels[i + 1] !== pixels[i + 2])) return true;
      return false;
    } catch { return true; }
  })();
  if (!nativeFlags) document.documentElement.classList.add('flag-font');
  // A nation as flag and code; the full name is the tooltip where it is used.
  const nation = code => {
    const n = liveNation(code), part = document.createDocumentFragment();
    if (n.flag) { const flag = element('span', 'flag', n.flag); flag.setAttribute('aria-hidden', 'true'); part.append(flag); }
    part.append(element('span', 'code', n.code)); return part;
  };
  // Small pictograms of the banner rows: the start gate, a skier on course and the finish flag.
  const svg = '<svg viewBox="0 0 24 24" width="20" height="20" aria-hidden="true" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round">';
  const icons = {
    next: svg + '<path d="M6 7v14M3 21h6"/><circle cx="6" cy="12" r="1.6" fill="currentColor"/><path d="M7.5 12h13" stroke-width="2.6"/></svg>',
    oncourse: svg + '<circle cx="16" cy="4" r="2" fill="currentColor" stroke="none"/><path d="M14 8l-5 3 4 3-2 5M9 11l-3-2M14 8l3 4"/><path d="M3 18l18 4"/></svg>',
    finish: svg + '<path d="M5 22V3"/><path d="M5 4h14v9H5" stroke-width="1.5"/><path d="M5 4h3.5v3H5zM12 4h3.5v3H12zM8.5 7H12v3H8.5zM15.5 7H19v3h-3.5zM5 10h3.5v3H5zM12 10h3.5v3H12z" fill="currentColor" stroke="none"/></svg>'
  };
  // One banner row: pictogram, bib, name, nation (two lines), time and rank, in a grid shared by all rows.
  const bannerRow = (kind, label, bib, name, code, time, rank) => {
    const li = element('li', kind), icon = element('span', 'icon'), place = element('span', 'nation'), clock = element('span', 'time');
    icon.innerHTML = icons[kind];
    if (code) { place.title = liveNation(code).name; fill(place, [...nation(code).childNodes]); }
    fill(clock, time);
    const who = element('span', 'who'); fill(who, name);
    li.append(icon, element('span', 'sr', label + ': '), element('span', 'bib', bib), who, place, clock, element('span', 'rank', rank));
    return li;
  };
  // Phones get two-line cells (name over club, Run 1 over Run 2, total over difference) instead of a wide table.
  const narrow = matchMedia('(max-width: 640px)');
  narrow.addEventListener?.('change', () => { if (state) render(state); });
  // A cell value is text, a node, {text, className} or a running time {started}; a stacked cell has one value per line.
  const put = (parent, value) => {
    if (value instanceof Node) parent.append(value);
    else if (value && value.seen != null) {
      const origin = liveClockOrigin(value.started, value.seen), clock = element('span', 'clock', liveRunningTime(origin, Date.now()));
      clock.dataset.origin = origin; parent.append(clock);
    }
    else if (value && value.text != null) parent.append(element('span', value.className, value.text));
    else parent.append(String(value));
  };
  const fill = (cell, value) => {
    if (!Array.isArray(value)) { put(cell, value); return; }
    cell.classList.add('stack'); value.forEach(line => { const span = element('span', 'line'); put(span, line); cell.append(span); });
  };
  // A favorite star or a statistics group keeps keyboard focus when it is redrawn.
  const focusKey = () => { const e = document.activeElement; return e?.dataset?.focusKey ?? null; };
  const restoreFocus = key => { if (key && document.activeElement?.dataset?.focusKey !== key) document.querySelector(`[data-focus-key="${CSS.escape(key)}"]`)?.focus({preventScroll: true}); };
  // A star button for a racer, in its own first column of the results.
  const star = c => {
    const on = isFavorite(c), b = element('button', 'star', on ? '★' : '☆');
    b.type = 'button'; b.dataset.bib = c.bib; b.dataset.focusKey = `star:${c.bib}`; b.setAttribute('aria-pressed', on);
    b.setAttribute('aria-label', `Favorite ${c.lastName} ${c.firstName}`); b.title = on ? 'Remove from favorites' : 'Add to favorites';
    return b;
  };
  // The filter chips beside the search, each removable; with several, one more removes them all.
  const chipLabel = c => c.kind === 'text' ? `“${c.value}”` : c.kind === 'club' ? `Club: ${c.value}` : `Nation: ${liveNation(c.value).name}`;
  function filterBar() {
    get('favoritesOnly').setAttribute('aria-pressed', filter.favorites);
    get('addFilter').hidden = !liveSearchText(get('search').value);
    const chips = filter.chips.map((c, i) => {
      const chip = element('button', 'chip', `${chipLabel(c)} ✕`);
      chip.type = 'button'; chip.dataset.kind = c.kind; chip.dataset.value = c.value; chip.setAttribute('aria-label', `Remove filter ${chipLabel(c)}`);
      chip.onclick = () => {
        filter.chips = filter.chips.filter(x => x !== c); render(state);
        // Focus moves to the next chip, or the search when none is left.
        const rest = get('chips').querySelectorAll('.chip[data-value]');
        (rest[Math.min(i, rest.length - 1)] || get('search')).focus({preventScroll: true});
      };
      return chip;
    });
    if (filter.chips.length > 1) {
      const clear = element('button', 'chip clear', 'Clear all'); clear.type = 'button';
      clear.onclick = () => { filter.chips = []; render(state); get('search').focus({preventScroll: true}); };
      chips.push(clear);
    }
    get('chips').replaceChildren(...chips);
  }
  // The typed search becomes a filter chip (Enter or + Filter) and the search field is free for the next one.
  function addSearch() {
    if (!liveSearchText(get('search').value)) return;
    filter.chips = liveFilterToggle(filter.chips.filter(c => !(c.kind === 'text' && c.value === liveSearchText(get('search').value))), 'text', get('search').value);
    get('search').value = filter.text = ''; render(state); get('search').focus({preventScroll: true});
  }
  // Selecting a club or nation in the statistics adds it as a filter (selecting it again removes it) and brings the
  // results into view.
  function pick(kind, key) {
    filter.chips = liveFilterToggle(filter.chips, kind, key); render(state);
    const chip = [...get('chips').querySelectorAll('.chip')].find(c => c.dataset.kind === kind && c.dataset.value === key);
    if (chip) {
      get('filters').scrollIntoView({block: 'start', behavior: matchMedia('(prefers-reduced-motion: reduce)').matches ? 'auto' : 'smooth'});
      chip.focus({preventScroll: true});
    }
  }
  function renderEntries() {
    const list = get('preDrawEntries');
    const focused = focusKey();
    const entries = livePreDrawEntries(preDraw, entriesHidden);
    const shown = entries.filter(entry => liveFilterMatch(entry, filter, isFavorite(entry)));
    list.replaceChildren(...shown.map(entry => {
      const row = element('li'), button = star(entry);
      button.removeAttribute('data-bib');
      button.dataset.focusKey = `star:entry:${entry.id}`;
      button.onclick = () => { saveFavorites(liveFavoritesToggle(favorites, entry)); renderEntries(); };
      row.append(button, personName(entry));
      if (entry.nation) {
        const country = element('span', 'nation');
        country.title = liveNation(entry.nation).name;
        country.append(nation(entry.nation));
        row.append(country);
      }
      if (entry.club) row.append(element('span', 'muted', entry.club));
      return row;
    }));
    list.hidden = shown.length === 0;
    if (preDraw) {
      get('matches').textContent = entries.length && liveFilterActive(filter) ? `${shown.length} of ${entries.length} entries` : '';
    }
    restoreFocus(focused);
  }
  function render(next) {
    renderEntries();
    get('head').closest('.table').hidden = !!preDraw;
    get('splitMode').hidden = !next;
    state = next;
    const focused = focusKey();
    get('results').replaceChildren(); get('runs').replaceChildren();
    get('filters').hidden = !next && !preDraw?.entriesPublished;
    const announcements = (preDraw ?? next)?.announcements ?? [];
    const announcementList = get('announcements');
    // Keep the live region stable while timing rows change.
    if (announcementList.children.length !== announcements.length
        || announcements.some((a, i) => announcementList.children[i]?.textContent !== a.text)) {
      announcementList.replaceChildren(...announcements.map(a => element('li', '', a.text)));
    }
    announcementList.hidden = announcements.length === 0;
    if (preDraw) {
      liveRadio.update(id, null);
      const competition = preDraw.competition;
      get('name').textContent = competition.name;
      title(competition.name);
      get('metadata').textContent = [competition.place, competition.discipline, competition.date].filter(Boolean).join(' · ');
      const notices = ['Start list not drawn yet'];
      if (preDraw.paused) notices.push('Publishing stopped');
      if (!preDraw.entriesPublished) notices.push('The organizer has not published the entry list.');
      get('course').textContent = notices.join(' · ');
      filterBar();
      get('course').hidden = false;
      get('track').replaceChildren();
      get('forerunners').hidden = get('summary').hidden = true;
      get('updated').textContent = '';
      if (documentCount > 0) viewButton('Entries', !documentsShown, () => { documentsShown = false; render(state); });
      documentsButton();
      documentsView();
      return;
    }
    if (!next) { documentsShown = false; documentsView(); liveRadio.update(id, null); get('name').textContent = 'Live timing unavailable'; get('metadata').textContent = ''; get('course').textContent = ended ? 'Session ended' : preDrawDisconnected ? 'Connection lost' : 'Awaiting publisher'; get('course').hidden = false; get('track').replaceChildren(); get('forerunners').hidden = true; get('summary').hidden = true; get('updated').textContent = ''; title(); return; }
    get('name').textContent = next.competition.name; title(next.competition.name);
    get('metadata').textContent = `${next.competition.place} · ${next.competition.discipline} · ${next.competition.date}`;
    // A viewer may look at another run; when the race moves on to a new current run, every viewer follows it.
    if (next.currentRun !== followedRun || !next.runs.some(r => r.number === selectedRun)) { selectedRun = followedRun = next.currentRun; }
    next.runs.forEach(r => viewButton(`Run ${r.number}`, !documentsShown && r.number === selectedRun, () => { selectedRun = r.number; documentsShown = false; render(state); }));
    documentsButton();
    documentsView();
    const run = next.runs.find(r => r.number === selectedRun);
    const competitor = bib => next.competitors.find(c => c.bib === bib);
    // A race with racers of one nation only shows no nation anywhere.
    const nationsShown = new Set(next.competitors.map(c => (c.nation || '').trim().toUpperCase()).filter(Boolean)).size > 1;
    const nationOf = c => nationsShown ? c.nation : '';
    // Everyone on course of the current run in start order, each with a running time. Forerunners are listed first with
    // an F and never get a time.
    const current = next.runs.find(r => r.number === next.currentRun);
    // When this viewer first saw each racer on course; it decides the running time's origin (see liveClockOrigin).
    const seenNow = Date.now(), courseKeys = new Set();
    const seen = (runNumber, bib) => { const key = `${runNumber}:${bib}`; courseKeys.add(key); if (!seenOnCourse.has(key)) seenOnCourse.set(key, seenNow); return seenOnCourse.get(key); };
    next.runs.forEach(r => r.results.filter(x => x.status === 'OnCourse').forEach(x => seen(r.number, x.bib)));
    for (const key of [...seenOnCourse.keys()]) if (!courseKeys.has(key)) seenOnCourse.delete(key);
    // In course order from the top: the racer who started last is highest, the first one (forerunners before racers)
    // is nearest the finish.
    // Forerunners belong to the time before the race: once the first racer of a run has started they are no longer shown
    // (also one left "on course" because its finish was never taken). A DNS or NPS marked ahead of time is no start.
    const racersStarted = r => r.results.some(x => x.startedAt || ['OnCourse', 'Finished', 'DNF', 'DSQ', 'Review'].includes(x.status));
    const onCourse = (racersStarted(current) ? [] : current.forerunners || []).filter(f => f.status === 'OnCourse').map(f => ({bib: `F ${f.letter}`, name: personName(f), nation: nationOf(f), forerunner: true}))
      .concat(current.results.filter(r => r.status === 'OnCourse').sort((a, b) => (Date.parse(a.startedAt) || 0) - (Date.parse(b.startedAt) || 0))
        .map(r => { const c = competitor(r.bib); return {bib: String(r.bib), name: personName(c), nation: nationOf(c), clock: {started: r.startedAt, seen: seen(current.number, r.bib)}}; }))
      .reverse();
    // Once every starter of the current run is finished or classified, the banner says so; a stopped or stale publisher too.
    const complete = current.startOrder.length > 0 && current.startOrder.every(bib => { const r = current.results.find(x => x.bib === bib); return r && !['Ready', 'OnCourse', 'Review'].includes(r.status); });
    const notice = stale ? 'Waiting for publisher · Last state retained' : next.paused ? 'Publishing stopped · Last state retained' : complete ? `Run ${next.currentRun} complete` : '';
    get('course').textContent = notice; get('course').hidden = !notice;
  // The latest finisher of the current run (or the latest DNF/DSQ) stays visible even when the time ranks low; it is
    // highlighted for ten seconds when it changes.
    const last = liveLatestFinish(current.results, ['Finished', 'DNF', 'DSQ']), totalRanked = current.number > 1 && last?.totalHundredths != null;
    const key = last ? `${current.number}:${last.bib}:${last.status}:${last.hundredths}` : '';
    if (latestKey !== null && key && key !== latestKey) {
      flashUntil = Date.now() + flashMs; clearTimeout(flashTimer);
      // Redraw when the highlight ends; the redraw decides from the time, so a later update cannot keep it on.
      flashTimer = setTimeout(() => { if (state) render(state); }, flashMs + 50);
    }
    latestKey = key;
    const flashing = !!last && Date.now() < flashUntil;
    // The banner follows the course from top to bottom: the racer after next, the next racer in the start gate (just
    // above the course), everyone on course and the latest finisher.
    const banner = [];
    if (!stale && !next.paused) {
      for (const bib of complete ? [] : liveNextStarters(current, 2).reverse()) { const c = competitor(bib); banner.push(bannerRow('next', 'Next', String(bib), personName(c), nationOf(c), '', '')); }
      for (const x of onCourse) banner.push(bannerRow('oncourse', 'On course', x.bib, x.name, x.nation, x.forerunner ? {text: 'forerunner', className: 'muted'} : x.clock, ''));
    }
    if (last) {
      const c = competitor(last.bib), place = totalRanked ? last.totalRank : last.rank, finished = last.status === 'Finished';
      const finish = bannerRow('finish', 'Last finish', String(last.bib), personName(c), nationOf(c),
        !finished ? last.status : totalRanked ? [time(last.hundredths), {text: `Total ${time(last.totalHundredths)}`, className: 'muted'}] : time(last.hundredths),
        finished && place ? `#${place}` : '');
      finish.id = 'latest'; finish.classList.toggle('out', !finished); finish.classList.toggle('flash', flashing);
      banner.push(finish);
    }
    get('track').replaceChildren(...banner);
    // Forerunners of the shown run: where each one is (at start, on course, finished), never a time.
    const forerunnerState = s => ({Ready:'at start', OnCourse:'on course', Finished:'finished', DNS:'DNS', DNF:'DNF', Review:'checking'})[s] || s;
    const shownRunners = racersStarted(run) ? [] : run.forerunners || [];
    get('forerunners').hidden = shownRunners.length === 0;
    get('forerunners').replaceChildren(...(shownRunners.length === 0 ? [] : ['Forerunners · ', ...shownRunners.flatMap((f, i) =>
      [...(i ? [' · '] : []), `${f.letter} `, personName(f), `: ${forerunnerState(f.status)}`])]));
    get('updated').textContent = `Run ${selectedRun} · ${new Date(next.updatedAt).toLocaleTimeString()}`;
    // Split columns appear only when this run has at least one intermediate time; the viewer picks intermediate or sector times.
    const splits = liveSplitCount(run.results);
    get('splitMode').hidden = splits === 0;
    get('splitMode').querySelectorAll('button').forEach(b => b.setAttribute('aria-pressed', b.dataset.mode === splitMode));
    // From Run 2 on, each earlier run's time and the combined time have their own columns, and standings use the combined
    // time. A publisher without totals keeps the run standings.
    const earlier = next.runs.filter(r => r.number < run.number).map(r => r.number).sort((a, b) => a - b);
    const later = run.number > 1, totals = later && run.results.some(r => r.totalHundredths != null);
    const rank = r => totals ? r.totalRank : r.rank, gap = r => totals ? r.totalDifference : r.difference;
    // Every time but the one the Rank column ranks shows its rank at that point in brackets: a run time its published run
    // rank, an intermediate or sector time its rank among this run's times there (computed here).
    const ranked = (text, place) => {
      if (place == null) return text;
      const part = document.createDocumentFragment(); part.append(text, ' ', element('span', place === 1 ? 'pos best' : 'pos', `(${place})`)); return part;
    };
    // No status column: the run's time column says DNS, DNF, DSQ or NPS, and a racer on course has the running time.
    const runTime = r => r.status === 'Finished' ? ranked(time(r.hundredths), totals ? r.rank : null) : r.status === 'OnCourse' ? {started: r.startedAt, seen: seen(run.number, r.bib)}
      : r.status === 'Ready' ? '—' : r.status;
    // An earlier run shows its time and run rank, or its status when the racer did not finish it.
    const earlierRun = x => !x ? '—' : x.status === 'Finished' ? ranked(time(x.hundredths), x.rank) : ['Ready', 'OnCourse'].includes(x.status) ? '—' : x.status;
    // Seconds only ("+1.23"); minutes only from one minute on ("+1:02.34").
    const difference = r => gap(r) == null ? '—' : '+' + (gap(r) >= 6000 ? time(gap(r)) : `${Math.floor(gap(r) / 100)}.${String(gap(r) % 100).padStart(2, '0')}`);
    // Places gained or lost since the previous run's standings (+/−, the FIS "Pr"), once the racer has finished this run:
    // from the provisional standing, which counts those ahead after the previous run who are still to come as ahead.
    const placesTitle = `Places gained or lost since Run ${run.number - 1}`;
    const provisional = totals ? liveProvisionalRanks(next, run.number) : new Map();
    const placesGained = x => {
      const now = provisional.get(x.r.bib), change = livePositionChange(now?.previous, now?.rank);
      if (change == null) return '';
      const e = element('span', change > 0 ? 'pr up' : change < 0 ? 'pr down' : 'pr same', String(change));
      e.title = (change === 0 ? `Same place as after Run ${run.number - 1}` : `${Math.abs(change)} ${Math.abs(change) === 1 ? 'place' : 'places'} ${change > 0 ? 'up' : 'down'} since Run ${run.number - 1}`)
        + (now.pending ? ` · provisional: ${now.pending} ${now.pending === 1 ? 'racer' : 'racers'} ahead after Run ${run.number - 1} still to come` : '');
      return e;
    };
    const nations = nationsShown, clubs = next.competitors.some(c => c.club);
    const splitHeads = liveSplitHeaders(splits, splitMode), compact = narrow.matches;
    const splitTable = new Map(run.results.map(r => [r.bib, liveSplitValues(r, splits, splitMode)]));
    const splitRanks = splitHeads.map((_, i) => { const values = run.results.map(r => splitTable.get(r.bib)[i]), ranks = liveTimeRanks(values); return new Map(run.results.map((r, j) => [r.bib, ranks[j]])); });
    const splitValues = x => (splitTable.get(x.r.bib) || liveSplitValues(x.r, splits, splitMode)).map((v, i) => v == null ? time(v) : ranked(time(v), splitRanks[i].get(x.r.bib)));
    // Each column: its heading (one entry per line of a stacked cell) and the value of a row {r: result, c: competitor,
    // before: earlier runs}. The last column ("result") leads with the time that decides the standings.
    const favoriteColumn = {head: element('span', 'sr', 'Favorite'), className: 'fav', value: x => star(x.c)};
    const columns = compact ? [
      favoriteColumn,
      // Places gained sit under rank and bib, and the nation beside the club under the name, which leaves the width to the times.
      {head: ['Rank', 'Bib', ...(totals ? ['+/−'] : [])], headTitle: placesTitle, value: x => { const pr = totals ? placesGained(x) : ''; return [rank(x.r) || '—', {text: String(x.r.bib), className: 'muted'}, ...(pr ? [pr] : [])]; }},
      {head: ['Name', nations ? 'Nation · Club' : 'Club'], className: 'name', value: x => {
        const lines = [{text: (x.c.lastName || '').toLocaleUpperCase(), className: 'last'}, x.c.firstName], from = element('span', 'muted');
        if (nations && x.c.nation) { const n = element('span', 'nation'); n.title = liveNation(x.c.nation).name; n.append(nation(x.c.nation)); from.append(n); }
        if (x.c.club) from.append(from.childNodes.length ? ' · ' : '', x.c.club);
        return from.childNodes.length ? [...lines, from] : lines;
      }},
      ...(splits ? [{head: splitHeads.map(h => h.replace('Intermediate', 'Int.').replace('Sector', 'Sec.')), num: true, className: 'splits', value: splitValues}] : []),
      ...(later ? [{head: [...earlier.map(n => `Run ${n}`), `Run ${run.number}`], num: true, className: 'runs', value: x => [...x.before.map(b => earlierRun(b.result)), runTime(x.r)]},
        {head: ['Total', 'Difference'], num: true, className: 'result', value: x => [time(x.r.totalHundredths), difference(x.r)]}]
        : [{head: ['Time', 'Difference'], num: true, className: 'result', value: x => [runTime(x.r), difference(x.r)]}])
    ] : [
      favoriteColumn,
      {head: 'Rank', value: x => rank(x.r) || '—'}, {head: 'Bib', value: x => x.r.bib},
      {head: 'Competitor', className: 'name', value: x => personName(x.c)},
      ...(nations ? [{head: 'Nation', className: 'nation', value: x => nation(x.c.nation), title: x => liveNation(x.c.nation).name}] : []),
      ...(clubs ? [{head: 'Club', value: x => x.c.club || ''}] : []),
      ...earlier.map((n, i) => ({head: `Run ${n}`, num: true, value: x => earlierRun(x.before[i].result)})),
      ...splitHeads.map((head, i) => ({head, num: true, value: x => splitValues(x)[i]})),
      {head: later ? `Run ${run.number}` : 'Finish', num: true, value: x => runTime(x.r)},
      ...(later ? [{head: 'Total', num: true, value: x => time(x.r.totalHundredths)}] : []),
      ...(totals ? [{head: '+/−', headTitle: placesTitle, num: true, className: 'gain', value: placesGained}] : []),
      {head: 'Difference', num: true, value: x => difference(x.r)}
    ];
    get('head').replaceChildren(...columns.map(column => { const th = document.createElement('th'); if (column.num) th.className = 'num'; if (column.className === 'fav') th.classList.add('fav'); if (column.headTitle) th.title = column.headTitle; fill(th, column.head); return th; }));
    document.querySelector('.table').classList.toggle('compact', compact);
    const rows = liveResultOrder(run.startOrder.map(bib => run.results.find(r => r.bib === bib) || {bib, status:'Ready'}), run.startOrder, rank);
    // The filter hides rows only; ranks and differences stay those of the whole race.
    filterBar();
    const shown = rows.filter(r => { const c = competitor(r.bib); return liveFilterMatch(c, filter, isFavorite(c)); });
    get('matches').textContent = liveFilterActive(filter) ? `${shown.length} of ${rows.length} racers` : '';
    if (shown.length === 0 && rows.length > 0) {
      const tr = document.createElement('tr'), td = element('td', 'none', 'No racers match the filter.');
      td.colSpan = columns.length; tr.append(td); get('results').append(tr);
    }
    // With classes the results are listed class by class, the active class first: the class of the latest finisher, else of
    // the racer on course or the next to start.
    const hasClasses = next.competitors.some(c => c.category);
    const onCourseBibs = run.results.filter(r => r.status === 'OnCourse').sort((a, b) => (Date.parse(a.startedAt) || 0) - (Date.parse(b.startedAt) || 0));
    const activeRacer = liveLatestFinish(run.results, ['Finished', 'DNF', 'DSQ'])?.bib ?? onCourseBibs[0]?.bib ?? liveNextStarters(run, 1)[0];
    const groups = hasClasses ? liveClassGroups(shown, bib => competitor(bib)?.category, run.startOrder, activeRacer) : [{name: '', rows: shown}];
    groups.forEach(group => {
    if (hasClasses) {
      const header = document.createElement('tr'), cell = element('td', 'classname');
      header.className = 'group'; cell.colSpan = columns.length; cell.append(element('span', 'name', group.name || 'Other'), element('span', 'count', `${group.rows.length}`));
      header.append(cell); get('results').append(header);
    }
    group.rows.forEach(r => {
      const x = {r, c: competitor(r.bib), before: liveEarlierRuns(next, run.number, r.bib)}, tr = document.createElement('tr');
      tr.dataset.bib = r.bib; tr.className = r.status.toLowerCase(); tr.classList.toggle('favorite', isFavorite(x.c));
      if (flashing && run.number === current.number && r.bib === last.bib) tr.classList.add('flash');
      columns.forEach(column => {
        const td = document.createElement('td'); if (column.num) td.classList.add('num'); if (column.className) td.classList.add(column.className);
        if (column.title) td.title = column.title(x);
        fill(td, column.value(x)); tr.append(td);
      });
      get('results').append(tr);
    });
    });
    summary(next, nationsShown);
    restoreFocus(focused);
  }
  // Race statistics under the results: racers, each run's outcome, and racers per nation and club, opened on demand. The
  // details elements stay in the page, so a list a viewer opened stays open across updates.
  function summary(next, nationsShown) {
    const count = (value, one, many) => `${value} ${value === 1 ? one : many}`;
    get('summary').hidden = next.competitors.length === 0;
    const nations = nationsShown ? liveGroupCounts(next.competitors, 'nation').filter(g => g.key) : [], clubs = liveGroupCounts(next.competitors, 'club').filter(g => g.key);
    get('totals').textContent = [count(next.competitors.length, 'racer', 'racers'), nations.length ? count(nations.length, 'nation', 'nations') : '',
      clubs.length ? count(clubs.length, 'club', 'clubs') : ''].filter(Boolean).join(' · ');
    get('runCounts').replaceChildren(...next.runs.slice().sort((a, b) => a.number - b.number).map(r => {
      const c = liveRunCounts(r), li = document.createElement('li');
      li.append(element('strong', '', `Run ${r.number}`), ' ' + [count(c.racers, 'starter', 'starters'), `${c.finished} finished`,
        `${c.DNS} DNS`, `${c.DNF} DNF`, `${c.DSQ} DSQ`, ...(c.NPS ? [`${c.NPS} NPS`] : []), ...(c.onCourse ? [`${c.onCourse} on course`] : []),
        ...(c.review ? [`${c.review} checking`] : []), ...(c.waiting ? [`${c.waiting} to start`] : [])].join(' · '));
      return li;
    }));
    get('byNation').hidden = nations.length === 0; get('byClub').hidden = clubs.length === 0;
    // Each group is a button that filters the results by it.
    const group = (kind, key, label, count) => {
      const li = document.createElement('li'), b = element('button', 'pick'), value = kind === 'nation' ? key.toUpperCase() : key;
      b.type = 'button'; b.dataset.focusKey = `${kind}:${value}`; b.setAttribute('aria-pressed', filter.chips.some(c => c.kind === kind && c.value === value));
      b.append(label, element('span', 'count', String(count))); b.onclick = () => pick(kind, value);
      li.append(b); return li;
    };
    get('nations').replaceChildren(...nations.map(g => {
      const name = element('span', 'group'); name.append(nation(g.key), ' ' + liveNation(g.key).name);
      return group('nation', g.key, name, g.count);
    }));
    get('clubs').replaceChildren(...clubs.map(g => group('club', g.key, element('span', 'group', g.key), g.count)));
  }
  // How many viewers watch this race now, this one included, as counted by the server; hidden while not connected.
  const viewers = count => { const e = get('viewers'); e.hidden = !(count > 0); e.textContent = count > 0 ? `${count} watching live` : ''; };
  function schedule() {
    connection('Reconnecting'); clearTimeout(retry); waiting = true;
    // Exponential backoff with jitter spreads every viewer's reconnect after a service restart.
    retry = setTimeout(connect, Math.min(15000, 1000 * 2 ** attempt++) * (0.5 + Math.random() / 2));
  }
  function drop(closing) {
    if (socket !== closing) return; // Late events from an abandoned socket never start a second connection.
    socket = null; clearInterval(closing.keepAlive);
    if (preDraw) {
      preDrawDisconnected = true;
      preDraw = null;
      render(null);
    }
    entriesHidden = false;
    pendingResync = null;
    // Without a connection there are no corrections or deletions: the radio stops until a fresh announcement arrives.
    liveRadio.update(id, null); viewers(0);
    closing.onopen = closing.onmessage = closing.onclose = closing.onerror = null;
    try { closing.close(); } catch { /* Already closed. */ }
    schedule();
  }
  const send = (current, message) => current.send(JSON.stringify(message) + '\u001e');
  // One synchronization step on the current connection: draw again when the shown state or its status changed, and ask for
  // the complete state after a random 0.5–5 s (at least 3 s after the previous request) when a gap was found, so that a
  // server-side fault never makes every viewer ask at once.
  function apply(current, step) {
    if (socket !== current) return;
    sync = step.sync;
    if (step.show) { preDrawDisconnected = false; preDraw = null; entriesHidden = false; stale = sync.phase === 'awaiting' && !!sync.state; ended = sync.phase === 'deleted'; render(ended ? null : sync.state); }
    if (ended || stale) hideDocuments();
    if (step.resync) {
      const delay = Math.max(500 + Math.random() * 4500, lastResync + 3000 - Date.now());
      setTimeout(() => {
        if (socket !== current || sync.connection !== current || sync.resyncSince == null) return;
        lastResync = Date.now();
        pendingResync = {id: 'resync-' + ++resyncId, receivedSync: false};
        send(current, {type: 1, target: 'Resync', arguments: [], invocationId: pendingResync.id});
      }, delay);
    }
  }
  async function connect() {
    clearTimeout(retry); waiting = false;
    try {
      connection('Connecting');
      const response = await fetch('/live/negotiate?negotiateVersion=1', {method:'POST'});
      if (!response.ok) throw Error('Negotiation failed');
      const info = await response.json(), url = new URL('/live', location.href);
      url.protocol = location.protocol === 'https:' ? 'wss:' : 'ws:'; url.searchParams.set('id', info.connectionToken);
      const current = socket = new WebSocket(url); let pending = '', handshaken = false, version = 2, heard = Date.now(), pinged = Date.now();
      current.onopen = () => current.send(JSON.stringify({protocol:'json',version:1}) + '\u001e');
      current.onmessage = event => {
        if (socket !== current) return;
        heard = Date.now(); pending += event.data; const messages = pending.split('\u001e'); pending = messages.pop();
        for (const raw of messages) {
          if (!raw) continue; const message = JSON.parse(raw);
          if (!handshaken) {
            if (message.error) { drop(current); return; }
            handshaken = true; attempt = 0; sync = liveSyncConnect(sync, current); connection('Live');
            send(current, {type: 1, target: 'WatchSync', arguments: [id, 2], invocationId: 'v2'});
          }
          else if (message.type === 1 && message.target === 'DocumentsChanged') refreshDocuments();
          else if (message.type === 1 && message.target === 'Radio') liveRadio.update(id, message.arguments[0]);
          else if (message.type === 1 && message.target === 'Viewers') viewers(message.arguments[0]);
          // Every (re)subscription gets the complete state or an explicit status; after a service restart the server is
          // empty until the publisher restores it, and the last results stay visible meanwhile.
          else if (message.type === 1 && message.target === 'Sync') {
            const full = message.arguments[0];
            if (pendingResync) pendingResync.receivedSync = true;
            if (version === 2 && full.status === 'PreDraw') {
              preDrawDisconnected = false;
              preDraw = full.preDraw;
              sync = {...sync, phase: 'preDraw', generation: full.generation, revision: full.revision, state: null,
                resyncSince: entriesHidden ? sync.resyncSince : null};
              render(null);
            } else apply(current, liveSyncFull(sync, current, full));
          }
          else if (message.type === 1 && message.target === 'Delta') apply(current, liveSyncDelta(sync, current, message.arguments[0], Date.now()));
          else if (message.type === 1 && message.target === 'Beacon') {
            const beacon = message.arguments[0];
            if (sync.phase === 'preDraw') {
              const step = livePreDrawBeacon(sync, beacon, entriesHidden, Date.now());
              if (step.hideEntries && !entriesHidden) { entriesHidden = true; renderEntries(); }
              apply(current, step);
            } else apply(current, liveSyncBeacon(sync, current, beacon, Date.now(), version));
          }
          else if (message.type === 3 && pendingResync && message.invocationId === pendingResync.id) {
            if (!message.error && pendingResync.receivedSync && preDraw) {
              entriesHidden = false;
              sync = {...sync, resyncSince: null};
              renderEntries();
            }
            pendingResync = null;
          }
          else if (message.type === 3 && message.invocationId === 'v2' && message.error) {
            version = 1;
            entriesHidden = false;
            preDrawDisconnected = false;
            if (preDraw) { preDraw = null; render(null); }
            sync = liveSyncConnect(sync, current);
            setTimeout(() => {
              if (socket === current) send(current, {type: 1, target: 'WatchSync', arguments: [id, liveSyncVersion], invocationId: '1'});
            }, 2000);
          }
          // An older server has no WatchSync: subscribe as earlier pages did and take its complete states.
          else if (message.type === 3 && message.invocationId === '1' && message.error) send(current, {type: 1, target: 'Watch', arguments: [id], invocationId: '2'});
          // Every successful subscription, the Live API v2 one included, then watches the session's documents.
          else if (message.type === 3 && ['v2', '1', '2'].includes(message.invocationId) && !message.error)
            send(current, {type: 1, target: 'WatchDocuments', arguments: [], invocationId: 'documents'});
          else if (message.type === 1 && message.target === 'State') apply(current, liveSyncLegacy(sync, current, message.arguments[0]));
          else if (message.type === 7) drop(current);
        }
      };
      current.onclose = current.onerror = () => drop(current);
      current.keepAlive = setInterval(() => {
        if (Date.now() - heard > serverTimeout) drop(current);
        else if (handshaken && Date.now() - pinged >= pingInterval) { pinged = Date.now(); current.send(JSON.stringify({type:6}) + '\u001e'); }
      }, 5000);
    } catch { socket = null; schedule(); }
  }
  addEventListener('offline', () => {
    if (id) { if (socket) drop(socket); }
    else { listRequest?.abort(); connection('Reconnecting'); clearPreDrawMatches(); }
  });
  // A returning network reconnects at once instead of waiting out the backoff.
  addEventListener('online', () => { if (id && waiting) { attempt = 0; connect(); } else if (!id) list(); });
  get('splitMode').querySelectorAll('button').forEach(b => b.onclick = () => {
    splitMode = b.dataset.mode;
    try { localStorage.setItem(splitModeKey, splitMode); } catch { /* Not remembered; the choice still applies now. */ }
    if (state) render(state);
  });
  get('search').addEventListener('input', () => { filter.text = get('search').value; if (preDraw || state) render(state); });
  get('search').addEventListener('keydown', event => { if (event.key === 'Enter') { event.preventDefault(); addSearch(); } });
  get('addFilter').onclick = addSearch;
  get('favoritesOnly').onclick = () => { filter.favorites = !filter.favorites; if (preDraw || state) render(state); };
  get('results').addEventListener('click', event => {
    const b = event.target.closest('button.star'), c = b && state?.competitors.find(x => x.bib === Number(b.dataset.bib));
    if (c) { saveFavorites(liveFavoritesToggle(favorites, c)); render(state); }
  });
  // Favorites changed in another tab of this browser apply here too.
  addEventListener('storage', event => {
    if (event.key !== favoritesKey && event.key !== null) return;
    favorites = loadFavorites();
    if (id) { if (preDraw) renderEntries(); else if (state) render(state); } else list();
  });
  // Running times on course (banner and results) tick between updates; only the clocks change, nothing else is redrawn.
  setInterval(() => { const now = Date.now(); document.querySelectorAll('.clock[data-origin]').forEach(e => { e.textContent = liveRunningTime(Number(e.dataset.origin), now); }); }, 100);
  if (id) { get('race').hidden = false; connect(); } else { get('list').hidden = false; list(); }
})();
