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
const { createSelectionStore, normalizeTrades } =
  await import('../../WLStyle.Studio/wwwroot/js/selection.js');

/** Stub container height, i.e. what the .chart CSS box offers before the plan is applied. */
const BoxHeight = 360;

function makeLibrary() {
  const chartState = {
    series: [], panes: [], markers: [], markerSeries: null, appliedOptions: [], fits: 0,
    // What the library would report for a pointer click, and the fixed mapping a test clicks against.
    click: null,
    firstBar: Math.floor(Date.parse(iso(1)) / 1000),
    xPerDay: 100
  };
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
        // A marker glyph hangs from the bar's own low or high, so the price axis is what places it.
        priceToCoordinate: (price) => 500 - price * 10,
        attachPrimitive(primitive) { chartState.primitive = primitive; },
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
    timeScale: () => ({
      fitContent() { chartState.fits += 1; },
      timeToCoordinate: (time) => (Number.isFinite(time)
        ? (time - chartState.firstBar) / 86400 * chartState.xPerDay + chartState.xPerDay
        : null)
    }),
    subscribeClick(handler) { chartState.click = handler; },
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
        // The real primitive attaches itself to the series in the handle's constructor and its
        // hitTest returns the externalId. The fake reports whichever id the test has targeted.
        series.attachPrimitive({
          hitTest: (x, y) => {
            chartState.hitArgs = { x, y };
            return chartState.nextHit ? { externalId: chartState.nextHit } : null;
          }
        });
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

/** Container stub: the real one is a DOM element, so it carries size, style and input listeners. */
function makeContainer({ width = 800, height = BoxHeight } = {}) {
  const listeners = new Map();
  return {
    clientWidth: width,
    clientHeight: height,
    style: {},
    listeners,
    addEventListener(type, handler) {
      if (!listeners.has(type)) listeners.set(type, []);
      listeners.get(type).push(handler);
    },
    fire(type) {
      for (const handler of listeners.get(type) || []) handler({ type });
    }
  };
}

function render(source = artifact, options = {}, size = {}) {
  const { lib, chartState } = makeLibrary();
  window.LightweightCharts = lib;
  const container = makeContainer(size);
  const result = buildChart(container, source, options);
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

test('the chart is fitted once when it is built', () => {
  const state = render();
  assert.equal(state.fits, 1, 'the whole history is in view after the build');
});

test('a fitted chart is fitted again when its box changes width', () => {
  const state = render();
  state.container.clientWidth = 1200;
  state.container._wlResizeObserver.callback();
  assert.equal(state.fits, 2, 'a wider box would otherwise leave empty space on the left');

  state.container.clientWidth = 1200;
  state.container._wlResizeObserver.callback();
  assert.equal(state.fits, 2, 'an unchanged width does not refit');
});

test('a chart the user zoomed keeps its range when the box is resized', () => {
  const state = render();
  state.container.fire('wheel');
  state.container.fire('pointerdown');
  state.container.clientWidth = 1200;
  state.container._wlResizeObserver.callback();
  assert.equal(state.fits, 1, 'the user’s zoom wins over the fitted state');
});

test('the Fit hook refits and puts the chart back into the fitted state', () => {
  const state = render();
  state.container.fire('wheel');
  state.container.clientWidth = 1200;
  state.container._wlResizeObserver.callback();
  assert.equal(state.fits, 1);

  state.container._wlFitToContent();
  assert.equal(state.fits, 2);
  state.container.clientWidth = 1300;
  state.container._wlResizeObserver.callback();
  assert.equal(state.fits, 3, 'after Fit the chart follows the box again');
});

test('a resize re-tiles the panes while the split is still ours', () => {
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

test('a split the user dragged between panes survives a resize', () => {
  const state = render();
  const dragged = 400;
  state.panes[0].setStretchFactor(dragged);
  state.container.clientHeight = 900;
  state.container.clientWidth = 1200;
  state.container._wlResizeObserver.callback();

  assert.equal(state.panes[0].getStretchFactor(), dragged, 'the dragged price pane keeps its share');
  assert.equal(state.panes[0].stretch, dragged);
});

test('dropping the chart releases its input listeners and its fit hook', () => {
  const state = render();
  const container = state.container;
  const signal = container._wlInputAbort.signal;
  assert.equal(signal.aborted, false);
  chartModule.dropChartFrom(container);
  assert.equal(signal.aborted, true, 'the wheel/pointer listeners are removed with the chart');
  assert.equal(container._wlFitToContent, null);
});

test('the time axis and crosshair label read the artifact exchange zone', () => {
  const state = render({ ...artifact, range: { timeZone: 'America/New_York' } });
  const instant = Math.floor(Date.parse('2013-10-07T13:31:00Z') / 1000);
  assert.equal(state.options.localization.timeFormatter(instant), '2013-10-07 09:31',
    'the crosshair label is the exchange clock, not 13:31 UTC');
  assert.equal(state.options.timeScale.tickMarkFormatter(instant, 3, 'en-US'), '09:31',
    'the axis ticks use the same clock');
  assert.equal(state.options.timeScale.timeVisible, true, 'the axis keeps its other options');
  assert.equal(state.options.timeScale.minBarSpacing, 0.05);
});

test('an artifact without an exchange zone keeps the library defaults', () => {
  const state = render();
  assert.equal(state.options.localization, undefined,
    'no zone to convert from, so the library formats its own labels');
  assert.equal(state.options.timeScale.tickMarkFormatter, undefined);
});

test('the Charts tab fits the window and adds no page scrollbar of its own', () => {
  const { panelHeight } = chartModule;
  const height = panelHeight({ viewport: 1000, top: 64, paddingBottom: 32 });
  assert.equal(height, 904, 'the panel ends on the bottom padding line');
  assert.equal(height + 32 + 64, 1000, 'nothing below the panel pushes the page');
  assert.notEqual(height, 1000 - 64 - 18,
    'a guessed bottom gap leaves the page 14 px too tall, which is the scrollbar this replaces');
  assert.equal(panelHeight({ viewport: 400, top: 300, paddingBottom: 32 }), 320,
    'a short window keeps the stack above its minimum instead of collapsing');
  assert.equal(panelHeight({ viewport: 1000, top: -100, paddingBottom: 32 }), 1068,
    'a scrolled page measures from the panel edge, so the tab grows no further');
});

test('plot budget constant is exported unchanged', () => {
  assert.equal(MaxPlotPoints, 45000,
    'the cap covers a Studio capture whole: 4000 bars, 1000 markers and 40000 indicator values');
});

// A marker click is a click on one fill: the side the marker was drawn for travels with the shape, and
// the selection resolves it to the trade whose own entry or exit that fill is. Resolving by time alone
// ties at distance zero whenever an earlier trade is still open when the later one is entered, and the
// earlier trade wins by source order.
const daySeconds = (day) => Math.floor(Date.parse(iso(day)) / 1000);
const dayX = (day) => (daySeconds(day) - daySeconds(1)) / 86400 * 100 + 100;
const markerOf = (side, day) => ({ timeUtc: iso(day), side, quantity: side === 'buy' ? '1' : '-1' });
const tradeOf = (entryDay, exitDay, quantity = 1) => ({
  Symbol: 'SPY R735QTJ8XC9X',
  EntryTimeUtc: iso(entryDay),
  ExitTimeUtc: iso(exitDay),
  Quantity: quantity, EntryPrice: 10, ExitPrice: 11, Fees: 1, EntryBasis: 10, NetProfit: 1, BarsHeld: 1
});

/** The rendered shapes the library's hit test would report for one fill group. */
const shapesAt = (state, seconds, side) =>
  state.markers.filter((marker) => marker.fillSeconds === seconds && marker.side === side);

/**
 * A click the library positionally hit-tests to this shape. `hoveredObjectId` stays stale on
 * purpose: the click path must trust the primitive's hitTest at the point, as touch does.
 */
function clickShape(state, shape, point = { x: 0, y: 0 }) {
  state.nextHit = shape.id;
  state.click({ time: shape.time, point, paneIndex: 0, hoveredObjectId: 'marker-stale' });
}

function clickMarker(state, day, side, occurrence = 0) {
  const shapes = shapesAt(state, daySeconds(day), side);
  assert.ok(shapes[occurrence], `a rendered ${side} marker at day ${day}`);
  clickShape(state, shapes[occurrence]);
}

test('a marker click hands over the fill’s own time and side', () => {
  const picks = [];
  const state = render(
    { ...artifact, markers: [markerOf('buy', 3), markerOf('sell', 6)] },
    { fill: true, onPickTrade: (seconds, marker) => picks.push({ seconds, marker }) });

  clickMarker(state, 3, 'buy');
  clickMarker(state, 6, 'sell');
  assert.deepEqual(picks.map((pick) => pick.seconds), [daySeconds(3), daySeconds(6)]);
  assert.deepEqual(picks.map((pick) => pick.marker.side), ['buy', 'sell'],
    'the shape carries the side it was drawn for, so the pick knows which fill it is');
  assert.deepEqual(state.markers.map((marker) => marker.id).filter((id) => !id), [],
    'every shape carries the id the primitive returns as externalId');
});

test('a click the library reports on no marker selects nothing', () => {
  const picks = [];
  const state = render(
    { ...artifact, markers: [markerOf('buy', 3)] },
    { fill: true, onPickTrade: (seconds) => picks.push(seconds) });
  state.nextHit = null;
  state.click({ time: daySeconds(3), point: { x: 1, y: 1 }, paneIndex: 0, hoveredObjectId: 'marker-0' });
  assert.deepEqual(picks, [], 'a null primitive hit must not fall back to a stale hover');
});

test('the later entry marker of a pyramided pair selects its own trade', () => {
  const store = createSelectionStore();
  store.setTrades(normalizeTrades([tradeOf(2, 6), tradeOf(3, 8)]));
  const state = render(
    { ...artifact, markers: [markerOf('buy', 2), markerOf('buy', 3), markerOf('sell', 8)] },
    { fill: true, onPickTrade: (seconds, marker) => store.selectFill({ seconds, side: marker.side }) });

  clickMarker(state, 3, 'buy');
  assert.equal(store.get().index, 1, 'the entry arrow clicked is the second trade, not the still-open first');
  clickMarker(state, 2, 'buy');
  assert.equal(store.get().index, 0);
  clickMarker(state, 8, 'sell');
  assert.equal(store.get().index, 1, 'the exit marker is the trade that closed there');
});

test('a reversal click highlights the trade the fill closed', () => {
  const store = createSelectionStore();
  store.setTrades(normalizeTrades([tradeOf(2, 4), tradeOf(4, 7, -1)]));
  const state = render(
    { ...artifact, markers: [markerOf('sell', 4), markerOf('buy', 7)] },
    { fill: true, onPickTrade: (seconds, marker) => store.selectFill({ seconds, side: marker.side }) });

  clickMarker(state, 4, 'sell');
  assert.equal(store.get().index, 0, 'the sell at the reversal closed the long');
  clickMarker(state, 7, 'buy');
  assert.equal(store.get().index, 1, 'the buy that covered the short is its exit');
});

test('a downsampled marker click selects the fill’s own second, not the bucket', () => {
  const picks = [];
  const fill = '2024-01-03T04:00:00Z';
  const state = render(
    { ...artifact, markers: [{ timeUtc: fill, side: 'buy', quantity: '1', attachment: 'nearest' }] },
    { fill: true, onPickTrade: (seconds, marker) => picks.push({ seconds, marker }) });

  clickShape(state, state.markers[0]);
  assert.equal(picks.length, 1, 'the click is not discarded because the times differ');
  assert.equal(picks[0].seconds, Math.floor(Date.parse(fill) / 1000),
    'the selection resolves the trade by the fill’s own stamp');
  assert.equal(picks[0].marker.time, daySeconds(3), 'the glyph is plotted on the bar it hangs from');
});

test('a same-bar round trip hit-tests each glyph under the pointer', () => {
  const picks = [];
  const state = render(
    { ...artifact, markers: [markerOf('buy', 4), markerOf('sell', 4)] },
    { fill: true, onPickTrade: (seconds, marker) => picks.push(marker.side) });

  clickMarker(state, 4, 'buy');
  clickMarker(state, 4, 'sell');
  assert.deepEqual(picks, ['buy', 'sell'],
    'both fills share one bar, and the library reports the fill under the pointer');
});

test('a same-bar round trip labels the buy Entry and the sell Exit', () => {
  const trades = normalizeTrades([tradeOf(4, 4)]);
  const state = render(
    { ...artifact, markers: [markerOf('buy', 4), markerOf('sell', 4)] },
    { fill: true });

  state.container._wlShowTrade(trades[0], { frame: false });
  assert.deepEqual(state.markers.map((marker) => marker.text), ['Entry', 'Exit'],
    'the shared timestamp does not restyle both fills as the entry');
  assert.ok(state.markers.every((marker) => marker.id), 're-styling keeps each shape’s id');
});

test('a click on the first buy’s label selects that fill, not the next one', () => {
  const picks = [];
  const state = render(
    { ...artifact, markers: [
      { timeUtc: '2024-01-03T10:00:00Z', side: 'buy', quantity: '1' },
      { timeUtc: '2024-01-03T15:30:00Z', side: 'buy', quantity: '1' }
    ] },
    { fill: true, onPickTrade: (seconds) => picks.push(seconds) });

  // The label sits below the arrow; the library's own hit test attributes it to the first id.
  clickShape(state, state.markers[0], { x: dayX(3), y: 500 - 9 * 10 + 23.2 });
  assert.deepEqual(picks, [Math.floor(Date.parse('2024-01-03T10:00:00Z') / 1000)]);
});

test('a touch tap resolves by the primitive hit test, with no hoveredObjectId', () => {
  const picks = [];
  const state = render(
    { ...artifact, markers: [markerOf('buy', 3), markerOf('buy', 3)] },
    { fill: true, onPickTrade: (seconds, marker) => picks.push(marker.id) });

  state.nextHit = state.markers[1].id;
  state.click({ time: daySeconds(3), point: { x: dayX(3), y: 0 }, paneIndex: 0, hoveredObjectId: null });
  assert.deepEqual(picks, [state.markers[1].id],
    'the tap hit-tests the painted marker instead of reading an empty hover');
});

test('three same-side fills on one bar each select their own fill', () => {
  const picks = [];
  const early = '2024-01-03T10:00:00Z';
  const middle = '2024-01-03T12:00:00Z';
  const late = '2024-01-03T15:30:00Z';
  const state = render(
    { ...artifact, markers: [
      { timeUtc: late, side: 'buy', quantity: '1' },
      { timeUtc: early, side: 'buy', quantity: '1' },
      { timeUtc: middle, side: 'buy', quantity: '1' }
    ] },
    { fill: true, onPickTrade: (seconds) => picks.push(seconds) });

  for (const marker of state.markers.filter((m) => m.time === daySeconds(3) && m.side === 'buy')) clickShape(state, marker);
  assert.deepEqual(picks, [Math.floor(Date.parse(early) / 1000),
    Math.floor(Date.parse(middle) / 1000), Math.floor(Date.parse(late) / 1000)],
    'markers sharing a bar are told apart by the library’s id, not array position in a hit radius');
});

test('two fills sharing a second and side select by ordinal', () => {
  const store = createSelectionStore();
  store.setTrades(normalizeTrades([tradeOf(3, 4), tradeOf(3, 4)]));
  const fill = iso(3);
  const state = render(
    { ...artifact, markers: [{ timeUtc: fill, side: 'buy', quantity: '1' },
      { timeUtc: fill, side: 'buy', quantity: '1' }] },
    { fill: true, onPickTrade: (seconds, marker, occurrence) =>
      store.selectFill({ seconds, side: marker.side, occurrence }) });

  clickMarker(state, 3, 'buy', 0);
  assert.equal(store.get().index, 0, 'the first arrow is the first order');
  clickMarker(state, 3, 'buy', 1);
  assert.equal(store.get().index, 1, 'the second arrow is the second order, not the first');
});

test('a partial fill does not consume a closed trade’s ordinal', () => {
  const store = createSelectionStore();
  store.setTrades(normalizeTrades([tradeOf(3, 4), tradeOf(3, 4)]));
  const fill = iso(3);
  const state = render(
    { ...artifact, markers: [
      { timeUtc: fill, side: 'buy', quantity: '-1', status: 'PartiallyFilled' },
      { timeUtc: fill, side: 'buy', quantity: '1', status: 'Filled' },
      { timeUtc: fill, side: 'buy', quantity: '1', status: 'Filled' },
      { timeUtc: iso(4), side: 'sell', quantity: '-1', status: 'Filled' },
      { timeUtc: iso(4), side: 'sell', quantity: '-1', status: 'Filled' }
    ] },
    { fill: true, onPickTrade: (seconds, marker, occurrence) =>
      store.selectFill({ seconds, side: marker.side, occurrence }) });

  const filled = state.markers.filter((marker) => marker.side === 'buy' && marker.status === 'Filled');
  assert.equal(filled.length, 2);
  clickShape(state, filled[0]);
  assert.equal(store.get().index, 0, 'the partial marker above it did not shift this order');
  clickShape(state, filled[1]);
  assert.equal(store.get().index, 1);
});

test('an ordinal past the matching trades leaves the selection alone', () => {
  const store = createSelectionStore();
  store.setTrades(normalizeTrades([tradeOf(3, 4)]));
  const fill = iso(3);
  const state = render(
    { ...artifact, markers: [{ timeUtc: fill, side: 'buy', quantity: '1', status: 'Filled' },
      { timeUtc: fill, side: 'buy', quantity: '1', status: 'Filled' }] },
    { fill: true, onPickTrade: (seconds, marker, occurrence) =>
      store.selectFill({ seconds, side: marker.side, occurrence }) });

  clickMarker(state, 3, 'buy', 0);
  assert.equal(store.get().index, 0);
  clickMarker(state, 3, 'buy', 1);
  assert.equal(store.get().index, 0, 'a fill with no matching closed trade keeps the current selection');
});

test('emphasis restyles only the chosen fill, not every same-side fill on its bar', () => {
  const trades = normalizeTrades([{
    ...tradeOf(3, 3),
    EntryTimeUtc: '2024-01-03T12:00:00Z',
    ExitTimeUtc: '2024-01-03T16:00:00Z'
  }]);
  const state = render(
    { ...artifact, markers: [
      { timeUtc: '2024-01-03T10:00:00Z', side: 'buy', quantity: '1' },
      { timeUtc: '2024-01-03T12:00:00Z', side: 'buy', quantity: '1' },
      { timeUtc: '2024-01-03T15:30:00Z', side: 'buy', quantity: '1' }
    ] },
    { fill: true });

  state.container._wlShowTrade(trades[0], { frame: false });
  assert.deepEqual(state.markers.map((marker) => marker.text), ['B', 'Entry', 'B'],
    'the other buys on the bar keep their own labels');
});

test('a partial fill matching no closed trade leaves the selection alone', () => {
  const store = createSelectionStore();
  store.setTrades(normalizeTrades([tradeOf(2, 3), tradeOf(4, 5)]));
  store.selectKey(store.list()[1].key);
  const state = render(
    { ...artifact, markers: [{ timeUtc: iso(3), side: 'buy', quantity: '-1', status: 'PartiallyFilled' }] },
    { fill: true, onPickTrade: (seconds, marker, occurrence, partial) =>
      store.selectFill({ seconds, side: marker.side, occurrence, partial }) });

  clickShape(state, state.markers[0]);
  assert.equal(store.get().index, 1,
    'a partial with no endpoint does not fall through to the nearest trade');
});

test('a click on a non-price pane never selects a price-pane marker', () => {
  const picks = [];
  const state = render(
    { ...artifact, markers: [markerOf('buy', 3)] },
    { fill: true, onPickTrade: (seconds) => picks.push(seconds) });

  state.nextHit = state.markers[0].id;
  state.click({ time: daySeconds(3), point: { x: dayX(3), y: 20 }, paneIndex: 1 });
  state.click({ time: daySeconds(3), point: { x: dayX(3), y: 20 }, paneIndex: 3 });
  assert.deepEqual(picks, [], 'the volume and oscillator panes own their own local point');

  state.click({ time: daySeconds(3), point: { x: dayX(3), y: 20 }, paneIndex: undefined });
  assert.deepEqual(picks, [], 'an axis click carries no pane and selects nothing');

  state.click({ time: daySeconds(3), point: { x: dayX(3), y: 20 }, paneIndex: 0 });
  assert.deepEqual(picks, [daySeconds(3)], 'the price pane still resolves through the primitive');
});

test('the primitive hit test receives the click point', () => {
  const picks = [];
  const state = render(
    { ...artifact, markers: [markerOf('buy', 3)] },
    { fill: true, onPickTrade: (seconds) => picks.push(seconds) });

  state.nextHit = state.markers[0].id;
  state.click({ time: daySeconds(3), point: { x: 123.5, y: 45.25 }, paneIndex: 0 });
  assert.deepEqual(state.hitArgs, { x: 123.5, y: 45.25 },
    'the hit test is asked about param.point, not a guessed glyph centre');

  state.hitArgs = null;
  state.click({ time: daySeconds(3), point: { x: 123.5, y: 45.25 }, paneIndex: 1 });
  assert.equal(state.hitArgs, null, 'another pane never reaches the price-pane primitive');
});

test('a partial glyph in a trade’s second leaves the selection alone', () => {
  const store = createSelectionStore();
  store.setTrades(normalizeTrades([tradeOf(2, 5), tradeOf(3, 4)]));
  store.selectKey(store.list()[0].key);
  const fill = iso(3);
  const state = render(
    { ...artifact, markers: [
      { timeUtc: fill, side: 'buy', quantity: '-1', status: 'PartiallyFilled' },
      { timeUtc: fill, side: 'buy', quantity: '1', status: 'Filled' }
    ] },
    { fill: true, onPickTrade: (seconds, marker, occurrence, partial) =>
      store.selectFill({ seconds, side: marker.side, occurrence, partial }) });

  clickShape(state, state.markers[0]);
  assert.equal(store.get().index, 0,
    'the partial shares trade 2’s entry second but is not that endpoint; the row stays');
  clickShape(state, state.markers[1]);
  assert.equal(store.get().index, 1, 'the completion selects the trade it ended');
});

test('emphasis marks the completion, not a partial print at the same second', () => {
  const trades = normalizeTrades([{
    ...tradeOf(3, 3),
    EntryTimeUtc: '2024-01-03T12:00:00Z',
    ExitTimeUtc: '2024-01-03T16:00:00Z'
  }]);
  const state = render(
    { ...artifact, markers: [
      { timeUtc: '2024-01-03T12:00:00Z', side: 'buy', quantity: '-1', status: 'PartiallyFilled' },
      { timeUtc: '2024-01-03T12:00:00Z', side: 'buy', quantity: '1', status: 'Filled' }
    ] },
    { fill: true });

  state.container._wlShowTrade(trades[0], { frame: false });
  assert.deepEqual(state.markers.map((marker) => marker.text), ['B', 'Entry'],
    'the filled row carries the Entry label');
});

test('an order with only partial fills leaves the emphasis alone', () => {
  const trades = normalizeTrades([{ ...tradeOf(3, 3),
    EntryTimeUtc: '2024-01-03T12:00:00Z', ExitTimeUtc: '2024-01-03T16:00:00Z' }]);
  const state = render(
    { ...artifact, markers: [
      { timeUtc: '2024-01-03T12:00:00Z', side: 'buy', quantity: '-1', status: 'PartiallyFilled' }
    ] },
    { fill: true });

  state.container._wlShowTrade(trades[0], { frame: false });
  assert.deepEqual(state.markers.map((marker) => marker.text), ['B'],
    'no completion, so nothing is relabelled as the endpoint');
});
