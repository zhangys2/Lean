// Node unit test for the strategy source a closed trade names. Run with:
//   node --test WLStyle.Studio.Tests/TestData/trade-source.test.mjs
// The Studio test project runs the same command (TradeSourceDisplayTests.NodeSourceFormatterTestPasses).
//
// The value is a place, not a link: the Trades table and the inspector both print `File.cs:line` from
// the one formatter, and anything that is not a recorded place prints as nothing at all.

import test from 'node:test';
import assert from 'node:assert/strict';
import { sourceText } from '../../WLStyle.Studio/wwwroot/js/format.js';
import { normalizeTrade } from '../../WLStyle.Studio/wwwroot/js/selection.js';
import { buildInspector } from '../../WLStyle.Studio/wwwroot/js/sections/inspector-model.js';

const row = (overrides = {}) => ({
  Symbol: 'SPY R735QTJ8XC9X',
  EntryTimeUtc: '2013-10-07T13:32:00Z',
  ExitTimeUtc: '2013-10-07T13:33:00Z',
  Quantity: 1,
  EntryPrice: 144.799016702,
  ExitPrice: 144.712554042,
  Fees: 2,
  EntryBasis: 144.799016702,
  NetProfit: -2.08646266,
  BarsHeld: 1,
  ...overrides
});

const trade = (overrides) => normalizeTrade(row(overrides));

const rowsOf = (group) => (group ? group.rows.map((entry) => [entry.label, entry.value]) : []);

test('a recorded source prints as file name and line', () => {
  assert.equal(sourceText({ file: 'SmaCrossWLStyle.cs', line: 42 }), 'SmaCrossWLStyle.cs:42');
});

test('no source prints as nothing', () => {
  for (const value of [null, undefined, {}, { file: 'a.cs' }, { line: 3 }, 'a.cs:3', 12, []]) {
    assert.equal(sourceText(value), null);
  }
});

test('a line that is not a positive integer is not a place', () => {
  for (const line of [0, -1, 1.5, '12', null, NaN]) {
    assert.equal(sourceText({ file: 'a.cs', line }), null);
  }
});

test('a control character anywhere in the name is not a plain file name', () => {
  // `char.IsControl` in the importer rejects every code point of Unicode category Cc: C0, DEL, and the
  // C1 range a document could carry without ever reaching the importer.
  const controls = [];
  for (let code = 0x00; code <= 0x1f; code++) controls.push(code);
  controls.push(0x7f);
  for (let code = 0x80; code <= 0x9f; code++) controls.push(code);
  for (const code of controls) {
    const character = String.fromCharCode(code);
    for (const file of [`a${character}b.cs`, `${character}ab.cs`, `ab.cs${character}`]) {
      assert.equal(sourceText({ file, line: 1 }), null, `U+${code.toString(16).padStart(4, '0')}`);
    }
  }
});

test('a name that is printable to the importer is still a plain file name', () => {
  // The view holds the importer's rule and no broader one: a printable non-ASCII name passes both.
  assert.equal(sourceText({ file: 'Sma\u00a0Cross.cs', line: 7 }), 'Sma\u00a0Cross.cs:7');
  assert.equal(sourceText({ file: 'СмаКросс.cs', line: 7 }), 'СмаКросс.cs:7');
});

test('a supplementary-plane character is one scalar, not a surrogate', () => {
  // The importer decodes scalars, and so does `for…of` here: a well-formed pair is one character,
  // so a strategy file whose name carries an emoji or a CJK Extension B character still has a place.
  for (const file of ['Sma\u{1F600}Cross.cs', '\u{20000}Momentum.cs', 'Sma\u00a0\u{1F600}.cs']) {
    assert.equal(sourceText({ file, line: 7 }), `${file}:7`, JSON.stringify(file));
    assert.deepEqual(trade({ EntrySource: { file, line: 7 } }).entrySource, { file, line: 7 },
      JSON.stringify(file));
  }
});

