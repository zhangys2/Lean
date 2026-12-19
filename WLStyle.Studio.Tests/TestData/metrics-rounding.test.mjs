// Node tests for the workspace page's display rounding of long raw metric values (D2): the value
// is rounded for display and the full source text stays in the tooltip, so a wide table never
// needs sideways scrolling to show the value. Short values and non-numeric text are untouched.
// Run with: node --test WLStyle.Studio.Tests/TestData/metrics-rounding.test.mjs
//
// metrics.js is the real module; only the DOM and the page location are stubbed (api.js reads
// window.location at import time).
import test from 'node:test';
import assert from 'node:assert/strict';

globalThis.window = globalThis;
globalThis.location = { search: '', hostname: '127.0.0.1' };
globalThis.document = {
  createElement: (tag) => ({ tagName: tag, textContent: '', title: '', className: '' })
};

const { rawDisplay } = await import('../../WLStyle.Studio/wwwroot/js/sections/metrics.js');

test('a short raw value is shown as-is with itself as the tooltip', () => {
  const span = rawDisplay('100000');
  assert.equal(span.textContent, '100000');
  assert.equal(span.title, '100000');
});

test('a value at the length limit is shown as-is', () => {
  const span = rawDisplay('123456789012');
  assert.equal(span.textContent, '123456789012');
  assert.equal(span.title, '123456789012');
});

test('a long number is rounded for display with the full text in the tooltip', () => {
  const span = rawDisplay('1234567890123');
  assert.equal(span.textContent, '1234570000000');
  assert.equal(span.title, '1234567890123');
});

test('a long small decimal is rounded to six significant digits, full text in the tooltip', () => {
  const span = rawDisplay('0.000012345678901234567');
  assert.equal(span.textContent, '0.0000123457');
  assert.equal(span.title, '0.000012345678901234567');
});

test('a long non-numeric text is not rounded away', () => {
  const span = rawDisplay('abcdefghijklmnop');
  assert.equal(span.textContent, 'abcdefghijklmnop');
  assert.equal(span.title, 'abcdefghijklmnop');
});

test('an empty value keeps the not-recorded rendering', () => {
  const span = rawDisplay('');
  assert.equal(span.textContent, 'not recorded');
});
