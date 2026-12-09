// Per-symbol Studio chart tab. Fetches P5-F artifacts from /api/results/{id}/charts.
// textContent only; parseFloat for plotting; no eval/innerHTML.

import { clear, section, unavailable } from '../ui.js';
import { chartAvailable } from '../charts.js';
import { ApiError, getChart, listCharts } from '../api.js';
import { DefaultChartHeight, panePlan, scaleMarginsFor } from './chart-panes.js';
import { ReadoutColors, buildReadout, createReadout } from './chart-readout.js';
import { exchangeTimeOptions } from './chart-timezone.js';

/**
 * Cap plotted points so a foreign artifact cannot freeze the tab. A capture Studio started asks the
 * engine for at most 4000 bars, 1000 markers and 40000 indicator values (ChartCaptureBudget on the
 * server side), so its artifacts always plot whole; the cap only bites on one captured under other
 * limits, and the status box then says how many rows were left out.
 */
export const MaxPlotPoints = 45000;

/** Below this the pane stack stops being a chart; the Charts tab never shrinks past it. */
const MinChartHeight = 320;

/**
 * Narrowest bar the time scale may use. The library default (0.5 px) cannot show a multi-day
 * minute artifact in a narrow window, so fitting to content would leave the oldest bars off-screen.
 */
const MinBarSpacing = 0.05;

/** Indicator families whose values are prices and may share the candle scale. */
const PriceFamilies = new Set(['SMA', 'EMA', 'BB']);

/** Only these marker tokens are rendered as text; artifact text is never rendered. */
const MarkerAttachments = new Set(['exact', 'nearest']);
const MarkerReasons = new Map([['no-price-data', 'no price']]);
const MarkerTextLimit = 60;

function text(value, fallback = '') {
  const next = value == null ? fallback : String(value);
  return next;
}

function reasonOf(error) {
  if (error instanceof ApiError) return error.message;
  return String((error && error.message) || error || 'chart could not be rendered');
}

function noteBox(title, body) {
  const box = document.createElement('div');
  box.className = 'chart-note';
  const heading = document.createElement('strong');
  heading.textContent = title;
  const detail = document.createElement('div');
  detail.className = 'chart-note-body';
  detail.textContent = body;
  box.append(heading, detail);
  return box;
}

function truncationSummary(truncations) {
  if (!Array.isArray(truncations) || truncations.length === 0) {
    return 'No truncation records.';
  }
  return truncations.map((row) => {
    const budget = text(row.budget, 'budget');
    const dropped = text(row.dropped, '0');
    const kept = text(row.kept, '?');
    const limit = text(row.limit, '?');
    return `${budget}: dropped ${dropped} (kept ${kept} / limit ${limit})`;
  }).join('; ');
}

function parseUtcSeconds(timeUtc) {
  if (!timeUtc || typeof timeUtc !== 'string') return NaN;
  const millis = Date.parse(timeUtc);
  return Number.isFinite(millis) ? Math.floor(millis / 1000) : NaN;
}

/**
 * Height the Charts tab panel takes: the window, minus the panel's own top edge and the page's own
 * bottom padding. Flush to the viewport on purpose: a guessed bottom gap is exactly what left the
 * tab sitting on a page scrollbar.
 *
 * @param {{viewport: number, top: number, paddingBottom?: number}} box `top` is the panel's distance
 *   from the top of the visible page, i.e. `getBoundingClientRect().top`
 * @param {number} [minimum] shortest the tab may become
 * @returns {number} the panel height in pixels
 */
export function panelHeight({ viewport, top, paddingBottom = 0 }, minimum = MinChartHeight) {
  return Math.max(minimum, Math.floor(viewport - top - paddingBottom));
}

/** Height the container can give the pane stack right now. */
function availableHeight(container) {
  const height = container && container.clientHeight;
  return Number.isFinite(height) && height > 0 ? height : DefaultChartHeight;
}

/** Height to plan for: the box the caller already sized, or the default stack height. */
function targetHeight(container, fill) {
  return fill ? availableHeight(container) : DefaultChartHeight;
}

/**
 * Hands each pane its share of the height. The library divides the chart between panes in proportion
 * to their stretch factors. Returns the factors it set, so a later resize can tell its own split from
 * one the user dragged.
 */
function applyPaneStretch(chart, plan) {
  const panes = chart.panes();
  const applied = [];
  plan.panes.forEach((pane, index) => {
    if (!panes[index]) return;
    panes[index].setStretchFactor(pane.stretch);
    applied.push(pane.stretch);
  });
  return applied;
}

