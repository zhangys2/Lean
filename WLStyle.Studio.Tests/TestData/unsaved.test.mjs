// Node unit test for the unsaved-state store. Run with:
//   node --test WLStyle.Studio.Tests/TestData/unsaved.test.mjs

import test from 'node:test';
import assert from 'node:assert/strict';
import { createUnsavedStore, deepEqual } from '../../WLStyle.Studio/wwwroot/js/unsaved.js';

test('unsaved code survives switching strategies and is marked per strategy', () => {
  const store = createUnsavedStore();
  store.setCode('A.cs', 'A.cs', 'class A { } // edited', 'class A { }');
  store.setCode('B.cs', 'B.cs', 'class B { }', 'class B { }');

  assert.equal(store.isDirty('A.cs'), true);
  assert.equal(store.isDirty('B.cs'), false, 'identical text is not dirty');
  assert.deepEqual(store.dirtyStrategies(), ['A.cs']);
  assert.deepEqual(store.dirtyCodePaths('A.cs'), ['A.cs']);
  assert.equal(store.codeText('A.cs', 'A.cs'), 'class A { } // edited',
    'the unsaved text is still there after switching away and back');
  assert.equal(store.savedCodeText('A.cs', 'A.cs'), 'class A { }');
});

test('saving clears the dirty mark; typing back to the saved text clears it too', () => {
  const store = createUnsavedStore();
  store.setCode('A.cs', 'A.cs', 'edited', 'saved');
  assert.equal(store.isCodeDirty('A.cs', 'A.cs'), true);
  store.setCode('A.cs', 'A.cs', 'saved', 'saved');
  assert.equal(store.isCodeDirty('A.cs', 'A.cs'), false);
  assert.equal(store.isDirty('A.cs'), false);
  assert.deepEqual(store.dirtyStrategies(), []);
});

test('settings are tracked per strategy and compared deeply', () => {
  const store = createUnsavedStore();
  store.setSettings('A.cs', { symbols: ['SPY'], startingCapital: 100000 }, { symbols: ['SPY'], startingCapital: 100000 });
  assert.equal(store.isSettingsDirty('A.cs'), false);
  store.setSettings('A.cs', { symbols: ['SPY'], startingCapital: 50000 }, { symbols: ['SPY'], startingCapital: 100000 });
  assert.equal(store.isSettingsDirty('A.cs'), true);
  assert.equal(store.isDirty('A.cs'), true);
  assert.deepEqual(store.settings('A.cs').values, { symbols: ['SPY'], startingCapital: 50000 });
  store.clearSettings('A.cs');
  assert.equal(store.isSettingsDirty('A.cs'), false);
  assert.equal(store.isDirty('A.cs'), false);
});

test('code and settings of one strategy are independent of another', () => {
  const store = createUnsavedStore();
  store.setCode('A.cs', 'A.cs', 'edited', 'saved');
  store.setSettings('B.cs', { symbols: ['QQQ'] }, { symbols: ['SPY'] });
  assert.equal(store.isDirty('A.cs'), true);
  assert.equal(store.isDirty('B.cs'), true);
  store.drop('A.cs');
  assert.equal(store.isDirty('A.cs'), false);
  assert.equal(store.isDirty('B.cs'), true, 'dropping one strategy keeps the other');
  store.clear();
  assert.equal(store.isDirty('B.cs'), false);
});

test('a clean entry is pruned so the store does not grow without bound', () => {
  const store = createUnsavedStore();
  store.setCode('A.cs', 'A.cs', 'same', 'same');
  assert.equal(store.isDirty('A.cs'), false);
  assert.deepEqual(store.dirtyStrategies(), []);
  store.setSettings('B.cs', { a: 1 }, { a: 1 });
  assert.deepEqual(store.dirtyStrategies(), []);
});

test('deepEqual compares plain JSON-shaped values', () => {
  assert.equal(deepEqual({ a: [1, { b: 2 }] }, { a: [1, { b: 2 }] }), true);
  assert.equal(deepEqual({ a: [1, { b: 2 }] }, { a: [1, { b: 3 }] }), false);
  assert.equal(deepEqual({ a: 1 }, { a: 1, b: 2 }), false);
  assert.equal(deepEqual([1, 2], [1, 2]), true);
  assert.equal(deepEqual([1, 2], { 0: 1, 1: 2 }), false);
  assert.equal(deepEqual(null, {}), false);
  assert.equal(deepEqual(null, null), true);
});
