// Node unit test for the pure helpers that link a selected trade to a captured chart.
// Run with: node --test WLStyle.Studio.Tests/TestData/chart-link.test.mjs

import test from 'node:test';
import assert from 'node:assert/strict';
import {
  chartEntryForSymbol,
  frameWindow,
  nearestMarkerIndex,
  nearestTimeIndex,
  spanBounds,
  symbolStem
} from '../../WLStyle.Studio/wwwroot/js/sections/chart-link.js';

const minute = (index) => Math.floor(Date.parse('2013-10-07T13:31:00Z') / 1000) + index * 60;
const times = Array.from({ length: 20 }, (_, index) => minute(index));

test('a chart file stem is the symbol id with its punctuation folded to underscores', () => {
  assert.equal(symbolStem('SPY R735QTJ8XC9X'), 'SPY_R735QTJ8XC9X');
  assert.equal(symbolStem('SPY'), 'SPY');
  assert.equal(symbolStem('BRK.B 1'), 'BRK.B_1');
  assert.equal(symbolStem(null), '');
});

test('the trade symbol finds its captured chart, whatever form the list spells', () => {
  const entries = [
    { key: 'AAPL_1', symbol: 'AAPL', symbolId: 'AAPL 1' },
    { key: 'SPY_R735QTJ8XC9X', symbol: 'SPY', symbolId: 'SPY R735QTJ8XC9X' }
  ];
  assert.equal(chartEntryForSymbol('SPY R735QTJ8XC9X', entries).key, 'SPY_R735QTJ8XC9X',
    'the trade keeps the producer symbol id, which is the artifact symbolId');
  assert.equal(chartEntryForSymbol('SPY_R735QTJ8XC9X', entries).key, 'SPY_R735QTJ8XC9X', 'a file stem also matches');
  assert.equal(chartEntryForSymbol('SPY', entries).key, 'SPY_R735QTJ8XC9X', 'a display ticker also matches');
  assert.equal(chartEntryForSymbol('QQQ', entries), null, 'a symbol this run did not capture has no entry');
  assert.equal(chartEntryForSymbol('', entries), null);
  assert.equal(chartEntryForSymbol('SPY', null), null);
});

test('framing picks the bars the trade covers, padded on both sides', () => {
  const span = frameWindow(times, minute(4), minute(10));
  assert.equal((span.to - span.from) / 60, 10, 'seven bars of trade plus two bars of padding each side');
  assert.equal(span.from, minute(2), 'the entry keeps room before it');
  assert.equal(span.to, minute(12), 'the exit keeps room after it');

  const single = frameWindow(times, minute(7), minute(7));
  assert.deepEqual(single, { from: minute(5), to: minute(9) },
    'a one-bar trade is padded by the minimum, not swallowed');

  const before = frameWindow(times, minute(0) - 3600, minute(2));
  assert.equal(before.from, minute(0) - 2 * 60, 'a trade before the chart is still framed with room');

  const after = frameWindow(times, minute(18), minute(19) + 3600);
  assert.equal(after.to, minute(19) + 2 * 60);

  assert.equal(frameWindow([], 0, 1), null);
  assert.equal(frameWindow(null, 0, 1), null);

  const long = Array.from({ length: 4000 }, (_, index) => minute(index));
  const longest = frameWindow(long, minute(0), minute(3999));
  assert.equal(longest.to - longest.from, (3999 + 2 * 40) * 60, 'the cap keeps a long trade from zooming out to nothing');
});

test('a time outside the plotted bars snaps to the nearest one', () => {
  assert.equal(nearestTimeIndex(times, minute(0) - 1000), 0);
  assert.equal(nearestTimeIndex(times, minute(19) + 1000), 19);
  assert.equal(nearestTimeIndex(times, minute(6) + 1), 6);
  assert.equal(nearestTimeIndex(times, minute(6) + 45), 7);
  assert.equal(nearestTimeIndex([], 0), -1);
  assert.equal(nearestTimeIndex(times, NaN), -1);
});

test('the marker nearest a click is the one the click landed on', () => {
  const markers = [minute(2), minute(8), minute(15)];
  assert.equal(nearestMarkerIndex(markers, minute(8) + 20), 1);
  assert.equal(nearestMarkerIndex(markers, minute(2) - 59), 0);
  assert.equal(nearestMarkerIndex(markers, minute(15) + 5000), 2);
  assert.equal(nearestMarkerIndex([], 0), -1);
  assert.equal(nearestMarkerIndex(markers, NaN), -1);
  assert.equal(nearestMarkerIndex([NaN, minute(9)], minute(9)), 1, 'an unusable marker time is skipped');
});

test('a shaded span is clamped to the points the curve actually draws', () => {
  assert.deepEqual(spanBounds(times, minute(4), minute(9)), { from: minute(4), to: minute(9) });
  assert.deepEqual(spanBounds(times, minute(0) - 5000, minute(3)), { from: minute(0), to: minute(3) },
    'a trade that starts before the curve is shaded from its first point');
  assert.deepEqual(spanBounds(times, minute(17), minute(19) + 5000), { from: minute(17), to: minute(19) },
    'a trade that ends after the curve is shaded to its last point');
  assert.deepEqual(spanBounds(times, minute(6) + 5, minute(6) + 5), { from: minute(6), to: minute(6) },
    'a trade inside one bar still lands on that bar');
  const inverted = spanBounds(times, minute(12), minute(2));
  assert.deepEqual(inverted, { from: minute(2), to: minute(12) }, 'a reversed span is still one band');
  assert.equal(spanBounds([], minute(1), minute(2)), null);
  assert.equal(spanBounds(times, NaN, NaN), null);
});
