// Pure helpers that connect a selected closed trade to one captured chart artifact: which captured
// chart belongs to the trade's symbol, which plotted bars frame the trade, and which plotted marker
// a click landed on. Kept out of chart.js so the node test can check the rules without a browser.

/**
 * Chart file stems and trade symbols differ only in punctuation: the capture writes the Lean symbol
 * id into a file name by replacing every character outside `[A-Za-z0-9.-]` with an underscore.
 */
export function symbolStem(value) {
  const text = value === null || value === undefined ? '' : String(value);
  return text.replace(/[^A-Za-z0-9.-]/g, '_');
}

/**
 * The chart list entry captured for a trade's symbol, or null when this run captured no chart for
 * it. Trades carry the producer's symbol id (`SPY R735QTJ8XC9X`), which is also the artifact's
 * `symbolId`; the file stem spells the same id with an underscore instead of the space.
 *
 * @param {string} symbol trade symbol, as the trade document spells it
 * @param {{key: string, symbol?: string, symbolId?: string}[]} entries `/charts` list entries
 * @returns {object|null} the matching entry
 */
export function chartEntryForSymbol(symbol, entries) {
  const wanted = symbol === null || symbol === undefined ? '' : String(symbol).trim();
  if (!wanted || !Array.isArray(entries) || entries.length === 0) return null;
  const stem = symbolStem(wanted);
  return entries.find((entry) => entry && (
    entry.symbolId === wanted
    || entry.key === wanted
    || entry.key === stem
  )) || entries.find((entry) => entry && (
    entry.symbol === wanted
    || symbolStem(entry.symbolId) === stem
    || symbolStem(entry.key) === stem
  )) || null;
}

/** How near the pointer must land to a marker glyph for a click on the canvas to be that marker. */
export const MarkerClickPixels = 24;

/**
 * Height a marker glyph occupies outward from its bar, text included. The library anchors a marker on
 * the bar's low (a buy, drawn below the bar) or its high (a sell, drawn above it) and draws the glyph
 * outward from there, so this is the band a click has to fall inside.
 */
export const MarkerGlyphPixels = 28;

/**
 * Pixel distance from a click to one marker's glyph: the horizontal gap to the marker's time, plus
 * whatever part of the vertical gap falls outside the band the glyph occupies. A click on empty price
 * action above or below the marker is therefore far away, while a click on the glyph is zero.
 *
 * @param {{x: number, y: number}|null} click pointer position on the canvas
 * @param {{x: number, anchorY: number, belowBar: boolean}} marker rendered marker: its x, the y of the
 *   bar edge it hangs from, and which side of the bar it hangs on
 * @param {number} [glyph] height the glyph occupies outward from its bar
 * @returns {number} distance in pixels, `Infinity` when a coordinate is unusable
 */
export function markerHitDistance(click, marker, glyph = MarkerGlyphPixels) {
  if (!click || !marker) return Infinity;
  const { x, y } = click;
  const { x: markerX, anchorY, belowBar } = marker;
  const usable = [x, y, markerX, anchorY].every((value) => Number.isFinite(value));
  if (!usable) return Infinity;
  const dx = Math.abs(x - markerX);
  const near = belowBar === false ? anchorY - glyph : anchorY;
  const far = belowBar === false ? anchorY : anchorY + glyph;
  const dy = y < near ? near - y : (y > far ? y - far : 0);
  return Math.hypot(dx, dy);
}

/** First index of `times` (ascending) whose time is at or after `target`, else the last index. */
function firstAtOrAfter(times, target) {
  let low = 0;
  let high = times.length - 1;
  let found = times.length - 1;
  while (low <= high) {
    const middle = (low + high) >> 1;
    if (times[middle] >= target) {
      found = middle;
      high = middle - 1;
    } else {
      low = middle + 1;
    }
  }
  return found;
}

/** Last index of `times` (ascending) whose time is at or before `target`, else 0. */
function lastAtOrBefore(times, target) {
  let low = 0;
  let high = times.length - 1;
  let found = 0;
  while (low <= high) {
    const middle = (low + high) >> 1;
    if (times[middle] <= target) {
      found = middle;
      low = middle + 1;
    } else {
      high = middle - 1;
    }
  }
  return found;
}

/**
 * Index of the plotted time nearest to `target`, or -1 when there is nothing to compare.
 * @param {number[]} times ascending seconds
 * @param {number} target seconds
 */
export function nearestTimeIndex(times, target) {
  if (!Array.isArray(times) || times.length === 0 || !Number.isFinite(target)) return -1;
  const after = firstAtOrAfter(times, target);
  const before = lastAtOrBefore(times, target);
  return Math.abs(times[after] - target) <= Math.abs(target - times[before]) ? after : before;
}

