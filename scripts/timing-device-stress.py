"""Checks that no timing impulse was lost between several devices whose inputs are wired together.

One press reaches every device at the same instant: primary timing (A), the B Clock and the hand clocks. The script reads
the raw input that OpenSkiTime saved in the event file, read-only and also while timing runs, decodes it independently of
the application, puts the impulses of one press together and reports every press that some device channel did not deliver.
Use a test event file, never a race. See docs/timing-device-stress-test.md.

Device clocks may differ by some seconds (--max-offset): each device's constant offset from A is estimated and removed.
The press mode (all channels at once, or start and finish apart) is recognized from the data. A Timy numbers every record
it stores: a skipped number was lost on the way to the computer, and numbers that run on show that the device itself did not
record a missing impulse. Printing a Timy's memory also sends every stored record over USB; those are not counted as
signals. All times are integers in 100 ns ticks.

Examples:
  python scripts/timing-device-stress.py --file C:/test/stress.ost --expect 30 --watch
  python scripts/timing-device-stress.py --file C:/test/stress.ost --since 12:00:00 --interval 60 --report C:/test/result.md
"""
import argparse
import base64
from collections import Counter, defaultdict
import datetime
import json
from pathlib import Path
import re
import sqlite3
import statistics
import sys
import time

SECOND = 10_000_000
DAY = 24 * 3600 * SECOND
EPOCH = datetime.datetime(1970, 1, 1, tzinfo=datetime.timezone.utc)
TOLERANCE = SECOND // 4  # impulses of one press, after the device clock offset is removed
STORED = 300 * SECOND  # a record this far from the device's running time is an old one from its memory
LISTING = 5 * SECOND  # a memory listing sends its lines without longer pauses than this
TIME_LINE = re.compile(r'^\s*(\d{2}):(\d{2}):(\d{2})[.:](\d{1,7})\s*$')
IMPULSE = re.compile(r'^\s*([?mMcCdDinxXtT*])?\s*(\d{1,5})(\*)?\s+[cC]([0-8])([mM])?\s+(\d{2}):(\d{2}):(\d{2})[.:](\d{1,7})(?:\s+\d{2}(?:\s*\d{1,4})?)?\s*$')
CHANNELS = [('A', 0), ('A', 1), ('B', 0), ('B', 1), ('HandStart', 0), ('HandFinish', 1)]
NAMES = {'A': 'A', 'B': 'B', 'HandStart': 'Hand 1', 'HandFinish': 'Hand 2'}


def ticks(text):
    """A stored UTC time ('2026-12-27 09:20:51.1234567+00:00') as ticks since 1970."""
    match = re.match(r'(\d{4}-\d\d-\d\d)[ T](\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?(?:([+-])(\d\d):(\d\d)|Z)?$', text)
    whole = datetime.datetime.fromisoformat(f'{match[1]}T{match[2]}+00:00') - EPOCH
    shift = (int(match[5]) * 3600 + int(match[6]) * 60) * (1 if match[4] == '+' else -1) if match[4] else 0
    return (whole.days * 86400 + whole.seconds - shift) * SECOND + int((match[3] or '0').ljust(7, '0'))


