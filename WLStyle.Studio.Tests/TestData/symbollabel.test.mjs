// Node tests for symbollabel.js: the ticker on screen, the full id in the tooltip, and the id
// shown only when two symbols in the same view share a ticker.
import test from 'node:test';
import assert from 'node:assert/strict';
import { tickerOf, symbolLabels } from '../../WLStyle.Studio/wwwroot/js/symbollabel.js';

test('tickerOf takes the first whitespace-separated token', () => {
  assert.equal(tickerOf('SPY R735QTJ8XC9X'), 'SPY');
  assert.equal(tickerOf('SPY'), 'SPY');
  assert.equal(tickerOf('  QQQ   R735QTJ8XC9X '), 'QQQ');
  assert.equal(tickerOf(''), '');
  assert.equal(tickerOf(null), '');
});

test('a lone symbol shows its ticker with the full id in the tooltip', () => {
  const labels = symbolLabels(['SPY R735QTJ8XC9X', 'QQQ R735QTJ8XC9X']);
  assert.deepEqual(labels.get('SPY R735QTJ8XC9X'), { label: 'SPY', title: 'SPY R735QTJ8XC9X' });
  assert.deepEqual(labels.get('QQQ R735QTJ8XC9X'), { label: 'QQQ', title: 'QQQ R735QTJ8XC9X' });
});

test('two symbols that share a ticker show the full id so the rows stay told apart', () => {
  const labels = symbolLabels(['SPY R735QTJ8XC9X', 'SPY ABCD1234', 'QQQ R735QTJ8XC9X']);
  assert.deepEqual(labels.get('SPY R735QTJ8XC9X'), { label: 'SPY R735QTJ8XC9X', title: 'SPY R735QTJ8XC9X' });
  assert.deepEqual(labels.get('SPY ABCD1234'), { label: 'SPY ABCD1234', title: 'SPY ABCD1234' });
  // The unrelated ticker is unaffected.
  assert.deepEqual(labels.get('QQQ R735QTJ8XC9X'), { label: 'QQQ', title: 'QQQ R735QTJ8XC9X' });
});

test('the ticker comparison is case-insensitive but the label keeps the source spelling', () => {
  const labels = symbolLabels(['spy R735QTJ8XC9X', 'SPY ABCD1234']);
  assert.equal(labels.get('spy R735QTJ8XC9X').label, 'spy R735QTJ8XC9X');
  assert.equal(labels.get('SPY ABCD1234').label, 'SPY ABCD1234');
});

test('empty and missing input yield no labels', () => {
  assert.equal(symbolLabels(null).size, 0);
  assert.equal(symbolLabels([]).size, 0);
  assert.equal(symbolLabels(['', '  ']).size, 0);
});
