// Node test for the Equity tab's lifecycle: a stale trades read must not republish the previous
// result's trades into the shared selection, and the tab must be able to take everything it created
// back down again (two charts, their resize observers and input listeners, the shade primitives, and
// its subscription to the selection store).
// Run with: node --test WLStyle.Studio.Tests/TestData/equity-tab.test.mjs
//
// equity.js is the real module; only fetch, the chart library and the DOM are stubbed.

import test from 'node:test';
import assert from 'node:assert/strict';

class StubElement {
  constructor(tag = 'div') {
    this.tagName = tag;
    this.className = '';
    this.textContent = '';
    this.title = '';
    this.hidden = false;
    this.children = [];
    this.listeners = {};
    this.clientWidth = 640;
    this.clientHeight = 260;
  }

  append(...nodes) {
    for (const node of nodes) {
      if (node && typeof node === 'object') node.parentNode = this;
    }
    this.children.push(...nodes);
  }

  replaceChildren(...nodes) {
    for (const node of this.children) {
      if (node && typeof node === 'object' && node.parentNode === this) node.parentNode = null;
    }
    this.children = [...nodes];
    for (const node of nodes) {
      if (node && typeof node === 'object') node.parentNode = this;
    }
  }

  /** What the browser's Node.contains answers, which is how a render knows it still owns the panel. */
  contains(node) {
    if (!node || typeof node !== 'object') return false;
    if (node === this) return true;
    return this.children.some((child) => child === node || (child && typeof child.contains === 'function'
      && child.contains(node)));
  }
  querySelectorAll(selector) {
    const matches = [];
    const walk = (node) => {
      if (!node || typeof node !== 'object') return;
      if (selector === '.chart' && String(node.className).split(' ').includes('chart')) matches.push(node);
      (node.children || []).forEach(walk);
    };
    this.children.forEach(walk);
    return matches;
  }
  setAttribute() {}
  addEventListener(name, callback) { (this.listeners[name] ||= []).push(callback); }
  removeEventListener() {}
}

globalThis.window = globalThis;
globalThis.location = { search: '', hostname: '127.0.0.1' };
globalThis.document = { cookie: '', createElement: (tag) => new StubElement(tag) };
globalThis.innerHeight = 900;

const observers = [];
class StubResizeObserver {
  constructor(callback) {
    this.callback = callback;
    this.observed = [];
    this.disconnected = false;
    observers.push(this);
  }

  observe(node) { this.observed.push(node); }
  disconnect() { this.disconnected = true; }
}
globalThis.ResizeObserver = StubResizeObserver;

/** The chart library surface equity.js and charts.js use, recording what was built and removed. */
function makeLibrary() {
  const built = { charts: [], primitives: [], detached: [], removed: 0, clicks: [] };
  const chart = () => {
    const instance = {
      addSeries: () => ({
        setData() {},
        attachPrimitive(primitive) { built.primitives.push(primitive); primitive.attached?.({ chart: instance }); },
        detachPrimitive(primitive) { built.detached.push(primitive); primitive.detached?.(); },
        priceScale: () => ({ applyOptions() {} })
      }),
      timeScale: () => ({ fitContent() {}, subscribeVisibleLogicalRangeChange() {}, unsubscribeVisibleLogicalRangeChange() {} }),
      applyOptions() {},
      remove() { built.removed += 1; }
    };
    built.charts.push(instance);
    return instance;
  };
  return {
    lib: { createChart: () => chart(), LineSeries: { type: 'Line' }, CandlestickSeries: { type: 'Candlestick' } },
    built
  };
}

const { lib, built } = makeLibrary();
globalThis.LightweightCharts = lib;

