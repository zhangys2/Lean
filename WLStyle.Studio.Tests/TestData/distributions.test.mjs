// Node unit test for the trade distributions. Run with:
//   node --test WLStyle.Studio.Tests/TestData/distributions.test.mjs
// Zero is always a bin edge, losses and gains never share a bar, trades with no value are
// counted and stated, and one trade / all-equal values / outliers are handled.

import test from 'node:test';
import assert from 'node:assert/strict';
import { distribution, DistributionMetrics } from '../../WLStyle.Studio/wwwroot/js/distributions.js';

function trades(values, metric = 'netProfit') {
  return values.map((value, index) => ({ key: `k${index}`, symbol: 'SPY', [metric]: value }));
}

test('zero is a bin edge: no bin straddles it and sides are told apart as text', () => {
  const { bins } = distribution(trades([-10, -5, -1, 0, 1, 5, 10]), 'netProfit');
  assert.ok(bins.length > 1);
  for (const bin of bins) {
    assert.ok(!(bin.from < 0 && bin.to > 0), `bin [${bin.from}, ${bin.to}) straddles zero`);
  }
  const zeroEdge = bins.some((bin) => bin.from === 0) || bins.some((bin) => bin.to === 0);
  assert.ok(zeroEdge, 'zero is an edge of some bin');
  for (const bin of bins) {
    if (bin.to <= 0 && bin.from < 0) assert.equal(bin.side, 'loss');
    else if (bin.from >= 0 && bin.to > 0) assert.equal(bin.side, 'gain');
  }
  // The counts sum to the valued trades and the sides separate the signs.
  assert.equal(bins.reduce((sum, bin) => sum + bin.count, 0), 7);
  const lossCount = bins.filter((bin) => bin.side === 'loss').reduce((sum, bin) => sum + bin.count, 0);
  const gainCount = bins.filter((bin) => bin.side === 'gain').reduce((sum, bin) => sum + bin.count, 0);
  const flatCount = bins.filter((bin) => bin.side === 'flat').reduce((sum, bin) => sum + bin.count, 0);
  assert.equal(lossCount, 3); // -10, -5, -1
  assert.equal(gainCount, 3); // 1, 5, 10
  assert.equal(flatCount, 1); // the exact zero is flat, never a gain
});

test('an exact zero gets its own flat bin between the loss and gain bins', () => {
  const { bins } = distribution(trades([-10, -5, 0, 1, 5, 10]), 'netProfit');
  const flat = bins.filter((bin) => bin.side === 'flat');
  assert.equal(flat.length, 1);
  assert.deepEqual(flat[0], { from: 0, to: 0, count: 1, side: 'flat' });
  const flatAt = bins.indexOf(flat[0]);
  assert.ok(bins.slice(0, flatAt).every((bin) => bin.side === 'loss'), 'loss bins come first');
  assert.ok(bins.slice(flatAt + 1).every((bin) => bin.side === 'gain'), 'gain bins come after');
  assert.equal(bins.reduce((sum, bin) => sum + bin.count, 0), 6);
});

test('zeros among all-positive values are flat, not gain', () => {
  const { bins } = distribution(trades([0, 1, 2, 3]), 'netProfit');
  const flat = bins.filter((bin) => bin.side === 'flat');
  assert.equal(flat.length, 1);
  assert.equal(flat[0].count, 1);
  assert.equal(bins.filter((bin) => bin.side === 'gain').reduce((sum, bin) => sum + bin.count, 0), 3);
});

test('trades with no value are counted and stated, never binned as zero', () => {
  const list = [
    { key: 'a', symbol: 'SPY', netProfit: 5 },
    { key: 'b', symbol: 'SPY', netProfit: null },
    { key: 'c', symbol: 'SPY' },
    { key: 'd', symbol: 'SPY', netProfit: -5 }
  ];
  const result = distribution(list, 'netProfit');
  assert.equal(result.total, 4);
  assert.equal(result.valued, 2);
  assert.equal(result.noValue, 2);
  assert.equal(result.bins.reduce((sum, bin) => sum + bin.count, 0), 2);
});

