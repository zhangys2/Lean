// The trade inspector's content as data, built from the selected trade, the result's currency and
// the captured chart artifact of the trade's symbol.
//
// Everything here is text: the renderer turns these rows into elements and text nodes, so no artifact
// or trade string is ever parsed as markup. The model is pure, which is how the node test checks what
// the inspector claims without a browser.

import { dateTime, excursionText, metric, number, sourceText } from '../format.js';
import { formatOscillator, formatPrice } from './chart-readout.js';
import { barTimeForFill } from './chart-link.js';

/** Indicator families measured in prices, printed like the price axis; the rest are oscillators. */
const PriceFamilies = new Set(['SMA', 'EMA', 'BB']);

const Dash = '—';

/** Seconds a fill may sit from its marker before the marker stops being evidence for this trade. */
const DefaultMarkerTolerance = 90;

function secondsOf(value) {
  if (!value || typeof value !== 'string') return null;
  const millis = Date.parse(value);
  return Number.isFinite(millis) ? Math.floor(millis / 1000) : null;
}

function label(value) {
  if (value === null || value === undefined) return '';
  const text = String(value).trim();
  return text;
}

/**
 * The bar an artifact plots for an instant: the last plotted bar at or before it, which is the bar a
 * fill was attached to (the producer floors a downsampled fill onto its bucket, and the chart hangs
 * the glyph there too). A fill earlier than every bar takes the first one. Returns null when the
 * artifact has no bars.
 */
export function barAt(artifact, seconds) {
  const bars = Array.isArray(artifact && artifact.bars) ? artifact.bars : [];
  if (!Number.isFinite(seconds) || bars.length === 0) return null;
  const plotted = [];
  for (const bar of bars) {
    const time = secondsOf(bar.timeUtc);
    if (time !== null) plotted.push({ time, timeLocal: label(bar.timeLocal) });
  }
  if (plotted.length === 0) return null;
  plotted.sort((a, b) => a.time - b.time);
  const time = barTimeForFill(plotted.map((bar) => bar.time), seconds);
  return plotted.find((bar) => bar.time === time);
}

/**
 * How far a fill may sit from its marker. Fill markers are attached to the bar that carries them, and
 * a downsampled artifact's bars are wider than a minute, so the artifact's own bucket span sets the
 * room a marker gets.
 */
export function markerTolerance(artifact) {
  const ticks = artifact && artifact.range ? Number(artifact.range.bucketSpanTicks) : NaN;
  const seconds = Number.isFinite(ticks) && ticks > 0 ? ticks / 10_000_000 : 0;
  return Math.max(DefaultMarkerTolerance, seconds * 2);
}

/**
 * The signal tag recorded on the fill marker nearest `seconds`, or '' when this artifact holds no
 * marker close enough to be that fill. The closed-trade document carries no tag of its own, so the
 * marker is the only source, and a missing one must stay missing.
 */
export function tagAt(artifact, seconds, tolerance = DefaultMarkerTolerance) {
  const markers = Array.isArray(artifact && artifact.markers) ? artifact.markers : [];
  if (!Number.isFinite(seconds) || markers.length === 0) return '';
  let best = null;
  let bestDistance = Infinity;
  for (const marker of markers) {
    const time = secondsOf(marker.timeUtc);
    if (time === null) continue;
    const distance = Math.abs(time - seconds);
    if (distance < bestDistance) {
      bestDistance = distance;
      best = marker;
    }
  }
  // Markers are stamped with the fill's own timeUtc, so a bucket-wide tolerance would borrow another
  // order's tag when this fill's marker was dropped by the capture budget. Match the fill itself.
  const slack = Math.min(tolerance, 5);
  if (!best || bestDistance > slack) return '';
  return label(best.tag);
}

/**
 * Every plotted indicator value at the bar for `seconds`: the newest sample at or before that bar,
 * which is what the chart draws at that x.
 *
 * @returns {{label: string, value: string, title: string}[]} one row per plotted series
 */
export function indicatorValuesAt(artifact, seconds) {
  const indicators = Array.isArray(artifact && artifact.indicators) ? artifact.indicators : [];
  if (!Number.isFinite(seconds) || indicators.length === 0) return [];
  const rows = [];
  for (const family of indicators) {
    const familyName = label(family.name).toUpperCase();
    const priceFamily = PriceFamilies.has(familyName);
    const seriesList = Array.isArray(family.series) ? family.series : [];
    for (const series of seriesList) {
      const values = Array.isArray(series.values) ? series.values : [];
      let chosen = null;
      for (const sample of values) {
        const time = secondsOf(sample.timeUtc);
        const value = Number(sample.value);
        if (time === null || time > seconds || !Number.isFinite(value)) continue;
        if (!chosen || time > chosen.time) chosen = { time, value };
      }
      rows.push({
        label: label(series.name) || label(family.name) || 'indicator',
        value: chosen ? (priceFamily ? formatPrice(chosen.value) : formatOscillator(chosen.value)) : Dash,
        title: chosen
          ? `value plotted at ${new Date(chosen.time * 1000).toISOString()}`
          : 'no plotted value at or before this bar'
      });
    }
  }
  return rows;
}

function row(label_, value, note = '', title = '') {
  return { label: label_, value, note, title: title || value };
}

