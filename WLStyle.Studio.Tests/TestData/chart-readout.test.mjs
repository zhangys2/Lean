// Node unit test for the crosshair readout. Run with:
//   node --test WLStyle.Studio.Tests/TestData/chart-readout.test.mjs
// The model is pure, and the renderer is driven against a tiny fake DOM so the test can assert the
// exact text the user sees without a browser.

import test from 'node:test';
import assert from 'node:assert/strict';
import {
  buildReadout,
  createReadout,
  formatOscillator,
  formatPercent,
  formatPrice,
  formatTimeLabel,
  formatVolume,
  frameAt
} from '../../WLStyle.Studio/wwwroot/js/sections/chart-readout.js';

const iso = (minute) => `2013-10-07T09:${String(minute).padStart(2, '0')}:00-04:00`;
const seconds = (minute) => Math.floor(Date.parse(iso(minute)) / 1000);

const bars = [
  { time: seconds(31), timeLocal: iso(31), open: 100, high: 101, low: 99, close: 100.5, volume: 1000 },
  { time: seconds(32), timeLocal: iso(32), open: 100.5, high: 102, low: 100, close: 101, volume: 2500 },
  { time: seconds(33), timeLocal: iso(33), open: 101, high: 101.5, low: 98, close: 99, volume: null }
];
const series = [
  { title: 'SMA', familyName: 'SMA', points: [{ time: seconds(31), value: 100.25 }, { time: seconds(32), value: 100.75 }] },
  { title: 'RSI', familyName: 'RSI', points: [{ time: seconds(33), value: 42.5 }] }
];
const source = buildReadout({ bars, series, timeZone: 'America/New_York' });

test('the time label is the exchange clock, not the browser clock', () => {
  assert.equal(formatTimeLabel('2013-10-07T09:31:00-04:00', 'America/New_York'), '2013-10-07 09:31');
  assert.equal(formatTimeLabel('2013-10-07T09:31:00-04:00', 'Europe/Berlin'), '2013-10-07 15:31');
  assert.equal(formatTimeLabel('2013-10-07T09:31:00-04:00'), '2013-10-07 09:31', 'no zone falls back');
  assert.equal(formatTimeLabel('2013-10-07T09:31:00-04:00', 'Not/AZone'), '2013-10-07 09:31',
    'an unknown zone falls back to the artifact text');
  assert.equal(formatTimeLabel(null, 'America/New_York'), '—');
});

test('numbers carry their units and never invent digits', () => {
  assert.equal(formatPrice(144.764431638), '144.76', 'prices read like the price axis');
  assert.equal(formatPrice(101), '101.00');
  assert.equal(formatPrice(null), '—');
  assert.equal(formatOscillator(59.1234), '59.123');
  assert.equal(formatOscillator(-0.00414), '-0.00414');
  assert.equal(formatOscillator(-0.039582), '-0.0396');
  assert.equal(formatOscillator(0.0000123), '0.00001');
  assert.equal(formatOscillator(null), '—');
  assert.equal(formatPercent(1.234), '+1.23%');
  assert.equal(formatPercent(-0.5), '-0.50%');
  assert.equal(formatPercent(0), '0.00%');
  assert.equal(formatPercent(null), '—');
  assert.equal(formatVolume(944284), '944,284');
  assert.equal(formatVolume(null), '—');
});

test('each frame reads O/H/L/C, change against the previous close and the bar volume', () => {
  const first = frameAt(source, seconds(31));
  assert.equal(first.changePercent, null, 'the first bar has nothing to compare with');
  assert.equal(first.volume, 1000);
  const second = frameAt(source, seconds(32));
  assert.ok(Math.abs(second.changePercent - (0.5 / 100.5) * 100) < 1e-9);
  assert.equal(second.timeLabel, '2013-10-07 09:32');
  assert.equal(second.open, 100.5);
  assert.equal(second.close, 101);
  const third = frameAt(source, seconds(33));
  assert.equal(third.volume, null, 'a bar without volume keeps a null, never a zero');
  assert.ok(third.changePercent < 0);
});

