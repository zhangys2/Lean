import test from 'node:test';
import assert from 'node:assert/strict';
import { renderReturns } from '../../WLStyle.Studio/wwwroot/js/sections/returns.js';
import { table } from '../../WLStyle.Studio/wwwroot/js/ui.js';

class Element {
  constructor(tag) { this.tag = tag; }
  children = [];
  attributes = new Map();
  classList = new Set();
  listeners = {};
  setAttribute(key, value) { this.attributes.set(key, value); }
  removeAttribute(key) { this.attributes.delete(key); }
  addEventListener(event, fn) { this.listeners[event] = fn; }
  append(...nodes) { this.children.push(...nodes); }
  replaceChildren(...nodes) { this.children = nodes; }
  set textContent(value) { this.replaceChildren(String(value)); }
  get textContent() { return this.children.map(n => n.textContent ?? n).join(''); }
  querySelectorAll(tag) {
    return this.children.flatMap(n => n instanceof Element ? (n.tag === tag ? [n] : n.querySelectorAll(tag)) : []);
  }
}
globalThis.Node = Element;
globalThis.document = { createElement: tag => new Element(tag), createDocumentFragment: () => new Element() };

function monthly(series) {
  const panel = new Element();
  renderReturns(panel, { run: { id: 'run-42' }, monthlyReturns: series });
  return panel.querySelectorAll('section')[0];
}
const rows = card => card.querySelectorAll('tbody')[0].children.map(tr => tr.children.map(td => td.textContent));
const point = { periodStart: '2024-01-01', return: 0.125 };
const legacy = { availability: 'available', unit: 'percent', values: [point] };
const jan = { ...point, periodEnd: '2024-01-31', isPartial: true, warnings: ['short-window'], reason: null,
  previousCloseTimeUtc: '2024-01-02T00:00:00Z', previousCloseEquity: 80,
  closeTimeUtc: '2024-01-31T21:00:00Z', closeEquity: 90 };
const gap = { ...jan, periodStart: '2024-02-01', periodEnd: '2024-02-29', isPartial: false, warnings: [],
  previousCloseTimeUtc: jan.closeTimeUtc, previousCloseEquity: 90,
  closeTimeUtc: null, closeEquity: null, return: null, reason: 'missing-current-close' };
const coverage = { warnings: [], diagnostics: { rejectedTimestamps: [] }, ratioOptions: {} };
const strict = { availability: 'partial', unit: 'fraction', periods: [jan, gap], values: [point], coverage };

function blocked(series, message) {
  const card = monthly({ ...strict, ...series });
  assert.ok(card.textContent.includes(`Data quality: ${message}`), JSON.stringify(series));
  assert.equal(card.querySelectorAll('table').length, 0);
}

test('invalid metadata or duplicate keys block the table even with numeric Values', () => {
  for (const bad of [{ warnings: 'gap' }, { warnings: 3 }, { diagnostics: 3 }, { ratioOptions: [] },
    { diagnostics: { rejectedTimestamps: 3 } }, { diagnostics: { rejectedTimestamps: 'bad' } }]) {
    blocked({ coverage: { ...coverage, ...bad } }, 'malformed coverage metadata.');
  }
  for (const coverage of [null, undefined, []]) blocked({ coverage }, 'missing coverage metadata.');
  blocked({ periods: [jan, gap, { ...jan }] }, 'duplicate period start');
});

test('legacy Values without Periods or with empty Periods stay in percentage points', () => {
  for (const series of [legacy, { ...legacy, periods: [] }]) {
    assert.deepEqual(rows(monthly(series)), [['2024-01-01', '0.125%']]);
  }
});

test('legacy PascalCase and fractional Values use the supplied units and dates', () => {
  const card = monthly({ Availability: 'available', Unit: 'fraction', Values: [{ PeriodStart: point.periodStart, Return: 0.125 }] });
  assert.deepEqual(rows(card), [['2024-01-01', '12.5%']]);
});

