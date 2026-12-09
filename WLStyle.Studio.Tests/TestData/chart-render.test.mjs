// Node test for the real chart.js render path with a recording stub of lightweight-charts 5.x.
// Run with: node --test WLStyle.Studio.Tests/TestData/chart-render.test.mjs
// Like the real library, the stub keeps a pane per requested index, tiles them by explicit pixel
// height, and only draws markers through the separate series-markers plugin the 5.x build exposes.

import test from 'node:test';
import assert from 'node:assert/strict';

globalThis.window = globalThis;
globalThis.location = { search: '' };
globalThis.ResizeObserver = class {
  constructor(callback) { this.callback = callback; }
  observe() {}
  disconnect() {}
};
const chartModule = await import('../../WLStyle.Studio/wwwroot/js/sections/chart.js');
const { buildChart, MaxPlotPoints } = chartModule;
const { DefaultChartHeight, OscillatorPaneHeight, panePlan } =
  await import('../../WLStyle.Studio/wwwroot/js/sections/chart-panes.js');

/** Stub container height, i.e. what the .chart CSS box offers before the plan is applied. */
const BoxHeight = 360;

function makeLibrary() {
  const chartState = { series: [], panes: [], markers: [], markerSeries: null, appliedOptions: [] };
  const paneAt = (index) => {
    while (chartState.panes.length <= index) {
      const pane = { index: chartState.panes.length, stretch: 0, series: [] };
      pane.setStretchFactor = (value) => { pane.stretch = value; };
      pane.getStretchFactor = () => pane.stretch;
      pane.paneIndex = () => pane.index;
      chartState.panes.push(pane);
    }
    return chartState.panes[index];
  };
  const chart = {
    addSeries: (definition, options = {}, paneIndex = 0) => {
      const entry = { kind: definition.type, options, paneIndex, margins: null, scaleMarginsCalls: [] };
      entry.api = {
        setData() {},
        priceScale: () => ({
          applyOptions: (o) => {
            entry.scaleMarginsCalls.push(o);
            if (o.scaleMargins) entry.margins = o.scaleMargins;
          }
        })
      };
      chartState.series.push(entry);
      paneAt(paneIndex).series.push(entry);
      return entry.api;
    },
    panes: () => chartState.panes,
    priceScale: (id) => ({ applyOptions: () => {} }),
    timeScale: () => ({ fitContent() {} }),
    applyOptions(options) { chartState.appliedOptions.push(options); },
    remove() {}
  };
  return {
    lib: {
      createChart: (container, options) => {
        chartState.options = options;
        return chart;
      },
      CandlestickSeries: { type: 'Candlestick' },
      HistogramSeries: { type: 'Histogram' },
      LineSeries: { type: 'Line' },
      createSeriesMarkers: (series, markers) => {
        chartState.markerSeries = series;
        chartState.markers = markers;
        return { setMarkers(next) { chartState.markers = next; } };
      }
    },
    chartState
  };
}

const iso = (day) => `2024-01-${String(day).padStart(2, '0')}T00:00:00Z`;
const days = Array.from({ length: 10 }, (_, i) => i + 1);
const line = (name) => ({ name, values: days.map((d) => ({ timeUtc: iso(d), value: String(d) })) });
const artifact = {
  bars: days.map((d) => ({
    timeUtc: iso(d), open: '10', high: '12', low: '9', close: '11', volume: '1000'
  })),
  markers: [
    { timeUtc: iso(2), side: 'sell', quantity: '-1', attachment: 'nearest' },
    { timeUtc: iso(3), side: 'buy', quantity: '1', attachment: 'exact' },
    { timeUtc: iso(4), side: 'sell', quantity: '-1' },
    { timeUtc: iso(5), side: 'buy', quantity: '1', attachmentReason: 'no-price-data' },
    { timeUtc: iso(6), side: 'sell', quantity: '-1', attachmentReason: 'mystery-reason' }
  ],
  indicators: [
    { name: 'SMA', series: [line('SMA')] },
    { name: 'RSI', series: [line('RSI')] },
    { name: 'MACD', series: [line('MACD'), line('Signal'), line('Histogram')] },
    { name: 'ATR', series: [line('ATR')] }
  ]
};

