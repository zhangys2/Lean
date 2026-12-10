// Per-symbol Studio chart tab. Fetches P5-F artifacts from /api/results/{id}/charts.
// textContent only; parseFloat for plotting; no eval/innerHTML.

import { clear, section, unavailable } from '../ui.js';
import { chartAvailable } from '../charts.js';
import { ApiError } from '../api.js';
import { loadChartArtifact, loadChartList } from '../chart-data.js';
import { DefaultChartHeight, panePlan, scaleMarginsFor } from './chart-panes.js';
import { ReadoutColors, buildReadout, createReadout } from './chart-readout.js';
import { exchangeTimeOptions } from './chart-timezone.js';
import {
  barTimeForFill,
  chartEntryForSymbol,
  frameWindow,
  MarkerClickPixels,
  markerHitDistance
} from './chart-link.js';
import { selection } from '../selection.js';
import { loadTrades } from '../trade-data.js';
import { isCurrentResult, resultGeneration } from '../result-generation.js';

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

/** Colour of the selected trade's markers and connector; distinct from every series colour. */
const EmphasisColor = '#f5c451';

/** Dashed line style index of the chart library. */
const LineStyleDashed = 2;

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

/** Half the arrow the library paints for size 1: (max(1,12) - 1) / 2, as its hit test uses. */
const ArrowHitPixels = 5.5;

