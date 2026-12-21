import { clear, section, table } from '../ui.js';
import { cell, edgeNumber, field, metric } from '../format.js';

const percent = fraction => Number.isFinite(fraction) ? `${edgeNumber(fraction * 100)}%` : 'N/A';
const nonblank = value => typeof value === 'string' && value.trim().length > 0;

// Date parsing alone normalizes invalid days and 24:00 into the next day.
function validDate(value, timestamp = false) {
  const pattern = timestamp ? /^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d{1,7})?(?:Z|\+00:00)$/ : /^\d{4}-\d{2}-\d{2}$/;
  if (typeof value !== 'string' || !pattern.test(value)) return false;
  const date = new Date(value);
  return Number.isFinite(date.getTime()) && date.toISOString().startsWith(value.slice(0, 10));
}

function validBoundary(time, equity) {
  if (time === null) return equity === null;
  return Number.isFinite(equity) && validDate(time, true);
}

function validRow(row, full) {
  const start = field(row, 'periodStart');
  const value = field(row, 'return');
  if (!validDate(start)) return false;
  if (!full) return Number.isFinite(value);
  const end = field(row, 'periodEnd');
  const warnings = field(row, 'warnings');
  const previous = field(row, 'previousCloseEquity');
  const close = field(row, 'closeEquity');
  const reason = field(row, 'reason');
  return validDate(end) && start <= end && typeof field(row, 'isPartial') === 'boolean'
    && Array.isArray(warnings) && warnings.every(nonblank)
    && validBoundary(field(row, 'previousCloseTimeUtc'), previous)
    && validBoundary(field(row, 'closeTimeUtc'), close)
    && (close === null || previous === null || previous <= 0
      ? value === null && nonblank(reason)
      : Number.isFinite(value) && reason === null);
}

function metadata(series, runId) {
  const list = document.createElement('dl');
  function add(label, value) {
    list.append(cell('dt', label), cell('dd', value ?? 'N/A'));
  }
  add('Run', runId);
  add('Availability', field(series, 'availability') ?? 'unavailable');
  const reason = field(series, 'reason');
  if (reason) add('Reason', reason);
  for (const [label, key] of [['Provenance', 'provenance'], ['Time zone', 'timeZoneId'],
    ['Enablement zone', 'enablementTimeZoneId'], ['TZDB', 'tzdbVersion']]) {
    const value = field(series, key);
    if (value) add(label, value);
  }
  const coverage = field(series, 'coverage');
  if (!coverage) return list;
  add('Configured start (local)', field(coverage, 'configuredStartLocal'));
  add('Configured end (local)', field(coverage, 'configuredEndLocal'));
  add('Observed start (UTC)', field(coverage, 'observedStartTimeUtc'));
  add('Observed end (UTC)', field(coverage, 'observedEndTimeUtc'));
  add('Starting equity', field(coverage, 'startingEquity'));
  add('Start time (UTC)', field(coverage, 'startingEquityTimeUtc'));
  const diagnostics = field(coverage, 'diagnostics');
  add('Eligible points', field(diagnostics, 'eligiblePointCount'));
  add('Warmup slices', field(diagnostics, 'warmupSliceCount'));
  add('Missing-bar slices', field(diagnostics, 'missingBarSliceCount'));
  add('Fill-forward-only slices', field(diagnostics, 'fillForwardOnlySliceCount'));
  add('Non-increasing timestamps', field(diagnostics, 'nonIncreasingTimestampCount'));
  for (const rejected of field(diagnostics, 'rejectedTimestamps') ?? []) {
    add('Rejected (UTC)', `${field(rejected, 'timeUtc')} — ${field(rejected, 'reason')}`);
  }
  const options = field(coverage, 'ratioOptions');
  add('Monthly MAR', percent(field(options, 'monthlyMinimumAcceptableReturn')));
  const rates = Object.entries(field(options, 'monthlyRiskFreeReturns') ?? {});
  add('Monthly risk-free', rates.map(([month, rate]) => `${month}: ${percent(rate)}`).join('; ') || 'None');
  add('Coverage warnings', field(coverage, 'warnings')?.join(', ') || 'None');
  return list;
}

function column(label, key, format = value => value ?? 'N/A', numeric = false) {
  const sortValue = row => field(row, key);
  return { label, numeric, sortValue, render: row => format(sortValue(row)) };
}

function renderSeries(card, series, label, runId) {
  card.append(metadata(series, runId));
  const periods = field(series, 'periods');
  const full = Array.isArray(periods) && periods.length > 0;
  const rows = full ? periods : field(series, 'values');
  const unit = field(series, 'unit') ?? 'percent';
  const status = field(series, 'availability');
  const invalid = message => card.append(cell('p', `Data quality: ${message}`, 'error'));
  if (periods !== undefined && !Array.isArray(periods)) return invalid('invalid periods collection.');
  if (!full && status !== 'available' && status !== 'partial') {
    if (!field(series, 'reason')) card.append(cell('p', 'No return series recorded.', 'unavailable'));
    return;
  }
  if (!Array.isArray(rows) || !rows.length) return invalid('missing return rows.');
  if (full && field(series, 'unit') !== 'fraction') return invalid('expected fractional returns.');
  const bad = rows.findIndex(row => !validRow(row, full));
  if (bad !== -1) return invalid(`malformed row ${bad + 1}. Check period boundaries, return and N/A reason.`);

  const start = column('Period start', 'periodStart');
  const change = column('Return', 'return', value => value === null ? 'N/A'
    : unit === 'fraction' ? percent(value) : metric(value, unit), true);
  const columns = full ? [start, column('Period end', 'periodEnd'), change,
    column('Reason', 'reason', reason => reason ?? '—'),
    column('Window', 'isPartial', partial => partial ? 'Partial' : 'Full'),
    column('Previous close (UTC)', 'previousCloseTimeUtc'),
    column('Previous equity', 'previousCloseEquity', undefined, true),
    column('Close (UTC)', 'closeTimeUtc'), column('Close equity', 'closeEquity', undefined, true),
    column('Warnings', 'warnings', warnings => warnings.join(', ') || '—')
  ] : [start, change];
  card.append(table(rows, columns, { pageSize: 50, label, nullsLast: true }));
}

export function renderReturns(panel, doc) {
  clear(panel);
  const grid = document.createElement('div');
  grid.className = 'panel-grid';
  const runId = field(field(doc, 'run'), 'id');
  for (const [key, label] of [['monthlyReturns', 'Monthly returns'], ['annualReturns', 'Annual returns']]) {
    const card = section(label);
    renderSeries(card, field(doc, key), label, runId);
    grid.append(card);
  }
  panel.append(grid);
}