/** True while every pane still holds the split this code last set, i.e. the user has not dragged one. */
function paneSplitUntouched(chart, applied) {
  const panes = chart.panes();
  if (!Array.isArray(applied) || panes.length !== applied.length) return false;
  return panes.every((pane, index) => Math.abs(pane.getStretchFactor() - applied[index]) < 1e-6);
}

function decimal(value) {
  if (value == null) return NaN;
  return typeof value === 'number' ? value : parseFloat(String(value));
}

/** Newest-first slice of `rows` that fits the remaining point budget. */
function takeNewest(rows, remaining) {
  if (remaining <= 0) return { rows: [], dropped: rows.length };
  if (rows.length <= remaining) return { rows, dropped: 0 };
  return { rows: rows.slice(rows.length - remaining), dropped: rows.length - remaining };
}

function markerLabel(marker) {
  const attachment = text(marker.attachment);
  if (MarkerAttachments.has(attachment)) return ` (${attachment})`;
  const reason = text(marker.attachmentReason);
  const label = MarkerReasons.get(reason);
  return label ? ` (${label})` : '';
}

/** Releases the chart and observer and clears the inline height set by buildChart. */
export function dropChartFrom(container) {
  if (container._wlDispose) {
    container._wlDispose();
    container._wlDispose = null;
  }
  if (container._wlInputAbort) {
    container._wlInputAbort.abort();
    container._wlInputAbort = null;
  }
  container._wlFitToContent = null;
  if (container._wlReadout) {
    container._wlReadout.destroy();
    container._wlReadout = null;
  }
  if (container._wlChart) {
    container._wlChart.remove();
    container._wlChart = null;
  }
  if (container._wlResizeObserver) {
    container._wlResizeObserver.disconnect();
    container._wlResizeObserver = null;
  }
  if (container.style) {
    container.style.height = '';
  }
}

