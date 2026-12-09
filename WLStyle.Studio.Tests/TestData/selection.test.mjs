// Node unit test for the shared selection store. Run with:
//   node --test WLStyle.Studio.Tests/TestData/selection.test.mjs
// The store is pure state, so every rule behind linked selection is pinned here without a browser.

import test from 'node:test';
import assert from 'node:assert/strict';
import {
  createSelectionStore,
  nearestTradeIndex,
  normalizeTrade,
  normalizeTrades,
  spanDistance,
  tradeKey
} from '../../WLStyle.Studio/wwwroot/js/selection.js';

const first = {
  Symbol: 'SPY R735QTJ8XC9X',
  EntryTimeUtc: '2013-10-07T14:57:00Z',
  ExitTimeUtc: '2013-10-07T15:05:00Z',
  Quantity: 1,
  EntryPrice: 145.47342545,
  ExitPrice: 145.248622534,
  Fees: 2,
  EntryBasis: 145.4734,
  NetProfit: -0.22,
  ReturnPercent: -0.15,
  BarsHeld: 8,
  Direction: 'Long'
};
const second = {
  Symbol: 'SPY R735QTJ8XC9X',
  EntryTimeUtc: '2013-10-07T15:35:00Z',
  ExitTimeUtc: '2013-10-07T16:04:00Z',
  Quantity: 1,
  EntryPrice: 145.4,
  ExitPrice: 145.35,
  Fees: '2',
  EntryBasis: '145.4',
  NetProfit: '-0.05',
  ReturnPercent: '-0.03',
  BarsHeld: 29
};

const trades = normalizeTrades([first, second]);

test('a row is read once into the shape every linked view uses, whatever its casing', () => {
  const trade = normalizeTrade(first);
  assert.equal(trade.symbol, 'SPY R735QTJ8XC9X');
  assert.equal(trade.entrySeconds, Math.floor(Date.parse('2013-10-07T14:57:00Z') / 1000));
  assert.equal(trade.exitSeconds, Math.floor(Date.parse('2013-10-07T15:05:00Z') / 1000));
  assert.equal(trade.entryPrice, 145.47342545);
  assert.equal(trade.barsHeld, 8);
  assert.equal(trade.direction, 'Long');
  assert.equal(trade.key, tradeKey('SPY R735QTJ8XC9X', '2013-10-07T14:57:00Z', '2013-10-07T15:05:00Z'));

  const camel = normalizeTrade({
    symbol: 'SPY', entryTimeUtc: '2013-10-07T14:57:00Z', exitTimeUtc: '2013-10-07T15:05:00Z',
    quantity: '1', entryPrice: '145.5', exitPrice: '146', fees: '1', netProfit: '0.5',
    returnPercent: '0.34', barsHeld: '8'
  });
  assert.equal(camel.quantity, 1, 'numeric strings become numbers');
  assert.equal(camel.barsHeld, 8);
  assert.equal(camel.direction, null, 'an absent Direction is null, never inferred');

  const wrapped = normalizeTrade({ ...first, Direction: { value: 'Short', reason: null } });
  assert.equal(wrapped.direction, 'Short', 'a SourceValue direction keeps its value');
});

test('a row with no symbol or no time cannot be placed and is dropped', () => {
  assert.equal(normalizeTrade(null), null);
  assert.equal(normalizeTrade({ Symbol: 'SPY', EntryTimeUtc: '2013-10-07T14:57:00Z' }), null);
  assert.equal(normalizeTrade({ EntryTimeUtc: '2013-10-07T14:57:00Z', ExitTimeUtc: '2013-10-07T15:05:00Z' }), null);
  assert.equal(normalizeTrade({ ...first, EntryTimeUtc: 'not a time' }), null);
  assert.equal(normalizeTrades(null).length, 0);
  assert.deepEqual(normalizeTrades([first, { Symbol: 'X' }]).length, 1);
});

test('an exit before its entry still gives one span to frame and shade', () => {
  const inverted = normalizeTrade({ ...first, ExitTimeUtc: '2013-10-07T14:00:00Z' });
  assert.equal(inverted.exitSeconds, inverted.entrySeconds);
});

