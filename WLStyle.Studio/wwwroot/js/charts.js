import { field, utcSeconds } from './format.js';

function library() {
  return window.LightweightCharts || null;
}

export function chartAvailable() { return Boolean(library()); }

function ordered(data) {
  const seen = new Set();
  return data
    .filter((point) => point !== null && point !== undefined)
    .map((point) => ({ ...point, time: typeof point.time === 'number'
      ? point.time
      : utcSeconds(field(point, 'timeUtc', 'TimeUtc')) }))
    .filter((point) => Number.isFinite(point.time) && !seen.has(point.time) && seen.add(point.time))
    .sort((a, b) => a.time - b.time);
}

/**
 * Draws one line series and hands back the pieces a caller needs to link it to something else (the
 * chart, its series, the plotted points). `onPick` receives the time of a clicked point, which is
 * how a click on the equity curve becomes a trade.
 *
 * @returns {{chart: object, series: object, points: object[]}|null} null when it cannot be drawn
 */
export function lineChart(container, points, { color = '#64b5f6', title = '', onPick = null } = {}) {
  const lib = library();
  if (!lib || !points.length) return null;
  const chart = lib.createChart(container, {
    width: Math.max(320, container.clientWidth || 640),
    height: 260,
    layout: { background: { color: '#1c2229' }, textColor: '#9aa8b6' },
    grid: { vertLines: { color: '#33404e' }, horzLines: { color: '#33404e' } },
    timeScale: { timeVisible: true, secondsVisible: false },
    rightPriceScale: { borderColor: '#33404e' }
  });
  const series = chart.addSeries(lib.LineSeries, { color, lineWidth: 2, title });
  series.setData(points);
  chart.timeScale().fitContent();
  // A fitted curve stays fitted when its box changes width: the library keeps its bar spacing across
  // a resize, so a curve that is narrowed (a panel opening beside it) would drop its oldest points
  // off the left edge instead of showing the same range. A real pan or zoom of the user ends that,
  // the same rule the Charts tab follows; a plain click must not, or picking a trade off the curve
  // would leave it un-fitted for good.
  let fitActive = true;
  let pressed = false;
  let press = null;
  // A click a pixel off its target is still a click: the curve only stops fitting once the pointer has
  // travelled far enough to be a pan. The pick below runs on click, not on this gesture.
  const PanPixels = 4;
  const stopFitting = () => { fitActive = false; };
  const inputOptions = { passive: true };
  if (typeof container.addEventListener === 'function') {
    container.addEventListener('wheel', stopFitting, inputOptions);
    container.addEventListener('touchstart', stopFitting, inputOptions);
    container.addEventListener('pointerdown', (event) => {
      pressed = true;
      press = event && Number.isFinite(event.clientX) && Number.isFinite(event.clientY)
        ? { x: event.clientX, y: event.clientY }
        : null;
    }, inputOptions);
    container.addEventListener('pointermove', (event) => {
      if (!pressed || !press) return;
      if (!event || !Number.isFinite(event.clientX) || !Number.isFinite(event.clientY)) return;
      if (Math.hypot(event.clientX - press.x, event.clientY - press.y) >= PanPixels) stopFitting();
    }, inputOptions);
    container.addEventListener('pointerup', () => { pressed = false; press = null; }, inputOptions);
    container.addEventListener('pointercancel', () => { pressed = false; press = null; }, inputOptions);
  }
  const observer = new ResizeObserver(() => {
    chart.applyOptions({ width: Math.max(320, container.clientWidth || 640) });
    if (fitActive) chart.timeScale().fitContent();
  });
  observer.observe(container);
  container._wlResizeObserver = observer;
  if (typeof onPick === 'function' && typeof chart.subscribeClick === 'function') {
    chart.subscribeClick((param) => {
      if (param && Number.isFinite(param.time)) onPick(param.time);
    });
  }
  return { chart, series, points };
}

export function candlestickChart(container, bars) {
  const lib = library();
  if (!lib || !bars.length) return false;
  const chart = lib.createChart(container, {
    width: Math.max(320, container.clientWidth || 640),
    height: 300,
    layout: { background: { color: '#1c2229' }, textColor: '#9aa8b6' },
    grid: { vertLines: { color: '#33404e' }, horzLines: { color: '#33404e' } },
    timeScale: { timeVisible: true, secondsVisible: false }
  });
  const series = chart.addSeries(lib.CandlestickSeries);
  series.setData(bars.map((bar) => ({
    time: bar.time,
    open: Number(bar.open),
    high: Number(bar.high),
    low: Number(bar.low),
    close: Number(bar.close)
  })));
  chart.timeScale().fitContent();
  const observer = new ResizeObserver(() => {
    chart.applyOptions({ width: Math.max(320, container.clientWidth || 640) });
  });
  observer.observe(container);
  container._wlResizeObserver = observer;
  return true;
}

export function equityPoints(curve) {
  return ordered((curve || []).map((point) => ({
    timeUtc: field(point, 'timeUtc', 'TimeUtc'),
    value: Number(field(point, 'equity', 'Equity'))
  })));
}

export function drawdownPoints(curve) {
  return ordered((curve || [])
    .filter((point) => field(point, 'drawdownPercent', 'DrawdownPercent') !== null
      && field(point, 'drawdownPercent', 'DrawdownPercent') !== undefined)
    .map((point) => ({
      timeUtc: field(point, 'timeUtc', 'TimeUtc'),
      value: Number(field(point, 'drawdownPercent', 'DrawdownPercent'))
    })));
}

export function priceBars(bars, symbol) {
  return ordered((bars || [])
    .filter((bar) => !symbol || field(bar, 'symbol', 'Symbol') === symbol)
    .map((bar) => ({
      timeUtc: field(bar, 'timeUtc', 'TimeUtc'),
      open: field(bar, 'open', 'Open'),
      high: field(bar, 'high', 'High'),
      low: field(bar, 'low', 'Low'),
      close: field(bar, 'close', 'Close')
    })));
}