/**
 * The whole inspector: what it says about one selected trade.
 *
 * @param {{snapshot: {index: number, trade: object, count: number}|null,
 *          currency?: string,
 *          artifact?: object|null,
 *          chartReason?: string}} input
 * @returns {{visible: boolean, title: string, subtitle: string,
 *            groups: {title: string, rows: object[]}[], notes: string[]}}
 */
export function buildInspector({ snapshot, currency = 'USD', artifact = null, chartReason = '' } = {}) {
  if (!snapshot || !snapshot.trade) {
    return { visible: false, title: '', subtitle: '', groups: [], notes: [] };
  }
  const trade = snapshot.trade;
  const notes = [];
  const groups = [];

  const tag = artifact ? tagAt(artifact, trade.entrySeconds, markerTolerance(artifact)) : '';
  if (artifact) {
    groups.push({
      title: 'Signal',
      rows: [
        tag
          ? row('Tag', tag, 'recorded on the captured entry fill')
          : row('Tag', 'not recorded', 'the captured entry fill carries no tag')
      ]
    });
  }

  const side = trade.direction ? ` · ${trade.direction}` : '';
  const entryBar = artifact ? barAt(artifact, trade.entrySeconds) : null;
  const exitBar = artifact ? barAt(artifact, trade.exitSeconds) : null;

  // The strategy source line that placed each order, when the run recorded one. It is a place noted
  // beside the fill, not a link: the panel never navigates into the strategy.
  const entrySource = sourceText(trade.entrySource);
  const exitSource = sourceText(trade.exitSource);
  groups.push({
    title: 'Entry',
    rows: [
      row('Time (UTC)', dateTime(trade.entryTimeUtc), entryBar ? `bar ${entryBar.timeLocal}` : ''),
      row('Price', metric(trade.entryPrice, currency)),
      row('Quantity', number(trade.quantity)),
      ...(entrySource ? [row('Source', entrySource, 'strategy line that placed the entry order')] : [])
    ]
  });
  groups.push({
    title: 'Exit',
    rows: [
      row('Time (UTC)', dateTime(trade.exitTimeUtc), exitBar ? `bar ${exitBar.timeLocal}` : ''),
      row('Price', metric(trade.exitPrice, currency)),
      ...(exitSource ? [row('Source', exitSource, 'strategy line that placed the closing order')] : [])
    ]
  });

  const derivedReturn = trade.returnPercent === null
    && Number.isFinite(trade.netProfit) && Number.isFinite(trade.entryBasis) && trade.entryBasis > 0;
  const profitRows = [
    row('Net P&L', metric(trade.netProfit, currency)),
    row('Return', returnPercent(trade), derivedReturn ? 'derived: net profit over entry basis' : ''),
    row('Fees', metric(trade.fees, currency)),
    row('Entry basis', metric(trade.entryBasis, currency)),
    row('Bars held', number(trade.barsHeld))
  ];
  // Excursions read like the Trades tab's columns — percentage of the entry price, then the amount in
  // the account currency — and appear only when the trade document recorded one. A recorded zero is a
  // measurement and stays a zero; the reason for a missing one is stated once, below.
  const mae = excursionText(trade.maePercent, trade.mae, currency);
  const mfe = excursionText(trade.mfePercent, trade.mfe, currency);
  if (mae !== null) profitRows.push(row('MAE', mae));
  if (mfe !== null) profitRows.push(row('MFE', mfe));
  groups.push({ title: 'Result', rows: profitRows });
  if (mae === null && mfe === null) {
    notes.push(trade.excursionReason
      ? `MAE/MFE are not recorded by this run: ${trade.excursionReason}.`
      : 'MAE/MFE are not recorded by this run.');
  }

  if (artifact) {
    const entryRows = indicatorValuesAt(artifact, entryBar ? entryBar.time : trade.entrySeconds);
    const exitRows = indicatorValuesAt(artifact, exitBar ? exitBar.time : trade.exitSeconds);
    if (entryRows.length) groups.push({ title: 'Indicators at entry', rows: entryRows });
    if (exitRows.length) groups.push({ title: 'Indicators at exit', rows: exitRows });
    if (!entryRows.length && !exitRows.length) {
      notes.push('The captured chart of this symbol holds no indicator values.');
    }
  } else {
    notes.push(chartReason || 'Chart data for this symbol was not captured, so the signal tag and '
      + 'the indicator values around the fills are not available.');
  }

  return {
    visible: true,
    title: trade.symbol,
    subtitle: `Trade ${snapshot.index + 1} of ${snapshot.count}${side}`,
    groups,
    notes
  };
}

/**
 * The trade's return in percent. The result document may leave it undefined (it is null when the
 * entry basis is not positive), so the same formula the producer uses is applied and marked as such.
 */
function returnPercent(trade) {
  if (trade.returnPercent !== null) return metric(trade.returnPercent, 'percent');
  if (Number.isFinite(trade.netProfit) && Number.isFinite(trade.entryBasis) && trade.entryBasis > 0) {
    return metric((100 * trade.netProfit) / trade.entryBasis, 'percent');
  }
  return Dash;
}

/** Where the inspector's numbers came from, printed as the panel footnote. */
export function inspectorSources({ artifact } = {}) {
  const parts = ['trade: closed-trades artifact'];
  if (artifact) parts.push('tag and indicators: captured chart artifact');
  return parts.join(' · ');
}
