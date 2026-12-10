// Node unit test for the trade inspector's content. Run with:
//   node --test WLStyle.Studio.Tests/TestData/inspector-model.test.mjs
// The model is pure data, so what the panel claims can be checked without a browser: the tag comes
// from the captured fill, the indicators come from the bars the fills were attached to, and an
// excursion the trade document does not carry is never shown as a zero.

import test from 'node:test';
import assert from 'node:assert/strict';
import {
  barAt,
  buildInspector,
  indicatorValuesAt,
  markerTolerance,
  tagAt
} from '../../WLStyle.Studio/wwwroot/js/sections/inspector-model.js';
import { normalizeTrade } from '../../WLStyle.Studio/wwwroot/js/selection.js';

const at = (iso) => Math.floor(Date.parse(iso) / 1000);
const entryIso = '2013-10-07T13:32:00Z';
const exitIso = '2013-10-07T13:33:00Z';

const row = {
  Symbol: 'SPY R735QTJ8XC9X',
  EntryTimeUtc: entryIso,
  ExitTimeUtc: exitIso,
  Quantity: 1,
  EntryPrice: 144.799016702,
  ExitPrice: 144.712554042,
  Fees: 2,
  EntryBasis: 144.799016702,
  NetProfit: -2.08646266,
  ReturnPercent: -1.440937036398522,
  BarsHeld: 1,
  Direction: { value: 'Long', reason: null }
};

const bars = [
  { timeUtc: '2013-10-07T13:31:00Z', timeLocal: '2013-10-07T09:31:00-04:00', open: '1', high: '1', low: '1', close: '1', volume: '1' },
  { timeUtc: entryIso, timeLocal: '2013-10-07T09:32:00-04:00', open: '1', high: '1', low: '1', close: '1', volume: '1' },
  { timeUtc: exitIso, timeLocal: '2013-10-07T09:33:00-04:00', open: '1', high: '1', low: '1', close: '1', volume: '1' }
];
const artifact = {
  range: { bucketSpanTicks: 600000000, timeZone: 'America/New_York' },
  bars,
  markers: [
    { timeUtc: entryIso, timeLocal: '2013-10-07T09:32:00-04:00', side: 'Buy', tag: 'WL ScoreCard entry' },
    { timeUtc: exitIso, timeLocal: '2013-10-07T09:33:00-04:00', side: 'Sell', tag: 'WL ScoreCard exit' }
  ],
  indicators: [
    { name: 'SMA', series: [{ name: 'SMA', values: [{ timeUtc: '2013-10-07T13:31:00Z', value: '144.9' }, { timeUtc: entryIso, value: '144.98' }] }] },
    { name: 'RSI', series: [{ name: 'RSI', values: [{ timeUtc: '2013-10-07T13:31:00Z', value: '29.3' }] }] },
    { name: 'MACD', series: [{ name: 'MACD', values: [] }] }
  ]
};

const snapshot = (overrides = {}) => ({
  index: 0,
  count: 3,
  trade: normalizeTrade({ ...row, ...overrides })
});

const group = (model, title) => model.groups.find((entry) => entry.title === title);
const value = (model, groupTitle, label) => (group(model, groupTitle) || { rows: [] }).rows
  .find((item) => item.label === label)?.value;

test('the inspector names the trade and where it sits in the list', () => {
  const model = buildInspector({ snapshot: snapshot(), currency: 'USD', artifact });
  assert.equal(model.visible, true);
  assert.equal(model.title, 'SPY R735QTJ8XC9X');
  assert.equal(model.subtitle, 'Trade 1 of 3 · Long');
});

test('nothing selected shows nothing', () => {
  assert.equal(buildInspector({ snapshot: null }).visible, false);
  assert.deepEqual(buildInspector({ snapshot: null }).groups, []);
});

test('the signal tag is read from the captured entry fill, not invented', () => {
  const model = buildInspector({ snapshot: snapshot(), currency: 'USD', artifact });
  assert.equal(value(model, 'Signal', 'Tag'), 'WL ScoreCard entry');
  assert.equal(tagAt(artifact, at(entryIso)), 'WL ScoreCard entry');
  assert.equal(tagAt(artifact, at('2013-10-07T15:00:00Z')), '', 'a marker far from the fill is not the tag');
  assert.equal(tagAt({ markers: [] }, at(entryIso)), '');
});