/** Exported for the node test, which drives it with a recording stub of the chart library. */
export function buildChart(container, artifact, { fill = false, legend = null } = {}) {
  const lib = window.LightweightCharts;
  if (!lib) return { ok: false, dropped: 0 };
  // The artifact knows the exchange zone its bars were captured in; every chart label uses it.
  const timeZone = text(artifact.range && artifact.range.timeZone);
  const bars = Array.isArray(artifact.bars) ? artifact.bars : [];
  const markers = Array.isArray(artifact.markers) ? artifact.markers : [];
  const indicators = Array.isArray(artifact.indicators) ? artifact.indicators : [];

  // One budget for every plotted row: candles, markers and indicator points.
  let remaining = MaxPlotPoints;
  const keptBars = takeNewest(bars, remaining);
  remaining -= keptBars.rows.length;
  const droppedBars = keptBars.dropped;

  const candleData = [];
  const volumeData = [];
  const readoutBars = [];
  for (const bar of keptBars.rows) {
    const time = parseUtcSeconds(bar.timeUtc);
    const open = decimal(bar.open);
    const high = decimal(bar.high);
    const low = decimal(bar.low);
    const close = decimal(bar.close);
    const volume = decimal(bar.volume);
    if (!Number.isFinite(time) || !Number.isFinite(open) || !Number.isFinite(high)
        || !Number.isFinite(low) || !Number.isFinite(close)) {
      continue;
    }
    candleData.push({ time, open, high, low, close });
    readoutBars.push({
      time,
      timeLocal: text(bar.timeLocal),
      open,
      high,
      low,
      close,
      volume: Number.isFinite(volume) ? volume : null
    });
    if (Number.isFinite(volume)) {
      volumeData.push({
        time,
        value: volume,
        color: close >= open ? 'rgba(127,209,162,0.45)' : 'rgba(239,138,138,0.45)'
      });
    }
  }
  if (candleData.length === 0) return { ok: false, dropped: droppedBars };

  // Spend the remaining point budget on indicators before choosing the layout: only
  // families with valid points that will actually be plotted may reserve a band.
  const plannedSeries = [];
  let droppedPoints = 0;
  for (const family of indicators) {
    const familyName = text(family.name).toUpperCase();
    const seriesList = Array.isArray(family.series) ? family.series : [];
    for (const series of seriesList) {
      const values = Array.isArray(series.values) ? series.values : [];
      const kept = takeNewest(values, remaining);
      remaining -= kept.rows.length;
      droppedPoints += kept.dropped;
      const points = [];
      for (const sample of kept.rows) {
        const time = parseUtcSeconds(sample.timeUtc);
        const value = decimal(sample.value);
        if (!Number.isFinite(time) || !Number.isFinite(value)) continue;
        points.push({ time, value });
      }
      if (points.length === 0) continue;
      plannedSeries.push({
        familyName,
        points,
        title: text(series.name || family.name || 'indicator')
      });
    }
  }

  const oscillatorFamilies = [...new Set(plannedSeries
    .map((series) => series.familyName)
    .filter((name) => name && !PriceFamilies.has(name)))];
  const plan = panePlan(oscillatorFamilies, volumeData.length > 0, targetHeight(container, fill));
  // The plan is the single source of truth for the stack height; the inline style wins over the
  // generic .chart CSS height used by the other Studio charts. A caller that already sized the box
  // (a full-window chart) keeps its own height and only gets the pane ratios.
  if (!fill) container.style.height = `${plan.height}px`;

  // Both the time axis ticks and the crosshair label read the exchange clock of the artifact, not
  // UTC: the library formats raw UTCTimestamps in UTC, which sits hours away from the exchange.
  const exchangeTime = exchangeTimeOptions(timeZone);
  const options = {
    autoSize: true,
    height: plan.height,
    layout: {
      background: { color: '#1c2229' },
      textColor: '#9aa8b6',
      panes: { separatorColor: '#33404e', separatorHoverColor: 'rgba(100,181,246,0.35)', enableResize: true }
    },
    grid: { vertLines: { color: '#33404e' }, horzLines: { color: '#33404e' } },
    timeScale: {
      timeVisible: true,
      secondsVisible: false,
      minBarSpacing: MinBarSpacing,
      ...exchangeTime.timeScale
    },
    rightPriceScale: { borderColor: '#33404e' }
  };
  if (exchangeTime.localization) options.localization = exchangeTime.localization;
  const chart = lib.createChart(container, options);
  const paneIndexOf = new Map();
  plan.panes.forEach((pane, index) => {
    paneIndexOf.set(pane.role === 'oscillator' ? `osc:${pane.family}` : pane.role, index);
  });

  const candles = chart.addSeries(lib.CandlestickSeries, {
    upColor: '#7fd1a2', downColor: '#ef8a8a', borderVisible: false, wickUpColor: '#7fd1a2', wickDownColor: '#ef8a8a'
  }, paneIndexOf.get('price'));
  candles.setData(candleData);
  candles.priceScale().applyOptions({ scaleMargins: scaleMarginsFor(plan.panes[paneIndexOf.get('price')]) });

  if (volumeData.length > 0) {
    const volumePane = plan.panes[paneIndexOf.get('volume')];
    const volumes = chart.addSeries(lib.HistogramSeries, {
      priceFormat: { type: 'volume' },
      color: '#64b5f6'
    }, paneIndexOf.get('volume'));
    volumes.priceScale().applyOptions({ scaleMargins: scaleMarginsFor(volumePane) });
    volumes.setData(volumeData);
  }

  const scalesFitted = new Set();
  let colorIndex = 0;
  for (const planned of plannedSeries) {
    const paneIndex = paneIndexOf.get(`osc:${planned.familyName}`) ?? paneIndexOf.get('price');
    const line = chart.addSeries(lib.LineSeries, {
      color: ReadoutColors[colorIndex % ReadoutColors.length],
      lineWidth: 2,
      title: planned.title
    }, paneIndex);
    colorIndex += 1;
    if (!scalesFitted.has(paneIndex)) {
      // A pane's scale exists only once its first series does, so margins go through the series.
      line.priceScale().applyOptions({ scaleMargins: scaleMarginsFor(plan.panes[paneIndex]) });
      scalesFitted.add(paneIndex);
    }
    line.setData(planned.points);
  }

  const keptMarkers = takeNewest(markers, remaining);
  remaining -= keptMarkers.rows.length;
  const droppedMarkers = keptMarkers.dropped;
  const markerShapes = [];
  for (const marker of keptMarkers.rows) {
    const time = parseUtcSeconds(marker.timeUtc);
    if (!Number.isFinite(time)) continue;
    const quantity = decimal(marker.quantity);
    const side = text(marker.side).toLowerCase();
    const buy = side === 'buy' || quantity > 0;
    markerShapes.push({
      time,
      position: buy ? 'belowBar' : 'aboveBar',
      color: buy ? '#7fd1a2' : '#ef8a8a',
      shape: buy ? 'arrowUp' : 'arrowDown',
      text: `${buy ? 'B' : 'S'}${markerLabel(marker)}`
    });
  }
  if (markerShapes.length > MarkerTextLimit) {
    for (const shape of markerShapes) {
      shape.text = '';
    }
  }
  if (markerShapes.length > 0) {
    markerShapes.sort((a, b) => a.time - b.time);
    // v5 moved trade markers off the series API into an opt-in plugin primitive.
    lib.createSeriesMarkers(candles, markerShapes);
  }

  let appliedStretch = applyPaneStretch(chart, plan);
  // The legend follows the crosshair and falls back to the last bar when the pointer is away.
  const readout = legend
    ? createReadout(legend, buildReadout({
      bars: readoutBars,
      series: plannedSeries,
      timeZone
    }))
    : null;
  if (readout) {
    chart.subscribeCrosshairMove((param) => {
      readout.update(param && Number.isFinite(param.time) ? param.time : null);
    });
  }
  // A fitted chart has to be fitted again when its box changes width: the library keeps its bar
  // spacing across resizes, so a fitted chart would otherwise drift away from the right edge and
  // leave empty space on the left. Any pan or zoom of the user turns that off, and a split the user
  // dragged between panes is kept as it is.
  let fitActive = true;
  let fittedWidth = 0;
  let dropped = false;
  const applyFit = () => {
    // fitContent measures against the size the library holds, which lags the box by one observer
    // callback, so the fit waits for the next frame: otherwise a fitted chart fits the old width.
    const run = () => {
      if (dropped) return;
      chart.timeScale().fitContent();
      fittedWidth = container.clientWidth || 0;
    };
    if (typeof requestAnimationFrame === 'function') requestAnimationFrame(run);
    else run();
  };
  const inputAbort = typeof AbortController === 'function' ? new AbortController() : null;
  const stopFitting = () => { fitActive = false; };
  if (inputAbort && typeof container.addEventListener === 'function') {
    const options = { passive: true, signal: inputAbort.signal };
    container.addEventListener('wheel', stopFitting, options);
    container.addEventListener('pointerdown', stopFitting, options);
    container.addEventListener('touchstart', stopFitting, options);
  }
  applyFit();
  const observer = new ResizeObserver(() => {
    const width = container.clientWidth || 0;
    if (fitActive && width > 0 && width !== fittedWidth) applyFit();
    const untouched = paneSplitUntouched(chart, appliedStretch);
    if (untouched) {
      const next = panePlan(oscillatorFamilies, volumeData.length > 0, targetHeight(container, fill));
      appliedStretch = applyPaneStretch(chart, next);
    }
  });
  observer.observe(container);
  container._wlResizeObserver = observer;
  container._wlChart = chart;
  container._wlPanePlan = plan;
  container._wlReadout = readout;
  container._wlInputAbort = inputAbort;
  container._wlDispose = () => { dropped = true; };
  // The Fit button refits and puts the chart back into the fitted state.
  container._wlFitToContent = () => {
    fitActive = true;
    applyFit();
  };
  return {
    ok: true,
    dropped: droppedBars + droppedMarkers + droppedPoints,
    droppedBars,
    droppedMarkers,
    droppedPoints
  };
}