test('indicator values follow the cursor and fall back to a dash', () => {
  const second = frameAt(source, seconds(32));
  assert.deepEqual(second.indicators.map((entry) => entry.title), ['SMA', 'RSI']);
  assert.equal(second.indicators[0].value, 100.75);
  assert.equal(second.indicators[1].value, null, 'RSI has no point at this minute');
  const third = frameAt(source, seconds(33));
  assert.equal(third.indicators[0].value, null);
  assert.equal(third.indicators[1].value, 42.5);
});

test('a cursor between bars shows the bar before it, and no cursor shows the last bar', () => {
  assert.equal(frameAt(source, seconds(32) + 30).time, seconds(32));
  assert.equal(frameAt(source, seconds(31) - 600).time, seconds(31), 'before the first bar');
  assert.equal(frameAt(source, null).time, seconds(33), 'at rest shows the newest bar');
  assert.equal(frameAt(source, seconds(33) + 600).time, seconds(33), 'past the end');
  assert.equal(frameAt({ times: [], frames: new Map() }, 5), null);
});

// Minimal DOM: enough for the renderer, and it records the text nodes it receives.
function fakeDom() {
  const node = (tag) => ({
    tag,
    className: '',
    textContent: '',
    children: [],
    classList: {
      values: new Set(),
      toggle(name, on) { if (on) this.values.add(name); else this.values.delete(name); },
      contains(name) { return this.values.has(name); }
    },
    attributes: {},
    setAttribute(name, value) { this.attributes[name] = String(value); },
    append(...children) { this.children.push(...children); },
    replaceChildren(...children) { this.children = [...children]; }
  });
  const document = {
    createElement: (tag) => node(tag),
    createTextNode: (value) => ({ tag: '#text', textContent: String(value) })
  };
  return { text: (value) => ({ tag: '#text', textContent: String(value) }), document, node };
}

/** Flattens a fake subtree into the text a browser would paint, in order. */
function flatten(node) {
  if (node.tag === '#text') return node.textContent;
  const own = node.children.length === 0 ? node.textContent : '';
  return own + node.children.map(flatten).join('');
}

test('the legend renders plain text nodes for the last bar and follows the cursor', () => {
  const dom = fakeDom();
  const host = dom.node('div');
  host.ownerDocument = dom.document;
  const readout = createReadout(host, source);

  assert.equal(host.children.length, 1, 'one legend element is appended to the host');
  const element = host.children[0];
  assert.equal(element.className, 'chart-readout');
  assert.equal(element.attributes.role, 'status', 'the legend is announced politely');
  assert.equal(element.attributes['aria-live'], 'off');
  assert.equal(element.hidden, false);

  const atRest = flatten(element);
  assert.match(atRest, /2013-10-07 09:33/);
  assert.match(atRest, /O 101\.00  H 101\.50  L 98\.00  C 99\.00/);
  assert.match(atRest, /Vol —/, 'a null volume prints a dash');
  assert.match(atRest, /RSI 42\.50/);
  assert.match(atRest, /SMA —/, 'a missing indicator value prints a dash');

  readout.update(seconds(32));
  const hovered = flatten(element);
  assert.match(hovered, /2013-10-07 09:32/);
  assert.match(hovered, /SMA 100\.75/, 'a price-family value prints as a price');
  assert.match(hovered, /RSI —/);
  assert.match(hovered, /Vol 2,500/);
  assert.match(hovered, /\+0\.50%/);
  const change = element.children.find((child) => child.className.includes('readout-change'));
  assert.ok(change.classList.contains('readout-up'));
  assert.ok(!change.classList.contains('readout-down'));

  readout.update(seconds(33));
  assert.ok(change.classList.contains('readout-down'), 'a fall colours the change');
  assert.ok(!change.classList.contains('readout-up'));

  readout.destroy();
  assert.deepEqual(host.children, [], 'the destroy path clears the host');
});
