// Node unit test for the per-symbol statistics. Run with:
//   node --test WLStyle.Studio.Tests/TestData/bysymbol.test.mjs
// Win, loss and flat are defined by net profit; totals must equal the closed trades.

import test from 'node:test';
import assert from 'node:assert/strict';
import { bySymbol } from '../../WLStyle.Studio/wwwroot/js/bysymbol.js';

function trade(overrides) {
  return {
    key: 'k', symbol: 'SPY', netProfit: 100, returnPercent: 1.5, fees: 1, barsHeld: 10,
    ...overrides
  };
}

test('rows are per symbol, sorted, with wins, losses and flat defined by net profit', () => {
  const trades = [
    trade({ symbol: 'QQQ', netProfit: -50, returnPercent: -1, fees: 2, barsHeld: 4 }),
    trade({ symbol: 'SPY', netProfit: 100, returnPercent: 2, fees: 1, barsHeld: 10 }),
    trade({ symbol: 'SPY', netProfit: 0, returnPercent: 0, fees: 1, barsHeld: 2 }),
    trade({ symbol: 'SPY', netProfit: -25, returnPercent: -0.5, fees: 1, barsHeld: 6 }),
    trade({ symbol: 'QQQ', netProfit: 75, returnPercent: 3, fees: 2, barsHeld: 8 })
  ];
  const { rows } = bySymbol(trades);
  assert.deepEqual(rows.map((row) => row.symbol), ['QQQ', 'SPY']);

  const qqq = rows[0];
  assert.equal(qqq.trades, 2);
  assert.equal(qqq.wins, 1);
  assert.equal(qqq.losses, 1);
  assert.equal(qqq.flat, 0);
  assert.equal(qqq.winRate, 0.5);
  assert.equal(qqq.netProfit, 25);
  assert.equal(qqq.avgReturnPercent, 1); // (-1 + 3) / 2
  assert.equal(qqq.fees, 4);
  assert.equal(qqq.avgBarsHeld, 6); // (4 + 8) / 2

  const spy = rows[1];
  assert.equal(spy.trades, 3);
  assert.equal(spy.wins, 1);
  assert.equal(spy.losses, 1);
  assert.equal(spy.flat, 1, 'exactly zero net profit is flat');
  assert.equal(spy.winRate, 1 / 3);
  assert.equal(spy.netProfit, 75);
  assert.equal(spy.avgBarsHeld, 6); // (10 + 2 + 6) / 3
});

test('totals equal the closed trades', () => {
  const trades = [
    trade({ symbol: 'SPY', netProfit: 100, returnPercent: 2, fees: 1, barsHeld: 10 }),
    trade({ symbol: 'QQQ', netProfit: -50, returnPercent: -1, fees: 2, barsHeld: 4 }),
    trade({ symbol: 'SPY', netProfit: 25, returnPercent: 0.5, fees: 3, barsHeld: 2 })
  ];
  const { rows, totals } = bySymbol(trades);
  assert.equal(totals.trades, 3);
  assert.equal(rows.reduce((sum, row) => sum + row.trades, 0), totals.trades);
  assert.equal(totals.wins, 2);
  assert.equal(totals.losses, 1);
  assert.equal(totals.flat, 0);
  assert.equal(totals.netProfit, 75);
  assert.equal(rows.reduce((sum, row) => sum + row.netProfit, 0), totals.netProfit);
  assert.equal(totals.fees, 6);
  assert.equal(totals.avgReturnPercent, 0.5); // (2 - 1 + 0.5) / 3
  assert.equal(totals.avgBarsHeld, 16 / 3);
  assert.equal(totals.winRate, 2 / 3);
});

test('a trade with no recorded net profit is counted but unclassified, never a guessed zero', () => {
  const trades = [
    trade({ symbol: 'SPY', netProfit: null }),
    trade({ symbol: 'SPY', netProfit: 10 })
  ];
  const { rows, totals } = bySymbol(trades);
  assert.equal(rows[0].trades, 2);
  assert.equal(rows[0].unclassified, 1);
  assert.equal(rows[0].wins, 1);
  assert.equal(rows[0].losses, 0);
  assert.equal(rows[0].flat, 0);
  assert.equal(rows[0].winRate, 1, 'the win rate is over the classified trades');
  assert.equal(rows[0].netProfit, 10, 'the missing value is not summed as zero');
  assert.equal(totals.unclassified, 1);
  assert.equal(totals.trades, 2);
});

test('sides with no recorded value are null, not zero', () => {
  const trades = [trade({ symbol: 'SPY', netProfit: null, returnPercent: null, fees: null, barsHeld: null })];
  const { rows, totals } = bySymbol(trades);
  assert.equal(rows[0].netProfit, null);
  assert.equal(rows[0].avgReturnPercent, null);
  assert.equal(rows[0].fees, null);
  assert.equal(rows[0].avgBarsHeld, null);
  assert.equal(rows[0].winRate, null);
  assert.equal(totals.netProfit, null);
  assert.equal(totals.winRate, null);
});

test('an empty trade list gives no rows and empty totals', () => {
  const { rows, totals } = bySymbol([]);
  assert.deepEqual(rows, []);
  assert.equal(totals.trades, 0);
  assert.equal(totals.netProfit, null);
  assert.equal(bySymbol(null).rows.length, 0);
});