async function loadList(id) {
  return listCharts(id);
}

async function loadArtifact(id, key) {
  return getChart(id, key);
}

/**
 * Mount the Charts tab for a selected result. Mirrors the Optimizer sub-tab lifecycle.
 * @returns {{ destroy(): void }}
 */
export async function mountCharts(panel, { id } = {}) {
  clear(panel);
  const card = section('Charts');
  panel.append(card);
  if (!id) {
    card.append(unavailable('Charts', 'Select a result to load.'));
    return { destroy() { clear(panel); } };
  }
  if (!chartAvailable()) {
    card.append(unavailable('Chart library (vendored Lightweight Charts file)', 'vendor/lightweight-charts'));
    return { destroy() { clear(panel); } };
  }

  let list;
  try {
    list = await loadList(id);
  } catch (error) {
    card.append(unavailable('Charts', reasonOf(error)));
    return { destroy() { clear(panel); } };
  }

  if (!list || list.availability !== 'available') {
    card.append(unavailable('Charts', `${text(list && list.reason, 'not available')}. To enable chart data, select “Capture chart data” on the Backtest page before starting the run.`));
    return { destroy() { clear(panel); } };
  }

  const symbols = Array.isArray(list.symbols) ? list.symbols : [];
  if (symbols.length === 0) {
    card.append(unavailable('Charts', 'Chart data was not captured. Enable “Capture chart data” on the Backtest page before starting a run.'));
    return { destroy() { clear(panel); } };
  }

  panel.classList.add('chart-fill');
  card.classList.add('chart-fill-card');

  const toolbar = document.createElement('div');
  toolbar.className = 'chart-toolbar';
  const picker = document.createElement('label');
  picker.className = 'field-inline chart-symbol-picker';
  picker.textContent = 'Symbol ';
  const select = document.createElement('select');
  select.setAttribute('aria-label', 'Chart symbol');
  for (const entry of symbols) {
    const option = document.createElement('option');
    option.value = text(entry.key);
    const status = text(entry.status, 'unknown');
    const label = text(entry.symbol || entry.key);
    option.textContent = `${label} · ${status}`;
    select.append(option);
  }
  picker.append(select);
  const fitButton = document.createElement('button');
  fitButton.type = 'button';
  fitButton.className = 'chart-fit';
  fitButton.textContent = 'Fit';
  fitButton.title = 'Fit the whole price history in the chart';
  const statusHost = document.createElement('div');
  statusHost.className = 'chart-status-host';
  toolbar.append(picker, fitButton, statusHost);
  card.append(toolbar);
  if (list.reason) {
    card.append(noteBox('Charts', text(list.reason)));
  }

  const legendHost = document.createElement('div');
  legendHost.className = 'chart-readout-host';
  const canvas = document.createElement('div');
  canvas.className = 'chart chart-stack';
  card.append(legendHost, canvas);

  // The tab owns the window height: the stack takes exactly the room left under the toolbar and
  // above the page's own bottom padding, so the Charts tab adds no page scrollbar of its own.
  function fitPanel() {
    const view = panel.closest('.content') || panel.parentElement;
    panel.style.height = `${panelHeight({
      viewport: document.documentElement.clientHeight || window.innerHeight,
      top: panel.getBoundingClientRect().top,
      paddingBottom: view ? parseFloat(window.getComputedStyle(view).paddingBottom) || 0 : 0
    })}px`;
  }
  fitPanel();
  window.addEventListener('resize', fitPanel);

  let generation = 0;
  function dropChart() {
    dropChartFrom(canvas);
  }

  async function showSelected() {
    const mine = ++generation;
    clear(statusHost);
    clear(legendHost);
    dropChart();
    clear(canvas);
    const key = select.value;
    const meta = symbols.find((entry) => entry.key === key) || {};
    if (meta.status === 'unavailable') {
      statusHost.append(noteBox('Unavailable', text(meta.reason, 'not available')));
      return;
    }
    let artifact;
    try {
      artifact = await loadArtifact(id, key);
    } catch (error) {
      statusHost.append(noteBox('Unavailable', reasonOf(error)));
      return;
    }
    if (mine !== generation) return;

    const status = text(artifact.status, 'unknown');
    statusHost.append(noteBox(
      `Status: ${status}`,
      truncationSummary(artifact.truncations)));
    let built;
    try {
      built = buildChart(canvas, artifact, { fill: true, legend: legendHost });
    } catch (error) {
      built = { ok: false, dropped: 0 };
      statusHost.append(noteBox('Could not render chart', reasonOf(error)));
    }
    if (built.ok && built.dropped > 0) {
      statusHost.append(noteBox(
        'Client plot limit',
        `dropped ${built.dropped} rows; kept the newest rows that fit ${MaxPlotPoints} points.`));
    }
    if (!built.ok) {
      statusHost.append(noteBox('No plottable bars', 'The artifact has no usable OHLC rows.'));
    }
  }

  fitButton.addEventListener('click', () => {
    if (typeof canvas._wlFitToContent === 'function') canvas._wlFitToContent();
  });
  select.addEventListener('change', () => {
    showSelected().catch((error) => {
      statusHost.append(noteBox('Unavailable', reasonOf(error)));
    });
  });
  await showSelected();
  return {
    destroy() {
      generation += 1;
      window.removeEventListener('resize', fitPanel);
      panel.classList.remove('chart-fill');
      panel.style.height = '';
      dropChart();
      clear(panel);
    }
  };
}

/** @deprecated Prefer mountCharts; kept so older imports keep resolving during the switch. */
export async function renderChart(panel, doc, id) {
  return mountCharts(panel, { id: id || (doc && doc.run && (doc.run.id || doc.run.Id)) || '' });
}
