import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import vm from 'node:vm';

const context = {};
vm.runInNewContext(readFileSync(new URL('../../src/OpenSkiTime.LiveTiming.Server/wwwroot/live-order.js', import.meta.url), 'utf8'), context);
const order = (rows, startOrder) => context.liveResultOrder(rows, startOrder).map(row => row.bib);

test('equal ranks are listed with the higher bib first, independent of start order', () => {
  const startOrder = [1, 2, 3, 4, 5, 6, 7];
  const rows = [
    { bib: 1, rank: 1 }, { bib: 2, rank: 4 }, { bib: 3, rank: 1 }, { bib: 4, rank: 4 },
    { bib: 5, rank: 4 }, { bib: 6, rank: 7 }, { bib: 7, rank: 1 }
  ];
  assert.deepEqual(order(rows, startOrder), [7, 3, 1, 5, 4, 2, 6]);
  assert.deepEqual(order(rows.slice().reverse(), startOrder.slice().reverse()), [7, 3, 1, 5, 4, 2, 6]);
});

test('from Run 2 on the combined rank orders the list, ex aequo with the higher bib first', () => {
  const startOrder = [4, 3, 2, 1, 5];
  // Bib 4 has the fastest Run 2 time but no combined time; bibs 1 and 2 share the best total.
  const rows = [
    { bib: 1, rank: 3, totalRank: 1 }, { bib: 2, rank: 2, totalRank: 1 }, { bib: 3, rank: 4, totalRank: 3 },
    { bib: 4, rank: 1, totalRank: null }, { bib: 5 }
  ];
  assert.deepEqual(context.liveResultOrder(rows, startOrder, row => row.totalRank).map(row => row.bib), [2, 1, 3, 4, 5]);
  assert.deepEqual(order(rows, startOrder), [4, 2, 1, 3, 5]);
});

test('rows without a rank follow the ranked rows in start order and nothing is dropped', () => {
  const startOrder = [30, 10, 20, 40, 50];
  const rows = [{ bib: 10 }, { bib: 50, rank: 2 }, { bib: 20 }, { bib: 40, rank: 1 }, { bib: 30 }];
  assert.deepEqual(order(rows, startOrder), [40, 50, 30, 10, 20]);
  assert.equal(context.liveResultOrder(rows, startOrder).length, rows.length);
});

test('the latest finisher is chosen by the full-precision device finish timestamp', () => {
  const latest = results => context.liveLatestFinish(results)?.bib ?? null;
  // 100 ns ticks beyond 2^53: a Number comparison would treat these two as equal.
  const rows = [
    { bib: 1, status: 'Finished', finishSourceTicks: '639326664491513001', at: '2026-12-12T10:05:00+00:00' },
    { bib: 2, status: 'Finished', finishSourceTicks: '639326664491513002', at: '2026-12-12T10:00:49+00:00' },
    { bib: 3, status: 'OnCourse', finishSourceTicks: null, at: '2026-12-12T10:06:00+00:00' },
    { bib: 4, status: 'DNF', finishSourceTicks: null, at: '2026-12-12T10:07:00+00:00' }
  ];
  assert.equal(latest(rows), 2);
  assert.equal(latest(rows.slice().reverse()), 2);
  // A later correction time does not make an earlier finisher the latest one.
  assert.equal(latest([{ bib: 5, status: 'Finished', finishSourceTicks: '100', at: '2026-12-12T12:00:00+00:00' },
    { bib: 6, status: 'Finished', finishSourceTicks: '200', at: '2026-12-12T10:00:00+00:00' }]), 6);
  // Without device timestamps the publish time decides; no finisher gives null.
  assert.equal(latest([{ bib: 7, status: 'Finished', at: '2026-12-12T10:00:00+00:00' }, { bib: 8, status: 'Finished', at: '2026-12-12T10:01:00+00:00' }]), 8);
  assert.equal(latest(rows.slice(2)), null);
  // Mixed sources: a later manually timed finish (no device timestamp) is still the latest.
  const mixed = [{ bib: 9, status: 'Finished', finishSourceTicks: '100', at: '2026-12-12T10:00:00+00:00' },
    { bib: 10, status: 'Finished', at: '2026-12-12T10:02:00+00:00' }];
  assert.equal(latest(mixed), 10);
  assert.equal(latest(mixed.slice().reverse()), 10);
  // With mixed sources the choice does not depend on the order of the results.
  const three = [{ bib: 11, status: 'Finished', finishSourceTicks: '100', at: '2026-12-12T12:00:00+00:00' },
    { bib: 12, status: 'Finished', at: '2026-12-12T11:00:00+00:00' },
    { bib: 13, status: 'Finished', finishSourceTicks: '200', at: '2026-12-12T10:02:00+00:00' }];
  for (const order of [[0, 1, 2], [0, 2, 1], [1, 0, 2], [1, 2, 0], [2, 0, 1], [2, 1, 0]])
    assert.equal(latest(order.map(i => three[i])), 11);
});

