// Node unit test for the Positions symbol filter. Run with:
//   node --test WLStyle.Studio.Tests/TestData/symbolfilter.test.mjs

import test from 'node:test';
import assert from 'node:assert/strict';
import { filterBySymbol } from '../../WLStyle.Studio/wwwroot/js/symbolfilter.js';

const trades = [
  { key: 'a', symbol: 'SPY' },
  { key: 'b', symbol: 'QQQ' },
  { key: 'c', symbol: 'spy' },
  { key: 'd', symbol: 'IWM' }
];

test('an empty query matches everything and keeps the source order', () => {
  for (const query of ['', '   ', null, undefined]) {
    const result = filterBySymbol(trades, query);
    assert.equal(result.matched, 4);
    assert.equal(result.total, 4);
    assert.deepEqual(result.trades.map((trade) => trade.key), ['a', 'b', 'c', 'd']);
  }
});

test('the match is case-insensitive on the ticker', () => {
  const lower = filterBySymbol(trades, 'spy');
  assert.deepEqual(lower.trades.map((trade) => trade.key), ['a', 'c']);
  assert.equal(lower.matched, 2);
  assert.equal(lower.total, 4);
  const upper = filterBySymbol(trades, 'SPY');
  assert.deepEqual(upper.trades.map((trade) => trade.key), ['a', 'c']);
  const mixed = filterBySymbol(trades, 'SpY');
  assert.deepEqual(mixed.trades.map((trade) => trade.key), ['a', 'c']);
});

test('a substring matches, so "n of N" can be shown', () => {
  const result = filterBySymbol(trades, 's');
  assert.equal(result.matched, 2); // SPY and spy contain an s; QQQ and IWM do not
  assert.equal(result.total, 4);
  const none = filterBySymbol(trades, 'zzz');
  assert.equal(none.matched, 0);
  assert.deepEqual(none.trades, []);
  assert.equal(none.total, 4);
});

test('the filtered list keeps the source order and the trade identities', () => {
  const result = filterBySymbol(trades, 'spy');
  assert.deepEqual(result.trades.map((trade) => trade.key), ['a', 'c'],
    'selection keys and paging stay correct because rows keep their identity and order');
});

test('a non-array input is treated as an empty list', () => {
  assert.deepEqual(filterBySymbol(null, 'spy'), { trades: [], matched: 0, total: 0 });
});
