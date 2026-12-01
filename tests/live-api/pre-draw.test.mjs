import {test} from 'node:test';
import assert from 'node:assert/strict';
import {readFileSync} from 'node:fs';
import {validate} from './schema.mjs';
import '../../src/OpenSkiTime.LiveTiming.Server/wwwroot/live-sync.js';
import '../../src/OpenSkiTime.LiveTiming.Server/wwwroot/live-favorites.js';

const entries = [
  {id: 'one', lastName: 'TESTER', firstName: 'Demo'},
  {id: 'two', lastName: 'TESTER', firstName: 'Demo'}
];
const state = {phase: 'preDraw', generation: 'one', revision: 1, resyncSince: null};
const preDraw = {entriesPublished: true, entries};

test('a beacon with a different status hides names even if the generation and revision agree', () => {
  const missed = livePreDrawBeacon(state, {status: 'Live', generation: 'one', revision: 1}, false, 500);
  assert.equal(missed.resync, true);
  assert.deepEqual(livePreDrawEntries(preDraw, missed.hideEntries), []);
  const matching = {status: 'PreDraw', generation: 'one', revision: 1};
  const whileWaiting = livePreDrawBeacon(missed.sync, matching, true, 600);
  assert.equal(whileWaiting.hideEntries, true);
  assert.equal(whileWaiting.resync, false);
  assert.equal(livePreDrawBeacon(missed.sync, matching, true, 30500).resync, true);
});

test('withheld and absent entry lists produce no rows', () => {
  assert.deepEqual(livePreDrawEntries(preDraw, false), entries);
  assert.deepEqual(livePreDrawEntries({...preDraw, entriesPublished: false}, false), []);
  assert.deepEqual(livePreDrawEntries(null, false), []);
});

test('duplicate name matches are counted and expire after sixty seconds', () => {
  const favorite = liveFavoriteOf(entries[0]);
  const match = {entries, expires: 61000};
  assert.equal(livePreDrawFavoriteCount(match, favorite, 60999), 2);
  assert.equal(livePreDrawFavoriteCount(match, favorite, 61000), 0);
  assert.equal(livePreDrawFavoriteCount(null, favorite, 1000), 0);
});

test('the v2 schema requires a pre-draw payload and disallows withheld entries', () => {
  const load = name => JSON.parse(readFileSync(new URL('../../website/live-api/' + name, import.meta.url), 'utf8'));
  const v2 = load('live-api-v2.schema.json');
  const references = {'./live-api.schema.json': load('live-api.schema.json')};
  const competition = {
    name: 'Synthetic GS', place: 'Test slope', discipline: 'GS', date: '2026-12-01',
    isFis: false, codex: '', gender: 'A', category: '', intermediateCount: 0, slope: '', runCount: 1
  };
  const entry = {...entries[0], nation: 'FIN', club: '', fisCode: '', category: ''};
  const payload = {
    status: 'PreDraw', generation: 'g1', revision: 1, state: null,
    preDraw: {version: 1, competition, entriesPublished: true, entries: [entry],
      updatedAt: '2026-12-01T08:00:00Z', paused: false}
  };
  const verify = message => validate(v2, 'SyncMessage', message, references);
  assert.deepEqual(verify(payload), []);
  assert.notDeepEqual(verify({...payload, preDraw: {...payload.preDraw, entriesPublished: false}}), []);
  assert.notDeepEqual(verify({...payload, status: 'Awaiting'}), []);
});
test('a later list refresh supersedes a pending favorite read, and a race replacement affects only that race', () => {
  const refresh = liveFavoriteRefresh();
  const first = refresh.begin();
  const oldA = refresh.track('A', first);
  const oldB = refresh.track('B', first);
  const next = refresh.begin();
  const withdrawnA = refresh.track('A', next);
  const slowerB = refresh.track('B', next);
  assert.equal(oldA(), false);
  assert.equal(oldB(), false);
  assert.equal(withdrawnA(), true);
  const latestA = refresh.track('A', next);
  assert.equal(withdrawnA(), false);
  assert.equal(latestA(), true);
  assert.equal(slowerB(), true);
  refresh.begin(); // Offline, a failed list, and a version downgrade all revoke pending requests.
  assert.equal(latestA(), false);
  assert.equal(slowerB(), false);
});

test('v2 recovers a missed pre-draw publication while awaiting, preserving v1 beacon semantics', () => {
  const connection = {};
  const awaiting = liveSyncFull(liveSyncConnect(null, connection), connection, {status: 'Awaiting'}).sync;
  const beacon = {status: 'PreDraw', generation: 'g1', revision: 1};
  assert.equal(liveSyncBeacon(awaiting, connection, beacon, 100, 2).resync, true);
  assert.equal(liveSyncBeacon(awaiting, connection, beacon, 100, 1).resync, false);
  assert.equal(liveSyncBeacon(awaiting, connection, {status: 'Awaiting'}, 100, 2).resync, false);
  const preDraw = {...awaiting, phase: 'preDraw', generation: 'g1', revision: 1};
  assert.equal(liveSyncBeacon(preDraw, connection, beacon, 100, 2).resync, false);
  assert.equal(liveSyncBeacon(preDraw, connection, {...beacon, revision: 2}, 100, 2).resync, true);
  assert.equal(liveSyncDelta(preDraw, connection, {generation: 'g1', revision: 2}, 100).resync, true);
});

test('withdrawing one race aborts its read without interfering with another race', () => {
  const refresh = liveFavoriteRefresh();
  const epoch = refresh.begin();
  const a = refresh.track('A', epoch), b = refresh.track('B', epoch);
  refresh.invalidate('A');
  assert.equal(a.signal.aborted, true);
  assert.equal(a(), false);
  assert.equal(b.signal.aborted, false);
  assert.equal(b(), true);
  refresh.begin();
  assert.equal(b.signal.aborted, true);
  assert.equal(b(), false);
});