function render(source = artifact) {
  const { lib, chartState } = makeLibrary();
  window.LightweightCharts = lib;
  const container = { clientWidth: 800, clientHeight: BoxHeight, style: {} };
  const result = buildChart(container, source);
  assert.ok(result.ok);
  chartState.container = container;
  return chartState;
}

const paneKinds = (state, paneIndex) => state.panes[paneIndex].series.map((s) => s.kind);

test('each oscillator family owns a pane with its own value scale', () => {
  const state = render();
  const families = state.series
    .filter((s) => ['RSI', 'MACD', 'Signal', 'Histogram', 'ATR'].includes(s.options.title));
  const panesOf = new Set(families.map((s) => s.paneIndex));
  assert.equal(panesOf.size, 3, 'RSI, MACD and ATR each own a pane');
  assert.ok(!panesOf.has(0), 'no oscillator shares the price pane');
  assert.ok(!panesOf.has(1), 'no oscillator shares the volume pane');
  for (const paneIndex of panesOf) {
    const first = state.series.find((s) => s.paneIndex === paneIndex);
    assert.ok(first.margins, `pane ${paneIndex} keeps its margins`);
    assert.ok(first.margins.top > 0 && first.margins.bottom > 0);
    assert.equal(first.scaleMarginsCalls.length, 1, 'margins are applied once per pane');
  }
});

test('panes tile the chart height with no gap and no overlap', () => {
  const state = render();
  const heights = state.panes.map((pane) => pane.stretch);
  assert.equal(heights.length, 5, 'price, volume and three oscillator panes');
  assert.equal(heights.reduce((total, value) => total + value, 0), state.options.height,
    'the pane weights add up to the chart height');
  assert.ok(heights.every((value) => value > 0));
  assert.ok(heights[0] > heights[2], 'price keeps the tallest pane');
  assert.deepEqual(heights, panePlan(['RSI', 'MACD', 'ATR'], true, DefaultChartHeight).panes
    .map((pane) => pane.height), 'the stub receives exactly the planned heights');
});

test('volume plots in its own pane, not under the candles', () => {
  const state = render();
  assert.equal(paneKinds(state, 0).filter((kind) => kind === 'Histogram').length, 0,
    'no histogram in the price pane');
  assert.deepEqual(paneKinds(state, 1), ['Histogram']);
  assert.ok(state.series.find((s) => s.kind === 'Histogram').options.priceFormat.type === 'volume');
});

test('moving-average overlays stay in the price pane', () => {
  const state = render();
  const sma = state.series.find((s) => s.options.title === 'SMA');
  assert.equal(sma.paneIndex, 0);
  assert.equal(state.series.find((s) => s.kind === 'Candlestick').paneIndex, 0);
});

test('chart height follows the pane stack, not a per-family band', () => {
  const state = render();
  assert.equal(state.options.height, DefaultChartHeight,
    'the default stack height, shared out between the panes');
  assert.ok(state.options.autoSize, 'the chart follows its container size');
  assert.equal(state.container.style.height, `${state.options.height}px`);
});

test('markers use only allowlisted attachment and reason labels', () => {
  const state = render();
  assert.deepEqual(state.markers.map((m) => m.text),
    ['S (nearest)', 'B (exact)', 'S', 'B (no price)', 'S']);
});

test('markers are bound to the candlestick series through the markers plugin', () => {
  const state = render();
  const candles = state.series.find((s) => s.kind === 'Candlestick');
  assert.ok(candles, 'a candlestick series exists');
  assert.equal(state.markerSeries, candles.api,
    'markers are attached to the series the chart drew candles on');
});

