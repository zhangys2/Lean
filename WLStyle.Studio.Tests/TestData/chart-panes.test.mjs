// Node unit test for the pure chart pane plan. Run with:
//   node --test WLStyle.Studio.Tests/TestData/chart-panes.test.mjs
// The Studio test project runs the same command (ChartsApiTests.NodeChartLayoutTestPasses).

import test from 'node:test';
import assert from 'node:assert/strict';
import {
  CompactOscillatorHeight,
  CompactPriceHeight,
  CompactVolumeHeight,
  DefaultChartHeight,
  OscillatorPaneHeight,
  PriceHeight,
  VolumePaneHeight,
  panePlan,
  scaleMarginsFor
} from '../../WLStyle.Studio/wwwroot/js/sections/chart-panes.js';

const sumHeights = (panes) => panes.reduce((total, pane) => total + pane.height, 0);
const roles = (plan) => plan.panes.map((pane) => pane.role);

test('a chart with no indicators and no volume is one price pane', () => {
  const plan = panePlan([], false);
  assert.equal(plan.height, DefaultChartHeight);
  assert.deepEqual(roles(plan), ['price']);
  assert.equal(plan.price, DefaultChartHeight);
  assert.equal(plan.volume, 0);
  assert.equal(plan.height, sumHeights(plan.panes), 'panes tile the chart exactly');
});

test('volume gets its own pane under the price pane', () => {
  const plan = panePlan([], true);
  assert.deepEqual(roles(plan), ['price', 'volume']);
  assert.equal(plan.panes[1].height, VolumePaneHeight);
  assert.equal(plan.price, DefaultChartHeight - VolumePaneHeight);
  assert.equal(plan.height, sumHeights(plan.panes));
});

test('every oscillator family gets one pane of its own, in artifact order', () => {
  const plan = panePlan(['RSI', 'MACD', 'ATR'], true);
  assert.deepEqual(roles(plan), ['price', 'volume', 'oscillator', 'oscillator', 'oscillator']);
  assert.deepEqual(plan.panes.map((pane) => pane.family), [null, null, 'RSI', 'MACD', 'ATR']);
  assert.deepEqual(plan.panes.map((pane) => pane.title), ['Price', 'Volume', 'RSI', 'MACD', 'ATR']);
  for (const pane of plan.panes.filter((entry) => entry.role === 'oscillator')) {
    assert.equal(pane.height, OscillatorPaneHeight);
  }
  assert.equal(plan.height, sumHeights(plan.panes));
});

test('panes never overlap, never empty, and each owns a distinct slot', () => {
  for (const volume of [false, true]) {
    for (let count = 0; count <= 6; count++) {
      const families = Array.from({ length: count }, (_, index) => `F${index}`);
      for (const available of [480, 640, 900]) {
        const plan = panePlan(families, volume, available);
        assert.equal(plan.panes.length, 1 + (volume ? 1 : 0) + count);
        assert.equal(plan.height, sumHeights(plan.panes), `count ${count} volume ${volume}`);
        for (const pane of plan.panes) {
          assert.ok(pane.height > 0, `${pane.title} must have height`);
          assert.ok(Number.isInteger(pane.height), `${pane.title} height is whole pixels`);
          assert.equal(pane.stretch, pane.height, 'the stretch factor doubles as the height weight');
        }
      }
    }
  }
});

test('spare height goes to the price pane, oscillators keep their default height', () => {
  const plan = panePlan(['RSI', 'MACD'], true, 1200);
  assert.equal(plan.height, 1200);
  assert.equal(plan.price, 1200 - VolumePaneHeight - 2 * OscillatorPaneHeight);
  assert.equal(plan.panes[2].height, OscillatorPaneHeight);
});

test('a chart at the full reference size uses the reference heights', () => {
  const full = PriceHeight + VolumePaneHeight + 2 * OscillatorPaneHeight;
  const plan = panePlan(['RSI', 'MACD'], true, full);
  assert.equal(plan.height, full);
  assert.equal(plan.price, PriceHeight);
  assert.equal(plan.volume, VolumePaneHeight);
});

