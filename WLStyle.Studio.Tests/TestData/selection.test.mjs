// Node unit test for the shared selection store. Run with:
//   node --test WLStyle.Studio.Tests/TestData/selection.test.mjs
// The store is pure state, so every rule behind linked selection is pinned here without a browser.

import test from 'node:test';
import assert from 'node:assert/strict';
import {
  createSelectionStore,
  fillTradeIndex,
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
  assert.equal(plain.maePercent, null);
  assert.equal(plain.excursionReason, null, 'a document without the fields states no reason');

  assert.equal(normalizeTrade({ ...first, Mae: -1.25, Mfe: 2.5 }).mae, -1.25);
  assert.equal(normalizeTrade({ ...first, mae: '-1.25', mfe: '2.5' }).mfe, 2.5);
  assert.equal(normalizeTrade({ ...first, maxAdverseExcursion: 3 }).mae, 3,
    'the longer spelling is accepted too');
  assert.equal(normalizeTrade({ ...first, Mae: 0 }).mae, 0, 'a recorded zero is data, not a placeholder');
  assert.equal(normalizeTrade({ ...first, Mae: 'n/a' }).mae, null);
});

// The trades API serves each excursion as a SourceValue ({value, reason}); a raw export carries the
// bare number. Both have to land in the same normalized shape, or the inspector disagrees with the
// Trades table that the API shape already feeds.
test('a SourceValue excursion is unwrapped, and keeps the amount and the percent', () => {
  const trade = normalizeTrade({
    ...first,
    Mae: { value: -2.08646266, reason: null },
    MaePercent: { value: -1.4409, reason: null },
    Mfe: { value: 0.5, reason: null },
    MfePercent: { value: 0.34, reason: null }
  });
  assert.equal(trade.mae, -2.08646266);
  assert.equal(trade.maePercent, -1.4409, 'the percentage is carried as well as the amount');
  assert.equal(trade.mfe, 0.5);
  assert.equal(trade.mfePercent, 0.34);
  assert.equal(trade.excursionReason, null, 'a recorded excursion states no reason');

  const camel = normalizeTrade({
    ...first, mae: { value: -1, reason: null }, maePercent: { Value: -2, Reason: null },
    mfePercent: { value: 3, reason: null }
  });
  assert.equal(camel.mae, -1, 'the camelCase spelling is read too');
  assert.equal(camel.maePercent, -2, 'a SourceValue is unwrapped under either casing');
  assert.equal(camel.mfePercent, 3);
  assert.equal(camel.mfe, null, 'an absent side stays absent');

  const zero = normalizeTrade({ ...first, Mae: { value: 0, reason: null }, MaePercent: { value: 0, reason: null } });
  assert.equal(zero.mae, 0, 'a recorded zero stays a measurement through a SourceValue');
  assert.equal(zero.maePercent, 0);
});