/** Median gap between neighbouring bars, in seconds: the natural unit of "a few bars" of padding. */
function medianGap(times) {
  const gaps = [];
  for (let index = 1; index < times.length; index += 1) {
    const gap = times[index] - times[index - 1];
    if (gap > 0) gaps.push(gap);
  }
  if (gaps.length === 0) return 60;
  gaps.sort((a, b) => a - b);
  return gaps[gaps.length >> 1];
}

/**
 * Time window that frames the bars covered by `from`..`to`, padded on both sides so the entry and
 * exit markers are not flush against the edges. Padding is a share of the trade's own bar count,
 * floored and capped, so a one-bar trade still gets room and a year-long trade does not zoom out to
 * nothing.
 *
 * The window is expressed in the plotted bars' own seconds and handed to
 * `timeScale().setVisibleRange`, which is what the library expects: framing by logical index assumed
 * one index per bar, and the extra time-scale points of overlaid series shifted the window just
 * enough to push an entry marker off the left edge.
 *
 * @param {number[]} times ascending bar times in seconds
 * @param {number} from seconds, the trade's entry
 * @param {number} to seconds, the trade's exit
 * @param {{fraction?: number, minPad?: number, maxPad?: number}} [options]
 * @returns {{from: number, to: number}|null} window in UTC seconds, or null with no bars to frame
 */
export function frameWindow(times, from, to, { fraction = 0.15, minPad = 2, maxPad = 40 } = {}) {
  if (!Array.isArray(times) || times.length === 0) return null;
  const start = Number.isFinite(from) ? from : times[0];
  const end = Number.isFinite(to) ? Math.max(to, start) : times[times.length - 1];
  const first = firstAtOrAfter(times, start);
  const last = lastAtOrBefore(times, end);
  const low = Math.min(first, last);
  const high = Math.max(first, last);
  const bars = Math.max(1, high - low + 1);
  const pad = Math.min(maxPad, Math.max(minPad, Math.round(bars * fraction)));
  const spacing = medianGap(times);
  return { from: times[low] - pad * spacing, to: times[high] + pad * spacing };
}

/**
 * The plotted bar a fill hangs from: the last bar at or before the fill, or the first bar when the
 * fill is earlier than all of them. A downsampled capture floors the fill onto the bucket that
 * contains it, which is this bar; the producer's own marker attachment uses the same rule.
 *
 * @param {number[]} barTimes ascending plotted bar seconds
 * @param {number} seconds the fill's own second
 * @returns {number} a plotted bar time (`seconds` when there are no bars)
 */
export function barTimeForFill(barTimes, seconds) {
  if (!Array.isArray(barTimes) || barTimes.length === 0) return seconds;
  let low = 0;
  let high = barTimes.length - 1;
  let found = 0;
  while (low <= high) {
    const middle = (low + high) >> 1;
    if (barTimes[middle] <= seconds) {
      found = middle;
      low = middle + 1;
    } else {
      high = middle - 1;
    }
  }
  return barTimes[found];
}

/**
 * Index of the plotted marker nearest to `target`, or -1. Used for "the marker this click landed
 * on": the library reports the clicked time, and the nearest marker in time is the trade endpoint
 * under the pointer.
 *
 * @param {number[]} times marker times in seconds, any order
 * @param {number} target seconds
 */
export function nearestMarkerIndex(times, target) {
  if (!Array.isArray(times) || times.length === 0 || !Number.isFinite(target)) return -1;
  let best = -1;
  let bestDistance = Infinity;
  for (let index = 0; index < times.length; index += 1) {
    if (!Number.isFinite(times[index])) continue;
    const distance = Math.abs(times[index] - target);
    if (distance < bestDistance) {
      bestDistance = distance;
      best = index;
    }
  }
  return best;
}

/**
 * The span a shaded band should cover on a plotted line: the curve's own points nearest to the
 * trade's entry and exit, so both band edges sit on drawn data instead of in empty space. The result
 * is clamped to the curve, which is what keeps a trade that starts before the first point (or ends
 * after the last) visible instead of dropping off the chart.
 *
 * @param {number[]} times ascending curve times in seconds
 * @param {number} from seconds, the trade's entry
 * @param {number} to seconds, the trade's exit
 * @returns {{from: number, to: number}|null} null when there is no curve to shade
 */
export function spanBounds(times, from, to) {
  if (!Array.isArray(times) || times.length === 0) return null;
  if (!Number.isFinite(from) && !Number.isFinite(to)) return null;
  const start = Number.isFinite(from) ? from : to;
  // The two bounds are ordered below, so a span handed over the wrong way round still shades.
  const end = Number.isFinite(to) ? to : start;
  const first = nearestTimeIndex(times, start);
  const last = nearestTimeIndex(times, end);
  if (first < 0 || last < 0) return null;
  return {
    from: times[Math.min(first, last)],
    to: times[Math.max(first, last)]
  };
}
