// Crosshair readout for the per-symbol Studio chart: the pure model plus a DOM renderer.
//
// The model is a plain lookup keyed by chart time, so the node unit test can check every number
// without a browser. The renderer only ever creates text nodes and elements: no markup string built
// from artifact data reaches the DOM, and series colours come from fixed classes, not inline styles.

/** Indicator families that live on the price axis, so their values print like prices. */
const PriceFamilies = new Set(['SMA', 'EMA', 'BB']);

/** Colours the chart assigns to overlay/oscillator series, in order. Mirrors the chart palette. */
export const ReadoutColors = ['#64b5f6', '#e6c07b', '#c678dd', '#56b6c2', '#d19a66', '#98c379'];

const Dash = '—';

function finite(value) {
  return typeof value === 'number' && Number.isFinite(value);
}

/**
 * Exchange time for one bar. The artifact carries the bar's local time and the exchange zone, so the
 * label is the exchange clock, not the browser's clock.
 *
 * @param {string} timeLocal ISO local timestamp with offset, e.g. `2013-10-07T09:31:00-04:00`
 * @param {string} [timeZone] IANA zone from the artifact, e.g. `America/New_York`
 */
export function formatTimeLabel(timeLocal, timeZone) {
  if (!timeLocal || typeof timeLocal !== 'string') return Dash;
  const fallback = timeLocal.replace('T', ' ').slice(0, 16);
  if (!timeZone) return fallback;
  const millis = Date.parse(timeLocal);
  if (!Number.isFinite(millis)) return fallback;
  try {
    return new Intl.DateTimeFormat('en-CA', {
      timeZone,
      year: 'numeric',
      month: '2-digit',
      day: '2-digit',
      hour: '2-digit',
      minute: '2-digit',
      hour12: false
    }).format(new Date(millis)).replace(',', '');
  } catch {
    return fallback;
  }
}

/** Prices read like the price axis: two decimals, grouped. */
export function formatPrice(value) {
  if (!finite(value)) return Dash;
  return new Intl.NumberFormat('en-US', {
    minimumFractionDigits: 2,
    maximumFractionDigits: 2
  }).format(value);
}

/**
 * Oscillator values keep the digits their magnitude needs and no more, so an RSI reads 42.50 while a
 * MACD reads -0.0041 instead of a wall of trailing digits.
 */
export function formatOscillator(value) {
  if (!finite(value)) return Dash;
  const magnitude = Math.abs(value);
  const digits = magnitude >= 1 ? 3 : (magnitude >= 0.01 ? 4 : 5);
  return new Intl.NumberFormat('en-US', {
    minimumFractionDigits: 2,
    maximumFractionDigits: digits
  }).format(value);
}

export function formatVolume(value) {
  if (!finite(value)) return Dash;
  return new Intl.NumberFormat('en-US', { maximumFractionDigits: 0 }).format(value);
}

/** Signed percentage with a fixed two decimals; `null` means there is no earlier bar to compare. */
export function formatPercent(value) {
  if (!finite(value)) return Dash;
  const sign = value > 0 ? '+' : '';
  return `${sign}${new Intl.NumberFormat('en-US', {
    minimumFractionDigits: 2,
    maximumFractionDigits: 2
  }).format(value)}%`;
}

/**
 * Builds the readout lookup from the plotted rows.
 *
 * @param {{bars: {time: number, timeLocal?: string, open: number, high: number, low: number,
 *           close: number, volume?: number}[],
 *          series: {title: string, familyName?: string, points: {time: number, value: number}[]}[],
 *          timeZone?: string}} input
 * @returns {{times: number[], frames: Map<number, object>, timeZone: string}}
 */