test('full rows preserve actual boundaries, partial labels, warnings and missing closes', () => {
  const card = monthly(strict);
  assert.equal(card.querySelectorAll('table')[0].attributes.get('aria-label'), 'Monthly returns');
  assert.deepEqual(rows(card), [
    ['2024-01-01', '2024-01-31', '12.5%', '—', 'Partial', jan.previousCloseTimeUtc, '80', jan.closeTimeUtc, '90', 'short-window'],
    ['2024-02-01', '2024-02-29', 'N/A', 'missing-current-close', 'Full', jan.closeTimeUtc, '90', 'N/A', 'N/A', '—']
  ]);
  assert.equal(jan.return, 0.125);
});

test('unavailable retains N/A rows, supplied reason and full coverage including rejected timestamps', () => {
  const card = monthly({ ...strict, availability: 'unavailable', reason: 'no-numeric-returns', periods: [gap], values: [],
    timeZoneId: 'America/New_York', enablementTimeZoneId: 'America/Chicago', tzdbVersion: '2025a', provenance: 'ScoreCard',
    coverage: { configuredStartLocal: '2024-01-02T00:00:00', configuredEndLocal: '2024-02-29T23:59:59.9999999',
      observedStartTimeUtc: '2024-01-02T15:00:00Z', observedEndTimeUtc: jan.closeTimeUtc,
      startingEquity: 123.45, startingEquityTimeUtc: jan.previousCloseTimeUtc, warnings: ['coverage-gap'],
      diagnostics: { eligiblePointCount: 17, warmupSliceCount: 12, missingBarSliceCount: 13, fillForwardOnlySliceCount: 14,
        nonIncreasingTimestampCount: 1, rejectedTimestamps: [{ timeUtc: '2024-01-05T12:30:00Z', reason: 'duplicate' }] },
      ratioOptions: { monthlyMinimumAcceptableReturn: 0.0135, monthlyRiskFreeReturns: { '2024-01-01T00:00:00': 0.0025 } } } });
  for (const part of ['run-42', 'unavailable', 'no-numeric-returns', 'America/New_York', 'America/Chicago', '2025a', 'ScoreCard',
    '2024-01-02T00:00:00', '2024-02-29T23:59:59.9999999', '2024-01-02T15:00:00Z', jan.closeTimeUtc, '123.45',
    jan.previousCloseTimeUtc, 'coverage-gap', 'Eligible points17', 'Warmup slices12', 'Missing-bar slices13',
    'Fill-forward-only slices14', 'Non-increasing timestamps1', '2024-01-05T12:30:00Z', 'duplicate', '1.35%',
    '2024-01-01T00:00:00', '0.25%']) assert.ok(card.textContent.includes(part), part);
  assert.equal(rows(card)[0][2], 'N/A');
  assert.match(monthly({ availability: 'unavailable', reason: 'reconciliation-failed' }).textContent, /reconciliation-failed/);
});

test('missing ratio data is not a zero return, and a zero starting balance stays visible', () => {
  const card = monthly({ ...strict, coverage: { ...coverage, startingEquity: 0,
    ratioOptions: { monthlyMinimumAcceptableReturn: null, monthlyRiskFreeReturns: { '2024-01-01': null } } } });
  assert.match(card.textContent, /Starting equity0/);
  assert.ok(card.textContent.includes('Monthly MARN/A'));
  assert.ok(card.textContent.includes('2024-01-01: N/A'));
});

test('bad rows cannot silently fall back to Values, disappear, or become zero', () => {
  for (const bad of [null, {}, { ...gap, reason: ' ' }, { ...gap, reason: undefined }, { ...jan, return: '0' },
    { ...jan, return: NaN }, { ...jan, periodEnd: '2024-02-31' }, { ...jan, closeTimeUtc: 'bad' },
    { ...jan, closeTimeUtc: '2024-01-31T24:00:00Z' }, { ...jan, return: null, reason: 'missing-current-close' },
    { ...jan, previousCloseEquity: null }, { ...jan, warnings: [null] }, { ...jan, isPartial: 1 }, { ...jan, reason: 'gap' }]) {
    const card = monthly({ ...strict, periods: [jan, bad] });
    assert.match(card.textContent, /data quality.*row 2/i);
    assert.equal(card.querySelectorAll('table').length, 0);
  }
  assert.match(monthly({ ...legacy, periods: {} }).textContent, /data quality/i);
});

