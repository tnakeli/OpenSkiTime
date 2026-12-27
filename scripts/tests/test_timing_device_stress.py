import base64
import datetime
import importlib.util
import json
from pathlib import Path
import sqlite3
import tempfile
import unittest

spec = importlib.util.spec_from_file_location('timing_device_stress', Path(__file__).parents[1] / 'timing-device-stress.py')
stress = importlib.util.module_from_spec(spec)
spec.loader.exec_module(stress)

UTC = datetime.timezone.utc
START = datetime.datetime(2026, 12, 27, 10, 0, 0, tzinfo=UTC)
MT1 = '100000002'


def stored(at): return at.strftime('%Y-%m-%d %H:%M:%S.%f') + '0+00:00'


def device_time(at): return at.astimezone().strftime('%H:%M:%S.%f')[:-2]


class Bench:
    """An event file with the raw input of A (Timy3), B (Timy) and two hand clocks (two channels of one MT1)."""

    def __init__(self, path):
        self.path = path
        self.rows = {'A': [], 'B': [], 'HandStart': [], 'HandFinish': []}

    def timy(self, role, at, channel, offset_ms=0, split=False, number=1):
        text = f' {number:04} C{channel} {device_time(at + datetime.timedelta(milliseconds=offset_ms))} 00\r'
        for part in ([text[:9], text[9:]] if split else [text]):
            body = json.dumps({'sdkBytes': '', 'sdkTextUtf8': base64.b64encode(part.encode()).decode()}).encode()
            self.rows[role].append((at + datetime.timedelta(milliseconds=30), 'alge-timy-sdk/v1', '1', body))

    def lines(self, role, at, *texts):
        """Device lines as they are, received one after another from the given time on."""
        for number, text in enumerate(texts):
            body = json.dumps({'sdkBytes': '', 'sdkTextUtf8': base64.b64encode((text + '\r').encode()).decode()}).encode()
            self.rows[role].append((at + datetime.timedelta(milliseconds=30 * number), 'alge-timy-sdk/v1', '1', body))

    def mt1(self, at, channel, offset_ms=0, stream='push', late_ms=400):
        stamp = at + datetime.timedelta(milliseconds=offset_ms)
        minutes = int(at.astimezone().utcoffset().total_seconds() // 60)
        trigger = {'deviceId': MT1, 'timestamp': int((stamp - datetime.datetime(1970, 1, 1, tzinfo=UTC)) / datetime.timedelta(microseconds=1)) * 10,
                   'timingChannel': f'C{channel}', 'fallingEdge': True, 'valid': True, 'blocked': False, 'type': 'StartNumberTrigger', 'timeOffset': minutes}
        body = json.dumps({'type': 'ENTITY_ADD', 'dto': trigger} if stream == 'push' else {'status': 0, 'data': [trigger]}).encode()
        for role in ('HandStart', 'HandFinish'):  # both captures of one MT1 receive all its triggers
            self.rows[role].append((at + datetime.timedelta(milliseconds=late_ms), 'alge-results/v1', stream, body))

    def notice(self, role, at, text): self.rows[role].append((at, 'transport-status', 'status', text.encode()))

    def save(self):
        db = sqlite3.connect(self.path)
        db.executescript('''CREATE TABLE TimingCaptures(Id, StartedAt, StoppedAt, CleanStop, OptionsJson);
            CREATE TABLE AuxiliaryCaptures(Id, Role, StartedAt, StoppedAt, CleanStop, OptionsJson);
            CREATE TABLE RawTimingPackets(SessionId, Sequence, ReceivedAt, Protocol, Stream, Bytes);
            CREATE TABLE AuxiliaryRawPackets(SessionId, Sequence, ReceivedAt, Protocol, Stream, Bytes);''')
        for role, rows in self.rows.items():
            if role == 'A': db.execute('INSERT INTO TimingCaptures VALUES(?,?,NULL,0,?)', (role, stored(START), '{}'))
            else: db.execute('INSERT INTO AuxiliaryCaptures VALUES(?,?,?,NULL,0,?)', (role, role, stored(START), '{}'))
            table = 'RawTimingPackets' if role == 'A' else 'AuxiliaryRawPackets'
            for number, (at, protocol, stream, body) in enumerate(rows, 1):
                db.execute(f'INSERT INTO {table} VALUES(?,?,?,?,?,?)', (role, number, stored(at), protocol, stream, body))
        db.commit(); db.close()


class StressTest(unittest.TestCase):
    def setUp(self):
        self.folder = tempfile.TemporaryDirectory()
        self.bench = Bench(Path(self.folder.name) / 'bench.ost')
        self.addCleanup(self.folder.cleanup)

    def run_bench(self, expect, roles=()):
        self.bench.save()
        result = stress.analyze(stress.read_file(self.bench.path), roles=roles)
        lines, passed = stress.summary(result, expect, [x for x in roles if not any(x == r for _, g, _ in result['rows'] for r, _ in g)])
        return result, '\n'.join(lines), passed

    def press(self, number, channels=(0, 1), b=True, hand=(0, 1), gap=7.3):
        at = START + datetime.timedelta(seconds=number * gap + number % 3 * 0.77)
        for channel in channels:
            self.bench.timy('A', at, channel, split=number % 4 == 0)
            if b: self.bench.timy('B', at, channel, offset_ms=-1234.5)
            if channel in hand: self.bench.mt1(at, channel, offset_ms=2500)

    def test_simultaneous_presses_of_devices_with_different_clocks_are_complete(self):
        for number in range(30): self.press(number)
        result, text, passed = self.run_bench(30)
        self.assertTrue(passed, text)
        self.assertTrue(result['together'])
        self.assertEqual(30, len(result['rows']))
        self.assertEqual({'A': 0, 'B': -12345000, 'HandStart': 25000000, 'HandFinish': 25000000}, result['clocks'])
        self.assertIn('| Hand 2 C1 | 30 | 30 |', text)

    def test_a_channel_missing_from_one_press_is_named(self):
        for number in range(12): self.press(number, hand=(0,) if number == 5 else (0, 1), b=number != 8)
        result, text, passed = self.run_bench(12)
        self.assertFalse(passed)
        self.assertEqual([[('HandFinish', 1)], [('B', 0), ('B', 1)]], [missing for _, _, missing in result['rows'] if missing])
        self.assertIn('missing B C0, B C1', text)
        self.assertIn('FAILED: 2 incomplete presses', text)

    def test_a_channel_that_never_delivers_fails_although_its_device_does(self):
        for number in range(3): self.press(number, hand=(0,))
        result, text, passed = self.run_bench(3, roles=('A', 'B', 'HandStart', 'HandFinish'))
        self.assertFalse(passed)
        self.assertEqual([[('HandFinish', 1)]] * 3, [missing for _, _, missing in result['rows']])
        self.assertIn('| Hand 2 C1 | 0 | 3 |', text)
        self.assertIn('nothing received from Hand 2', text)
        self.bench = Bench(Path(self.folder.name) / 'one-channel.ost')
        for number in range(3): self.press(number)
        self.bench.rows['B'] = self.bench.rows['B'][::2]  # only C0 of B
        result, text, passed = self.run_bench(3, roles=('A', 'B', 'HandStart', 'HandFinish'))
        self.assertFalse(passed)
        self.assertEqual([[('B', 1)]] * 3, [missing for _, _, missing in result['rows']])
        self.assertIn('| B C1 | 0 | 3 |', text)

    def test_start_and_finish_pressed_apart_expect_only_their_own_channel(self):
        for number in range(20): self.press(number, channels=(number % 2,))
        result, text, passed = self.run_bench(10)
        self.assertTrue(passed, text)
        self.assertFalse(result['together'])

    def test_a_signal_every_minute_is_not_matched_to_the_next_minute(self):
        for number in range(40): self.press(number, hand=(0, 1) if number else (), gap=60)
        result, _, passed = self.run_bench(None)
        self.assertFalse(passed)
        self.assertEqual(1, sum(1 for _, _, missing in result['rows'] if missing))
        self.assertEqual(25000000, result['clocks']['HandStart'])

    def test_a_minute_that_no_device_delivered_and_the_drift_against_the_signal_are_reported(self):
        for number in range(121):
            if number == 50: continue
            at = START + datetime.timedelta(minutes=number)
            for channel in (0, 1):
                self.bench.timy('A', at, channel, offset_ms=2 + number / 10)  # 6 ms/h
                self.bench.timy('B', at, channel, offset_ms=-1)
                self.bench.mt1(at, channel)
        self.bench.save()
        result = stress.analyze(stress.read_file(self.bench.path))
        lines, passed = stress.summary(result, None, [], interval=60)
        absent, between, drift = stress.periodic(result, 60)
        self.assertFalse(passed)
        self.assertEqual((1, 0), (len(absent), len(between)))
        rates = {role: rate for role, _, _, rate in drift}
        self.assertAlmostEqual(6, rates['A'] , delta=0.7)
        self.assertAlmostEqual(0, rates['B'], delta=0.1)
        self.assertIn('1 signals that no device delivered', lines[-1])

    def test_different_signals_are_never_taken_for_one_signal_and_a_clock_difference(self):
        self.bench.timy('A', START, 0); self.bench.timy('B', START, 0)
        self.bench.mt1(START + datetime.timedelta(seconds=62.5636), 0)
        result, text, passed = self.run_bench(None)
        self.assertFalse(passed)
        self.assertEqual([[('HandStart', 0)], [('A', 0), ('B', 0)]], [missing for _, _, missing in result['rows']])

    def test_the_history_check_never_counts_twice_and_bounce_is_reported(self):
        for number in range(5): self.press(number)
        at = START + datetime.timedelta(seconds=7.3 + 0.77)
        self.bench.mt1(at, 0, offset_ms=2500, stream='cloud', late_ms=9000)
        result, text, passed = self.run_bench(5)
        self.assertTrue(passed, text)
        self.bench = Bench(Path(self.folder.name) / 'bounce.ost')
        for number in range(5): self.press(number)
        self.bench.timy('A', at + datetime.timedelta(milliseconds=40), 0)
        self.bench.notice('B', at, 'Timy USB disconnected')
        result, text, passed = self.run_bench(5)
        self.assertFalse(passed)
        self.assertIn('1 repeated impulses', text)
        self.assertIn('B: Timy USB disconnected', text)

    def record(self, number, at, channel): return f' {number:04} C{channel} {device_time(at)} 00'

    def minutes(self, count, without=lambda minute, channel: False, number=lambda minute, channel: 2 * minute + channel + 1):
        for minute in range(count):
            at = START + datetime.timedelta(minutes=minute)
            self.bench.lines('A', at - datetime.timedelta(seconds=1), device_time(at - datetime.timedelta(seconds=1))[:-3])
            for channel in (0, 1):
                self.bench.timy('B', at, channel, number=2 * minute + channel + 1)
                if not without(minute, channel): self.bench.timy('A', at, channel, number=number(minute, channel))

    def test_a_printed_memory_adds_no_signals_and_an_impulse_given_meanwhile_counts(self):
        self.minutes(4)
        at = START + datetime.timedelta(minutes=4)
        for channel in (0, 1): self.bench.timy('B', at, channel, number=9 + channel)
        old = ['    0001 C0M 01:18:15.97   00', self.record(2, START - datetime.timedelta(hours=5), 1),
            self.record(9, at - datetime.timedelta(seconds=70), 0), self.record(77, at - datetime.timedelta(seconds=40), 1)]  # another day, nearly this time
        own = [self.record(2 * minute + channel + 1, START + datetime.timedelta(minutes=minute), channel) for minute in range(5) for channel in (0, 1)]
        for second in (17, 40): self.bench.lines('A', at + datetime.timedelta(seconds=second), *old, *own, '  ALGE-TIMING', '  TIMY V 24C1')
        result, text, passed = self.run_bench(5)
        self.assertTrue(passed, text)
        self.assertEqual(5, len(result['rows']))
        self.assertIn('`(memory listing: record of another time)` × 8', text)
        self.assertIn('`(memory listing: record already received)` × 18', text)
        self.assertIn('A: record numbers 0001–0010, none missing', text)

    def test_the_record_numbers_tell_a_loose_wire_from_a_record_lost_on_the_way(self):
        self.minutes(6, without=lambda minute, channel: minute == 3, number=lambda minute, channel: 2 * (minute - (minute > 3)) + channel + 1)
        _, text, passed = self.run_bench(None)
        self.assertFalse(passed)
        self.assertIn('missing A C0, A C1 (not recorded by A either', text)
        self.assertIn('1 incomplete presses (1 of them not recorded by the devices themselves)', text)
        self.assertNotIn('lost on the way in', text)
        self.bench = Bench(Path(self.folder.name) / 'lost.ost')
        self.minutes(6, without=lambda minute, channel: minute == 3 and channel == 1)
        _, text, passed = self.run_bench(None)
        self.assertFalse(passed)
        self.assertIn('A: record numbers 0001–0012, missing 0008', text)
        self.assertIn('1 incomplete presses; device records lost on the way in 1 places', text)
        self.assertNotIn('recorded by A', text)

    def test_a_silent_device_fails_and_another_number_of_complete_presses_is_said(self):
        for number in range(6): self.press(number, hand=())
        _, text, passed = self.run_bench(6, roles=('HandStart', 'HandFinish'))
        self.assertFalse(passed)
        self.assertIn('nothing received from Hand 1, Hand 2', text)
        self.bench = Bench(Path(self.folder.name) / 'more.ost')
        for number in range(6): self.press(number)
        _, text, passed = self.run_bench(5)
        self.assertFalse(passed)
        self.assertIn('NO LOSS, but the number of presses is not 5', text)


if __name__ == '__main__':
    unittest.main()