test('the latest outcome can be a DNF or DSQ, chosen by publish time', () => {
  const results = [{ bib: 1, status: 'Finished', finishSourceTicks: '100', at: '2026-12-12T10:00:00+00:00' },
    { bib: 2, status: 'DNF', at: '2026-12-12T10:01:00+00:00' }, { bib: 3, status: 'DNS', at: '2026-12-12T10:02:00+00:00' }];
  assert.equal(context.liveLatestFinish(results).bib, 1);
  assert.equal(context.liveLatestFinish(results, ['Finished', 'DNF', 'DSQ']).bib, 2);
});

test('running time counts tenths from the start instant, or from when the viewer saw the start when that instant is implausible', () => {
  const start = '2026-12-12T10:00:00Z', at = ms => Date.parse(start) + ms;
  // Seen on course within the plausible window: the published start is the origin.
  assert.equal(context.liveClockOrigin(start, at(30_000)), at(0));
  assert.equal(context.liveClockOrigin(start, at(-4_000)), at(0));
  assert.equal(context.liveRunningTime(at(0), at(65_678)), '1:05.6');
  assert.equal(context.liveRunningTime(at(0), at(-2_000)), '0:00.0');
  // A start far ahead of the viewer's clock or long ago (another device clock or date), or none: since the viewer saw it.
  assert.equal(context.liveClockOrigin(start, at(-60_000)), at(-60_000));
  assert.equal(context.liveClockOrigin(start, at(700_000)), at(700_000));
  assert.equal(context.liveClockOrigin(null, at(5_000)), at(5_000));
  assert.equal(context.liveClockOrigin(undefined, at(5_000)), at(5_000));
  // The origin is chosen once: a clock 60 s ahead keeps counting from the first sighting, without jumping back to zero.
  const origin = context.liveClockOrigin(start, at(-60_000));
  assert.equal(context.liveRunningTime(origin, at(-3_000)), '0:57.0');
  assert.equal(context.liveRunningTime(origin, at(10_000)), '1:10.0');
});

test('a later correction of an earlier finisher does not make it the latest outcome', () => {
  // Bib 1 finished at 10:01 and was corrected at 12:00; bib 2 did not finish at 10:05.
  const results = [{ bib: 1, status: 'Finished', finishSourceTicks: '100', startedAt: '2026-12-12T10:00:00Z', hundredths: 6000, at: '2026-12-12T12:00:00Z' },
    { bib: 2, status: 'DNF', at: '2026-12-12T10:05:00Z' }];
  assert.equal(context.liveLatestFinish(results, ['Finished', 'DNF', 'DSQ']).bib, 2);
  assert.equal(context.liveLatestFinish(results.slice().reverse(), ['Finished', 'DNF', 'DSQ']).bib, 2);
});

test('a corrected run time does not move a finisher whose device impulses are published', () => {
  // Bib 1 started 10:00:00 and finished 10:01:00 by its impulses (60 s = 600,000,000 ticks); its time was corrected to
  // 10 minutes. Bib 2 did not finish at 10:05, so it stays the latest outcome.
  const results = [{ bib: 1, status: 'Finished', startSourceTicks: '1000000000', finishSourceTicks: '1600000000',
    startedAt: '2026-12-12T10:00:00Z', hundredths: 60000, at: '2026-12-12T12:00:00Z' }, { bib: 2, status: 'DNF', at: '2026-12-12T10:05:00Z' }];
  assert.equal(context.liveLatestFinish(results, ['Finished', 'DNF', 'DSQ']).bib, 2);
});