test('one trade gives one degenerate bin', () => {
  const { bins } = distribution(trades([42]), 'netProfit');
  assert.equal(bins.length, 1);
  assert.deepEqual(bins[0], { from: 42, to: 42, count: 1, side: 'gain' });
});

test('all-equal values give one bin, and all-zero values a flat bin', () => {
  const equal = distribution(trades([-3, -3, -3]), 'netProfit');
  assert.equal(equal.bins.length, 1);
  assert.deepEqual(equal.bins[0], { from: -3, to: -3, count: 3, side: 'loss' });

  const zeros = distribution(trades([0, 0]), 'netProfit');
  assert.equal(zeros.bins.length, 1);
  assert.deepEqual(zeros.bins[0], { from: 0, to: 0, count: 2, side: 'flat' });
});

test('all-negative values keep zero as the top edge and zeros get their own bin', () => {
  const { bins } = distribution(trades([-10, -5, 0]), 'netProfit');
  const last = bins[bins.length - 1];
  assert.deepEqual(last, { from: 0, to: 0, count: 1, side: 'flat' });
  assert.equal(bins.reduce((sum, bin) => sum + bin.count, 0), 3);
  for (const bin of bins.slice(0, -1)) assert.equal(bin.side, 'loss');
});

test('all-positive values start at a zero edge', () => {
  const { bins } = distribution(trades([1, 2, 3, 100]), 'netProfit');
  assert.equal(bins[0].from, 0, 'the first bin starts at zero');
  assert.equal(bins.reduce((sum, bin) => sum + bin.count, 0), 4);
  assert.ok(bins.every((bin) => bin.side === 'gain'));
});

test('outliers are kept visible in equal-width bins over the whole range', () => {
  const values = [1, 1, 1, 1, 1, 1, 1, 1, 1, 10000];
  const { bins } = distribution(trades(values), 'netProfit');
  assert.equal(bins.reduce((sum, bin) => sum + bin.count, 0), values.length);
  const last = bins[bins.length - 1];
  assert.equal(last.count, 1, 'the outlier lands in the last bin');
  assert.equal(last.to, 10000);
  assert.ok(bins.length <= 20, 'the bin count stays bounded');
});

test('an empty list and a list with no values give no bins', () => {
  assert.deepEqual(distribution([], 'netProfit').bins, []);
  const none = distribution([{ key: 'a', symbol: 'SPY' }], 'netProfit');
  assert.deepEqual(none.bins, []);
  assert.equal(none.noValue, 1);
  assert.equal(none.total, 1);
});

test('the metric can be Return % or Bars held, and an unknown key falls back', () => {
  assert.deepEqual(DistributionMetrics.map((metric) => metric.key),
    ['returnPercent', 'netProfit', 'barsHeld']);
  const byReturn = distribution(trades([0.5, -0.25], 'returnPercent'), 'returnPercent');
  assert.equal(byReturn.metric, 'returnPercent');
  assert.equal(byReturn.bins.reduce((sum, bin) => sum + bin.count, 0), 2);
  const byBars = distribution(trades([3, 7], 'barsHeld'), 'barsHeld');
  assert.equal(byBars.metric, 'barsHeld');
  const fallback = distribution(trades([1]), 'nope');
  assert.equal(fallback.metric, 'returnPercent');
});

test('bins are ascending and every valued trade is binned exactly once', () => {
  const values = [-100, -33, -3, -0.5, 0, 0.5, 3, 33, 100, 7, -7, 70];
  const { bins, valued } = distribution(trades(values), 'netProfit');
  for (let index = 1; index < bins.length; index += 1) {
    assert.ok(bins[index].from >= bins[index - 1].from, 'bins are ascending');
  }
  assert.equal(bins.reduce((sum, bin) => sum + bin.count, 0), valued);
  assert.equal(valued, values.length);
});