test('the marker tolerance follows the artifact bucket span', () => {
  assert.equal(markerTolerance(artifact), 120, 'a one-minute bucket gives two minutes of room');
  assert.equal(markerTolerance(null), 90);
  const hourly = { ...artifact, range: { bucketSpanTicks: 3_600_000_000 } };
  assert.equal(markerTolerance(hourly), 720, 'a downsampled artifact has wider buckets');
  // Markers carry the fill's own stamp: a warehouse-wide bucket window no longer lends a tag.
  const near = at('2013-10-07T13:38:00Z');
  assert.equal(tagAt(artifact, near, markerTolerance(artifact)), '', 'a minute artifact rejects it');
  assert.equal(tagAt(hourly, near, markerTolerance(hourly)), '', 'an hourly artifact rejects it too');
});

test('entry, exit and result rows carry the trade document numbers with their units', () => {
  const model = buildInspector({ snapshot: snapshot(), currency: 'USD', artifact });
  assert.equal(value(model, 'Entry', 'Time (UTC)'), '2013-10-07 13:32:00Z');
  assert.equal(value(model, 'Entry', 'Price'), '$144.80');
  assert.equal(value(model, 'Entry', 'Quantity'), '1');
  assert.equal(value(model, 'Exit', 'Time (UTC)'), '2013-10-07 13:33:00Z');
  assert.equal(value(model, 'Exit', 'Price'), '$144.71');
  assert.equal(value(model, 'Result', 'Net P&L'), '-$2.09');
  assert.equal(value(model, 'Result', 'Return'), '-1.4409%');
  assert.equal(value(model, 'Result', 'Fees'), '$2.00');
  assert.equal(value(model, 'Result', 'Bars held'), '1');
});

test('a return the document leaves out is derived and marked as such', () => {
  const model = buildInspector({ snapshot: snapshot({ ReturnPercent: undefined }), currency: 'USD', artifact });
  assert.equal(value(model, 'Result', 'Return'), '-1.4409%', 'the producer formula, from net profit over basis');
  const row = group(model, 'Result').rows.find((item) => item.label === 'Return');
  assert.match(row.note, /net profit over entry basis/);
});

test('excursions appear only when the trade document carries them', () => {
  const without = buildInspector({ snapshot: snapshot(), currency: 'USD', artifact });
  assert.equal(value(without, 'Result', 'MAE'), undefined);
  assert.equal(value(without, 'Result', 'MFE'), undefined);
  assert.ok(without.notes.some((note) => /MAE\/MFE are not recorded/.test(note)),
    'the panel says so instead of drawing a zero');

  const with_ = buildInspector({ snapshot: snapshot({ Mae: -1.25, Mfe: 2.5 }), currency: 'USD', artifact });
  assert.equal(value(with_, 'Result', 'MAE'), '-$1.25');
  assert.equal(value(with_, 'Result', 'MFE'), '$2.50');
  assert.equal(with_.notes.some((note) => /MAE\/MFE/.test(note)), false);
});

// The API serves the four excursions as SourceValues; this is the shape that used to read as "not
// recorded" because the inspector asked for a bare number.
test('SourceValue excursions read as percent · amount, exactly like the trades table', () => {
  const mae = { value: -2.08646266, reason: null };
  const maePercent = { value: -1.440937036398522, reason: null };
  const mfe = { value: 0.5, reason: null };
  const mfePercent = { value: 0.34, reason: null };
  const model = buildInspector({
    snapshot: snapshot({ Mae: mae, MaePercent: maePercent, Mfe: mfe, MfePercent: mfePercent }),
    currency: 'USD',
    artifact
  });
  assert.equal(value(model, 'Result', 'MAE'), '-1.4409% · -$2.09');
  assert.equal(value(model, 'Result', 'MFE'), '0.34% · $0.50');
  assert.equal(model.notes.some((note) => /MAE\/MFE/.test(note)), false,
    'a recorded excursion is never called unrecorded');

  const camel = buildInspector({
    snapshot: snapshot({ mae: mae, maePercent: maePercent }), currency: 'USD', artifact
  });
  assert.equal(value(camel, 'Result', 'MAE'), '-1.4409% · -$2.09', 'the camelCase spelling too');

  const amountOnly = buildInspector({ snapshot: snapshot({ Mae: mae }), currency: 'USD', artifact });
  assert.equal(value(amountOnly, 'Result', 'MAE'), '-$2.09', 'an amount without a percent still shows');
  const percentOnly = buildInspector({ snapshot: snapshot({ MaePercent: maePercent }), currency: 'USD', artifact });
  assert.equal(value(percentOnly, 'Result', 'MAE'), '-1.4409%', 'and a percent without an amount');
});

