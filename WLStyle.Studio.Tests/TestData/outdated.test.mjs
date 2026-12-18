// Node unit test for the "Outdated" comparison. Run with:
//   node --test WLStyle.Studio.Tests/TestData/outdated.test.mjs

import test from 'node:test';
import assert from 'node:assert/strict';
import { compareCode, compareSettings, normalizeLf, outdated } from '../../WLStyle.Studio/wwwroot/js/outdated.js';

const HASH_A = 'a'.repeat(64);
const HASH_B = 'b'.repeat(64);
const HASH_C = 'c'.repeat(64);

function runSource(overrides = {}) {
  return {
    workspacePath: 'Strategy.cs',
    files: [
      { path: 'Strategy.cs', sourceHash: HASH_A, text: 'class Strategy {}\n' },
      { path: 'shared/Helper.cs', sourceHash: HASH_B, text: 'class Helper {}\n' }
    ],
    ...overrides
  };
}

function currentState(overrides = {}) {
  return {
    path: 'Strategy.cs',
    files: [
      { path: 'Strategy.cs', sourceHash: HASH_A },
      { path: 'shared/Helper.cs', sourceHash: HASH_B }
    ],
    ...overrides
  };
}

test('identical code and settings are current', () => {
  const code = compareCode(runSource(), currentState(), null);
  assert.equal(code.status, 'current');
  assert.deepEqual(code.changedFiles, []);
  const settings = compareSettings(
    { symbols: ['SPY'], resolution: 'Minute', startingCapital: 100000, parameters: { Fast: '10' } },
    { symbols: ['SPY'], resolution: 'Minute', startingCapital: 100000, parameters: { Fast: '10' } });
  assert.equal(settings.status, 'current');
  assert.equal(settings.changed, false);
});

test('a changed selected file, shared file, added or removed file is outdated', () => {
  const changedSelected = compareCode(runSource(), currentState({
    files: [
      { path: 'Strategy.cs', sourceHash: HASH_C },
      { path: 'shared/Helper.cs', sourceHash: HASH_B }
    ]
  }), null);
  assert.equal(changedSelected.status, 'outdated');
  assert.deepEqual(changedSelected.changedFiles, ['Strategy.cs']);

  const changedShared = compareCode(runSource(), currentState({
    files: [
      { path: 'Strategy.cs', sourceHash: HASH_A },
      { path: 'shared/Helper.cs', sourceHash: HASH_C }
    ]
  }), null);
  assert.equal(changedShared.status, 'outdated');
  assert.deepEqual(changedShared.changedFiles, ['shared/Helper.cs']);

  const addedShared = compareCode(runSource(), currentState({
    files: [
      { path: 'Strategy.cs', sourceHash: HASH_A },
      { path: 'shared/Helper.cs', sourceHash: HASH_B },
      { path: 'shared/New.cs', sourceHash: HASH_C }
    ]
  }), null);
  assert.equal(addedShared.status, 'outdated');
  assert.deepEqual(addedShared.changedFiles, ['shared/New.cs']);

  const removedShared = compareCode(runSource(), currentState({
    files: [{ path: 'Strategy.cs', sourceHash: HASH_A }]
  }), null);
  assert.equal(removedShared.status, 'outdated');
  assert.deepEqual(removedShared.changedFiles, ['shared/Helper.cs']);
});

test('a rename alone does not mark the code outdated: the selected file is compared by role', () => {
  const renamed = compareCode(runSource(), {
    path: 'Moved.cs',
    files: [
      { path: 'Moved.cs', sourceHash: HASH_A },
      { path: 'shared/Helper.cs', sourceHash: HASH_B }
    ]
  }, null);
  assert.equal(renamed.status, 'current');
});

test('unsaved edits are included: dirty text differing from the run is outdated', () => {
  const dirty = compareCode(runSource(), currentState(), { 'Strategy.cs': 'class Strategy { } // edited\n' });
  assert.equal(dirty.status, 'outdated');
  assert.deepEqual(dirty.changedFiles, ['Strategy.cs']);
});

test('unsaved edits that restore the run exact source are not outdated', () => {
  // The saved file changed since the run, but the editor text is the run's text again.
  const dirty = compareCode(runSource(), currentState({
    files: [
      { path: 'Strategy.cs', sourceHash: HASH_C },
      { path: 'shared/Helper.cs', sourceHash: HASH_B }
    ]
  }), { 'Strategy.cs': 'class Strategy {}\r\n' }); // CRLF normalizes to the run's LF text
  assert.equal(dirty.status, 'current');
});