def local_shift(at):
    """The offset of local time from UTC at an instant, in ticks."""
    return int((EPOCH + datetime.timedelta(seconds=at // SECOND)).astimezone().utcoffset().total_seconds()) * SECOND


def place(time_of_day, received):
    """A device time of day on the local date nearest to when it was received, so a test may pass midnight."""
    local = received + local_shift(received)
    day = local - local % DAY
    return min((day + shift + time_of_day for shift in (-DAY, 0, DAY)), key=lambda x: abs(x - local))


def clock(value, digits=4):
    value %= DAY
    seconds, rest = divmod(value, SECOND)
    return f'{seconds // 3600:02}:{seconds // 60 % 60:02}:{seconds % 60:02}.{rest:07}'[:9 + digits]


def milliseconds(value, digits=1):
    sign, value = '-' if value < 0 else '+', abs(value)
    unit = 10 ** (4 - digits)
    value = (value + unit // 2) // unit
    return f'{sign}{value // 10 ** digits}.{value % 10 ** digits:0{digits}}'


def read_file(path):
    """(role, session id, started, stopped, clean stop, options, packets) of every capture. The connection is read-only
    and closed at once, so it never holds up the application's own saving."""
    db = sqlite3.connect(Path(path).resolve().as_uri() + '?mode=ro', uri=True, timeout=2)
    try:
        db.execute('BEGIN')
        captures = [('A', *row) for row in db.execute('SELECT Id, StartedAt, StoppedAt, CleanStop, OptionsJson FROM TimingCaptures')]
        captures += db.execute('SELECT Role, Id, StartedAt, StoppedAt, CleanStop, OptionsJson FROM AuxiliaryCaptures').fetchall()
        packets = defaultdict(list)
        for table in ('RawTimingPackets', 'AuxiliaryRawPackets'):
            for row in db.execute(f'SELECT SessionId, Sequence, ReceivedAt, Protocol, Stream, Bytes FROM {table} ORDER BY SessionId, Sequence'):
                packets[row[0]].append(row[1:])
    finally:
        db.close()
    return [(role, key, ticks(start), stop and ticks(stop), bool(clean), json.loads(options), packets[key])
            for role, key, start, stop, clean, options in captures]


def decode(role, packets):
    """Impulses (role, channel, device ticks, received ticks, way), what else the device or its connection sent, and the
    records a Timy numbered (device ticks, received ticks, number)."""
    impulses, notices, other, lines, records = [], [], Counter(), {}, []
    seen, running, listed = set(), None, None
    for _, received_text, protocol, stream, data in packets:
        received = ticks(received_text)
        if protocol == 'transport-status':
            notices.append((received, role, data.decode('utf-8', 'replace')))
        elif protocol.startswith('alge-results/'):
            root = json.loads(data)
            entries = root['data'] if isinstance(root, dict) and 'data' in root else [root]
            for entry in entries if isinstance(entries, list) else [entries]:
                change, trigger = (entry.get('type'), entry['dto']) if 'dto' in entry else (None, entry)
                channel = int(trigger['timingChannel'][1:])
                if change == 'ENTITY_DELETE' or trigger['type'] != 'StartNumberTrigger' or not trigger.get('valid') or trigger.get('blocked') or not trigger.get('fallingEdge'):
                    other[f"ALGE Results {change or ''} {trigger['type']} valid={trigger.get('valid')} blocked={trigger.get('blocked')} falling={trigger.get('fallingEdge')}"] += 1
                    continue
                # The history check delivers the same trigger again: the first delivery counts.
                key = (trigger['deviceId'], channel, trigger['timestamp'])
                if key in seen: continue
                seen.add(key)
                device = trigger['timestamp'] + trigger.get('timeOffset', 0) * 60 * SECOND
                impulses.append((role, channel, place(device % DAY, received), received, stream))
        else:
            if protocol.startswith('alge-timy-sdk/'):
                data = base64.b64decode(json.loads(data)['sdkTextUtf8'])
            text = lines.pop(stream, '') + data.decode('ascii', 'replace')
            *complete, lines[stream] = re.split(r'[\r\n]', text)
            for line in complete:
                line = ''.join(c for c in line if c >= ' ' or c == '\t')
                if not line.strip(): continue
                match = IMPULSE.match(line)
                if match and (match[1] or '-') not in 'cCdDin':  # a flagged line corrects or repeats an earlier impulse
                    at, number, channel = place(time_of_day(*match.group(6, 7, 8, 9)), received), int(match[2]), int(match[4])
                    key = (number, channel, at)
                    # While a listing runs, only the record that continues the newest one is new: another day's record may
                    # carry nearly the present time of day. An impulse given meanwhile arrives as part of the listing.
                    follows = not records or number == records[-1][2] + 1 and at >= records[-1][0]
                    if key in seen: other['(memory listing: record already received)'] += 1; listed = received
                    elif (running and abs((at - running[0]) - (received - running[1])) > STORED
                            or listed and received - listed < LISTING and not follows):
                        other['(memory listing: record of another time)'] += 1; listed = received
                    else:
                        seen.add(key); records.append((at, received, number))
                        if match[5]: other['(key press on the device itself)'] += 1  # never on the shared wires
                        else: impulses.append((role, channel, at, received, 'usb'))
                else:
                    if match := TIME_LINE.match(line): running = (place(time_of_day(*match.groups()), received), received)
                    other[re.sub(r'\d', '#', line.strip())] += 1
    return impulses, notices, other, records


def time_of_day(hours, minutes, seconds, fraction):
    return (int(hours) * 3600 + int(minutes) * 60 + int(seconds)) * SECOND + int(fraction.ljust(7, '0'))


def skipped(records):
    """Record numbers that never reached the computer, as (first, last). A lower number is a cleared memory, not a loss."""
    numbers = [x[2] for x in records]
    return [(a + 1, b - 1) for a, b in zip(numbers, numbers[1:]) if b > a + 1]


def unrecorded(records, at):
    """Whether the device itself recorded nothing more at this time of its clock: its record numbers run on past it."""
    before, after = ([x[2] for x in records if (x[0] <= at + TOLERANCE) == early] for early in (True, False))
    return bool(before and after) and after[0] == before[-1] + 1


def offsets(impulses, limit):
    """The clock difference of each role's device from A: the one shared by most pairs, the smallest when several fit
    equally. Only differences up to the limit count: otherwise two different signals, of which each device missed one,
    would look like one signal and a clock difference."""
    base = sorted(x[2] for x in impulses if x[0] == 'A')
    result = {'A': 0}
    for role in ('B', 'HandStart', 'HandFinish'):
        own = sorted(x[2] for x in impulses if x[0] == role)
        votes = Counter()
        for a in base:
            for t in own:
                if abs(t - a) <= limit: votes[(t - a) // (SECOND // 10)] += 1
        if not votes: result[role] = 0; continue
        best = max(votes.values())
        near = min((x for x in votes if votes[x] * 10 >= best * 8), key=abs)
        differences = [t - a for a in base for t in own if abs(t - a) <= limit and abs((t - a) // (SECOND // 10) - near) <= 1]
        result[role] = int(statistics.median_low(differences))
    return result


def presses(impulses, clocks):
    """Groups of impulses of one press: {(role, channel): [impulse, ...]} in time order."""
    ordered = sorted((x for x in impulses if (x[0], x[1]) in CHANNELS and x[0] in clocks), key=lambda x: x[2] - clocks[x[0]])
    groups, last = [], None
    for impulse in ordered:
        at = impulse[2] - clocks[impulse[0]]
        if last is None or at - last > TOLERANCE: groups.append(defaultdict(list)); last = at
        groups[-1][(impulse[0], impulse[1])].append(impulse)
    return groups


def press_time(group, clocks):
    return min(x[2] - clocks[x[0]] for items in group.values() for x in items)


def analyze(captures, since=None, until=None, limit=5 * SECOND, roles=()):
    """The presses of the captures. Every channel of the given roles must deliver, also one that never sent anything."""
    impulses, notices, other, sessions, records = [], [], defaultdict(Counter), [], defaultdict(list)
    for role, key, started, stopped, clean, options, packets in captures:
        found, status, rest, numbered = decode(role, packets)
        impulses += found; notices += status; other[role] += rest
        records[role] += [x for x in numbered if (since is None or x[1] >= since) and (until is None or x[1] <= until)]
        sessions.append((role, started, stopped, clean, options.get('Device', ''), len(packets)))
    impulses = [x for x in impulses if (since is None or x[3] >= since) and (until is None or x[3] <= until)]
    notices = [x for x in notices if (since is None or x[0] >= since) and (until is None or x[0] <= until)]
    clocks = offsets(impulses, limit)
    groups = presses(impulses, clocks)
    used = [x for x in CHANNELS if x[0] in roles or any(x in g for g in groups)]
    both = sum(1 for g in groups if len({c for _, c in g}) == 2)
    together = len(groups) > 0 and both * 2 >= len(groups)
    rows = []
    for group in groups:
        expected = used if together else [x for x in used if x[1] in {c for _, c in group}]
        rows.append((press_time(group, clocks), group, [x for x in expected if x not in group]))
    return {'sessions': sessions, 'notices': sorted(notices), 'other': other, 'clocks': clocks, 'used': used, 'together': together, 'rows': rows, 'records': records}


def periodic(result, interval):
    """With a synchronized signal every interval seconds: signals that no device delivered, input between two signals, and
    each device clock's difference from the full interval at the start and the end."""
    step, rows, clocks = interval * SECOND, result['rows'], result['clocks']
    if not rows: return [], [], []
    # The signal's place within the interval on A's clock, whatever the clock was set to.
    phase = statistics.median_low([(at + step // 2) % step - step // 2 for at, _, _ in rows])
    numbers, between = {}, []
    for at, group, _ in rows:
        number = (at - phase + step // 2) // step
        if abs(at - phase - number * step) > TOLERANCE or number in numbers: between.append(at)
        else: numbers[number] = group
    absent = [number * step + phase for number in range(min(numbers), max(numbers) + 1) if number not in numbers]
    drift = []
    for role in ('A', 'B', 'HandStart', 'HandFinish'):
        points = [(number, next(g[x][0][2] for x in sorted(g) if x[0] == role) - number * step) for number, g in sorted(numbers.items()) if any(x[0] == role for x in g)]
        if len(points) < 2: continue
        tenth = max(1, len(points) // 10)
        first, last = (statistics.median_low([x for _, x in part]) for part in (points[:tenth], points[-tenth:]))
        hours = (points[-1][0] - points[0][0]) * interval / 3600
        drift.append((role, first, last, (last - first) / 10_000 / hours))
    return absent, between, drift


def cell(group, channel, at, clocks):
    items = group.get(channel)
    if not items: return ''
    return milliseconds(items[0][2] - clocks[channel[0]] - at) + (f' ({len(items)}x)' if len(items) > 1 else '')


def spread(values):
    return f'{milliseconds(min(values))} … {milliseconds(max(values))}'


def summary(result, expect, missing_devices, interval=None):
    rows, clocks, used = result['rows'], result['clocks'], result['used']
    out = []
    counts = {x: sum(len(g.get(x, [])) for _, g, _ in rows) for x in CHANNELS}
    lost = [(at, missing) for at, _, missing in rows if missing]
    repeated = [(at, x) for at, g, _ in rows for x in g if len(g[x]) > 1]
    out += ['| Channel | Impulses |' + (' Expected |' if expect else ''), '|---|---:|' + ('---:|' if expect else '')]
    for x in CHANNELS:
        if x in used or x[0] in missing_devices:
            out.append(f'| {NAMES[x[0]]} C{x[1]} | {counts[x]} |' + (f' {expect} |' if expect else ''))
    out += ['', f"Presses: {len(rows)} ({'all channels at once' if result['together'] else 'start and finish apart'}), complete: {len(rows) - len(lost)}, incomplete: {len(lost)}."]
    silent = {at: [r for r in sorted({r for r, _ in missing}) if unrecorded(result['records'].get(r, []), at + clocks[r])] for at, missing in lost}
    for at, missing in lost:
        out.append(f"- {clock(at)}: missing {', '.join(f'{NAMES[r]} C{c}' for r, c in missing)}"
            + (f" (not recorded by {' and '.join(NAMES[r] for r in silent[at])} either: the record numbers run on)" if silent[at] else ''))
    for at, x in repeated: out.append(f'- {clock(at)}: {NAMES[x[0]]} C{x[1]} more than once within {TOLERANCE * 1000 // SECOND} ms (contact bounce or repeated input)')
    out += ['', '| Device | Clock against A | Spread after removing it (ms) | Change first to last tenth (ms) | Arrival later than its fastest (ms): median / max |', '|---|---:|---:|---:|---:|']
    for role in ('A', 'B', 'HandStart', 'HandFinish'):
        items = [(at, g[x][0]) for at, g, _ in rows for x in g if x[0] == role]
        if not items: continue
        delays = [x[3] + local_shift(x[3]) - x[2] for _, x in items]
        late = [x - min(delays) for x in delays]
        text = f"{milliseconds(int(statistics.median_low(late)), 0)[1:].rstrip('.')} / {milliseconds(max(late), 0)[1:].rstrip('.')}"
        pairs = [(g[x][0][2] - g[('A', x[1])][0][2] - clocks[role]) for _, g, _ in rows for x in g if x[0] == role and ('A', x[1]) in g]
        if role == 'A': out.append(f'| A | – | – | – | {text} |'); continue
        tenth = max(1, len(pairs) // 10)
        change = milliseconds(int(statistics.median_low(pairs[-tenth:]) - statistics.median_low(pairs[:tenth]))) if pairs else '–'
        out.append(f"| {NAMES[role]} | {milliseconds(clocks[role])} ms | {spread(pairs) if pairs else '–'} | {change} | {text} |")
    arrivals = [(x, sorted(g[x][0][3] - min(g[c][0][3] for c in g if c[0] == 'A') for _, g, _ in rows if x in g and any(c[0] == 'A' for c in g))) for x in used if x[0] != 'A']
    if any(v for _, v in arrivals): out += ['', '| Received after A (ms) | Median | 90 % within | Longest |', '|---|---:|---:|---:|']
    out += [f"| {NAMES[x[0]]} C{x[1]} | " + ' | '.join(milliseconds(y, 0).rstrip('.') for y in (statistics.median_low(v), v[(len(v) * 9 + 9) // 10 - 1], v[-1])) + ' |' for x, v in arrivals if v]
    out.append('')
    gaps = {role: skipped(records) for role, records in result['records'].items()}
    for role, records in result['records'].items():
        if records and len({x[2] for x in records}) > 1: out.append(f"{NAMES[role]}: record numbers {records[0][2]:04}–{records[-1][2]:04}, " + ('missing ' + ', '.join(f'{a:04}' + (f'–{b:04}' if b > a else '') for a, b in gaps[role]) if gaps[role] else 'none missing: everything the device recorded was received') + '.')
    for role in ('A', 'B'):
        same = [g[(role, 1)][0][2] - g[(role, 0)][0][2] for _, g, _ in rows if (role, 0) in g and (role, 1) in g]
        if same: out.append(f'\n{role}: C1 − C0 of the same press {spread(same)} ms ({len(same)} presses).')
    absent, between = [], []
    if interval:
        absent, between, drift = periodic(result, interval)
        if rows: out.append(f"\nSignal every {interval} s: {clock(rows[0][0], 0).rstrip('.')} – {clock(rows[-1][0], 0).rstrip('.')}, signals that no device delivered: {len(absent)}, input between signals: {len(between)}.")
        out += [f'- {clock(at)}: no device' for at in absent] + [f'- {clock(at)}: between signals' for at in between]
        if drift: out += ['', '| Device clock against the signal | At the start (ms) | At the end (ms) | Drift (ms/h) |', '|---|---:|---:|---:|']
        out += [f'| {NAMES[role]} | {milliseconds(first)} | {milliseconds(last)} | {rate:+.2f} |' for role, first, last, rate in drift]
    ways = Counter(x[4] for _, g, _ in rows for role, c in g for x in g[(role, c)] if role.startswith('Hand'))
    if ways: out.append('\nALGE Results triggers first received by ' + ', '.join(f"{'realtime push' if k == 'push' else 'history check'}: {v}" for k, v in ways.items()) + '.')
    if result['notices']:
        out.append('\nConnection notices:')
        out += [f'- {clock(at + local_shift(at), 0).rstrip(".")} {NAMES[role]}: {text}' for at, role, text in result['notices']]
    unread = {NAMES[r]: dict(c) for r, c in result['other'].items() if c}
    if unread: out.append('\nOther device lines (digits as #): ' + '; '.join(f"{r}: " + ', '.join(f'`{k}` × {v}' for k, v in c.items()) for r, c in unread.items()))
    wrong = [x for x in used if expect and counts[x] != expect]
    gaps = sum(len(x) for x in gaps.values())
    own = sum(1 for at, missing in lost if set(silent[at]) == {r for r, _ in missing})
    passed = bool(rows) and not (lost or missing_devices or wrong or repeated or absent or between or gaps)
    if passed: verdict = 'PASSED: every press was received from every channel' + (f', {expect} per channel.' if expect else '.')
    elif rows and not (lost or missing_devices or repeated or absent or between or gaps): verdict = f'NO LOSS, but the number of presses is not {expect}: every press was received from every channel.'
    else: verdict = 'FAILED: ' + '; '.join(x for x in [
        not rows and 'no presses', lost and f'{len(lost)} incomplete presses' + (f' ({own} of them not recorded by the devices themselves)' if own else ''),
        gaps and f'device records lost on the way in {gaps} places', repeated and f'{len(repeated)} repeated impulses',
        absent and f'{len(absent)} signals that no device delivered', between and f'{len(between)} times input between signals',
        missing_devices and 'nothing received from ' + ', '.join(NAMES[x] for x in missing_devices)] if x) + '.'
    return out + ['', '**' + verdict + '**'], passed


def table(result):
    used, clocks = result['used'], result['clocks']
    out = ['| # | Time (clock of A) | ' + ' | '.join(f'{NAMES[r]} C{c}' for r, c in used) + ' |', '|---:|---|' + '---:|' * len(used)]
    for number, (at, group, missing) in enumerate(result['rows'], 1):
        out.append(f'| {number} | {clock(at)} | ' + ' | '.join('**MISSING**' if x in missing else cell(group, x, at, clocks) for x in used) + ' |')
    return out


def instant(text, now):
    """HH:MM:SS local time today as UTC ticks."""
    hours, minutes, seconds = (int(x) for x in text.split(':'))
    local = now + local_shift(now)
    return local - local % DAY + (hours * 3600 + minutes * 60 + seconds) * SECOND - local_shift(now)


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument('--file', required=True, help='test event file (.ost)')
    parser.add_argument('--expect', type=int, help='presses per channel')
    parser.add_argument('--interval', type=int, help='seconds between the signals of a synchronized source, for example 60')
    parser.add_argument('--max-offset', type=int, default=5, help='largest clock difference between the devices, in seconds')
    parser.add_argument('--minutes', type=int, help='with --watch: ends after this time')
    parser.add_argument('--since', help='only input received from this local time on (HH:MM:SS, today)')
    parser.add_argument('--until', help='only input received up to this local time (HH:MM:SS, today)')
    parser.add_argument('--roles', default='A,B,HandStart,HandFinish', help='devices that must deliver')
    parser.add_argument('--watch', action='store_true', help='follow the file and print each press; ends --quiet seconds after the last one, once --expect is reached')
    parser.add_argument('--quiet', type=int, default=20)
    parser.add_argument('--idle', type=int, default=900, help='with --watch: also ends after this many seconds without any input')
    parser.add_argument('--report', help='write the result as Markdown')
    args = parser.parse_args(argv)
    sys.stdout.reconfigure(encoding='utf-8', line_buffering=True)
    now = time.time_ns() // 100
    since, until = (x and instant(x, now) for x in (args.since, args.until))
    roles = [x for x in args.roles.split(',') if x]
    shown, changed, known, result = 0, time.monotonic(), None, None
    end = time.monotonic() + args.minutes * 60 if args.minutes else None
    while True:
        began = time.monotonic()
        try: result = analyze(read_file(args.file), since, until, args.max_offset * SECOND, roles)
        except sqlite3.OperationalError as error:
            if not args.watch: raise
            result = result or analyze([])  # the application is just closing or opening its connection
            print('waiting:', error, file=sys.stderr) if known is None else None
        if not args.watch: break
        state = sum(len(x) for _, g, _ in result['rows'] for x in g.values())
        if state != known: known, changed = state, time.monotonic()
        settled = time.monotonic() - changed
        rows = result['rows']
        # The newest press is shown once its slower devices have had time to deliver it.
        ready = len(rows) if settled > 6 else max(shown, len(rows) - 1)
        for number in range(shown, ready):
            at, group, missing = rows[number]
            print(f'{number + 1:3} {clock(at)}  ' + '  '.join(f"{NAMES[x[0]]} C{x[1]} {'MISSING' if x in missing else cell(group, x, at, result['clocks']) or '-'}" for x in result['used']))
        shown = max(shown, ready)
        complete = args.expect and result['used'] and all(sum(len(g.get(x, [])) for _, g, _ in rows) >= args.expect for x in result['used'])
        if complete and settled > args.quiet or settled > args.idle or end and time.monotonic() > end: break
        time.sleep(max(2, 4 * (time.monotonic() - began)))  # a long recording takes longer to read
    missing_devices = [x for x in roles if not any(x == r for _, g, _ in result['rows'] for r, _ in g)]
    lines, passed = summary(result, args.expect, missing_devices, args.interval)
    print('\n' + '\n'.join(lines))
    if args.report: Path(args.report).write_text('\n'.join(['## Presses', '', 'The first impulse of each press is the time; the other cells are differences from it in milliseconds after removing each device\'s constant clock offset.', ''] + table(result) + ['', '## Result', ''] + lines) + '\n', encoding='utf-8')
    return 0 if passed else 1


if __name__ == '__main__':
    sys.exit(main())