test('more than 60 plotted markers keep shapes but drop all text', () => {
  const busy = {
    ...artifact,
    markers: Array.from({ length: 61 }, (_, index) => ({
      timeUtc: iso((index % 10) + 1),
      side: index % 2 === 0 ? 'buy' : 'sell',
      quantity: index % 2 === 0 ? '1' : '-1',
      attachment: 'exact'
    }))
  };
  const state = render(busy);
  assert.equal(state.markers.length, 61);
  assert.ok(state.markers.every((marker) => marker.text === ''), 'no marker text when cluttered');
  assert.ok(state.markers.every((marker) => marker.shape), 'shapes remain');
});

test('container height follows the pane plan for zero and three families', () => {
  let state = render({ ...artifact, indicators: [] });
  assert.equal(state.container.style.height, `${DefaultChartHeight}px`);
  assert.equal(state.panes.length, 2, 'price and volume');
  state = render();
  assert.equal(state.container.style.height, `${DefaultChartHeight}px`);
  assert.equal(state.panes.length, 5, 'price, volume and three oscillator panes');
});

test('a caller that sized the box keeps its height and only takes the pane ratios', () => {
  const { lib, chartState } = makeLibrary();
  window.LightweightCharts = lib;
  const container = { clientWidth: 900, clientHeight: 480, style: {} };
  assert.ok(buildChart(container, artifact, { fill: true }).ok);
  chartState.container = container;
  assert.equal(container.style.height, undefined,
    'the full-window chart leaves the height to the caller, not an inline style');
  const weights = chartState.panes.map((pane) => pane.stretch);
  assert.equal(weights.reduce((total, value) => total + value, 0),
    panePlan(['RSI', 'MACD', 'ATR'], true, 480).height,
    'the stack weights follow the measured box height');
});

test('switching away from a tall chart clears its inline height', () => {
  const state = render();
  const container = state.container;
  assert.equal(container.style.height, '640px');
  let removed = 0;
  let disconnected = 0;
  container._wlChart = { remove() { removed += 1; } };
  container._wlResizeObserver = { disconnect() { disconnected += 1; } };

  assert.equal(typeof chartModule.dropChartFrom, 'function', 'the drop path must be reusable');
  chartModule.dropChartFrom(container);

  assert.equal(container.style.height, '', 'an empty or loading symbol reverts to the CSS height');
  assert.equal(container._wlChart, null);
  assert.equal(container._wlResizeObserver, null);
  assert.equal(removed, 1);
  assert.equal(disconnected, 1);
});

test('indicators dropped by the plot budget reserve no pane and no extra height', () => {
  const base = Date.parse(iso(1));
  const source = {
    ...artifact,
    bars: Array.from({ length: MaxPlotPoints }, (_, index) => ({
      timeUtc: new Date(base + index * 60000).toISOString(),
      open: '10', high: '12', low: '9', close: '11', volume: '1000'
    })),
    markers: [],
    indicators: [{ name: 'RSI', series: [line('RSI')] }]
  };
  const state = render(source);

  assert.equal(state.container.style.height, `${DefaultChartHeight}px`,
    'the stack is price and volume only');
  assert.equal(state.panes.length, 2, 'just price and volume');
  assert.ok(state.series.every((series) => series.kind !== 'Line'));
});

test('a resize re-tiles the pane heights for the new container height', () => {
  const state = render();
  state.container.clientHeight = 900;
  state.container._wlResizeObserver.callback();

  const weights = state.panes.map((pane) => pane.stretch);
  assert.equal(weights.length, 5);
  assert.equal(weights.reduce((total, value) => total + value, 0), DefaultChartHeight,
    'the default stack keeps its planned height on resize');
  assert.equal(weights[2], OscillatorPaneHeight, 'oscillators keep their reference height');
  assert.deepEqual(state.appliedOptions, [],
    'autoSize owns the width, so the resize handler never calls applyOptions');
});

test('plot budget constant is exported unchanged', () => {
  assert.equal(MaxPlotPoints, 8000);
});