test('the next starters follow the furthest racer who started; a late starter comes after them and a DNS marked ahead is not a start', () => {
  const run = (statuses) => ({ startOrder: [1, 2, 3, 4, 5, 6], results: Object.entries(statuses).map(([bib, status]) => ({ bib: Number(bib), status })) });
  const next = (statuses, count) => [...context.liveNextStarters(run(statuses), count)];
  assert.deepEqual(next({}), [1, 2]);
  assert.deepEqual(next({ 1: 'Finished', 2: 'OnCourse' }), [3, 4]);
  // Bib 2 missed its turn: the gate moves on and bib 2 waits after the others.
  assert.deepEqual(next({ 1: 'Finished', 3: 'OnCourse' }, 6), [4, 5, 6, 2]);
  // Bib 5 is marked DNS before it is due; it never moves the position.
  assert.deepEqual(next({ 1: 'DNF', 2: 'OnCourse', 5: 'DNS' }), [3, 4]);
  assert.deepEqual(next({ 1: 'Finished', 2: 'Finished', 3: 'Finished', 4: 'DSQ', 5: 'Review', 6: 'Finished' }), []);
});

test('a run is complete only when every starter has a final status', () => {
  const run = { startOrder: [7, 2], results: [{ bib: 7, status: 'Finished' }] };
  assert.equal(context.liveRunComplete({ startOrder: [], results: [] }), false);
  assert.equal(context.liveRunComplete(run), false);
  const completeWith = status => context.liveRunComplete({ ...run, results: [...run.results, { bib: 2, status }] });
  for (const status of ['Ready', 'OnCourse', 'Review']) assert.equal(completeWith(status), false, status);
  for (const status of ['Finished', 'DNF', 'DSQ', 'DNS', 'NPS']) assert.equal(completeWith(status), true, status);
});

test('completing and reopening a run changes the active class even when the pending racer is hidden', () => {
  const classes = { 9: 'N12', 4: 'N10', 2: 'N12', 6: 'M12' };
  const run = { startOrder: [9, 4, 2, 6], results: [] };
  assert.equal(context.liveActiveClassBib(run), 9);
  run.results.push({ bib: 4, status: 'OnCourse' });
  assert.equal(context.liveActiveClassBib(run), 4);
  run.results = [
    { bib: 9, status: 'Review' }, { bib: 4, status: 'DNS' },
    { bib: 2, status: 'Finished', at: '2026-01-01T10:01:00Z' },
    { bib: 6, status: 'DNF', at: '2026-01-01T10:02:00Z' }
  ];
  const shown = run.results.slice(1);
  const headings = () => Array.from(context.liveClassGroups(shown, bib => classes[bib], run.startOrder, context.liveActiveClassBib(run)), g => g.name);
  assert.deepEqual(headings(), ['M12', 'N12', 'N10']);
  run.results[0].status = 'NPS';
  assert.deepEqual(headings(), ['N12', 'N10', 'M12']);
  run.results[0].status = 'Ready';
  assert.deepEqual(headings(), ['M12', 'N12', 'N10']);
});

test('results of a race with classes list the active class first and the others in start order', () => {
  const classes = { 1: 'N10', 2: 'N10', 3: 'M10', 4: 'M10', 5: 'N12', 6: 'N12' };
  const startOrder = [1, 2, 3, 4, 5, 6];
  const classOf = bib => classes[bib];
  const rows = [{ bib: 2 }, { bib: 1 }, { bib: 4 }, { bib: 3 }, { bib: 6 }, { bib: 5 }];
  const names = groups => Array.from(groups, g => g.name);
  // The latest finisher is in M10: that class first, N10 and N12 follow in start order; rows keep their order in a class.
  const groups = context.liveClassGroups(rows, classOf, startOrder, 3);
  assert.deepEqual(names(groups), ['M10', 'N10', 'N12']);
  assert.deepEqual(Array.from(groups[0].rows, r => r.bib), [4, 3]);
  assert.deepEqual(Array.from(groups[1].rows, r => r.bib), [2, 1]);
  // Without an active racer the classes keep the start order.
  assert.deepEqual(names(context.liveClassGroups(rows, classOf, startOrder, null)), ['N10', 'M10', 'N12']);
  assert.deepEqual(names(context.liveClassGroups(rows, classOf, startOrder, 5)), ['N12', 'N10', 'M10']);
  // Racers without a class form one group; a hidden class (filtered out) does not appear.
  assert.deepEqual(names(context.liveClassGroups([{ bib: 9 }], () => '', [9], 9)), ['']);
  assert.deepEqual(names(context.liveClassGroups(rows.filter(r => classes[r.bib] !== 'M10'), classOf, startOrder, 5)), ['N12', 'N10']);
});
