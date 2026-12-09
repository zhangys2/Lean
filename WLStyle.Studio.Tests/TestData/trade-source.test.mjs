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