test('excursions are read only when the trade document carries them', () => {
  const plain = normalizeTrade(first);
  assert.equal(plain.mae, null, 'an absent MAE is null, not a zero the user could read as data');
  assert.equal(plain.mfe, null);

  assert.equal(normalizeTrade({ ...first, Mae: -1.25, Mfe: 2.5 }).mae, -1.25);
  assert.equal(normalizeTrade({ ...first, mae: '-1.25', mfe: '2.5' }).mfe, 2.5);
  assert.equal(normalizeTrade({ ...first, maxAdverseExcursion: 3 }).mae, 3,
    'the longer spelling is accepted too');
  assert.equal(normalizeTrade({ ...first, Mae: 0 }).mae, 0, 'a recorded zero is data, not a placeholder');
  assert.equal(normalizeTrade({ ...first, Mae: 'n/a' }).mae, null);
});

test('the trade open at a moment wins, otherwise the nearest one does', () => {
  const inside = trades[0].entrySeconds + 60;
  assert.equal(nearestTradeIndex(trades, inside), 0, 'a trade that is open at that time is the answer');
  assert.equal(nearestTradeIndex(trades, trades[0].exitSeconds), 0, 'either end of the span counts');
  assert.equal(nearestTradeIndex(trades, trades[0].entrySeconds - 60), 0, 'before the first trade');
  assert.equal(nearestTradeIndex(trades, trades[1].exitSeconds + 3600), 1, 'after the last trade');
  assert.equal(nearestTradeIndex([], 0), -1);
  assert.equal(nearestTradeIndex(trades, NaN), -1);
  assert.equal(spanDistance(trades[0], inside), 0);
  assert.equal(spanDistance(trades[0], trades[1].entrySeconds), trades[1].entrySeconds - trades[0].exitSeconds);
});

test('the store selects, steps and clears, and tells its listeners once per change', () => {
  const store = createSelectionStore();
  const seen = [];
  const stop = store.subscribe((snapshot) => seen.push(snapshot));
  assert.equal(store.get(), null);

  store.setTrades(trades);
  assert.equal(seen.length, 1, 'filling the list is a change');
  assert.deepEqual(seen[0], null, 'no trade is selected by merely having trades');

  store.select(1);
  assert.equal(store.get().index, 1);
  assert.equal(store.get().count, 2);
  assert.equal(seen.length, 2);

  store.select(1);
  assert.equal(seen.length, 2, 'reselecting the same trade is not a change');

  store.next();
  assert.equal(store.get().index, 1, 'next stops at the last trade');
  store.previous();
  assert.equal(store.get().index, 0);
  store.previous();
  assert.equal(store.get().index, 0, 'previous stops at the first trade');

  store.selectKey(trades[1].key);
  assert.equal(store.get().index, 1);
  store.clear();
  assert.equal(store.get(), null);
  assert.equal(seen.length, 5);

  store.clear();
  assert.equal(seen.length, 5, 'clearing an empty selection is not a change');

  stop();
  store.select(0);
  assert.equal(seen.length, 5, 'unsubscribing stops the notifications');
});

test('two views loading the same rows do not fight over the selection', () => {
  const store = createSelectionStore();
  store.setTrades(trades);
  store.select(1);
  let notified = 0;
  store.subscribe(() => { notified += 1; });

  store.setTrades(normalizeTrades([first, second]));
  assert.equal(notified, 0, 'an identical list is a no-op');
  assert.equal(store.get().index, 1, 'the selection survives the second load');

  store.setTrades(normalizeTrades([second, first]));
  assert.equal(store.get().trade.key, trades[1].key, 'a reordered list keeps the same trade selected');
  assert.equal(store.get().index, 0);

  store.setTrades([]);
  assert.equal(store.get(), null, 'a result without trades drops the selection');
});

test('selecting by time is what a click on an equity point needs', () => {
  const store = createSelectionStore();
  store.setTrades(trades);
  store.selectNearest(trades[1].entrySeconds + 30);
  assert.equal(store.get().index, 1);
  store.selectNearest(trades[0].entrySeconds - 3600);
  assert.equal(store.get().index, 0);
  assert.equal(store.nearestIndex(NaN), -1);
});
