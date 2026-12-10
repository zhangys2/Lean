// Node unit test for the pure MAE/MFE cell formatting. Run with:
//   node --test WLStyle.Studio.Tests/TestData/trade-excursion.test.mjs
// The Studio test project runs the same command (TradesExcursionTests.NodeExcursionFormatterTestPasses).

import test from 'node:test';
import assert from 'node:assert/strict';
import { excursion } from '../../WLStyle.Studio/wwwroot/js/format.js';

const source = (value, reason = null) => ({ value, reason });

test('a recorded excursion shows the percentage and the currency amount', () => {
  const text = excursion(source(-1.4409), source(-2.08646266), 'USD');
  assert.ok(text.startsWith('-1.4409% · '), text);
  assert.ok(text.includes('2.09'), text);
});

test('both fields absent is unavailable, never zero', () => {
  assert.equal(excursion(source(null, 'not recorded by source'), source(null, 'not recorded by source'), 'USD'), null);
  assert.equal(excursion(undefined, undefined, 'USD'), null);
});

test('a recorded zero stays a value', () => {
  const text = excursion(source(0), source(0), 'USD');
  assert.ok(text.startsWith('0% · '), text);
  assert.ok(text.includes('0.00'), text);
});

test('one side alone still renders', () => {
  assert.equal(excursion(source(null), source(12.5), 'USD').startsWith('$'), true);
  assert.equal(excursion(source(-2), source(null), 'USD'), '-2%');
});

test('an unknown account currency falls back to the code', () => {
  assert.ok(excursion(source(null), source(3), 'XYZ').includes('XYZ'));
});
