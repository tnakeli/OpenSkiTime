"""Real Chromium + WebSocket E2E. No Azure, device or personal data required.
Run: python tests/live-timing-browser-e2e.py --dotnet <dotnet.exe>
Requires: pip install playwright; python -m playwright install chromium.
"""
import argparse
import copy
import base64
import hashlib
import json
import os
import re
from pathlib import Path
import secrets
import socket
import struct
import subprocess
import time
import zlib
import datetime
import urllib.request
from playwright.sync_api import sync_playwright, expect

# The last release of the race page before viewer synchronization (live.js speaking only Watch and State).
LEGACY_PAGE = '89b5561'


def check_icons(page):
    """The page declares the favicon set with absolute paths, and every icon loads from the offline server."""
    expect(page.locator('head link[rel="icon"][href="/favicon.ico"][sizes="32x32"]')).to_have_count(1)
    expect(page.locator('head link[rel="icon"][href="/favicon.svg"][type="image/svg+xml"]')).to_have_count(1)
    expect(page.locator('head link[rel="apple-touch-icon"][href="/apple-touch-icon.png"]')).to_have_count(1)
    for href in page.eval_on_selector_all('head link[rel="icon"], head link[rel="apple-touch-icon"]', 'links => links.map(link => link.href)'):
        # A query string makes this a request of its own: Chromium fetches the page's favicon itself, and a routed fetch of
        # that same URL meanwhile fails with "Failed to fetch".
        status = page.evaluate('async url => (await fetch(url + "?e2e")).status', href)
        assert status == 200, f'{href} answered {status}'


def minimal_pdf():
    """A synthetic one-page PDF generated in code (no binary fixture): valid enough for the browser's built-in viewer."""
    content = b'0.8 g 20 20 160 160 re f'
    objects = [b'<</Type/Catalog/Pages 2 0 R>>', b'<</Type/Pages/Kids[3 0 R]/Count 1>>',
               b'<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]/Contents 4 0 R>>',
               b'<</Length %d>>\nstream\n' % len(content) + content + b'\nendstream']
    out, offsets = b'%PDF-1.4\n', []
    for number, body in enumerate(objects, 1):
        offsets.append(len(out))
        out += b'%d 0 obj\n' % number + body + b'\nendobj\n'
    xref = len(out)
    out += b'xref\n0 %d\n0000000000 65535 f \n' % (len(objects) + 1)
    out += b''.join(b'%010d 00000 n \n' % offset for offset in offsets)
    return out + b'trailer\n<</Size %d/Root 1 0 R>>\nstartxref\n%d\n%%%%EOF\n' % (len(objects) + 1, xref)


