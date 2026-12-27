import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import test from 'node:test';
import { faults, plant, raceFailed } from '../plant-faults.mjs';

const root = new URL('../../', import.meta.url);

test('every fault can still be planted in the present source', () => {
  assert.ok(Object.keys(faults).length >= 20);
  for (const [name, edits] of Object.entries(faults)) {
    const changed = new Map();
    const read = file => changed.get(file) ?? readFileSync(new URL(file, root), 'utf8').replaceAll('\r\n', '\n');
    assert.doesNotThrow(() => plant(edits, read, (file, text) => {
      assert.notEqual(text, read(file), name);
      changed.set(file, text);
    }), name);
  }
});

test('a fault whose place is missing or not the only one is refused', () => {
  assert.throws(() => plant([['a.cs', 'x', 'y']], () => 'x x', () => {}), /2 times/);
  assert.throws(() => plant([['a.cs', 'x', 'y']], () => 'z', () => {}), /0 times/);
});

test('only a failed race counts as noticed', () => {
  assert.ok(raceFailed('x\nfailed OpenSkiTime.Tests.Rehearsal.RaceReplayTests.ARecordedRace(name: "training") (2s)\n'));
  assert.ok(!raceFailed('Zero tests ran\nfailed [Test Case Cleanup Failure (OpenSkiTime.Tests.Rehearsal.RaceReplayTests)]\nfailed with 1 error(s)'));
});
