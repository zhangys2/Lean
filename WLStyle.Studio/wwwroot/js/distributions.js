// Histogram of the closed trades of one run by one metric (Return %, Net profit or Bars held),
// computed from the trades already loaded (the normalized shape selection.js produces). Pure:
// no DOM, no fetch — the node test drives every rule here directly, and the view draws the same
// numbers as an SVG/DOM chart and as a table.
//
// Rules:
// - Zero is always a bin edge: no bin straddles zero, so losses and gains never share a bar.
//   A bin entirely below zero is a loss bin, one above zero is a gain bin, and trades with an
//   exact zero value get their own degenerate "flat" bin at zero — a zero is never counted as a
//   gain. The side is carried as text (`side`), so losses, gains and flat are told apart without
//   colour as well as by it.
// - Trades with no recorded value for the metric are counted (`noValue`) and stated, never
//   binned as zero.
// - One trade, all-equal values and outliers are handled: a single value gives one degenerate
//   bin, equal values give one bin, and equal-width bins over the whole range keep outliers
//   visible instead of crashing or silently dropping them.
// - Win, loss and flat are defined by net profit (see bysymbol.js); this module only bins the
//   chosen metric. Figures are for closed trades.

export const DistributionMetrics = [
  { key: 'returnPercent', label: 'Return %' },
  { key: 'netProfit', label: 'Net profit' },
  { key: 'barsHeld', label: 'Bars held' }
];

const MaxBins = 20;

function finite(value) {
  if (value === null || value === undefined || value === '') return null;
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? parsed : null;
}

function sideOf(from, to) {
  if (from >= 0 && to > 0) return 'gain';
  if (from < 0 && to <= 0) return 'loss';
  return 'flat';
}

/**
 * The histogram of one metric over the closed trades.
 *
 * @param {object[]} trades normalized closed trades (selection.js shape)
 * @param {string} metricKey one of DistributionMetrics' keys
 * @returns {{metric: string, label: string, bins: object[], noValue: number, total: number, valued: number}}
 *   bins: [{ from, to, count, side }] in ascending order; `side` is 'loss' | 'gain' | 'flat'
 */
export function distribution(trades, metricKey) {
  const metric = DistributionMetrics.find((entry) => entry.key === metricKey) ?? DistributionMetrics[0];
  const list = Array.isArray(trades) ? trades : [];
  const values = [];
  let noValue = 0;
  for (const trade of list) {
    const value = finite(trade && typeof trade === 'object' ? trade[metric.key] : null);
    if (value === null) noValue += 1;
    else values.push(value);
  }
  const base = { metric: metric.key, label: metric.label, noValue, total: list.length, valued: values.length };
  if (values.length === 0) {
    return { ...base, bins: [] };
  }

  const min = Math.min(...values);
  const max = Math.max(...values);
  if (min === max) {
    return {
      ...base,
      bins: [{ from: min, to: max, count: values.length, side: sideOf(min, max) }]
    };
  }

  // Target bin count: grows with the sample, bounded so a huge list stays readable.
  const target = Math.min(MaxBins, Math.max(1, Math.ceil(Math.sqrt(values.length))));
  const bins = [];
  let negativeCount = 0;
  let negativeWidth = 0;
  if (min < 0) {
    negativeCount = max > 0
      ? Math.max(1, Math.round((target * (-min)) / (max - min)))
      : target;
    negativeWidth = -min / negativeCount;
    for (let index = 0; index < negativeCount; index += 1) {
      const from = min + index * negativeWidth;
      const to = index === negativeCount - 1 ? 0 : min + (index + 1) * negativeWidth;
      bins.push({ from, to, count: 0, side: 'loss' });
    }
  }
  // Exact zeros get their own degenerate flat bin at zero, between the loss and gain bins: a
  // zero is never absorbed by a gain bin.
  const hasZero = values.includes(0);
  const flatIndex = hasZero ? bins.length : -1;
  if (hasZero) {
    bins.push({ from: 0, to: 0, count: 0, side: 'flat' });
  }
  let positiveCount = 0;
  let positiveWidth = 0;
  const positiveStart = bins.length;
  if (max > 0) {
    positiveCount = min < 0 ? Math.max(1, target - negativeCount) : target;
    positiveWidth = max / positiveCount;
    for (let index = 0; index < positiveCount; index += 1) {
      const from = index * positiveWidth;
      const to = index === positiveCount - 1 ? max : (index + 1) * positiveWidth;
      bins.push({ from, to, count: 0, side: 'gain' });
    }
  }

  for (const value of values) {
    let index;
    if (value < 0) {
      index = Math.min(negativeCount - 1, Math.max(0, Math.floor((value - min) / negativeWidth)));
    } else if (value === 0) {
      index = flatIndex;
    } else {
      index = positiveStart + Math.min(positiveCount - 1, Math.max(0, Math.floor(value / positiveWidth)));
    }
    bins[index].count += 1;
  }

  return { ...base, bins };
}