test('a SourceValue with no value keeps its reason, which is not a zero', () => {
  const trade = normalizeTrade({
    ...first,
    Mae: { value: null, reason: 'not recorded by source' },
    MaePercent: { value: null, reason: 'not recorded by source' }
  });
  assert.equal(trade.mae, null);
  assert.equal(trade.maePercent, null);
  assert.equal(trade.excursionReason, 'not recorded by source');

  const both = normalizeTrade({
    ...first,
    Mae: { value: null, reason: null },
    Mfe: { value: null, reason: 'no bar was delivered for this symbol' }
  });
  assert.equal(both.mae, null);
  assert.equal(both.excursionReason, 'no bar was delivered for this symbol',
    'any side may carry the reason');

  const refused = normalizeTrade({ ...first, MfePercent: { value: 'n/a', reason: 'unparsable' } });
  assert.equal(refused.mfePercent, null);
  assert.equal(refused.excursionReason, 'unparsable');

  const recorded = normalizeTrade({
    ...first, Mae: { value: -1.5, reason: null }, MaePercent: { value: null, reason: 'no entry price' }
  });
  assert.equal(recorded.mae, -1.5, 'a reason beside a recorded amount changes nothing');
  assert.equal(recorded.maePercent, null);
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

// Two closed trades can share a symbol and both fill stamps: pyramiding, or a round trip that opens
// and closes on one bar. Identity has to tell them apart, or both rows look selected and picking one
// always lands on the first.
test('trades that share a symbol and both fill times still have their own identity', () => {
  const sameBar = { ...first };
  const [one, two] = normalizeTrades([sameBar, { ...sameBar }]);
  assert.notEqual(one.key, two.key, 'the second row gets its own key');
  assert.equal(one.key, tradeKey('SPY R735QTJ8XC9X', '2013-10-07T14:57:00Z', '2013-10-07T15:05:00Z'),
    'the first row keeps the plain key');
  assert.equal(two.key, `${one.key}|#2`);

  const [a, b, c] = normalizeTrades([sameBar, { ...sameBar }, { ...sameBar }]);
  assert.deepEqual([a.key, b.key, c.key].filter((key, at, all) => all.indexOf(key) === at).length, 3,
    'three rows, three distinct keys');

  const store = createSelectionStore();
  store.setTrades(normalizeTrades([sameBar, { ...sameBar }]));
  store.selectKey(two.key);
  assert.equal(store.get().index, 1, 'picking the duplicate selects the row that was clicked, not the first');
  store.selectKey(one.key);
  assert.equal(store.get().index, 0);

  // A refresh re-reads the same rows in the same order: identity survives it.
  store.selectKey(two.key);
  store.setTrades(normalizeTrades([sameBar, { ...sameBar }]));
  assert.equal(store.get().index, 1, 'the selection survives a re-read of the same rows');
  assert.equal(store.get().trade.key, two.key);
});

test('a producer trade id is the identity when the document carries one', () => {
  const rows = [
    { ...first, TradeId: 'T-1' },
    { ...first, TradeId: 'T-2' },
    { ...first, tradeId: 'T-3' }
  ];
  const trades = normalizeTrades(rows);
  assert.deepEqual(trades.map((trade) => trade.key), ['tradeId:T-1', 'tradeId:T-2', 'tradeId:T-3'],
    'the producer’s own id is used instead of the field tuple');

  const store = createSelectionStore();
  store.setTrades(trades);
  store.selectKey('tradeId:T-2');
  assert.equal(store.get().index, 1);
});

test('a row list handed to the store with repeated keys is made unique, not merged', () => {
  const repeated = [
    { ...trades[0] },
    { ...trades[0] },
    { ...trades[1] }
  ];
  const store = createSelectionStore();
  store.setTrades(repeated);
  const keys = store.list().map((trade) => trade.key);
  assert.equal(new Set(keys).size, 3, 'every stored trade has its own key');
  store.selectKey(keys[1]);
  assert.equal(store.get().index, 1);
});

test('a nearest-time lookup can be limited to the trades of one symbol', () => {
  const qqq = { ...first, Symbol: 'QQQ 1', EntryTimeUtc: '2013-10-07T14:50:00Z', ExitTimeUtc: '2013-10-07T15:20:00Z' };
  const list = normalizeTrades([qqq, first]);
  const spyers = (trade) => trade.symbol === 'SPY R735QTJ8XC9X';
  const insideBoth = list[1].entrySeconds + 30;
  assert.equal(nearestTradeIndex(list, insideBoth), 0, 'both spans are open, the first trade wins');
  assert.equal(nearestTradeIndex(list, insideBoth, spyers), 1,
    'the same click, limited to the chart’s own symbol');

  // QQQ is open at 14:51 and SPY is not: the open span wins overall, but a SPY-only lookup still
  // answers with the nearest SPY trade rather than nothing.
  const onlyQqq = list[0].entrySeconds + 60;
  assert.equal(nearestTradeIndex(list, onlyQqq), 0, 'the trade that is open wins');
  assert.equal(nearestTradeIndex(list, onlyQqq, spyers), 1, 'and the filtered lookup stays on its symbol');

  const after = list[1].exitSeconds + 3600;
  assert.equal(nearestTradeIndex(list, after, spyers), 1, 'after both spans, the nearest one of that symbol');
  assert.equal(nearestTradeIndex(list, insideBoth, () => false), -1, 'nothing to choose when the filter refuses all');
});

// A chart marker is a fill, not a moment: the click lands on one order's arrow, and that order is the
// entry of one trade or the exit of another. Resolving by time alone ties at distance zero whenever an
// earlier trade is still open at the later entry, and the first trade in the list wins.
test('a marker click selects the trade whose own fill it is, not the earlier overlapping one', () => {
  const minute = (index) => Math.floor(Date.parse('2014-03-03T14:30:00Z') / 1000) + index * 60;
  const at = (entry, exit) => ({
    Symbol: 'SPY R735QTJ8XC9X',
    EntryTimeUtc: new Date(entry * 1000).toISOString(),
    ExitTimeUtc: new Date(exit * 1000).toISOString(),
    Quantity: 1, EntryPrice: 100, ExitPrice: 101, Fees: 1, EntryBasis: 100, NetProfit: 1, BarsHeld: 1
  });
  const pyramid = normalizeTrades([at(minute(0), minute(6)), at(minute(2), minute(8))]);
  assert.deepEqual(pyramid.map((trade) => [trade.entrySeconds, trade.exitSeconds]),
    [[minute(0), minute(6)], [minute(2), minute(8)]]);

  // The second entry is inside the first trade's span, so a nearest-open-trade rule ties at zero and
  // answers the first trade: the fill identity is what breaks it.
  assert.equal(nearestTradeIndex(pyramid, minute(2)), 0,
    'the time-only rule is the tie this fixes, and it still answers the first trade');
  assert.equal(fillTradeIndex(pyramid, { seconds: minute(2), side: 'buy' }), 1,
    'the later entry marker is the second trade');
  assert.equal(fillTradeIndex(pyramid, { seconds: minute(0), side: 'buy' }), 0,
    'the first entry marker is the first trade');
  assert.equal(fillTradeIndex(pyramid, { seconds: minute(6), side: 'sell' }), 0,
    'the first exit marker is the trade that closed there');
  assert.equal(fillTradeIndex(pyramid, { seconds: minute(8), side: 'sell' }), 1);
});

test('a reversal marker belongs to the trade it closed, and the entry marker to the one it opened', () => {
  const minute = (index) => Math.floor(Date.parse('2014-03-04T14:30:00Z') / 1000) + index * 60;
  const at = (entry, exit, quantity) => ({
    Symbol: 'SPY R735QTJ8XC9X',
    EntryTimeUtc: new Date(entry * 1000).toISOString(),
    ExitTimeUtc: new Date(exit * 1000).toISOString(),
    Quantity: quantity, EntryPrice: 100, ExitPrice: 101, Fees: 1, EntryBasis: 100, NetProfit: 1, BarsHeld: 1
  });
  // A sell at minute 2 closes the long and opens the short with the same fill.
  const rows = normalizeTrades([at(minute(0), minute(2), 1), at(minute(2), minute(5), -1)]);
  assert.equal(fillTradeIndex(rows, { seconds: minute(2), side: 'sell' }), 0,
    'the sell at the reversal closed the long, so the long is highlighted');
  assert.equal(fillTradeIndex(rows, { seconds: minute(5), side: 'buy' }), 1,
    'the buy that covered the short is its exit');
  assert.equal(fillTradeIndex(rows, { seconds: minute(0), side: 'buy' }), 0);
});

test('a marker with no matching fill, or no side, still resolves the way a click on time does', () => {
  const store = createSelectionStore();
  store.setTrades(trades);
  // A partial exit is a fill of a trade without being that trade's own exit stamp.
  store.selectFill({ seconds: trades[1].entrySeconds + 30 });
  assert.equal(store.get().index, 1, 'time alone is the fallback, not an error');
  store.selectFill({ seconds: trades[1].entrySeconds + 30, side: 'sell' });
  assert.equal(store.get().index, 1, 'a side that matches no exit falls back to the nearest trade');
  store.selectFill({ seconds: NaN, side: 'buy' });
  assert.equal(store.get(), null, 'an unusable time clears rather than keeping a stale row');
});

test('a marker resolves to a trade of the chart it was clicked on', () => {
  const minute = (index) => Math.floor(Date.parse('2014-03-05T14:30:00Z') / 1000) + index * 60;
  const at = (symbol, entry, exit) => ({
    Symbol: symbol,
    EntryTimeUtc: new Date(entry * 1000).toISOString(),
    ExitTimeUtc: new Date(exit * 1000).toISOString(),
    Quantity: 1, EntryPrice: 100, ExitPrice: 101, Fees: 1, EntryBasis: 100, NetProfit: 1, BarsHeld: 1
  });
  const rows = normalizeTrades([
    at('AAPL R735QTJ8XC9X', minute(2), minute(9)),
    at('SPY R735QTJ8XC9X', minute(0), minute(6)),
    at('SPY R735QTJ8XC9X', minute(2), minute(8))
  ]);
  const spy = (trade) => trade.symbol.startsWith('SPY');
  assert.equal(fillTradeIndex(rows, { seconds: minute(2), side: 'buy' }, spy), 2,
    'another symbol entering at the same second does not answer for this chart');
  assert.equal(fillTradeIndex(rows, { seconds: minute(2), side: 'buy' }), 0,
    'without the filter the first exact entry in the list answers');
  const store = createSelectionStore();
  store.setTrades(rows);
  store.selectFill({ seconds: minute(2), side: 'buy' }, spy);
  assert.equal(store.get().trade.key, rows[2].key);
  store.selectKey(rows[2].key);
  assert.equal(store.get().index, 2, 'and the exact key is what the chart emphasised');
});

test('a marker resolves short trades by their own entry and exit sides', () => {
  const at = (m) => Date.UTC(2024, 0, 2, 14, m) / 1000;
  const shorts = normalizeTrades([
    { symbol: 'SPY', direction: 'Short', entryTimeUtc: '2024-01-02T14:00:00Z', exitTimeUtc: '2024-01-02T14:06:00Z' },
    { symbol: 'SPY', direction: 'Short', entryTimeUtc: '2024-01-02T14:02:00Z', exitTimeUtc: '2024-01-02T14:08:00Z' }
  ]);
  assert.equal(fillTradeIndex(shorts, { seconds: at(2), side: 'sell' }), 1, 'later short entry is a sell');
  assert.equal(fillTradeIndex(shorts, { seconds: at(0), side: 'sell' }), 0);
  assert.equal(fillTradeIndex(shorts, { seconds: at(6), side: 'buy' }), 0, 'covering buy closes the first short');
  assert.equal(fillTradeIndex(shorts, { seconds: at(8), side: 'buy' }), 1);
});
