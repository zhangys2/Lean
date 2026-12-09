// Per-symbol Studio chart tab. Fetches P5-F artifacts from /api/results/{id}/charts.
// textContent only; parseFloat for plotting; no eval/innerHTML.

import { clear, section, unavailable } from '../ui.js';
import { chartAvailable } from '../charts.js';
import { ApiError, getChart, listCharts } from '../api.js';
import { oscillatorLayout } from './chart-layout.js';

/** Cap plotted points so a large truncated artifact cannot freeze the tab. */
export const MaxPlotPoints = 8000;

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
export function buildChart(container, artifact) {
  const lib = window.LightweightCharts;
  if (!lib) return { ok: false, dropped: 0 };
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
  const layout = oscillatorLayout(oscillatorFamilies, volumeData.length > 0);
  // The pure layout is the single source of truth for this pane's height; the inline
  // style wins over the generic .chart CSS height used by the other Studio charts.
  container.style.height = `${layout.height}px`;

  const chart = lib.createChart(container, {
    width: Math.max(320, container.clientWidth || 640),
    height: layout.height,
    layout: { background: { color: '#1c2229' }, textColor: '#9aa8b6' },
    grid: { vertLines: { color: '#33404e' }, horzLines: { color: '#33404e' } },
    timeScale: { timeVisible: true, secondsVisible: false },
    rightPriceScale: { borderColor: '#33404e' }
  });
  const candles = chart.addSeries(lib.CandlestickSeries, {
    upColor: '#7fd1a2', downColor: '#ef8a8a', borderVisible: false, wickUpColor: '#7fd1a2', wickDownColor: '#ef8a8a'
  });
  candles.setData(candleData);

  if (volumeData.length > 0) {
    const volumes = chart.addSeries(lib.HistogramSeries, {
      priceFormat: { type: 'volume' },
      priceScaleId: 'volume',
      color: '#64b5f6'
    });
    // Margins only stick once a series with this scale id exists, so apply them through the series.
    volumes.priceScale().applyOptions({
      scaleMargins: { top: layout.volume.top, bottom: layout.volume.bottom }
    });
    volumes.setData(volumeData);
  }

  // Candles keep the upper band; each present oscillator family owns one band below it.
  chart.priceScale('right').applyOptions({
    scaleMargins: { top: layout.candle.top, bottom: layout.candle.bottom }
  });
  const overlayColors = ['#64b5f6', '#e6c07b', '#c678dd', '#56b6c2', '#d19a66', '#98c379'];
  let colorIndex = 0;
  const bandsPlaced = new Set();
  for (const planned of plannedSeries) {
    const band = layout.bands.find((entry) => entry.family === planned.familyName);
    const priceScaleId = band ? band.scaleId : undefined;
    const line = chart.addSeries(lib.LineSeries, {
      color: overlayColors[colorIndex % overlayColors.length],
      lineWidth: 2,
      title: planned.title,
      priceScaleId
    });
    colorIndex += 1;
    if (band && !bandsPlaced.has(band.scaleId)) {
      // The scale exists only now that its first series does; margins set earlier are lost.
      line.priceScale().applyOptions({ scaleMargins: { top: band.top, bottom: band.bottom } });
      bandsPlaced.add(band.scaleId);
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

  chart.timeScale().fitContent();
  const observer = new ResizeObserver(() => {
    chart.applyOptions({ width: Math.max(320, container.clientWidth || 640) });
  });
  observer.observe(container);
  container._wlResizeObserver = observer;
  container._wlChart = chart;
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
  card.append(picker);
  if (list.reason) {
    card.append(noteBox('Charts', text(list.reason)));
  }

  const statusHost = document.createElement('div');
  statusHost.className = 'chart-status-host';
  const canvas = document.createElement('div');
  canvas.className = 'chart';
  card.append(statusHost, canvas);

  let generation = 0;
  function dropChart() {
    dropChartFrom(canvas);
  }

  async function showSelected() {
    const mine = ++generation;
    clear(statusHost);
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
      built = buildChart(canvas, artifact);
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

  select.addEventListener('change', () => {
    showSelected().catch((error) => {
      statusHost.append(noteBox('Unavailable', reasonOf(error)));
    });
  });
  await showSelected();
  return {
    destroy() {
      generation += 1;
      dropChart();
      clear(panel);
    }
  };
}

/** @deprecated Prefer mountCharts; kept so older imports keep resolving during the switch. */
export async function renderChart(panel, doc, id) {
  return mountCharts(panel, { id: id || (doc && doc.run && (doc.run.id || doc.run.Id)) || '' });
}
