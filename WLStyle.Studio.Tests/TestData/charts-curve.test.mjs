// Node test for the equity/drawdown curve's fitted state. Run with:
//   node --test WLStyle.Studio.Tests/TestData/charts-curve.test.mjs
// The curve stays fitted across a resize until the user really pans or zooms; a click with a little
// pointer jitter is not a pan.

import test from 'node:test';
import assert from 'node:assert/strict';

globalThis.window = globalThis;
globalThis.ResizeObserver = class {
  constructor(callback) { this.callback = callback; }
  observe() {}
  disconnect() {}
};
const { lineChart } = await import('../../WLStyle.Studio/wwwroot/js/charts.js');

function makeContainer() {
  const listeners = new Map();
  return {
    clientWidth: 640,
    style: {},
    addEventListener(type, handler) {
      if (!listeners.has(type)) listeners.set(type, []);
      listeners.get(type).push(handler);
    },
    fire(type, event = {}) {
      for (const handler of listeners.get(type) || []) handler({ type, ...event });
    }
  };
}

function makeLibrary() {
  const state = { fits: 0, click: null };
  const chart = {
    addSeries: () => ({ setData() {} }),
    applyOptions() {},
    timeScale: () => ({ fitContent() { state.fits += 1; } }),
    subscribeClick(handler) { state.click = handler; }
  };
  return {
    state,
    lib: { createChart: () => chart, LineSeries: { type: 'Line' } }
  };
}

function curve() {
  const { state, lib } = makeLibrary();
  window.LightweightCharts = lib;
  const container = makeContainer();
  assert.ok(lineChart(container, [{ time: 1, value: 2 }]));
  return { state, container };
}

test('a click with a little pointer jitter keeps the curve fitted', () => {
  const { state, container } = curve();
  container.fire('pointerdown', { clientX: 100, clientY: 100 });
  container.fire('pointermove', { clientX: 102, clientY: 101 });
  container.fire('pointerup', {});
  container.clientWidth = 800;
  container._wlResizeObserver.callback();
  assert.equal(state.fits, 2, 'the click that picks a point must not end the fit');
});

test('a real drag ends the fitted state', () => {
  const { state, container } = curve();
  container.fire('pointerdown', { clientX: 100, clientY: 100 });
  container.fire('pointermove', { clientX: 140, clientY: 100 });
  container.clientWidth = 800;
  container._wlResizeObserver.callback();
  assert.equal(state.fits, 1, 'the user panned, so a resize keeps their range');
});

test('a click on the curve reports the plotted time', () => {
  const picked = [];
  const { state, lib } = makeLibrary();
  window.LightweightCharts = lib;
  const container = makeContainer();
  lineChart(container, [{ time: 1, value: 2 }], { onPick: (time) => picked.push(time) });
  state.click({ time: 42 });
  state.click(null);
  assert.deepEqual(picked, [42]);
});