test('a short window blends down to the compact layout instead of squeezing one pane', () => {
  const full = PriceHeight + VolumePaneHeight + 3 * OscillatorPaneHeight;
  const compact = CompactPriceHeight + CompactVolumeHeight + 3 * CompactOscillatorHeight;
  const middle = Math.round((full + compact) / 2);
  const plan = panePlan(['RSI', 'MACD', 'ATR'], true, middle);
  assert.equal(plan.height, middle);
  assert.ok(plan.price < PriceHeight && plan.price > CompactPriceHeight, `price ${plan.price}`);
  assert.ok(plan.volume < VolumePaneHeight && plan.volume > CompactVolumeHeight);
  const oscillator = plan.panes[2].height;
  assert.ok(oscillator < OscillatorPaneHeight && oscillator > CompactOscillatorHeight);
  assert.equal(plan.height, sumHeights(plan.panes));
});

test('below the compact layout the stack stops shrinking', () => {
  const compact = CompactPriceHeight + CompactVolumeHeight + 3 * CompactOscillatorHeight;
  const plan = panePlan(['RSI', 'MACD', 'ATR'], true, 200);
  assert.equal(plan.height, compact);
  assert.equal(plan.price, CompactPriceHeight);
  assert.equal(plan.volume, CompactVolumeHeight);
  assert.equal(plan.panes[2].height, CompactOscillatorHeight);
  assert.equal(plan.height, sumHeights(plan.panes));
});

test('a measured box keeps its own height and shrinks every pane together', () => {
  const compact = CompactPriceHeight + CompactVolumeHeight + 3 * CompactOscillatorHeight;
  const plan = panePlan(['RSI', 'MACD', 'ATR'], true, 300, { grow: false });
  assert.equal(plan.height, 300, 'never asks for more room than it was given');
  assert.equal(plan.height, sumHeights(plan.panes), 'the panes still tile the box exactly');
  assert.ok(plan.panes.every((pane) => pane.height >= 1));
  const compactPlan = panePlan(['RSI', 'MACD', 'ATR'], true, 300, { grow: false });
  assert.ok(plan.price < CompactPriceHeight, 'the price pane shrinks with the rest');
  assert.ok(compactPlan.panes[2].height < CompactOscillatorHeight);
  assert.ok(Math.abs(plan.price / plan.panes[2].height - CompactPriceHeight / CompactOscillatorHeight)
    < 0.2, 'the compact proportions survive the shrink');
  assert.equal(compact, 420, 'the compact reference layout is the baseline');
});

test('fit mode still gives spare height to the price pane', () => {
  const plan = panePlan(['RSI'], true, 900, { grow: false });
  assert.equal(plan.height, 900);
  assert.equal(plan.height, sumHeights(plan.panes));
  assert.equal(plan.panes[2].height, OscillatorPaneHeight);
});

test('an unusable height falls back to the default chart height', () => {
  for (const value of [undefined, null, 0, -20, Number.NaN, Number.POSITIVE_INFINITY, 'tall']) {
    const plan = panePlan(['RSI'], false, value);
    assert.equal(plan.height, DefaultChartHeight, `height ${value}`);
  }
});

test('family names are normalised and empty slots never reserve a pane', () => {
  const plan = panePlan(['', null, 'RSI', undefined], false);
  assert.deepEqual(plan.panes.map((pane) => pane.family), [null, 'RSI']);
  const notAnArray = panePlan('RSI', false);
  assert.deepEqual(roles(notAnArray), ['price']);
});

test('each pane role carries its own value-scale margins', () => {
  const price = scaleMarginsFor({ role: 'price' });
  const volume = scaleMarginsFor({ role: 'volume' });
  const oscillator = scaleMarginsFor({ role: 'oscillator' });
  assert.ok(price.top > 0 && price.bottom > 0, 'price keeps air above and below');
  assert.equal(volume.bottom, 0, 'volume bars sit on the pane floor');
  assert.ok(oscillator.top > 0 && oscillator.bottom > 0);
  assert.notDeepEqual(price, oscillator);
  price.top = 0.5;
  assert.equal(scaleMarginsFor({ role: 'price' }).top, 0.10, 'margin objects are copies, not shared');
});