test('an unpaired surrogate is not a character and not a name', () => {
  // `\p{Cs}` matches a lone surrogate code unit, which is exactly what the importer refuses to decode.
  for (const file of ['Sma\ud800Cross.cs', 'Sma\udc00Cross.cs', '\ud83d.cs']) {
    assert.equal(sourceText({ file, line: 1 }), null, JSON.stringify(file));
    assert.equal(trade({ EntrySource: { file, line: 1 } }).entrySource, null, JSON.stringify(file));
  }
});

test('a line beyond the importer\'s 32-bit bound is not a place', () => {
  // The importer reads the line with `TryGetInt32`, so anything past Int32.MaxValue was never recorded.
  for (const line of [2147483648, 4294967296, 9999999999, Number.MAX_SAFE_INTEGER]) {
    assert.equal(sourceText({ file: 'a.cs', line }), null, String(line));
    assert.equal(trade({ EntrySource: { file: 'a.cs', line } }).entrySource, null, String(line));
  }
  assert.equal(sourceText({ file: 'a.cs', line: 2147483647 }), 'a.cs:2147483647');
});

test('the API casing and the raw export casing both normalize to one shape', () => {
  assert.deepEqual(
    trade({ EntrySource: { file: 'SmaCrossWLStyle.cs', line: 42 }, ExitSource: { File: 'SmaCrossWLStyle.cs', Line: 87 } })
      .entrySource,
    { file: 'SmaCrossWLStyle.cs', line: 42 });
  assert.deepEqual(
    trade({ EntrySource: { file: 'SmaCrossWLStyle.cs', line: 42 } }).exitSource,
    null,
    'a trade whose closing order has no recorded place carries none');
});

test('a normalized trade the API left without sources has neither', () => {
  const plain = trade();
  assert.equal(plain.entrySource, null);
  assert.equal(plain.exitSource, null);
});

test('a malformed source is dropped rather than displayed', () => {
  const hostile = [
    { file: '/etc/passwd', line: 1 },
    { file: '..\\SmaCrossWLStyle.cs', line: 1 },
    { file: 'Sma\u2215Cross.cs', line: 1 },
    { file: '', line: 1 },
    { file: 'SmaCrossWLStyle.cs', line: 0 },
    { file: 'SmaCrossWLStyle.cs', line: -4 },
    { file: 12, line: 1 }
  ];
  for (const entrySource of hostile) {
    assert.equal(trade({ EntrySource: entrySource }).entrySource, null, JSON.stringify(entrySource));
  }
});

test('the inspector shows the source beside the fill it belongs to', () => {
  const snapshot = {
    index: 0,
    count: 1,
    trade: trade({
      EntrySource: { file: 'SmaCrossWLStyle.cs', line: 42 },
      ExitSource: { file: 'SmaCrossWLStyle.cs', line: 87 }
    })
  };
  const { groups } = buildInspector({ snapshot });
  const entry = groups.find((group) => group.title === 'Entry');
  const exit = groups.find((group) => group.title === 'Exit');
  assert.deepEqual(rowsOf(entry).filter(([label]) => label === 'Source'), [['Source', 'SmaCrossWLStyle.cs:42']]);
  assert.deepEqual(rowsOf(exit).filter(([label]) => label === 'Source'), [['Source', 'SmaCrossWLStyle.cs:87']]);
  // The place is a note about the fill, not a link out of the panel.
  const note = entry.rows.find((entryRow) => entryRow.label === 'Source');
  assert.equal(note.href, undefined);
});

test('a trade without a recorded place adds no source row', () => {
  const snapshot = { index: 0, count: 1, trade: trade() };
  const { groups } = buildInspector({ snapshot });
  for (const title of ['Entry', 'Exit']) {
    assert.deepEqual(
      rowsOf(groups.find((group) => group.title === title)).filter(([label]) => label === 'Source'),
      [],
      `${title} must not invent a source row`);
  }
});