/** The vendored library's marker size: clamp(barSpacing, 12, 30), evened. */
function evenClamp(barSpacing) {
  const rounded = Math.ceil(Math.min(Math.max(barSpacing, 12), 30));
  return rounded % 2 === 0 ? rounded : rounded - 1;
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
  container._wlShowTrade = null;
  container._wlFrameTrade = null;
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
export function buildChart(container, artifact, { fill = false, legend = null, onPickTrade = null } = {}) {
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
  // The plotted bar times, ascending: the reference for framing a trade and for marker clicks.
  const barTimes = candleData.map((bar) => bar.time);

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
    const fillSeconds = parseUtcSeconds(marker.timeUtc);
    if (!Number.isFinite(fillSeconds)) continue;
    // The glyph is drawn on a plotted bar, which is the bucket for a downsampled capture and the
    // fill's own bar when the capture is at native resolution. The fill's own second travels with the
    // shape, because that — not the bucket — is what names the trade endpoint a click landed on.
    const time = barTimeForFill(barTimes, fillSeconds);
    const quantity = decimal(marker.quantity);
    const side = text(marker.side).toLowerCase();
    const buy = side === 'buy' || quantity > 0;
    markerShapes.push({
      time,
      fillSeconds,
      // The side travels with the shape: a click on it is a click on this fill, and the selection
      // has to know whether it landed on an entry or an exit to answer the trade it belongs to.
      side: buy ? 'buy' : 'sell',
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
  markerShapes.sort((a, b) => a.time - b.time || a.fillSeconds - b.fillSeconds);
  let markerHandle = null;
  if (markerShapes.length > 0) {
    // v5 moved trade markers off the series API into an opt-in plugin primitive. The handle is kept
    // so the selected trade can be emphasised without rebuilding the whole chart.
    markerHandle = lib.createSeriesMarkers(candles, markerShapes);
  }

  // The selected trade is drawn as one continuous annotation: emphasised end markers plus a dashed
  // connector between the two fills, so entry and exit read as a single position. The connector is
  // created on first use, so a chart with no selected trade carries no empty series.
  let connector = null;
  function connectorSeries() {
    if (!connector) {
      connector = chart.addSeries(lib.LineSeries, {
        color: EmphasisColor,
        lineWidth: 2,
        lineStyle: LineStyleDashed,
        priceLineVisible: false,
        lastValueVisible: false,
        crosshairMarkerVisible: false,
        pointMarkersVisible: false
      }, paneIndexOf.get('price'));
    }
    return connector;
  }
  /** Nearest fill of the requested side, so a same-second buy and sell are told apart. */
  function nearestFillIndex(seconds, side) {
    if (!Number.isFinite(seconds)) return -1;
    let best = -1;
    let bestDistance = Infinity;
    for (let index = 0; index < markerShapes.length; index += 1) {
      const shape = markerShapes[index];
      if (!Number.isFinite(shape.fillSeconds)) continue;
      // A side is required: a buy is never the exit of a long, so an artifact with no sell marker
      // leaves the exit unlabelled instead of relabelling a buy.
      if (side && shape.side !== side) continue;
      const distance = Math.abs(shape.fillSeconds - seconds);
      const tieWins = distance === bestDistance && side && shape.side === side
        && best >= 0 && markerShapes[best].side !== side;
      if (distance < bestDistance || tieWins) {
        bestDistance = distance;
        best = index;
      }
    }
    return best;
  }

  /** Shows the selected trade on this chart, or clears the emphasis. */
  function showTrade(trade) {
    if (!trade) {
      if (markerHandle) markerHandle.setMarkers(markerShapes);
      if (connector) connector.setData([]);
      return null;
    }
    // The side is part of the match: a same-bar round trip puts a buy and a sell on one time, and
    // the buy is the entry, the sell the exit. Time alone would restyle both as Entry.
    const entrySide = /short/i.test(String(trade.direction || '')) ? 'sell' : 'buy';
    const exitSide = entrySide === 'buy' ? 'sell' : 'buy';
    const entryAt = nearestFillIndex(trade.entrySeconds, entrySide);
    const exitAt = nearestFillIndex(trade.exitSeconds, exitSide);
    const entryTime = entryAt >= 0 ? markerShapes[entryAt].time : null;
    const exitTime = exitAt >= 0 ? markerShapes[exitAt].time : null;
    if (markerHandle) {
      // Only the one shape each endpoint chose: a bar can hold several fills of the same side, and
      // matching by time and side alone would relabel all of them.
      markerHandle.setMarkers(markerShapes.map((shape, index) => {
        if (index === entryAt) {
          return { ...shape, color: EmphasisColor, shape: 'circle', size: 2, text: 'Entry' };
        }
        if (index === exitAt) {
          return { ...shape, color: EmphasisColor, shape: 'circle', size: 2, text: 'Exit' };
        }
        return shape;
      }));
    }
    // A trade whose two fills share one bar has no span to draw a line across.
    if (entryTime !== null && exitTime !== null && entryTime !== exitTime
        && Number.isFinite(trade.entryPrice) && Number.isFinite(trade.exitPrice)) {
      connectorSeries().setData([
        { time: entryTime, value: trade.entryPrice },
        { time: exitTime, value: trade.exitPrice }
      ]);
    } else if (connector) {
      connector.setData([]);
    }
    return entryTime;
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
      if (dropped || !fitActive) return;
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
  container._wlCandles = candles;
  container._wlPanePlan = plan;
  container._wlReadout = readout;
  container._wlInputAbort = inputAbort;
  container._wlDispose = () => { dropped = true; };
  // The Fit button refits and puts the chart back into the fitted state.
  container._wlFitToContent = () => {
    fitActive = true;
    applyFit();
  };
  // A selection frames its own window, so it also takes the chart out of the fitted state: a fit
  // landing on the next frame would otherwise throw the trade back out of view.
  container._wlShowTrade = (trade, { frame = true } = {}) => {
    showTrade(trade);
    if (!trade || !frame) return null;
    return container._wlFrameTrade(trade.entrySeconds, trade.exitSeconds);
  };
  // Framing takes the chart out of the fitted state, so a fit landing on the next frame cannot throw
  // the trade back out of view.
  container._wlFrameTrade = (from, to) => {
    const view = frameWindow(barTimes, from, to);
    if (!view) return null;
    fitActive = false;
    chart.timeScale().setVisibleRange(view);
    return view;
  };
  // A click on the canvas picks the trade whose entry or exit marker lies nearest under the pointer:
  // the library hands over the clicked time, and the marker is confirmed against the glyph's own
  // rendered position in both directions, so a click on empty price action — above, below or beside
  // the marker — selects nothing. The bar a marker hangs from gives its y: a buy marker is anchored
  // on the bar's low, a sell marker on its high, in the price pane, which is the top pane, so a
  // pane-local coordinate is also the canvas coordinate.
  const barEdges = new Map(candleData.map((bar) => [bar.time, bar]));
  if (typeof chart.subscribeClick === 'function') {
    chart.subscribeClick((param) => {
      if (!param || typeof onPickTrade !== 'function') return;
      const click = param.point && Number.isFinite(param.point.x) && Number.isFinite(param.point.y)
        ? { x: param.point.x, y: param.point.y }
        : null;
      if (!click) return;
      const scale = chart.timeScale();
      // The vendored library ignores extra marker fields: same-bar markers share the bar's x and
      // stack vertically (its Or.AM/Lr layout). Hit-test exactly those painted positions.
      const barSpacing = Number(scale.options && scale.options().barSpacing) || 6;
      const glyphSize = evenClamp(barSpacing);
      const stackStep = Math.max(glyphSize * 0.1, 3);
      const half = glyphSize / 2;
      let stackAbove = stackStep;
      let stackBelow = stackStep;
      let stackedTime = NaN;
      let best = null;
      let bestDistance = MarkerClickPixels;
      let bestOrdinal = 0;
      const ordinals = new Map();
      for (const marker of markerShapes) {
        const ordinalKey = `${marker.fillSeconds}|${marker.side}`;
        const ordinal = ordinals.get(ordinalKey) || 0;
        ordinals.set(ordinalKey, ordinal + 1);
        if (marker.time !== stackedTime) {
          stackAbove = stackStep;
          stackBelow = stackStep;
          stackedTime = marker.time;
        }
        const bar = barEdges.get(marker.time);
        if (!bar) continue;
        const markerX = typeof scale.timeToCoordinate === 'function'
          ? scale.timeToCoordinate(marker.time)
          : null;
        const anchorPrice = marker.position === 'belowBar' ? bar.low : bar.high;
        const anchorY = Number.isFinite(anchorPrice) && typeof candles.priceToCoordinate === 'function'
          ? candles.priceToCoordinate(anchorPrice)
          : null;
        const below = marker.position === 'belowBar';
        const offset = below ? stackBelow : stackAbove;
        const centreY = Number.isFinite(anchorY) ? anchorY + (below ? 1 : -1) * (half + offset) : null;
        const distance = markerHitDistance(click, {
          x: markerX,
          anchorY: centreY,
          // The painted arrow extends from the centre toward the bar: up for a buy, down for a sell.
          belowBar: !below
        }, ArrowHitPixels);
        // An exact tie goes to the earlier fill, never to array order.
        if (distance < bestDistance
            || (distance === bestDistance && best && marker.fillSeconds < best.fillSeconds)) {
          bestDistance = distance;
          best = marker;
          bestOrdinal = ordinal;
        }
        const advance = (marker.text ? 1.2 * 12 : 0) + glyphSize + stackStep;
        if (below) stackBelow += advance;
        else stackAbove += advance;
      }
      if (!best) return;
      // The fill's own second and its ordinal among same-second, same-side fills, not the plotted
      // bucket: the store resolves the trade endpoint the producer recorded.
      onPickTrade(best.fillSeconds, best, bestOrdinal);
    });
  }
  return {
    ok: true,
    dropped: droppedBars + droppedMarkers + droppedPoints,
    droppedBars,
    droppedMarkers,
    droppedPoints
  };
}

// Both the tab and the inspector need the same captured artifact, so the read is shared.
async function loadList(id) {
  return loadChartList(id);
}

async function loadArtifact(id, key) {
  return loadChartArtifact(id, key);
}

/**
 * Mount the Charts tab for a selected result. Mirrors the Optimizer sub-tab lifecycle.
 * @returns {{ destroy(): void }}
 */
export async function mountCharts(panel, { id } = {}) {
  // Every read below belongs to this result. If the reader switches result while one is in flight,
  // the answer describes a run nobody is looking at and is dropped rather than published.
  const atMount = resultGeneration();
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
    if (!isCurrentResult(atMount, id)) return { destroy() { clear(panel); } };
    card.append(unavailable('Charts', reasonOf(error)));
    return { destroy() { clear(panel); } };
  }
  if (!isCurrentResult(atMount, id)) return { destroy() { clear(panel); } };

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

  // Trade navigation belongs next to the symbol it acts on: the same store drives the Trades tab,
  // the equity link, the inspector and the keyboard, so a step here moves all of them together.
  const tradeNav = document.createElement('div');
  tradeNav.className = 'chart-trade-nav';
  const previousButton = document.createElement('button');
  previousButton.type = 'button';
  previousButton.className = 'chart-trade-step';
  previousButton.textContent = '◀';
  previousButton.title = 'Previous trade (Left arrow)';
  previousButton.setAttribute('aria-label', 'Previous trade');
  const nextButton = document.createElement('button');
  nextButton.type = 'button';
  nextButton.className = 'chart-trade-step';
  nextButton.textContent = '▶';
  nextButton.title = 'Next trade (Right arrow)';
  nextButton.setAttribute('aria-label', 'Next trade');
  const clearButton = document.createElement('button');
  clearButton.type = 'button';
  clearButton.className = 'chart-trade-step';
  clearButton.textContent = '✕';
  clearButton.title = 'Clear the trade selection (Escape)';
  clearButton.setAttribute('aria-label', 'Clear trade selection');
  const tradeChip = document.createElement('span');
  tradeChip.className = 'chart-trade-chip';
  tradeChip.setAttribute('role', 'status');
  tradeNav.append(previousButton, nextButton, tradeChip, clearButton);
  previousButton.addEventListener('click', () => selection.previous());
  nextButton.addEventListener('click', () => selection.next());
  clearButton.addEventListener('click', () => selection.clear());

  const statusHost = document.createElement('div');
  statusHost.className = 'chart-status-host';
  // Notes about the selection that are not about the chart itself, such as a trade whose symbol this
  // run never captured.
  const tradeNotes = document.createElement('div');
  tradeNotes.className = 'chart-trade-notes';
  toolbar.append(picker, fitButton, tradeNav, statusHost);
  card.append(toolbar, tradeNotes);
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

  // The trade list is what previous/next, the marker click and the equity link resolve through, so
  // the tab asks for it even when the Trades tab was never opened. A run without trade rows still
  // charts; only the linking is unavailable.
  loadTrades(id).then((trades) => {
    if (!isCurrentResult(atMount, id)) return;
    selection.setTrades(trades);
  }).catch(() => {});

  /** Names the selected trade in one glance; the tooltip carries its exact UTC span. */
  function describe(snapshot) {
    if (!snapshot) return 'No trade selected';
    const trade = snapshot.trade;
    return `Trade ${snapshot.index + 1}/${snapshot.count} · ${trade.symbol}`;
  }

  /**
   * Points the whole tab at one selection: the nav buttons, the chip, the emphasised markers and the
   * framed range. A trade in a symbol this run did not capture is stated, never guessed at.
   */
  function applySelection(snapshot) {
    previousButton.disabled = !snapshot || snapshot.index <= 0;
    nextButton.disabled = !snapshot || snapshot.index >= snapshot.count - 1;
    clearButton.disabled = !snapshot;
    tradeChip.textContent = describe(snapshot);
    tradeChip.title = snapshot
      ? `${snapshot.trade.entryTimeUtc} → ${snapshot.trade.exitTimeUtc}`
      : 'Select a trade on the Trades tab, or click a marker on the chart';
    clear(tradeNotes);
    if (!snapshot) {
      if (typeof canvas._wlShowTrade === 'function') canvas._wlShowTrade(null);
      return;
    }
    const entry = chartEntryForSymbol(snapshot.trade.symbol, symbols);
    if (!entry) {
      const captured = symbols.map((item) => text(item.symbol || item.key)).join(', ');
      tradeNotes.append(noteBox(
        'Trade symbol was not captured',
        `${snapshot.trade.symbol} has no captured chart in this run, so this trade cannot be drawn.`
        + ` Captured: ${captured || 'none'}.`));
      if (typeof canvas._wlShowTrade === 'function') canvas._wlShowTrade(null);
      return;
    }
    if (entry.key !== select.value) {
      select.value = entry.key;
      showSelected().catch(() => {});
      return;
    }
    if (typeof canvas._wlShowTrade === 'function') canvas._wlShowTrade(snapshot.trade);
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
    if (mine !== generation || !isCurrentResult(atMount, id)) return;

    const status = text(artifact.status, 'unknown');
    statusHost.append(noteBox(
      `Status: ${status}`,
      truncationSummary(artifact.truncations)));
    let built;
    try {
      built = buildChart(canvas, artifact, {
        fill: true,
        legend: legendHost,
        // A click resolves to the fill under the pointer, inside this chart's own symbol: the marker's
        // time and side say which trade's entry or exit it is (an earlier trade still open covers the
        // later entry's time, so the time alone would tie), and the symbol keeps another instrument's
        // overlapping trade out of it.
        onPickTrade: (seconds, marker, occurrence) => selection.selectFill(
          { seconds, side: marker && marker.side, occurrence },
          (trade) => chartEntryForSymbol(trade.symbol, [{ ...meta, key }]) !== null)
      });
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
    // A rebuilt chart renders the current selection again: the trade is only drawn on its own
    // symbol, which is also the symbol this chart was built from.
    const snapshot = selection.get();
    if (built.ok && snapshot && typeof canvas._wlShowTrade === 'function') {
      const entry = chartEntryForSymbol(snapshot.trade.symbol, symbols);
      if (entry && entry.key === key) canvas._wlShowTrade(snapshot.trade);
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
  // Open on the symbol the selection names, so arriving from a Trades row shows that trade at once.
  const opening = selection.get();
  const openingEntry = opening ? chartEntryForSymbol(opening.trade.symbol, symbols) : null;
  if (openingEntry) select.value = openingEntry.key;
  await showSelected();
  applySelection(selection.get());
  const unsubscribe = selection.subscribe((snapshot) => applySelection(snapshot));
  return {
    destroy() {
      generation += 1;
      unsubscribe();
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
