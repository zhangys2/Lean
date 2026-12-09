// Node test for the real chart.js render path with a recording stub of lightweight-charts 5.x.
// Run with: node --test WLStyle.Studio.Tests/TestData/chart-render.test.mjs
// Like the real library, the stub drops scaleMargins applied to a price scale that has no series yet,
// and it only draws markers through the separate series-markers plugin the 5.x build exposes.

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

function makeLibrary() {
  const scales = new Map();
  const chartState = { series: [], scales, markers: [], markerSeries: null, appliedOptions: [] };
  const scaleOf = (id) => {
    if (!scales.has(id)) scales.set(id, { id, seriesCount: 0, margins: null });
    return scales.get(id);
  };
  const addSeries = (kind, options = {}) => {
    const id = options.priceScaleId || 'right';
    const scale = scaleOf(id);
    scale.seriesCount += 1;
    const api = {
      setData() {},
      priceScale: () => ({ applyOptions: (o) => apply(scale, o) })
    };
    chartState.series.push({ kind, id, options, api });
    return api;
  };
  const apply = (scale, o) => {
    if (o.scaleMargins && scale.seriesCount > 0) scale.margins = o.scaleMargins;
  };
  const chart = {
    addSeries: (definition, o) => addSeries(definition.type, o),
    priceScale: (id) => ({ applyOptions: (o) => apply(scaleOf(id), o) }),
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
  const container = { clientWidth: 800, style: {} };
  const result = buildChart(container, source);
  assert.ok(result.ok);
  chartState.container = container;
  return chartState;
}

test('every oscillator scale keeps its margins because they are applied after its series exists', () => {
  const state = render();
  const oscillatorIds = [...new Set(state.series
    .filter((s) => s.id.startsWith('studio-osc-')).map((s) => s.id))];
  assert.equal(oscillatorIds.length, 3, 'RSI, MACD and ATR each own a scale');
  for (const id of oscillatorIds) {
    assert.ok(state.scales.get(id).margins, `margins for ${id} were lost (applied before its series)`);
  }
});

test('bands are disjoint and candles keep at least 45 percent of the pane', () => {
  const state = render();
  const spans = [...state.scales.values()]
    .filter((s) => s.id.startsWith('studio-osc-') || s.id === 'volume')
    .map((s) => ({ id: s.id, from: s.margins.bottom, to: 1 - s.margins.top }))
    .sort((a, b) => a.from - b.from);
  assert.equal(spans.length, 4, 'volume plus three oscillator bands');
  for (let i = 1; i < spans.length; i += 1) {
    assert.ok(spans[i].from >= spans[i - 1].to - 1e-9,
      `${spans[i - 1].id} and ${spans[i].id} overlap`);
  }
  const right = state.scales.get('right').margins;
  assert.ok(right, 'candle scale margins must be set');
  assert.ok(1 - right.top - right.bottom >= 0.45, 'candles keep >= 45% of the pane');
  assert.ok(right.bottom >= Math.max(...spans.map((s) => s.to)) - 1e-9,
    'candles do not overlap the bands below');
});

test('moving-average overlays stay on the candle scale', () => {
  const state = render();
  const sma = state.series.find((s) => s.options.title === 'SMA');
  assert.equal(sma.id, 'right');
});

test('chart height grows with the three oscillator families and stays bounded', () => {
  const state = render();
  assert.equal(state.options.height, 690, '360 px base plus 110 px per family');
  assert.ok(state.options.height <= 720);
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

test('container height follows the pure layout for zero and three families', () => {
  let state = render({ ...artifact, indicators: [] });
  assert.equal(state.container.style.height, '360px', 'no families keeps the base height');
  state = render();
  assert.equal(state.container.style.height, '690px', 'three families grow the container');
});

test('switching away from a tall chart clears its inline height', () => {
  const state = render();
  const container = state.container;
  assert.equal(container.style.height, '690px');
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

test('indicators dropped by the plot budget reserve no band and no extra height', () => {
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

  assert.equal(state.container.style.height, '360px', 'no oscillator actually rendered');
  assert.ok(state.series.every((series) => !series.id.startsWith('studio-osc-')));
  assert.ok(![...state.scales.keys()].some((id) => id.startsWith('studio-osc-')));
  assert.ok(Math.abs(state.scales.get('right').margins.bottom - 0.1) < 1e-9);
  assert.ok(Math.abs(state.scales.get('volume').margins.top - 0.92) < 1e-9);
});

test('resize observer changes width only and leaves the container height unchanged', () => {
  const state = render();
  const height = state.container.style.height;
  state.container.clientWidth = 1024;
  state.container._wlResizeObserver.callback();

  assert.deepEqual(state.appliedOptions, [{ width: 1024 }]);
  assert.equal(state.container.style.height, height);
});

test('plot budget constant is exported unchanged', () => {
  assert.equal(MaxPlotPoints, 8000);
});