// A fetch router that can hold the trades read of one result until the test releases it.
const held = new Map();
// Curve reads the test keeps in flight, per result id.
const heldCurves = new Map();
const releaseCurve = (id) => {
  const waiting = heldCurves.get(id) || [];
  heldCurves.delete(id);
  for (const resolve of waiting) resolve();
};
const release = (id) => {
  const waiting = held.get(id) || [];
  held.delete(id);
  for (const resolve of waiting) resolve();
};
const response = (body) => ({
  ok: true,
  status: 200,
  headers: { get: (name) => (name.toLowerCase() === 'x-total-count' ? String(Array.isArray(body) ? body.length : 0) : null) },
  json: async () => body
});
const tradeRow = (id) => ({
  Symbol: 'SPY R735QTJ8XC9X',
  EntryTimeUtc: '2013-10-07T13:32:00Z',
  ExitTimeUtc: '2013-10-07T13:33:00Z',
  Quantity: 1, EntryPrice: 100, ExitPrice: 101, Fees: 1, EntryBasis: 100, NetProfit: 1, BarsHeld: 1, id
});

globalThis.fetch = async (url) => {
  if (/\/trades\?/.test(url)) {
    const id = /results\/([^/]+)\/trades/.exec(url)[1];
    if (held.has(id)) {
      await new Promise((resolve) => held.set(id, [...(held.get(id) || []), resolve]));
    }
    return response([tradeRow(id)]);
  }
  if (/\/curve\?/.test(url)) {
    const curveId = /results\/([^/]+)\/curve/.exec(url)[1];
    if (heldCurves.has(curveId)) {
      await new Promise((resolve) => heldCurves.set(curveId, [...(heldCurves.get(curveId) || []), resolve]));
    }
    return response([
      { timeUtc: '2013-10-07T13:31:00Z', equity: 100000, drawdown: 0, drawdownPercent: 0 },
      { timeUtc: '2013-10-07T13:32:00Z', equity: 100001, drawdown: 0, drawdownPercent: 0 },
      { timeUtc: '2013-10-07T13:33:00Z', equity: 100002, drawdown: 0, drawdownPercent: 0 }
    ]);
  }
  return response({});
};

const { renderEquity } = await import('../../WLStyle.Studio/wwwroot/js/sections/equity.js');
const { forgetCurve } = await import('../../WLStyle.Studio/wwwroot/js/api.js');
const { beginResultLoad } = await import('../../WLStyle.Studio/wwwroot/js/result-generation.js');
const { selection } = await import('../../WLStyle.Studio/wwwroot/js/selection.js');

const doc = {
  scoreCard: {
    availability: 'available',
    equityAndDrawdownCurve: { availability: 'available', unit: 'USD' }
  },
  configuration: { accountCurrency: 'USD' }
};
const settle = async (times = 6) => {
  for (let index = 0; index < times; index += 1) {
    await new Promise((resolve) => setImmediate(resolve));
  }
};

test('a trades read that lands after a result change is ignored', async () => {
  selection.clear();
  selection.setTrades([]);
  held.set('run-a', []);
  beginResultLoad('run-a');

  const panel = new StubElement('section');
  const mounting = renderEquity(panel, doc, 'run-a');
  await settle();
  assert.equal(selection.list().length, 0, 'nothing is published while the read is in flight');

  // The reader switches result: the app bumps the generation the view was built for, then the old
  // trades request finally answers.
  beginResultLoad('run-b');
  release('run-a');
  await mounting;
  await settle();

  assert.equal(selection.list().length, 0,
    'the previous result’s trades never enter the store after a result change');
  assert.equal(selection.get(), null);
});

test('the live result still publishes its trades', async () => {
  selection.clear();
  selection.setTrades([]);
  beginResultLoad('run-b');
  const panel = new StubElement('section');
  await renderEquity(panel, doc, 'run-b');
  assert.equal(selection.list().length, 1, 'the current result’s trades do enter the store');
});

