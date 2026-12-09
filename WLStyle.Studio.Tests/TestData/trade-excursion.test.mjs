// Node unit test for the MAE/MFE cell text the Trades table and the trade inspector print. Run with:
//   node --test WLStyle.Studio.Tests/TestData/trade-excursion.test.mjs
// The Studio test project runs the same command (TradesExcursionTests.NodeExcursionFormatterTestPasses).
//
// The path under test is the real one: a row as the API serves it (SourceValues) is normalized once
// into the trade the linked views share, and that trade is formatted by the one rule both views use.

import test from 'node:test';
import assert from 'node:assert/strict';
import { excursionText } from '../../WLStyle.Studio/wwwroot/js/format.js';
import { normalizeTrade } from '../../WLStyle.Studio/wwwroot/js/selection.js';

const source = (value, reason = null) => ({ value, reason });
const row = (overrides) => normalizeTrade({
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
const cell = (trade, percentKey, amountKey, currency = 'USD') => excursionText(trade[percentKey], trade[amountKey], currency);

test('a recorded excursion shows the percentage and the currency amount', () => {
  const trade = row({ Mae: source(-2.08646266), MaePercent: source(-1.440937036398522) });
  const text = cell(trade, 'maePercent', 'mae');
  assert.equal(text, '-1.4409% · -$2.09');
});

test('a recorded zero is a measurement, not a missing value', () => {
  const trade = row({ Mfe: source(0), MfePercent: source(0) });
  assert.equal(cell(trade, 'mfePercent', 'mfe'), '0% · $0.00');
});

test('an excursion the run did not record is unavailable, never zero', () => {
  const trade = row({});
  assert.equal(cell(trade, 'maePercent', 'mae'), null);
  assert.equal(excursionText(null, null, 'USD'), null);
  // The API's way of saying so is a SourceValue with no value and a reason.
  const refused = row({ Mae: source(null, 'not recorded by source'), MaePercent: source(null, 'not recorded by source') });
  assert.equal(cell(refused, 'maePercent', 'mae'), null);
  assert.equal(refused.excursionReason, 'not recorded by source');
});

test('a raw export with bare numbers reads the same as the API shape', () => {
  const raw = row({
    Mae: -2.08646266, MaePercent: -1.440937036398522,
    Mfe: 0, MfePercent: 0
  });
  const api = row({
    Mae: source(-2.08646266), MaePercent: source(-1.440937036398522),
    Mfe: source(0), MfePercent: source(0)
  });
  assert.equal(cell(raw, 'maePercent', 'mae'), cell(api, 'maePercent', 'mae'));
  assert.equal(cell(raw, 'mfePercent', 'mfe'), cell(api, 'mfePercent', 'mfe'));
});

test('one side alone still renders', () => {
  const amountOnly = row({ Mae: source(12.5) });
  assert.equal(cell(amountOnly, 'maePercent', 'mae'), '$12.50');
  const percentOnly = row({ MaePercent: source(-2) });
  assert.equal(cell(percentOnly, 'maePercent', 'mae'), '-2%');
});

test('an unknown account currency falls back to the code', () => {
  const trade = row({ Mae: source(3) });
  assert.ok(cell(trade, 'maePercent', 'mae', 'XYZ').includes('XYZ'));
});