test('a recorded zero excursion reads as zero, not as missing', () => {
  const model = buildInspector({
    snapshot: snapshot({ Mae: { value: 0, reason: null }, MaePercent: { value: 0, reason: null } }),
    currency: 'USD',
    artifact
  });
  assert.equal(value(model, 'Result', 'MAE'), '0% · $0.00');
  assert.equal(model.notes.some((note) => /MAE\/MFE/.test(note)), false);
});

test('a SourceValue that carries only a reason is reported, still not drawn as a zero', () => {
  const model = buildInspector({
    snapshot: snapshot({
      Mae: { value: null, reason: 'not recorded by source' },
      Mfe: { value: null, reason: 'not recorded by source' }
    }),
    currency: 'USD',
    artifact
  });
  assert.equal(value(model, 'Result', 'MAE'), undefined);
  assert.ok(model.notes.some((note) => /MAE\/MFE are not recorded by this run: not recorded by source\./
    .test(note)), 'the panel repeats the source reason');
});

test('indicator values come from the bar each fill was attached to', () => {
  const model = buildInspector({ snapshot: snapshot(), currency: 'USD', artifact });
  assert.equal(value(model, 'Indicators at entry', 'SMA'), '144.98');
  assert.equal(value(model, 'Indicators at entry', 'RSI'), '29.30', 'the newest sample at or before the bar');
  assert.equal(value(model, 'Indicators at entry', 'MACD'), '—', 'a series with no value yet prints a dash');
  assert.equal(value(model, 'Indicators at exit', 'SMA'), '144.98');
  assert.deepEqual(indicatorValuesAt(artifact, NaN), []);
});

test('an indicator that has no value before the bar is a dash, never a zero', () => {
  const early = indicatorValuesAt(artifact, at('2013-10-07T13:00:00Z'));
  assert.equal(early.find((row) => row.label === 'SMA').value, '—');
});

test('a symbol without a captured chart says what is missing instead of failing', () => {
  const model = buildInspector({
    snapshot: snapshot(),
    currency: 'USD',
    artifact: null,
    chartReason: 'The chart artifact of SPY R735QTJ8XC9X was not captured in this run.'
  });
  assert.equal(group(model, 'Signal'), undefined, 'no tag is claimed without an artifact');
  assert.equal(group(model, 'Indicators at entry'), undefined);
  assert.ok(model.notes.some((note) => /not captured/.test(note)));
  // The trade's own numbers still show; the chart only adds to them.
  assert.equal(value(model, 'Entry', 'Price'), '$144.80');
});

test('the bar a fill belongs to is the nearest plotted bar', () => {
  assert.equal(barAt(artifact, at(entryIso)).timeLocal, '2013-10-07T09:32:00-04:00');
  assert.equal(barAt(artifact, at('2013-10-07T13:32:20Z')).timeLocal, '2013-10-07T09:32:00-04:00');
  assert.equal(barAt(artifact, at('2013-10-07T23:00:00Z')).timeLocal, '2013-10-07T09:33:00-04:00');
  assert.equal(barAt({ bars: [] }, at(entryIso)), null);
});

test('a fill hangs from the last plotted bar at or before it', () => {
  const day = (n) => ({
    timeUtc: `2024-01-0${n}T00:00:00Z`,
    timeLocal: `2024-01-0${n}T00:00:00`
  });
  const daily = { bars: [day(2), day(3), day(4)] };

  assert.equal(barAt(daily, at('2024-01-03T15:30:00Z')).timeLocal, '2024-01-03T00:00:00',
    'past the gap midpoint is still the 3 January bucket');
  assert.equal(barAt(daily, at('2024-01-04T00:00:00Z')).timeLocal, '2024-01-04T00:00:00',
    'a bar boundary is that bar');
  assert.equal(barAt(daily, at('2024-01-01T12:00:00Z')).timeLocal, '2024-01-02T00:00:00',
    'a fill earlier than every bar takes the first bar');
  assert.equal(barAt({ bars: [] }, at('2024-01-03T00:00:00Z')), null);
});

test('a tag never comes from another fill on a wide bucket', () => {
  const artifact = {
    bars: [],
    range: { bucketSpanTicks: 864000000000 },
    markers: [{ timeUtc: '2024-01-01T15:00:00Z', tag: 'OTHER' }]
  };
  assert.equal(tagAt(artifact, at('2024-01-03T10:00:00Z')), '',
    'a marker two days away is not this fill, even inside the bucket tolerance');
  assert.equal(tagAt(artifact, at('2024-01-01T15:00:03Z')), 'OTHER',
    'a few seconds of stamp slack still accepts the fill’s own marker');
});