test('a dirty shared file is compared by text too', () => {
  const dirty = compareCode(runSource(), currentState(), { 'shared/Helper.cs': 'class Helper { } // x\n' });
  assert.equal(dirty.status, 'outdated');
  assert.deepEqual(dirty.changedFiles, ['shared/Helper.cs']);
});

test('a dirty file outside the scoped set does not mark the code outdated', () => {
  const dirty = compareCode(runSource(), currentState(), { 'Other.cs': 'class Other {}\n' });
  assert.equal(dirty.status, 'current');
});

test('a run with no recorded source is unknown, never a guess', () => {
  assert.equal(compareCode(null, currentState(), null).status, 'unknown');
  assert.equal(compareCode(runSource(), null, null).status, 'unknown');
  const noFiles = compareCode({ workspacePath: 'Strategy.cs', files: [] }, currentState(), null);
  assert.equal(noFiles.status, 'outdated', 'the recorded selected file is gone from the record');
});

test('settings compare field by field, with symbols as a set and numbers as numbers', () => {
  const run = {
    symbols: ['SPY', 'QQQ'], resolution: 'Minute', startDate: '2013-10-07', endDate: '2013-10-11',
    startingCapital: 100000, marginFactor: null, sizer: 'Quantity', sizerAmount: null,
    commissionPerShare: 0, slippagePercent: 0, parameters: { Fast: '10', Slow: '30' }
  };
  const same = compareSettings(run, {
    symbols: ['qqq', 'SPY', 'SPY'], resolution: 'Minute', startDate: '2013-10-07', endDate: '2013-10-11',
    startingCapital: 100000.0, marginFactor: null, sizer: 'Quantity', sizerAmount: null,
    commissionPerShare: 0.0, slippagePercent: 0, parameters: { Slow: '30', Fast: '10' }
  });
  assert.equal(same.status, 'current', 'symbol order, duplicates, case and number formatting do not matter');

  const changedCapital = compareSettings(run, { ...run, startingCapital: 50000 });
  assert.equal(changedCapital.status, 'outdated');
  assert.deepEqual(changedCapital.fields, ['startingCapital']);

  const changedSymbols = compareSettings(run, { ...run, symbols: ['SPY'] });
  assert.equal(changedSymbols.status, 'outdated');
  assert.deepEqual(changedSymbols.fields, ['symbols']);

  const changedParameters = compareSettings(run, { ...run, parameters: { Fast: '11', Slow: '30' } });
  assert.equal(changedParameters.status, 'outdated');
  assert.deepEqual(changedParameters.fields, ['parameters']);

  const addedParameter = compareSettings(run, { ...run, parameters: { Fast: '10', Slow: '30', Extra: '1' } });
  assert.equal(addedParameter.status, 'outdated');

  const clearedCapital = compareSettings(run, { ...run, startingCapital: null });
  assert.equal(clearedCapital.status, 'outdated');
  assert.deepEqual(clearedCapital.fields, ['startingCapital']);
});

test('a run with no recorded settings is unknown', () => {
  assert.equal(compareSettings(null, {}).status, 'unknown');
  assert.equal(compareSettings({}, null).status, 'unknown');
});

test('the combined badge says which of the two changed', () => {
  const run = { source: runSource(), settings: { symbols: ['SPY'], resolution: 'Minute' } };
  const current = {
    state: currentState(),
    settings: { symbols: ['SPY'], resolution: 'Daily' },
    unsavedCode: null
  };
  const badge = outdated(run, current);
  assert.equal(badge.outdated, true);
  assert.equal(badge.code.status, 'current');
  assert.equal(badge.settings.status, 'outdated');
  assert.deepEqual(badge.settings.fields, ['resolution']);

  const allCurrent = outdated(run, {
    state: currentState(),
    settings: { symbols: ['SPY'], resolution: 'Minute' },
    unsavedCode: null
  });
  assert.equal(allCurrent.outdated, false);

  const unknownRun = outdated({ source: null, settings: null }, current);
  assert.equal(unknownRun.outdated, false, 'unknown is not outdated');
  assert.equal(unknownRun.code.status, 'unknown');
  assert.equal(unknownRun.settings.status, 'unknown');
});

test('normalizeLf converts CRLF and CR to LF', () => {
  assert.equal(normalizeLf('a\r\nb\rc\n'), 'a\nb\nc\n');
  assert.equal(normalizeLf(null), '');
});