function key(header, key) {
  let prevented = false;
  header.listeners.keydown({ key, preventDefault() { prevented = true; } });
  assert.ok(prevented);
}

test('returns sort raw fractions, keeping gaps after negative, zero and positive in either direction', () => {
  const march = { ...jan, periodStart: '2024-03-01', periodEnd: '2024-03-31', return: 0,
    closeTimeUtc: '2024-03-31T21:00:00.1234567+00:00' };
  const april = { ...jan, periodStart: '2024-04-01', periodEnd: '2024-04-30', return: -0.1, closeTimeUtc: '2024-04-30T21:00:00Z' };
  const card = monthly({ ...strict, periods: [jan, gap, march, april] });
  const [start, , ret] = card.querySelectorAll('th');
  key(ret, 'Enter');
  assert.equal(ret.attributes.get('aria-sort'), 'ascending');
  assert.deepEqual(rows(card).map(row => row[2]), ['-10%', '0%', '12.5%', 'N/A']);
  key(ret, ' ');
  assert.equal(ret.attributes.get('aria-sort'), 'descending');
  assert.deepEqual(rows(card).map(row => row[2]), ['12.5%', '0%', '-10%', 'N/A']);
  start.listeners.click();
  assert.equal(start.attributes.get('aria-sort'), 'ascending');
  assert.ok(!ret.attributes.has('aria-sort'));
  const close = card.querySelectorAll('th')[7];
  key(close, 'Enter');
  assert.deepEqual(rows(card).map(row => row[7]), [jan.closeTimeUtc, march.closeTimeUtc, april.closeTimeUtc, 'N/A']);
  key(close, ' ');
  assert.deepEqual(rows(card).map(row => row[7]), [april.closeTimeUtc, march.closeTimeUtc, jan.closeTimeUtc, 'N/A']);
});

const columns = [{ label: 'Value', key: 'value', sortValue: r => r.value }];
const sample = [{ value: 2 }, { value: null }, { value: -3 }];
test('default table stays unlabelled, initially unsorted, clickable and null-last', () => {
  const root = table(sample, columns);
  assert.equal(root.querySelectorAll('table')[0].attributes.has('aria-label'), false);
  const [header] = root.querySelectorAll('th');
  assert.deepEqual(rows(root).flat(), ['2', '—', '-3']);
  header.listeners.click();
  assert.deepEqual(rows(root).flat(), ['-3', '2', '—']);
  key(header, ' ');
  assert.deepEqual(rows(root).flat(), ['2', '-3', '—']);
});

test('non-finite sort keys stay with nulls after finite numbers in both directions', () => {
  const root = table([2, NaN, Infinity, -Infinity, null, -3].map(value => ({ value })), columns, { nullsLast: true });
  for (const [action, first, second] of [['Enter', '-3', '2'], [' ', '2', '-3']]) {
    key(root.querySelectorAll('th')[0], action);
    assert.deepEqual(rows(root).flat(), [first, second, 'NaN', 'Infinity', '-Infinity', '—']);
  }
});

test('label and nullsLast are independent options; false puts nulls first', () => {
  const root = table(sample, columns, { label: 'Samples', nullsLast: false });
  assert.equal(root.querySelectorAll('table')[0].attributes.get('aria-label'), 'Samples');
  const [header] = root.querySelectorAll('th');
  key(header, 'Enter');
  assert.deepEqual(rows(root).flat(), ['—', '-3', '2']);
  key(header, ' ');
  assert.deepEqual(rows(root).flat(), ['—', '2', '-3']);
});