def gray_pixels(png, low=196, high=212):
    """Counts pixels with equal red, green and blue in [low, high] in an 8-bit RGB or RGBA PNG (stdlib only)."""
    position, data, width, height, channels = 8, b'', 0, 0, 0
    while position < len(png):
        length, kind = struct.unpack('>I4s', png[position:position + 8])
        chunk = png[position + 8:position + 8 + length]
        if kind == b'IHDR':
            width, height, depth, color, _, _, interlace = struct.unpack('>IIBBBBB', chunk)
            assert depth == 8 and color in (2, 6) and interlace == 0, 'unexpected screenshot format'
            channels = 3 if color == 2 else 4
        elif kind == b'IDAT':
            data += chunk
        position += length + 12
    raw, stride, count = zlib.decompress(data), width * channels, 0
    previous = bytearray(stride)
    for row in range(height):
        start = row * (stride + 1)
        filter_type, line = raw[start], bytearray(raw[start + 1:start + 1 + stride])
        for i in range(stride):
            left = line[i - channels] if i >= channels else 0
            up, corner = previous[i], previous[i - channels] if i >= channels else 0
            if filter_type == 1:
                line[i] = (line[i] + left) & 255
            elif filter_type == 2:
                line[i] = (line[i] + up) & 255
            elif filter_type == 3:
                line[i] = (line[i] + (left + up) // 2) & 255
            elif filter_type == 4:
                estimate = left + up - corner
                nearest = min((abs(estimate - left), left), (abs(estimate - up), up), (abs(estimate - corner), corner))[1]
                line[i] = (line[i] + nearest) & 255
        count += sum(1 for x in range(0, stride, channels) if low <= line[x] <= high and line[x] == line[x + 1] == line[x + 2])
        previous = line
    return count


def check_pdf(page, base, sid, token, request, require_viewer=True, browser_label='chromium'):
    """A document served by the live server carries its security headers and opens in the browser's PDF viewer.

    The headers are read by the browser itself. Where the browser has a built-in PDF viewer (navigator.pdfViewerEnabled; headless
    Chromium may have none), the document is also embedded: the restrictive Content-Security-Policy must not stop it from loading.
    Real browsers (Edge, Chrome, Firefox, Safari) are still a manual check; see the work order's human verification list.
    """
    collection = f'/api/sessions/{sid}/documents'
    selection = f'/api/sessions/{sid}/document-selection'
    updated = '2026-12-01T10:00:00+00:00'
    section = page.locator('#documents')
    link = section.locator('a')
    expect(section).to_be_hidden()

    def declare(pdf, title):
        document = hashlib.sha256(pdf).hexdigest()
        request('PUT', selection, {'documents': [{'id': document, 'title': title, 'fileName': 'start-list.pdf',
                'bytes': len(pdf), 'updatedAt': updated}], 'keepFileNames': ['start-list.pdf']}, token)
        return document

    def send(document, pdf):
        upload = urllib.request.Request(f'{base}{collection}/{document}', data=pdf, method='PUT',
                                        headers={'Content-Type': 'application/pdf', 'Authorization': 'Bearer ' + token})
        with urllib.request.urlopen(upload, timeout=10):
            pass

    pdf = minimal_pdf()
    document = declare(pdf, 'Synthetic start list')
    expect(section).to_be_hidden()
    send(document, pdf)
    # Documents have their own view: a Documents button beside the Run buttons opens it, and the race view stays meanwhile.
    documents_button = page.locator('#runs button', has_text='Documents')
    expect(documents_button).to_be_visible(timeout=10000)
    expect(documents_button).to_have_attribute('aria-pressed', 'false')
    expect(section).to_be_hidden()
    expect(page.locator('.table')).to_be_visible()
    documents_button.click()
    expect(section).to_be_visible()
    expect(documents_button).to_have_attribute('aria-pressed', 'true')
    expect(page.locator('.table')).to_be_hidden()
    expect(page.locator('#filters')).to_be_hidden()
    expect(page.locator('#runs button', has_text='Run 1')).to_have_attribute('aria-pressed', 'false')
    expect(link).to_have_text('Synthetic start list')
    expect(link).to_have_attribute('target', '_blank')
    expect(link).to_have_attribute('href', f'{collection}/{document}')
    expect(section.locator('time')).to_have_attribute('datetime', updated)
    expect(section.locator('.muted')).to_contain_text(f'{len(pdf)} B')
    url = f'/api/sessions/{sid}/documents/{document}'
    headers = page.evaluate("async url => { const r = await fetch(url); return { status: r.status, type: r.headers.get('content-type'), sniff: r.headers.get('x-content-type-options'), disposition: r.headers.get('content-disposition'), csp: r.headers.get('content-security-policy'), size: (await r.arrayBuffer()).byteLength }; }", url)
    assert headers['status'] == 200 and headers['type'] == 'application/pdf' and headers['sniff'] == 'nosniff', headers
    assert headers['disposition'] == 'inline; filename="start-list.pdf"' and headers['size'] == len(pdf), headers
    assert "default-src 'none'" in headers['csp'] and 'sandbox' not in headers['csp'] and "object-src 'none'" not in headers['csp'], headers
    viewer_checked = False
    if page.evaluate('navigator.pdfViewerEnabled'):
        # A dedicated page: the viewer's frames must not count as navigations of the race page, and its console errors and
        # Content-Security-Policy violations are collected separately.
        viewer = page.context.new_page()
        try:
            problems = []
            viewer.on('console', lambda message: problems.append(message.text) if message.type == 'error' else None)
            viewer.on('pageerror', lambda error: problems.append(str(error)))
            viewer.add_init_script("document.addEventListener('securitypolicyviolation', e => console.error('CSP violation: ' + e.violatedDirective + ' ' + e.blockedURI))")
            viewer.goto(f'{base}/health')
            viewer.evaluate("""url => new Promise(resolve => {
                const embed = document.createElement('embed'); embed.type = 'application/pdf'; embed.src = url; embed.width = 300; embed.height = 300;
                embed.addEventListener('load', () => resolve(true)); document.body.append(embed); setTimeout(() => resolve(false), 10000); })""", url)
            # The viewer renders the document in a frame of its own; an embed that only fired load without one did not open it.
            deadline = time.monotonic() + 10
            while len(viewer.frames) < 2 and time.monotonic() < deadline:
                viewer.wait_for_timeout(100)
            assert len(viewer.frames) >= 2, 'The built-in PDF viewer did not open the served document'
            viewer.wait_for_timeout(1000)
            assert not problems, f'The served document raised browser errors or Content-Security-Policy violations: {problems}'
            # The page must actually render: the synthetic page is a mid-gray square (0.8 g), which neither an error page nor an
            # empty viewer shows. The viewer's own frames cannot be inspected, so the embed is read back as pixels.
            rendered = 0
            for _ in range(50):
                rendered = gray_pixels(viewer.locator('embed').screenshot())
                if rendered > 1000:
                    break
                viewer.wait_for_timeout(200)
            assert rendered > 1000, f'The PDF viewer opened but did not render the synthetic page ({rendered} gray pixels)'
            viewer_checked = True
            print(f'PDF viewer check passed in {browser_label} (navigator.pdfViewerEnabled, {rendered} gray pixels rendered).')
        finally:
            viewer.close()
    elif require_viewer:
        raise AssertionError(f'{browser_label} has no built-in PDF viewer, so viewer compatibility cannot be checked; '
                             'use a browser configuration with one (the default launches Chromium with channel "chromium") or pass --allow-no-pdf-viewer.')
    else:
        print('SKIPPED: this browser has no built-in PDF viewer; the served PDF headers were checked, viewer compatibility was not.')
    unlisted = page.evaluate("async url => (await fetch(url.replace(/[0-9a-f]{64}$/, '0'.repeat(64)))).status", url)
    assert unlisted == 404, 'A document that is not listed must answer 404'
    page.set_viewport_size({'width': 390, 'height': 844})
    expect(section).to_be_visible()
    replacement = pdf + b'\n% Synthetic revision\n'
    replacement_id = declare(replacement, 'Synthetic revised start list')
    expect(link).to_have_attribute('href', f'{collection}/{document}')
    send(replacement_id, replacement)
    expect(link).to_have_text('Synthetic revised start list', timeout=10000)
    expect(link).to_have_attribute('href', f'{collection}/{replacement_id}')
    expect(link).to_have_attribute('target', '_blank')
    expect(section.locator('.muted')).to_contain_text(f'{len(replacement)} B')
    assert section.bounding_box()['width'] < 390
    # The Run button returns to the race view.
    page.locator('#runs button', has_text='Run 1').click()
    expect(section).to_be_hidden()
    expect(page.locator('.table')).to_be_visible()
    expect(page.locator('#runs button', has_text='Run 1')).to_have_attribute('aria-pressed', 'true')
    documents_button.click()
    expect(section).to_be_visible()
    # When the last document is withdrawn, the button goes and the race view returns.
    request('PUT', selection, {'documents': [], 'keepFileNames': []}, token)
    expect(section).to_be_hidden(timeout=10000)
    expect(documents_button).to_have_count(0)
    expect(page.locator('.table')).to_be_visible()
    page.set_viewport_size({'width': 1100, 'height': 844})
    return viewer_checked


def check_custom_pdfs(page, base, sid, token, request):
    """Custom PDFs published beside each other: sanitized file names, inline disposition, rename, replace and removal on the page."""
    collection = f'/api/sessions/{sid}/documents'
    selection = f'/api/sessions/{sid}/document-selection'
    updated = '2026-12-01T10:00:00+00:00'
    section = page.locator('#documents')
    links = section.locator('a')
    expect(section).to_be_hidden()
    rules = minimal_pdf() + b'\n% Synthetic custom rules\n'
    map_pdf = minimal_pdf() + b'\n% Synthetic custom course map\n'
    ids = {name: hashlib.sha256(data).hexdigest() for name, data in (('rules', rules), ('map', map_pdf))}

    def declare(entries):
        documents = [{'id': hashlib.sha256(data).hexdigest(), 'title': title, 'fileName': name, 'bytes': len(data), 'updatedAt': updated}
                     for title, name, data in entries]
        request('PUT', selection, {'documents': documents, 'keepFileNames': [name for _, name, _ in entries]}, token)

    def send(data):
        upload = urllib.request.Request(f'{base}{collection}/{hashlib.sha256(data).hexdigest()}', data=data, method='PUT',
                                        headers={'Content-Type': 'application/pdf', 'Authorization': 'Bearer ' + token})
        with urllib.request.urlopen(upload, timeout=10):
            pass

    entries = [('Event rules', 'Entry rules 2026.pdf', rules), ('Course map', 'course-map.pdf', map_pdf)]
    declare(entries)
    send(rules)
    send(map_pdf)
    expect(links).to_have_count(2, timeout=10000)
    expect(section.locator(f'a[href="{collection}/{ids["rules"]}"]')).to_have_text('Event rules')
    expect(section.locator(f'a[href="{collection}/{ids["map"]}"]')).to_have_text('Course map')
    disposition = page.evaluate("async url => (await fetch(url)).headers.get('content-disposition')", f'{collection}/{ids["rules"]}')
    assert disposition == 'inline; filename="Entry rules 2026.pdf"', disposition
    # Rename: the same bytes under a new title.
    entries[0] = ('Event rules (final)', 'Entry rules 2026.pdf', rules)
    declare(entries)
    expect(section.locator(f'a[href="{collection}/{ids["rules"]}"]')).to_have_text('Event rules (final)', timeout=10000)
    # Replace: new bytes and file name; the old link disappears.
    revised = rules + b'\n% Synthetic revision\n'
    revised_id = hashlib.sha256(revised).hexdigest()
    entries[0] = ('Event rules (final)', 'Entry rules v2.pdf', revised)
    declare(entries)
    send(revised)
    expect(section.locator(f'a[href="{collection}/{revised_id}"]')).to_have_text('Event rules (final)', timeout=10000)
    expect(section.locator(f'a[href="{collection}/{ids["rules"]}"]')).to_have_count(0, timeout=10000)
    status = page.evaluate("async url => (await fetch(url)).status", f'{collection}/{ids["rules"]}')
    assert status == 404, 'A replaced custom PDF must no longer be served'
    # Remove one: only the other stays; remove the last one and the section hides.
    declare(entries[1:])
    expect(links).to_have_count(1, timeout=10000)
    expect(links.first).to_have_text('Course map')
    request('PUT', selection, {'documents': [], 'keepFileNames': []}, token)
    expect(section).to_be_hidden(timeout=10000)
    print('Custom PDF check passed: sanitized names, inline disposition, rename, replace and removal.')


def check_class_order(page, request, sid, token, state):
    # Each class has one racer. Run 2 starts in a different order from Run 1.
    race = copy.deepcopy(state)
    race['competitors'] = race['competitors'][:3]
    for racer, category in zip(race['competitors'], ['N10', 'N12', 'N14']):
        racer['category'] = category
    first, second = race['runs']
    first['startOrder'] = [1, 2, 3]
    first['results'] = [dict(bib=bib, status='Finished', hundredths=6000, rank=1, difference=0,
                             at=f'2026-10-02T09:0{bib}:00Z') for bib in first['startOrder']]
    second['startOrder'] = [3, 1, 2]
    second['results'] = [dict(bib=bib, status='Finished', hundredths=5900, rank=1, difference=0,
                              totalHundredths=11900, totalRank=1, totalDifference=0, at=f'2026-10-02T11:0{i}:00Z')
                         for i, bib in enumerate(second['startOrder'], 1)]
    last = second['results'].pop()
    race['version'] += 1
    request('PUT', f'/api/sessions/{sid}/state', race, token)
    headings = page.locator('#results tr.group .name')
    expect(headings).to_have_text(['N10', 'N14', 'N12'])
    page.locator('#runs button', has_text='Run 1').click()
    expect(headings).to_have_text(['N10', 'N12', 'N14'])
    page.locator('#runs button', has_text='Run 2').click()
    second['results'].append(last)
    race['version'] += 1
    request('PUT', f'/api/sessions/{sid}/state', race, token)
    expect(page.locator('#course')).to_have_text('Run 2 complete')
    expect(page.locator('#latest .bib')).to_have_text('2')
    expect(headings).to_have_text(['N14', 'N10', 'N12'])


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--configuration', default='Debug')
    parser.add_argument('--allow-no-pdf-viewer', action='store_true', help='skip, instead of fail, the PDF viewer check when the browser has none')
    args = parser.parse_args()
    root = Path(__file__).resolve().parents[1]
    assembly = root / 'src/OpenSkiTime.LiveTiming.Server/bin' / args.configuration / 'net10.0/OpenSkiTime.LiveTiming.Server.dll'
    with socket.socket() as reserve:
        reserve.bind(('127.0.0.1', 0))
        port = reserve.getsockname()[1]
    base = f'http://127.0.0.1:{port}'
    publisher_key = 'ost_pk_' + secrets.token_urlsafe(32)
    # Sync beacons every 3 s instead of 30 s, so a lost last delta is repaired within the test's patience.
    env = dict(os.environ, LiveTiming__SigningKey=base64.b64encode(secrets.token_bytes(32)).decode(), Logging__LogLevel__Default='Warning',
               LiveTiming__PublisherKeys='e2e:' + hashlib.sha256(publisher_key.encode()).hexdigest(), LiveTiming__SyncBeaconSeconds='3')
    process = None

    def start():
        nonlocal process
        process = subprocess.Popen([args.dotnet, str(assembly), '--urls', base], cwd=assembly.parent, env=env,
                                   stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            try:
                request('GET', '/health')
                return
            except OSError:
                time.sleep(.1)
        raise RuntimeError('Server did not become healthy')

    def request(method, path, value=None, token=None, extra_headers=None):
        headers = {'Content-Type': 'application/json', **(extra_headers or {})}
        if token:
            headers['Authorization'] = 'Bearer ' + token
        data = json.dumps(value).encode() if value is not None else (b'' if method == 'POST' else None)
        with urllib.request.urlopen(urllib.request.Request(base + path, data=data, headers=headers, method=method), timeout=5) as response:
            raw = response.read()
            return json.loads(raw) if raw else None

    try:
        start()
        session = request('POST', '/api/sessions', token=publisher_key)
        sid, token = session['sessionId'], session['publisherToken']
        state = {'version': 1, 'competition': {'name': 'Synthetic browser race', 'place': 'Test slope', 'discipline': 'SL', 'date': '2026-10-02',
                 'isFis': False, 'codex': '', 'gender': 'M', 'category': 'Club', 'intermediateCount': 2, 'slope': 'Offline slope'},
                 'competitors': [{'bib': i, 'lastName': f'TEST{i}', 'firstName': 'Synthetic', 'nation': 'FIN', 'club': 'Test Club', 'fisCode': ''} for i in range(1, 7)],
                 'currentRun': 1, 'runs': [{'number': 1, 'listCreatedAt': '2026-10-02T09:00:00Z', 'startOrder': list(range(1, 7)), 'results': [
                 {'bib': i, 'status': 'Ready', 'hundredths': None, 'rank': None, 'difference': None, 'at': '2026-10-02T09:00:00Z'} for i in range(1, 7)]}],
                 'updatedAt': '2026-10-02T09:00:00Z', 'paused': False}
        instance = request('GET', '/health')['instanceId']
        pre_draw = {'version': 1, 'competition': state['competition'], 'entriesPublished': True,
                    'entries': [{'id': 'entry-one', 'lastName': 'TEST1', 'firstName': 'Synthetic', 'nation': 'FIN',
                                 'club': 'Test Club', 'fisCode': '', 'category': ''}],
                    'updatedAt': state['updatedAt'],
                    'announcements': [{'id': 1, 'text': 'Synthetic jury notice', 'postedAt': state['updatedAt']}]}

        def publish_pre_draw(sequence, value):
            return request('PUT', f'/api/sessions/{sid}/pre-draw', value, token,
                           {'X-OpenSkiTime-Live-Instance': instance, 'X-OpenSkiTime-Live-PreDraw-Sequence': str(sequence)})

        first = publish_pre_draw(1, pre_draw)
        with sync_playwright() as playwright:
            # Chromium's new headless mode (channel "chromium") has the built-in PDF viewer; the old headless shell has none.
            browser_label = 'chromium (new headless, built-in PDF viewer)'
            try:
                browser = playwright.chromium.launch(channel='chromium')
            except Exception:
                browser = playwright.chromium.launch()
                browser_label = 'chromium (default headless)'
            # A desktop viewer first; the phone layout is checked further down.
            context = browser.new_context(viewport={'width': 1100, 'height': 844})
            # The browser may contact only this offline service.
            # While blocked, the page cannot reach the hub: SignalR negotiation fails as in a network outage.
            blocked = {'on': False}
            # Only network requests are restricted: the browser's built-in PDF viewer loads its own (non-HTTP) resources.
            context.route('**/*', lambda route: route.continue_() if not route.request.url.startswith(('http:', 'https:'))
                          or route.request.url.startswith(base)
                          and not (blocked['on'] and '/live/negotiate' in route.request.url) else route.abort())
            # Viewer WebSockets pass through a proxy that can silence the server like a half-open connection after a revision
            # swap, lose deltas, and drop the connection.
            silent, drop, sockets = {'on': False}, {'Delta': 0, 'Sync': 0}, []

            def proxy(ws):
                upstream = ws.connect_to_server()
                sockets.append((ws, upstream))

                def relay(message):
                    if silent['on']:
                        return
                    for target, count in drop.items():
                        if count and isinstance(message, str) and f'"target":"{target}"' in message:
                            drop[target] -= 1
                            return
                    ws.send(message)
                upstream.on_message(relay)
            context.route_web_socket(re.compile(r'/live\?'), proxy)
            page = context.new_page()
            failures = []
            page.on('pageerror', lambda error: failures.append(str(error)))
            # The landing page lists every active published race and links to it.
            page.goto(base + '/')
            check_icons(page)
            expect(page.locator('#races a')).to_have_text('Synthetic browser race')
            expect(page.locator('footer a', has_text='Privacy')).to_have_attribute('href', 'https://openskiti.me/privacy/')
            page.locator('#races a').click()
            expect(page).to_have_url(base + '/r/' + sid)
            check_icons(page)
            expect(page.locator('#connection')).to_have_text('Live')
            expect(page.locator('#name')).to_have_text('Synthetic browser race')
            expect(page.locator('#course')).to_have_text('Start list not drawn yet')
            expect(page.locator('#announcements li')).to_have_text('Synthetic jury notice')
            expect(page.locator('#preDrawEntries li .last')).to_have_text('TEST1')
            expect(page.locator('#preDrawEntries li')).to_contain_text('FIN')
            expect(page.locator('#preDrawEntries li')).to_contain_text('Test Club')
            page.locator('#favoritesOnly').click()
            expect(page.locator('#preDrawEntries li')).to_have_count(0)
            page.locator('#favoritesOnly').click()
            expect(page.locator('#runs button')).to_have_count(0)
            expect(page.locator('#results tr')).to_have_count(0)
            expect(page.locator('#radio')).to_be_hidden()
            page.locator('#preDrawEntries .star').click()
            front = context.new_page()
            front.goto(base + '/')
            expect(front.locator('#favoriteList')).to_contain_text('Entered, start list not drawn yet')
            race_state = re.compile(r'/api/sessions/[^/]+/state\?api=2$')
            for fail in (lambda route: route.fulfill(status=404, headers={'X-OpenSkiTime-Live-Api': '1, 2'}),
                         lambda route: route.abort(),
                         lambda route: route.fulfill(status=200, json={})):
                front.route(race_state, fail)
                front.evaluate("dispatchEvent(new StorageEvent('storage', {key: 'openskitime.live.favorites'}))")
                expect(front.locator('#favoriteList')).to_contain_text('Not in a race published here right now.')
                front.unroute(race_state, fail)
                front.evaluate("dispatchEvent(new StorageEvent('storage', {key: 'openskitime.live.favorites'}))")
                expect(front.locator('#favoriteList')).to_contain_text('Entered, start list not drawn yet')

            renamed = {**pre_draw, 'entries': [pre_draw['entries'][0], {**pre_draw['entries'][0], 'id': 'entry-two'}]}
            publish_pre_draw(2, renamed)
            front.reload()
            expect(front.locator('#favoriteList')).to_contain_text('Entered (2 entries share this name), start list not drawn yet')
            front.evaluate("dispatchEvent(new Event('offline'))")
            expect(front.locator('#favoriteList')).to_contain_text('Not in a race published here right now.')

            # Lose a full update, hide the rows on the beacon, and disconnect before Resync can show names.
            expect(page.locator('#preDrawEntries li')).to_have_count(2)
            drop['Sync'] = 2
            publish_pre_draw(3, pre_draw)
            expect(page.locator('#preDrawEntries li')).to_have_count(0, timeout=10000)
            blocked['on'] = True
            page.evaluate("dispatchEvent(new Event('offline'))")
            expect(page.locator('#course')).to_have_text('Connection lost')
            expect(page.locator('#preDrawEntries li')).to_have_count(0)
            drop['Sync'] = 0
            blocked['on'] = False
            page.evaluate("dispatchEvent(new Event('online'))")
            expect(page.locator('#preDrawEntries li')).to_have_count(1)

            drop['Sync'] = 1
            publish_pre_draw(4, {**pre_draw, 'entriesPublished': False, 'entries': []})
            expect(page.locator('#preDrawEntries li')).to_have_count(0, timeout=10000)
            expect(page.locator('#course')).to_contain_text('The organizer has not published the entry list.', timeout=10000)
            front.reload()
            expect(front.locator('#favoriteList')).to_contain_text('Not in a race published here right now.')
            front.close()
            request('PUT', f'/api/sessions/{sid}/state', state, token,
                    {'X-OpenSkiTime-Live-Transition-From': first['generation']})
            expect(page.locator('#results tr')).to_have_count(6)
            # Exercise version fallback on a separate socket with explicit SignalR replies.
            fallback_context = browser.new_context()
            fallback_context.route('**/*', lambda route: route.continue_() if route.request.url.startswith(base) else route.abort())
            watches, connections = [], []

            def send_hub(ws, message):
                ws.send(json.dumps(message) + '\x1e')

            def mock_hub(ws):
                connections.append(ws)

                def receive(raw):
                    for frame in raw.rstrip('\x1e').split('\x1e'):
                        message = json.loads(frame)
                        if 'protocol' in message:
                            send_hub(ws, {})
                        elif message.get('target') in ('WatchSync', 'Watch'):
                            watches.append((message['target'], message['arguments'], time.monotonic()))
                            if message.get('arguments') == [sid, 2]:
                                send_hub(ws, {'type': 1, 'target': 'Sync', 'arguments': [first]})
                            elif message.get('arguments') == [sid, 1]:
                                send_hub(ws, {'type': 3, 'invocationId': message['invocationId'], 'error': 'Unknown method'})
                            else:
                                send_hub(ws, {'type': 1, 'target': 'State', 'arguments': [state]})

                ws.on_message(receive)

            fallback_context.route_web_socket(re.compile(r'/live\?'), mock_hub)
            fallback = fallback_context.new_page()
            fallback.goto(base + '/r/' + sid)
            expect(fallback.locator('#preDrawEntries li')).to_have_count(1)
            for status, notice in [('Awaiting', 'Awaiting publisher'), ('Deleted', 'Session ended')]:
                send_hub(connections[-1], {'type': 1, 'target': 'Sync', 'arguments': [
                    {'status': status, 'generation': None, 'revision': 0, 'state': None}]})
                expect(fallback.locator('#preDrawEntries li')).to_have_count(0)
                expect(fallback.locator('#course')).to_have_text(notice)
                send_hub(connections[-1], {'type': 1, 'target': 'Sync', 'arguments': [first]})
                expect(fallback.locator('#preDrawEntries li')).to_have_count(1)
            fallback_at = time.monotonic()
            send_hub(connections[-1], {'type': 3, 'invocationId': 'v2', 'error': 'Unsupported sync version'})
            expect(fallback.locator('#preDrawEntries li')).to_have_count(0)
            expect(fallback.locator('#results tr')).to_have_count(6)
            assert [(target, args) for target, args, _ in watches] == [
                ('WatchSync', [sid, 2]), ('WatchSync', [sid, 1]), ('Watch', [sid])]
            assert watches[1][2] - fallback_at >= 1.9
            fallback_context.close()
            page.evaluate("localStorage.removeItem('openskitime.live.favorites')")
            page.reload()
            expect(page.locator('#results tr')).to_have_count(6)
            # No intermediate times yet: the column is removed rather than filled with dashes.
            expect(page.locator('#splitMode')).to_be_hidden()
            # No status column: a run's time column says DNS/DNF/DSQ and shows the running time on course.
            # A race of one nation shows no nation anywhere: no column, nothing in the banner, no nation statistics.
            expect(page.locator('#head th:not(.fav)')).to_have_text(['Rank', 'Bib', 'Competitor', 'Club', 'Finish', 'Difference'])
            expect(page.locator('#track li.next')).to_have_count(2)
            expect(page.locator('#track .nation .code')).to_have_count(0)
            expect(page.locator('#byNation')).to_be_hidden()
            expect(page.locator('#totals')).to_have_text('6 racers · 1 club')
            # A second nation brings them back: flag and code, the country name on hover.
            state['version'] += 1
            state['competitors'][5]['nation'] = 'SWE'
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#head th:not(.fav)')).to_have_text(['Rank', 'Bib', 'Competitor', 'Nation', 'Club', 'Finish', 'Difference'])
            expect(page.locator('tr[data-bib="1"] td:not(.fav)')).to_have_count(7)
            expect(page.locator('tr[data-bib="1"] td.nation')).to_have_text(re.compile(r'FIN$'))
            expect(page.locator('tr[data-bib="1"] td.nation')).to_have_attribute('title', 'Finland')
            expect(page.locator('tr[data-bib="6"] td.nation .flag')).to_have_text('\U0001F1F8\U0001F1EA')
            # Where the platform draws flags as letters (Windows), the bundled flag font draws them.
            if page.evaluate("document.documentElement.classList.contains('flag-font')"):
                assert page.evaluate("document.fonts.ready.then(() => [...document.fonts].some(f => f.family.includes('Twemoji Country Flags') && f.status === 'loaded'))"), 'flag font not loaded'
            # The banner follows the course from the top down: the racer after next, then the next racer just above the course.
            expect(page.locator('#track li.next .bib')).to_have_text(['2', '1'])
            expect(page.locator('#track li.next .who')).to_have_text(['TEST2 Synthetic', 'TEST1 Synthetic'])
            # Person name rule: the surname is its own bold element in the banner and in the results.
            expect(page.locator('#track li.next .who .last')).to_have_text(['TEST2', 'TEST1'])
            expect(page.locator('#track li.next .who .last').first).to_have_css('font-weight', '700')
            expect(page.locator('tr[data-bib="1"] td.name .last')).to_have_text('TEST1')
            expect(page.locator('tr[data-bib="1"] td.name .last')).to_have_css('font-weight', '700')
            expect(page.locator('#track li.next .nation .code')).to_have_text(['FIN', 'FIN'])
            expect(page.locator('#course')).to_be_hidden()
            # Race statistics below the results; racers per nation and club open on demand.
            expect(page.locator('#totals')).to_have_text('6 racers · 2 nations · 1 club')
            expect(page.locator('#runCounts li')).to_have_text(['Run 1 6 starters · 0 finished · 0 DNS · 0 DNF · 0 DSQ · 6 to start'])
            expect(page.locator('#nations')).to_be_hidden()
            page.locator('#byNation summary').click()
            expect(page.locator('#nations li')).to_have_text([re.compile(r'FIN Finland\s*5$'), re.compile(r'SWE Sweden\s*1$')])
            # The server counts this race's viewers; the footer shows it.
            expect(page.locator('#viewers')).to_have_text('1 watching live')
            # Selecting a nation in the statistics shows only its racers, as a removable chip; ranks are not recalculated.
            page.locator('#nations button', has_text='Sweden').click()
            expect(page.locator('#results tr')).to_have_count(1)
            expect(page.locator('#results tr[data-bib="6"]')).to_have_count(1)
            expect(page.locator('#chips .chip')).to_have_text('Nation: Sweden ✕')
            expect(page.locator('#chips .chip')).to_be_focused()
            expect(page.locator('#matches')).to_have_text('1 of 6 racers')
            expect(page.locator('#nations button', has_text='Sweden')).to_have_attribute('aria-pressed', 'true')
            # Several nations are alternatives; removing a chip moves focus to the next one, or to the search.
            page.locator('#nations button', has_text='Finland').click()
            expect(page.locator('#results tr')).to_have_count(6)
            expect(page.locator('#chips .chip')).to_have_text(['Nation: Sweden ✕', 'Nation: Finland ✕', 'Clear all'])
            page.locator('#chips .chip', has_text='Sweden').click()
            expect(page.locator('#results tr')).to_have_count(5)
            expect(page.locator('#chips .chip', has_text='Finland')).to_be_focused()
            page.locator('#chips .chip', has_text='Finland').click()
            expect(page.locator('#search')).to_be_focused()
            expect(page.locator('#results tr')).to_have_count(6)
            expect(page.locator('#matches')).to_have_text('')
            # A club too; selecting it again removes the filter.
            page.locator('#byClub summary').click()
            page.locator('#clubs button', has_text='Test Club').click()
            expect(page.locator('#chips .chip')).to_have_text('Club: Test Club ✕')
            expect(page.locator('#matches')).to_have_text('6 of 6 racers')
            page.locator('#clubs button', has_text='Test Club').click()
            expect(page.locator('#chips .chip')).to_have_count(0)
            # Search by name, club, nation or bib, ignoring case; nothing found says so.
            page.locator('#search').fill('test3 synth')
            expect(page.locator('#results tr')).to_have_count(1)
            expect(page.locator('#results tr[data-bib="3"]')).to_have_count(1)
            page.locator('#search').fill('sweden')
            expect(page.locator('#results tr[data-bib="6"]')).to_have_count(1)
            expect(page.locator('#results tr')).to_have_count(1)
            page.locator('#search').fill('4')
            expect(page.locator('#results tr[data-bib="4"]')).to_have_count(1)
            page.locator('#search').fill('nobody')
            expect(page.locator('#results td.none')).to_have_text('No racers match the filter.')
            # Enter keeps a search as a filter chip, and searches are alternatives too: two names show both racers.
            page.locator('#search').fill('test2')
            page.locator('#search').press('Enter')
            expect(page.locator('#search')).to_have_value('')
            page.locator('#search').fill('test5')
            expect(page.locator('#addFilter')).to_be_visible()
            page.locator('#addFilter').click()
            expect(page.locator('#chips .chip')).to_have_text(['“test2” ✕', '“test5” ✕', 'Clear all'])
            expect(page.locator('#results tr')).to_have_count(2)
            # The typed text must match as well.
            page.locator('#search').fill('test5')
            expect(page.locator('#results tr')).to_have_count(1)
            page.locator('#search').fill('')
            page.locator('#chips .chip', has_text='Clear all').click()
            expect(page.locator('#chips .chip')).to_have_count(0)
            expect(page.locator('#results tr')).to_have_count(6)
            # The search keeps its text and focus through the live update below.
            page.locator('#search').fill('SYNTHETIC')
            # Forerunners show where they are (on course, at start) but never a time and never a results row.
            expect(page.locator('#forerunners')).to_be_hidden()
            state['version'] += 1
            state['runs'][0]['forerunners'] = [{'letter': 'A', 'lastName': 'FORERUNNER', 'firstName': 'Synthetic', 'nation': 'FIN', 'status': 'OnCourse'},
                                               {'letter': 'B', 'lastName': 'SECOND', 'firstName': 'Synthetic', 'nation': 'FIN', 'status': 'Ready'}]
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#forerunners')).to_have_text('Forerunners · A FORERUNNER Synthetic: on course · B SECOND Synthetic: at start')
            expect(page.locator('#search')).to_be_focused()
            expect(page.locator('#search')).to_have_value('SYNTHETIC')
            expect(page.locator('#results tr')).to_have_count(6)
            page.locator('#search').fill('')
            # A star makes a racer a favorite in this browser only (local storage, never sent to the server); the star keeps
            # focus, and Favorites shows only them.
            page.locator('tr[data-bib="2"] button.star').click()
            expect(page.locator('tr[data-bib="2"] button.star')).to_have_attribute('aria-pressed', 'true')
            expect(page.locator('tr[data-bib="2"] button.star')).to_be_focused()
            assert page.evaluate("JSON.parse(localStorage.getItem('openskitime.live.favorites'))") == [
                {'code': '', 'lastName': 'TEST2', 'firstName': 'Synthetic', 'nation': 'FIN', 'club': 'Test Club'}]
            page.locator('#favoritesOnly').click()
            expect(page.locator('#results tr')).to_have_count(1)
            expect(page.locator('#results tr[data-bib="2"]')).to_have_class(re.compile('favorite'))
            page.locator('#favoritesOnly').click()
            expect(page.locator('#results tr')).to_have_count(6)
            # Everyone on course has a banner row; a forerunner on it shows no running time.
            expect(page.locator('#track li.oncourse .bib')).to_have_text(['F A'])
            expect(page.locator('#track li.oncourse .who')).to_have_text(['FORERUNNER Synthetic'])
            expect(page.locator('#track li.oncourse .time')).to_have_text(['forerunner'])
            expect(page.locator('#results tr')).to_have_count(6)
            state['version'] += 1
            state['runs'][0]['forerunners'][0]['status'] = 'Finished'
            state['runs'][0]['forerunners'][1]['status'] = 'Finished'
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#forerunners')).to_have_text('Forerunners · A FORERUNNER Synthetic: finished · B SECOND Synthetic: finished')
            expect(page.locator('#track li.oncourse')).to_have_count(0)
            # Racers on course are listed in course order from the top: the one who started last is highest.
            waiting = copy.deepcopy(state['runs'][0]['results'])
            state['version'] += 1
            for bib, ago in [(5, 40), (6, 15)]:
                started = (datetime.datetime.now(datetime.timezone.utc) - datetime.timedelta(seconds=ago)).isoformat().replace('+00:00', 'Z')
                state['runs'][0]['results'][bib - 1].update(status='OnCourse', at=started, startedAt=started)
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#track li.oncourse .bib')).to_have_text(['6', '5'])
            # Once the first racer has started, the forerunners are no longer shown.
            expect(page.locator('#forerunners')).to_be_hidden()
            state['version'] += 1
            state['runs'][0]['results'] = waiting
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#track li.oncourse')).to_have_count(0)
            navigations = []
            page.on('framenavigated', lambda frame: navigations.append(frame.url))
            for bib, status, kind in [(1, 'OnCourse', 'CompetitorStarted'), (1, 'OnCourse', 'IntermediateTime'), (1, 'Finished', 'CompetitorFinished'),
                                      (2, 'DNS', 'DNS'), (3, 'DNF', 'DNF'), (4, 'DSQ', 'DSQ')]:
                state['version'] += 1
                result = state['runs'][0]['results'][bib - 1]
                result['status'] = status
                if kind == 'IntermediateTime':
                    result['intermediates'] = [{'number': 1, 'hundredths': 2134, 'at': '2026-10-02T09:00:21.340Z'}]
                if status == 'Finished':
                    result.update(hundredths=6012, rank=1, difference=0)
                # Each change is published later than the previous one; a started racer carries its start instant.
                now = datetime.datetime.now(datetime.timezone.utc)
                result['at'] = now.isoformat().replace('+00:00', 'Z')
                if kind == 'CompetitorStarted':
                    # Started 70 s ago, so the 1:00.12 finish lies before the later DNF, as on a real course.
                    result['startedAt'] = (now - datetime.timedelta(seconds=70)).isoformat().replace('+00:00', 'Z')
                request('POST', f'/api/sessions/{sid}/events', {'version': state['version'], 'run': 1, 'kind': kind, 'result': result, 'at': state['updatedAt']}, token)
                expect(page.locator(f'tr[data-bib="{bib}"]')).to_have_class(re.compile(rf'(^|\s){status.lower()}(\s|$)'))
                if status in ('DNS', 'DNF', 'DSQ'):
                    expect(page.locator(f'tr[data-bib="{bib}"] td:not(.fav)').nth(-2)).to_have_text(status)
                if kind == 'CompetitorStarted':
                    # The racer is listed on course with a running time that ticks between updates, in the results too.
                    expect(page.locator('#track li.oncourse .who')).to_have_text(['TEST1 Synthetic'])
                    expect(page.locator('#track li')).to_have_class([re.compile('next'), re.compile('next'), re.compile('oncourse')])
                    expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(-2)).to_have_text(re.compile(r'^1:1\d\.\d$'))
                    expect(page.locator('#track li.next .bib')).to_have_text(['3', '2'])
                    clock = page.locator('#track li.oncourse .clock')
                    expect(clock).to_have_text(re.compile(r'^1:1\d\.\d$'))
                    first = clock.inner_text(); page.wait_for_timeout(400)
                    assert clock.inner_text() != first, 'running time does not tick'
                if kind == 'CompetitorFinished':
                    # The new latest finisher is highlighted for ten seconds, in the banner and in the results.
                    expect(page.locator('#latest .bib')).to_have_text('1')
                    expect(page.locator('#latest .who')).to_have_text('TEST1 Synthetic')
                    expect(page.locator('#latest .time')).to_have_text('1:00.12')
                    expect(page.locator('#latest .rank')).to_have_text('#1')
                    expect(page.locator('#latest')).to_have_class(re.compile('flash'))
                    expect(page.locator('tr[data-bib="1"]')).to_have_class(re.compile('flash'))
                    page.wait_for_timeout(8000)
                    expect(page.locator('tr[data-bib="1"]')).to_have_class(re.compile('flash'), timeout=100)
                    expect(page.locator('#latest')).not_to_have_class(re.compile('flash'), timeout=5000)
                    expect(page.locator('#track li.oncourse')).to_have_count(0)
                if kind == 'DNS':
                    expect(page.locator('#latest .time')).to_have_text('1:00.12')
                if kind == 'DNF':
                    # A DNF is the latest outcome too, shown with its status and highlighted.
                    expect(page.locator('#latest .bib')).to_have_text('3')
                    expect(page.locator('#latest .time')).to_have_text('DNF')
                    expect(page.locator('#latest .rank')).to_have_text('')
                    expect(page.locator('#latest')).to_have_class(re.compile('out.*flash|flash.*out'))
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(5)).to_contain_text('0:21.34')
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('1:00.12')
            # Changes arrive as deltas. A lost last delta (nothing follows it) is found by the sync beacon and repaired
            # with the complete state.
            drop['Delta'] = 1
            request('POST', f'/api/sessions/{sid}/pause', token=token)
            page.wait_for_timeout(300)
            assert drop['Delta'] == 0, 'the pause was not sent as a delta'
            expect(page.locator('#course')).not_to_contain_text('Publishing stopped', timeout=100)
            expect(page.locator('#course')).to_contain_text('Publishing stopped', timeout=15000)
            # A lost delta followed by another is a gap: the next one does not fit, and the page asks for the state.
            drop['Delta'] = 1
            state['version'] += 1
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            page.wait_for_timeout(300)
            assert drop['Delta'] == 0, 'the resumed state was not sent as a delta'
            expect(page.locator('#course')).to_contain_text('Publishing stopped', timeout=100)
            state['version'] += 1
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#course')).not_to_contain_text('Publishing stopped', timeout=15000)
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('1:00.12')
            # A DNS marked ahead of time is not a start: the next racers are those after the last one who started.
            expect(page.locator('#track li.next .bib')).to_have_text(['6', '5'])
            expect(page.locator('#runCounts li')).to_have_text(['Run 1 6 starters · 1 finished · 1 DNS · 1 DNF · 1 DSQ · 2 to start'])
            # The viewer switches between cumulative intermediate times and sector times, each in its own column; the last
            # sector ends at the finish. The choice is remembered by this browser across a reload.
            expect(page.locator('#head th:not(.fav)')).to_have_text(['Rank', 'Bib', 'Competitor', 'Nation', 'Club', 'Intermediate 1', 'Finish', 'Difference'])
            expect(page.locator('#splitMode button[data-mode="intermediate"]')).to_have_attribute('aria-pressed', 'true')
            page.locator('#splitMode button[data-mode="sector"]').click()
            expect(page.locator('#head th:not(.fav)')).to_have_text(['Rank', 'Bib', 'Competitor', 'Nation', 'Club', 'Sector 1', 'Sector 2', 'Finish', 'Difference'])
            expect(page.locator('tr[data-bib="1"] td:not(.fav)')).to_have_text(['1', '1', 'TEST1 Synthetic', re.compile(r'FIN$'), 'Test Club', '0:21.34 (1)', '0:38.78 (1)', '1:00.12', '+0.00'])
            page.reload()
            expect(page.locator('#connection')).to_have_text('Live')
            expect(page.locator('#splitMode button[data-mode="sector"]')).to_have_attribute('aria-pressed', 'true')
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('0:38.78 (1)')
            expect(page.locator('tr[data-bib="2"] button.star')).to_have_attribute('aria-pressed', 'true')
            page.locator('#splitMode button[data-mode="intermediate"]').click()
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('1:00.12')
            navigations.clear()
            # In Run 2 every racer shows the Run 1 result and, once finished, the combined time that orders the standings.
            second = json.loads(json.dumps(state))
            first_run = second['runs'][0]
            first_run['results'][4].update(status='Finished', hundredths=6100, rank=2, difference=88)
            second['currentRun'] = 2
            second['runs'].append({'number': 2, 'listCreatedAt': '2026-10-02T11:00:00Z', 'startOrder': [5, 1], 'results': [
                {'bib': 5, 'status': 'Finished', 'hundredths': 5900, 'rank': 1, 'difference': 0, 'at': '2026-10-02T11:01:00Z',
                 'totalHundredths': 12000, 'totalRank': 1, 'totalDifference': 0},
                {'bib': 1, 'status': 'OnCourse', 'hundredths': None, 'rank': None, 'difference': None, 'at': '2026-10-02T11:02:00Z'}]})
            request('PUT', f'/api/sessions/{sid}/state', second, token)
            expect(page.locator('#runs button[aria-pressed="true"]')).to_have_text('Run 2')
            expect(page.locator('#head th:not(.fav)')).to_have_text(['Rank', 'Bib', 'Competitor', 'Nation', 'Club', 'Run 1', 'Run 2', 'Total', '+/−', 'Difference'])
            expect(page.locator('#head th', has_text='+/−')).to_have_attribute('title', 'Places gained or lost since Run 1')
            expect(page.locator('#results tr')).to_have_count(2)
            # Each run time has its run rank in brackets. +/− follows the provisional standing: bib 5 was 2nd after Run 1 and
            # leads now, but the Run 1 leader (bib 1, on course) still counts ahead, so it has not gained a place yet.
            expect(page.locator('tr[data-bib="5"] td:not(.fav)')).to_have_text(['1', '5', 'TEST5 Synthetic', re.compile(r'FIN$'), 'Test Club', '1:01.00 (2)', '0:59.00 (1)', '2:00.00', '0', '+0.00'])
            expect(page.locator('tr[data-bib="5"] td.gain .pr')).to_have_class('pr same')
            expect(page.locator('tr[data-bib="5"] td.gain .pr')).to_have_attribute('title', 'Same place as after Run 1 · provisional: 1 racer ahead after Run 1 still to come')
            expect(page.locator('tr[data-bib="5"] .pos.best')).to_have_text(['(1)'])
            # On course without a published start instant: the running time still ticks, from when this viewer saw the start.
            expect(page.locator('tr[data-bib="1"] td:not(.fav)')).to_have_text(['—', '1', 'TEST1 Synthetic', re.compile(r'FIN$'), 'Test Club', '1:00.12 (1)', re.compile(r'^0:0\d\.\d$'), '—', '', '—'])
            expect(page.locator('#track li.oncourse .time')).to_have_text([re.compile(r'^0:0\d\.\d$')])
            page.locator('#runs button', has_text='Run 1').click()
            expect(page.locator('#head th:not(.fav)').nth(5)).to_have_text('Intermediate 1')
            # A run the viewer chose stays selected through updates while the current run is unchanged.
            second['runs'][1]['results'][1]['intermediates'] = [{'number': 1, 'hundredths': 2050, 'at': '2026-10-02T11:02:20.500Z'}]
            request('PUT', f'/api/sessions/{sid}/state', second, token)
            expect(page.locator('#updated')).to_contain_text('Run 1')
            expect(page.locator('#runs button[aria-pressed="true"]')).to_have_text('Run 1')
            page.locator('#runs button', has_text='Run 2').click()
            expect(page.locator('#head th:not(.fav)')).to_have_text(['Rank', 'Bib', 'Competitor', 'Nation', 'Club', 'Run 1', 'Intermediate 1', 'Run 2', 'Total', '+/−', 'Difference'])
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('0:20.50 (1)')
            expect(page.locator('#runCounts li')).to_have_text(['Run 1 6 starters · 2 finished · 1 DNS · 1 DNF · 1 DSQ · 1 to start',
                                                               'Run 2 2 starters · 1 finished · 0 DNS · 0 DNF · 0 DSQ · 1 on course'])
            # A phone gets stacked cells instead of the wide table: rank over bib over places gained, last name over first
            # name over nation and club, Run 1 over Run 2, total over difference. Neither the page nor the table scrolls sideways.
            page.evaluate("window.announcementTestPage = true")
            literal = '<b>Course inspection</b> ' + 'X' * 220
            for width in (1100, 390):
                page.set_viewport_size({'width': width, 'height': 844})
                older = {'id': 1, 'text': 'Original notice', 'postedAt': '2026-10-02T09:00:00Z'}
                newer = {'id': 2, 'text': literal, 'postedAt': '2026-10-02T09:01:00Z'}
                for announcements, expected in (([older], ['Original notice']),
                                                ([newer, older], [literal, 'Original notice']),
                                                ([newer], [literal]), ([], [])):
                    second['version'] += 1
                    second['announcements'] = announcements
                    request('PUT', f'/api/sessions/{sid}/state', second, token)
                    expect(page.locator('#announcements li')).to_have_text(expected)
                    expect(page.locator('#announcements b')).to_have_count(0)
                    assert page.evaluate('document.documentElement.scrollWidth') <= width
                    assert page.evaluate('window.announcementTestPage') is True
                expect(page.locator('#announcements')).to_be_hidden()
            second.pop('announcements')
            page.set_viewport_size({'width': 390, 'height': 844})
            expect(page.locator('.table')).to_have_class(re.compile('compact'))
            expect(page.locator('tr[data-bib="5"] td:not(.fav)').first.locator('.line')).to_have_text(['1', '5', '0'])
            expect(page.locator('tr[data-bib="5"] td:not(.fav)').first.locator('.pr.same')).to_have_count(1)
            expect(page.locator('tr[data-bib="5"] td.name .line')).to_have_text(['TEST5', 'Synthetic', re.compile(r'FIN · Test Club$')])
            expect(page.locator('tr[data-bib="5"] td.name .nation .code')).to_have_text('FIN')
            expect(page.locator('tr[data-bib="5"] td.runs .line')).to_have_text(['1:01.00 (2)', '0:59.00 (1)'])
            expect(page.locator('tr[data-bib="5"] td.result .line')).to_have_text(['2:00.00', '+0.00'])
            expect(page.locator('tr[data-bib="1"] td.splits .line')).to_have_text(['0:20.50 (1)'])
            assert page.evaluate('document.documentElement.scrollWidth') <= 390
            assert page.evaluate("(() => { const t = document.querySelector('.table'); return t.scrollWidth <= t.clientWidth; })()"), 'phone table scrolls sideways'
            page.set_viewport_size({'width': 1100, 'height': 844})
            expect(page.locator('.table')).not_to_have_class(re.compile('compact'))
            # The Run 1 leader finishes behind bib 5: bib 5 has now gained a place for good, and bib 1 lost one.
            second['version'] += 1
            second['runs'][1]['results'][1].update(status='Finished', hundredths=6100, rank=2, difference=200, totalHundredths=12112, totalRank=2, totalDifference=112)
            request('PUT', f'/api/sessions/{sid}/state', second, token)
            expect(page.locator('tr[data-bib="5"] td.gain')).to_have_text('1')
            expect(page.locator('tr[data-bib="5"] td.gain .pr')).to_have_class('pr up')
            expect(page.locator('tr[data-bib="5"] td.gain .pr')).to_have_attribute('title', '1 place up since Run 1')
            expect(page.locator('tr[data-bib="1"] td.gain')).to_have_text('-1')
            expect(page.locator('tr[data-bib="1"] td.gain .pr')).to_have_class('pr down')
            check_class_order(page, request, sid, token, second)
            page.locator('#runs button', has_text='Run 1').click()
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#runs button')).to_have_count(1)
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('1:00.12')
            # Missing keep-alive pings reveal the silent socket; the viewer replaces it without a page reload.
            silent['on'] = True
            # 'Reconnecting' shows for under a second before 'Connecting'; leaving 'Live' is the detection itself.
            expect(page.locator('#connection')).not_to_have_text('Live', timeout=50000)
            silent['on'] = False
            expect(page.locator('#connection')).to_have_text('Live', timeout=20000)
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('1:00.12')
            request('POST', f'/api/sessions/{sid}/pause', token=token)
            expect(page.locator('#course')).to_contain_text('Publishing stopped')
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#course')).not_to_contain_text('Publishing stopped')
            # Same signing key validates the race token after a real server process restart.
            process.kill()
            process.wait(timeout=10)
            expect(page.locator('#connection')).to_have_text('Reconnecting', timeout=10000)
            start()
            # The restarted server has empty RAM: the viewer reconnects by itself and keeps the last results until the publisher restores them.
            expect(page.locator('#connection')).to_have_text('Live', timeout=20000)
            expect(page.locator('#course')).to_contain_text('Waiting for publisher')
            expect(page.locator('#results tr')).to_have_count(6)
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('1:00.12')
            request('PUT', f'/api/sessions/{sid}/state', state, token)
            expect(page.locator('#course')).not_to_contain_text('Waiting for publisher')
            expect(page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('1:00.12')
            # A page opened before viewer synchronization keeps its old script across a server update: it subscribes
            # without declaring synchronization and still gets the complete state after every change.
            legacy = subprocess.run(['git', 'show', f'{LEGACY_PAGE}:src/OpenSkiTime.LiveTiming.Server/wwwroot/live.js'], cwd=root,
                                    capture_output=True, text=True, encoding='utf-8')
            legacy_checked = legacy.returncode == 0
            if legacy_checked:
                old = browser.new_context(viewport={'width': 1100, 'height': 844})
                old.route('**/*', lambda route: route.continue_() if route.request.url.startswith(base) else route.abort())
                old.route(re.compile(r'/live\.js$'), lambda route: route.fulfill(body=legacy.stdout, content_type='text/javascript'))
                old_page = old.new_page()
                old_page.on('pageerror', lambda error: failures.append(str(error)))
                old_page.goto(base + '/r/' + sid)
                expect(old_page.locator('#connection')).to_have_text('Live')
                expect(old_page.locator('tr[data-bib="1"] td:not(.fav)').nth(6)).to_have_text('1:00.12')
                state['version'] += 1
                state['runs'][0]['forerunners'][0]['status'] = 'OnCourse'
                request('PUT', f'/api/sessions/{sid}/state', state, token)
                expect(old_page.locator('#forerunners')).to_contain_text('A FORERUNNER Synthetic: on course')
                # The current page no longer shows forerunners once racers have started; the old script still lists them.
                expect(page.locator('#forerunners')).to_be_hidden()
                state['version'] += 1
                state['runs'][0]['forerunners'][0]['status'] = 'Finished'
                request('PUT', f'/api/sessions/{sid}/state', state, token)
                expect(old_page.locator('#forerunners')).to_contain_text('A FORERUNNER Synthetic: finished')
                old.close()
            else:
                print(f'NOTE: commit {LEGACY_PAGE} is not available; the page from before viewer synchronization was not checked.')
            # The front page lists the favorites with their results in every published race. Removing one there removes
            # it in the race page open in another tab too.
            front = context.new_page()
            front.on('pageerror', lambda error: failures.append(str(error)))
            front.goto(base + '/')
            expect(front.locator('#favorites')).to_be_visible()
            expect(front.locator('#favoriteList > li .who .person')).to_have_text(['TEST2 Synthetic'])
            expect(front.locator('#favoriteList .entries a')).to_have_text(['Synthetic browser race'])
            expect(front.locator('#favoriteList .entries a')).to_have_attribute('href', '/r/' + sid)
            expect(front.locator('#favoriteList .entries .runs')).to_have_text(re.compile(r'^Run 1 '))
            front.locator('#favoriteList button.star').click()
            expect(front.locator('#favorites')).to_be_hidden()
            expect(page.locator('tr[data-bib="2"] button.star')).to_have_attribute('aria-pressed', 'false')
            front.close()
            pdf_viewer_checked = check_pdf(page, base, sid, token, request, not args.allow_no_pdf_viewer, browser_label)
            check_custom_pdfs(page, base, sid, token, request)
            # Deleted while the page was offline: on reconnecting it is told so and clears the results, instead of keeping
            # them as waiting for the publisher.
            blocked['on'] = True
            for ws, upstream in sockets:
                ws.close()
                upstream.close()
            expect(page.locator('#connection')).not_to_have_text('Live', timeout=10000)
            request('DELETE', f'/api/sessions/{sid}/data', token=token)
            page.wait_for_timeout(1500)
            expect(page.locator('#results tr')).to_have_count(6, timeout=100)
            blocked['on'] = False
            expect(page.locator('#connection')).to_have_text('Live', timeout=30000)
            expect(page.locator('#results tr')).to_have_count(0)
            expect(page.locator('#name')).to_have_text('Live timing unavailable')
            expect(page.locator('#course')).to_have_text('Session ended')
            assert not navigations, f'Updates caused page navigation: {navigations}'
            assert not failures, f'Browser errors: {failures}'
            browser.close()
        print('PASS: offline responsive Chromium (desktop columns and two-line phone cells), nation flags/codes (hidden for one nation, flag font where needed), start gate/on course/finish banner, race statistics with several nation and club filters, name/club/nation/bib search kept as filter chips and keeping focus through updates, favorite stars in local storage with a favorites-only filter and the front-page favorites list synced across tabs, live viewer count, forerunner progress without times, live start/intermediate/finish/DNS/DNF/DSQ in the time column with a ten-second highlight, intermediate/sector toggle remembered across reload, Run 2 with Run 1 and total columns, time ranks in brackets and the +/- places-gained column, and current-run following, stop/resume, updates as deltas with a lost last delta repaired by the sync beacon and a gap repaired by resync, silent-socket and process restart/self-reconnect/retained state/full resync, '
              + ('a page from before viewer synchronization still updating, ' if legacy_checked else '') + 'served PDF headers' + (' and viewer compatibility under the restrictive Content-Security-Policy' if pdf_viewer_checked else ' (viewer compatibility skipped: no built-in PDF viewer)') + ', deletion while the page was offline; zero refreshes or browser errors.')
    finally:
        if process and process.poll() is None:
            process.kill()
            process.wait(timeout=10)


if __name__ == '__main__':
    main()