test('destroy takes the charts, observers, primitives and subscription back down', async () => {
  selection.clear();
  selection.setTrades([]);
  beginResultLoad('run-c');
  const panel = new StubElement('section');
  const before = {
    charts: built.charts.length,
    removed: built.removed,
    primitives: built.primitives.length,
    detached: built.detached.length,
    observers: observers.length
  };
  const controller = await renderEquity(panel, doc, 'run-c');
  await settle();

  assert.equal(typeof controller.destroy, 'function', 'the tab hands back a teardown');
  const owning = built.charts.slice(before.charts);
  const ownObservers = observers.slice(before.observers);
  assert.equal(owning.length, 2, 'two curves, two charts');
  assert.equal(ownObservers.length, 2, 'each curve observes its own box');
  assert.equal(built.primitives.length - before.primitives, 2, 'both curves carry a shade');

  controller.destroy();
  assert.equal(built.removed - before.removed, 2, 'both charts are removed');
  assert.equal(built.detached.length - before.detached, 2, 'both shade primitives are detached');
  assert.deepEqual(ownObservers.map((observer) => observer.disconnected), [true, true],
    'both resize observers are disconnected');
  assert.equal(ownObservers.every((observer) => observer.observed.length === 1), true,
    'each observer watched the box it was told to');
  assert.equal(panel.children.length, 0, 'the panel is emptied');

  // The store subscription is gone: a later selection cannot repaint the removed panel.
  const spans = built.primitives.slice(before.primitives).map((primitive) => {
    let calls = 0;
    const setSpan = primitive.setSpan;
    primitive.setSpan = (value) => { calls += 1; return setSpan.call(primitive, value); };
    return () => calls;
  });
  selection.selectNearest(Math.floor(Date.parse('2013-10-07T13:32:00Z') / 1000));
  await settle(2);
  assert.deepEqual(spans.map((count) => count()), [0, 0], 'nothing is repainted after teardown');
});

// A result change can mount the new result's Equity view into the same panel while the old result's
// curve request is still in flight. When that stale request answers, the app destroys the controller
// it got back; the placeholder must take down what that abandoned render owns and nothing else, or it
// wipes the view the reader is now looking at.
test('a stale render answering late leaves the newer result’s panel alone', async () => {
  selection.clear();
  selection.setTrades([]);
  heldCurves.set('run-a', []);
  forgetCurve('run-a');
  beginResultLoad('run-a');

  const panel = new StubElement('section');
  const stale = renderEquity(panel, doc, 'run-a');
  await settle();
  assert.equal(panel.children.length, 1, 'the first result has its card in the panel');

  // Result B: the app destroys what it could and mounts B's view into the same panel.
  beginResultLoad('run-b');
  panel.replaceChildren();
  const live = await renderEquity(panel, doc, 'run-b');
  await settle();
  const liveChildren = [...panel.children];
  assert.equal(liveChildren.length, 1, 'the second result is what the reader sees');

  // A's curve finally answers; the app sees its mount is stale and disposes what it got.
  releaseCurve('run-a');
  const staleController = await stale;
  const before = {
    removed: built.removed,
    charts: built.charts.length,
    detached: built.detached.length
  };
  staleController.destroy();
  await settle();

  assert.deepEqual(panel.children, liveChildren,
    'the stale render must not clear the panel the newer result is using');
  assert.equal(built.charts.length - before.charts, 0, 'and it built no charts of its own to remove');
  assert.equal(built.detached.length - before.detached, 0);

  // The live view still works: its own teardown empties the panel it does own.
  live.destroy();
  assert.equal(panel.children.length, 0, 'the live view still owns and clears its panel');
});

test('an abandoned render clears its own card and nothing else', async () => {
  selection.clear();
  selection.setTrades([]);
  heldCurves.set('run-d', []);
  beginResultLoad('run-d');

  const own = new StubElement('section');
  const abandoned = renderEquity(own, doc, 'run-d');
  await settle();

  // The result changes: the card this render made is no longer the panel's content.
  beginResultLoad('run-e');
  releaseCurve('run-d');
  const controller = await abandoned;
  controller.destroy();
  await settle();
  assert.equal(own.children.length, 0, 'a card the render still owns is cleared as before');
});