export function buildReadout({ bars, series, timeZone = '' } = {}) {
  const rows = Array.isArray(bars) ? [...bars].sort((a, b) => a.time - b.time) : [];
  const listed = Array.isArray(series) ? series : [];
  const seriesAt = listed.map((entry, index) => ({
    title: String(entry.title ?? ''),
    family: String(entry.familyName ?? ''),
    priceFamily: PriceFamilies.has(String(entry.familyName ?? '').toUpperCase()),
    colorIndex: index % ReadoutColors.length,
    values: new Map((Array.isArray(entry.points) ? entry.points : [])
      .map((point) => [point.time, point.value]))
  }));

  const frames = new Map();
  const times = [];
  let previousClose = null;
  for (const bar of rows) {
    if (!finite(bar.time)) continue;
    const indicators = seriesAt.map((entry) => ({
      title: entry.title,
      family: entry.family,
      priceFamily: entry.priceFamily,
      colorIndex: entry.colorIndex,
      value: entry.values.has(bar.time) ? entry.values.get(bar.time) : null
    }));
    frames.set(bar.time, {
      time: bar.time,
      timeLabel: formatTimeLabel(bar.timeLocal, timeZone),
      open: bar.open,
      high: bar.high,
      low: bar.low,
      close: bar.close,
      volume: finite(bar.volume) ? bar.volume : null,
      changePercent: previousClose && previousClose !== 0
        ? ((bar.close - previousClose) / previousClose) * 100
        : null,
      indicators
    });
    times.push(bar.time);
    previousClose = bar.close;
  }
  return { times, frames, timeZone };
}

/**
 * The frame to show for a cursor time: the exact bar, else the most recent bar before it, else the
 * first bar. `null` (no cursor) gives the last bar, which is what the legend shows at rest.
 */
export function frameAt(source, time) {
  if (!source || source.times.length === 0) return null;
  if (!finite(time)) return source.frames.get(source.times[source.times.length - 1]);
  if (source.frames.has(time)) return source.frames.get(time);
  let candidate = null;
  for (const candidateTime of source.times) {
    if (candidateTime > time) break;
    candidate = candidateTime;
  }
  return source.frames.get(candidate ?? source.times[0]);
}

/**
 * Renders the legend into `host` and keeps it pointing at the bar under the cursor.
 * @param {HTMLElement} host empty element owned by the caller
 * @param {object} source result of {@link buildReadout}
 * @returns {{update: (time: number|null) => void, destroy: () => void, element: HTMLElement}}
 */
export function createReadout(host, source) {
  const element = host.ownerDocument.createElement('div');
  element.className = 'chart-readout';
  element.setAttribute('role', 'status');
  element.setAttribute('aria-live', 'off');

  const timeLabel = host.ownerDocument.createElement('span');
  timeLabel.className = 'readout-time';
  const ohlc = host.ownerDocument.createElement('span');
  ohlc.className = 'readout-item readout-ohlc';
  const change = host.ownerDocument.createElement('span');
  change.className = 'readout-item readout-change';
  const volume = host.ownerDocument.createElement('span');
  volume.className = 'readout-item readout-volume';
  element.append(timeLabel, ohlc, change, volume);

  const indicatorHost = host.ownerDocument.createElement('span');
  indicatorHost.className = 'readout-indicators';
  element.append(indicatorHost);
  host.append(element);

  function update(time) {
    const frame = frameAt(source, time);
    if (!frame) {
      element.hidden = true;
      return;
    }
    element.hidden = false;
    timeLabel.textContent = frame.timeLabel;
    ohlc.textContent = `O ${formatPrice(frame.open)}  H ${formatPrice(frame.high)}  `
      + `L ${formatPrice(frame.low)}  C ${formatPrice(frame.close)}`;
    change.textContent = formatPercent(frame.changePercent);
    change.classList.toggle('readout-up', finite(frame.changePercent) && frame.changePercent > 0);
    change.classList.toggle('readout-down', finite(frame.changePercent) && frame.changePercent < 0);
    volume.textContent = `Vol ${formatVolume(frame.volume)}`;
    indicatorHost.replaceChildren();
    for (const indicator of frame.indicators) {
      const item = host.ownerDocument.createElement('span');
      item.className = `readout-indicator readout-c${indicator.colorIndex}`;
      const name = host.ownerDocument.createElement('span');
      name.className = 'readout-series';
      name.textContent = indicator.title;
      const shown = indicator.priceFamily
        ? formatPrice(indicator.value) : formatOscillator(indicator.value);
      item.append(name, host.ownerDocument.createTextNode(` ${shown}`));
      indicatorHost.append(item);
    }
  }

  update(null);
  return {
    update,
    destroy() {
      host.replaceChildren();
    },
    element
  };
}
