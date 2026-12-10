// App-level test for the Equity tab's lifecycle: it now hands the page a controller, so leaving the
// tab or changing the result must tear it down (two charts, their observers, the shade primitives and
// its subscription) and returning must mount a fresh one.
// Run with: node --test WLStyle.Studio.Tests/TestData/equity-tab-lifecycle.test.mjs
// It boots the real app.js in a VM against a stubbed DOM, the same way the Charts tab test does.

import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const testsDirectory = path.dirname(fileURLToPath(import.meta.url));
import { createSelectionStore } from '../../WLStyle.Studio/wwwroot/js/selection.js';

const appPath = path.join(testsDirectory, '..', '..', 'WLStyle.Studio', 'wwwroot', 'js', 'app.js');

class StubElement {
  constructor(id = '') {
    this.id = id;
    this.value = '';
    this.textContent = '';
    this.hidden = false;
    this.children = [];
    this.attributes = {};
    this.listeners = {};
  }

  set innerHTML(value) {
    this._innerHTML = value;
    if (value === '') this.children = [];
  }

  get innerHTML() { return this._innerHTML || ''; }
  setAttribute(name, value) { this.attributes[name] = value; }
  addEventListener(name, callback) { this.listeners[name] = callback; }
  append(...children) { this.children.push(...children); }
  focus() {}
  replaceChildren(...children) { this.children = [...children]; }
}

const settle = () => new Promise((resolve) => setImmediate(resolve));

async function boot({ holdEquity = false } = {}) {
  const source = (await readFile(appPath, 'utf8'))
    .replace(/^import .*;[ \t]*\r?\n/gm, '') + '\nglobalThis.__appState = state;';
  const elements = new Map();
  const getElementById = (id) => {
    if (!elements.has(id)) elements.set(id, new StubElement(id));
    return elements.get(id);
  };
  const document = { getElementById, createElement: (tag) => new StubElement(tag) };
  const window = {
    location: { href: 'http://studio.local/#metrics', hash: '#metrics' },
    history: {
      replaceState(_state, _title, value) {
        const next = new URL(value);
        window.location.href = next.href;
        window.location.hash = next.hash;
      }
    },
    addEventListener() {}
  };
  const equity = { mounts: 0, destroys: 0, ids: [], panel: null, holding: null };
  let generation = 0;
  const context = {
    document,
    window,
    URL,
    Map,
    Set,
    captureSessionGeneration: () => 0,
    isSessionCurrent: () => true,
    isStaleSessionRequest: (error) => error?.name === 'StaleSessionRequestError',
    beginResultLoad(id) { generation += 1; return generation; },
    resultGeneration: () => generation,
    isCurrentResult: (captured) => captured === generation,
    getResult: async (id) => ({
      run: { id: id || 'run-a', status: 'completed' },
      configuration: {},
      scoreCard: {}
    }),
    isFixtureMode: () => false,
    listResults: async () => [{ id: 'run-a', label: 'Run A' }, { id: 'run-b', label: 'Run B' }],
    login: async () => {},
    selectedResultId: () => 'run-a',
    dateTime: (value) => value || '',
    pick: (object, camel, pascal) => object?.[camel] ?? object?.[pascal],
    clear: (element) => { element.children = []; element.textContent = ''; element.innerHTML = ''; },
    sourceSpan: () => new StubElement('source'),
    renderMetrics() {},
    renderTrades() {},
    renderNsf() {},
    renderReturns() {},
    mountOptimizer: async () => ({ destroy() {} }),
    selection: createSelectionStore(),
    forgetTrades() {},
    forgetCharts() {},
    retainTrades() {},
    retainCharts() {},
    forgetCurve() {},
    retainCurve() {},
    mountInspector: () => ({ destroy() {} }),
    mountCharts: async () => ({ destroy() {} }),
    renderEquity: async (panel, _doc, id) => {
      equity.mounts += 1;
      equity.ids.push(id);
      equity.panel = panel;
      const chart = new StubElement('chart-stub');
      panel.append(chart);
      if (holdEquity && !equity.holding) {
        // A render that is still in flight: the test decides when it answers.
        await new Promise((resolve) => { equity.holding = resolve; });
      }
      return {
        destroy() {
          equity.destroys += 1;
          panel.replaceChildren();
        }
      };
    }
  };
  vm.runInNewContext(source, context, { filename: appPath });
  await settle();
  await settle();
  return { equity, elements, context };
}

function click(tab, elements) {
  elements.get(`tab-${tab}`).listeners.click();
}

test('leaving the Equity tab destroys it, and returning mounts a fresh one', async () => {
  const { equity, elements } = await boot();
  assert.equal(equity.mounts, 0, 'the equity tab is not mounted at startup');

  click('equity', elements);
  await settle();
  assert.equal(equity.mounts, 1);
  assert.equal(equity.destroys, 0);
  assert.equal(equity.panel.children.length, 1, 'the curves are in the panel');

  click('metrics', elements);
  await settle();
  assert.equal(equity.destroys, 1, 'leaving the tab tears the equity view down');
  assert.equal(equity.panel.children.length, 0, 'the destroy path empties the panel');

  click('equity', elements);
  await settle();
  assert.equal(equity.mounts, 2, 'coming back mounts a new view instead of reusing a stale one');
  assert.equal(equity.destroys, 1);
  assert.equal(equity.panel.children.length, 1);
});

test('changing the result destroys the equity view before the new run loads', async () => {
  const { equity, elements } = await boot();
  click('equity', elements);
  await settle();
  assert.deepEqual(equity.ids, ['run-a']);

  const select = elements.get('result-select');
  select.value = 'run-b';
  select.listeners.change({ target: { value: 'run-b' } });
  await settle();
  await settle();

  assert.equal(equity.destroys, 1, 'the previous run’s equity view is destroyed');
  assert.equal(equity.mounts, 2);
  assert.deepEqual(equity.ids, ['run-a', 'run-b']);
  assert.equal(equity.panel.children.length, 1);
});

test('a result change while another tab is open mounts no equity view', async () => {
  const { equity, elements } = await boot();
  click('equity', elements);
  await settle();
  click('trades', elements);
  await settle();
  assert.equal(equity.destroys, 1);

  const select = elements.get('result-select');
  select.value = 'run-b';
  select.listeners.change({ target: { value: 'run-b' } });
  await settle();
  await settle();

  assert.equal(equity.mounts, 1, 'nothing is mounted while another tab is open');
  assert.equal(equity.destroys, 1, 'and there is nothing left to destroy');
  assert.equal(equity.panel.children.length, 0);
});

test('a render abandoned by a tab switch is not remembered as drawn', async () => {
  const { equity, elements } = await boot({ holdEquity: true });
  click('equity', elements);
  await settle();
  assert.equal(equity.mounts, 1, 'the first visit is in flight');

  // The reader leaves while the tab is still rendering.
  click('metrics', elements);
  await settle();
  equity.holding();
  await settle();

  assert.equal(equity.destroys, 1, 'an abandoned render is destroyed as soon as it answers');

  click('equity', elements);
  await settle();
  assert.equal(equity.mounts, 2, 'reopening builds the curves again rather than trusting the stale key');
  assert.equal(equity.panel.children.length, 1);
});
