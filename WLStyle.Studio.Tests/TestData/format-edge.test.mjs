import test from 'node:test';
import assert from 'node:assert/strict';
import { edgeNumber, number } from '../../WLStyle.Studio/wwwroot/js/format.js';

test('signed and unsigned zero have one display value', () => {
  assert.equal(edgeNumber(-0), '0');
  assert.equal(edgeNumber(0), '0');
});

test('a tiny nonzero loss keeps significant digits and never becomes negative zero', () => {
  assert.equal(edgeNumber(-0.00003), '-0.00003');
  assert.notEqual(edgeNumber(-0.00003), edgeNumber(0));
});

test('ordinary edges keep the shared compact number formatting', () => {
  assert.equal(edgeNumber(-12.34567), number(-12.34567, 4));
  assert.equal(edgeNumber(5), number(5, 4));
});
