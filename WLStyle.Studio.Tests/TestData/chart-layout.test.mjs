// Node unit test for the pure chart band layout. Run with:
//   node --test WLStyle.Studio.Tests/TestData/chart-layout.test.mjs
// The Studio test project runs the same command (ChartsApiTests.NodeChartLayoutTestPasses).

import test from 'node:test';
import assert from 'node:assert/strict';
import { oscillatorLayout, BottomRegion } from '../../WLStyle.Studio/wwwroot/js/sections/chart-layout.js';

const close = (actual, expected) => Math.abs(actual - expected) < 1e-9;

function assertBands(bands, expectedBottoms, expectedTops) {
  assert.equal(bands.length, expectedBottoms.length);
  assert.equal(new Set(bands.map((band) => band.scaleId)).size, bands.length,
    'each oscillator family must own a distinct price scale');
  bands.forEach((band, index) => {
    assert.ok(close(band.bottom, expectedBottoms[index]), `band ${index} bottom ${band.bottom}`);
    assert.ok(close(band.top, expectedTops[index]), `band ${index} top ${band.top}`);
    assert.ok(band.top > band.bottom, `band ${index} must have height`);
    assert.ok(band.bottom >= 0 && band.top <= 1, `band ${index} must stay in the pane`);
  });
}

test('no families and no volume keeps the default candle band', () => {
  const layout = oscillatorLayout([], false);
  assert.deepEqual(layout.bands, []);
  assert.ok(close(layout.candle.bottom, 0.1));
});

test('no families with volume reserves the volume slice', () => {
  const layout = oscillatorLayout([], true);
  assert.deepEqual(layout.bands, []);
  assert.ok(close(layout.candle.bottom, 0.12));
  assert.ok(close(layout.volume.top, 0.9));
});

test('one family takes the whole bottom region', () => {
  const layout = oscillatorLayout(['RSI'], false);
  assertBands(layout.bands, [0], [1 - BottomRegion]);
  assert.ok(close(layout.candle.bottom, BottomRegion));
});

test('two families with volume stack above the volume slice', () => {
  const layout = oscillatorLayout(['RSI', 'MACD'], true);
  assertBands(layout.bands, [0.1, 0.2], [0.8, 0.7]);
  assert.ok(close(layout.candle.bottom, BottomRegion));
  assert.ok(close(layout.volume.top, 0.9));
});

test('RSI+MACD+ATR with volume split the remaining region evenly', () => {
  const layout = oscillatorLayout(['RSI', 'MACD', 'ATR'], true);
  const band = (BottomRegion - 0.1) / 3;
  assertBands(
    layout.bands,
    [0.1, 0.1 + band, 0.1 + 2 * band],
    [0.9 - band, 0.9 - 2 * band, 0.9 - 3 * band]);
  assert.ok(close(layout.candle.bottom, BottomRegion));
});

test('RSI+MACD+ATR without volume use the full bottom region', () => {
  const layout = oscillatorLayout(['RSI', 'MACD', 'ATR'], false);
  const band = BottomRegion / 3;
  assertBands(layout.bands, [0, band, 2 * band], [0.9, 0.8, 0.7]);
});

test('bands never overlap the candles or each other', () => {
  for (const volume of [false, true]) {
    for (let count = 0; count <= 4; count++) {
      const families = Array.from({ length: count }, (_, index) => `F${index}`);
      const layout = oscillatorLayout(families, volume);
      const ordered = [...layout.bands].sort((a, b) => a.bottom - b.bottom);
      for (let index = 1; index < ordered.length; index++) {
        assert.ok(ordered[index].bottom >= 1 - ordered[index - 1].top - 1e-9,
          `bands ${index - 1} and ${index} must not overlap`);
      }
      if (ordered.length > 0) {
        assert.ok(ordered[ordered.length - 1].top >= 1 - layout.candle.bottom - 1e-9,
          'the top band must start below the candles');
      }
    }
  }
});