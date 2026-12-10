// App-level test for the Charts tab lifecycle: leaving the tab or changing the result must tear the
// mounted chart down (chart, resize observer, window listener), and returning must mount a fresh one.
// Run with: node --test WLStyle.Studio.Tests/TestData/chart-tab-lifecycle.test.mjs
// It boots the real app.js in a VM against a stubbed DOM, the same way the loader test does.

import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const testsDirectory = path.dirname(fileURLToPath(import.meta.url));
import { createSelectionStore } from '../../WLStyle.Studio/wwwroot/js/selection.js';
import {
  beginResultLoad,
  isCurrentResult,
  resultGeneration
} from '../../WLStyle.Studio/wwwroot/js/result-generation.js';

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

async function boot({ mountCharts } = {}) {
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
  const charts = { mounts: 0, destroys: 0, ids: [], panel: null };
  const stubMountCharts = async (panel, { id }) => {
    charts.mounts += 1;
    charts.ids.push(id);
    charts.panel = panel;
    panel.className = 'chart-fill';
    const chart = new StubElement('chart-stub');
    panel.append(chart);
    return {
      destroy() {
        charts.destroys += 1;
        panel.className = '';
        panel.replaceChildren();
      }
    };
  };
  const context = {
    document,
    window,
    URL,
    Map,
    Set,
    captureSessionGeneration: () => 0,
    isSessionCurrent: () => true,
    isStaleSessionRequest: (error) => error?.name === 'StaleSessionRequestError',
    beginResultLoad,
    isCurrentResult,
    resultGeneration,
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
    renderEquity() {},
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
    mountCharts: mountCharts ?? stubMountCharts
  };
  vm.runInNewContext(source, context, { filename: appPath });
  await settle();
  await settle();
  return { charts, elements, window };
}

function click(tab, elements) {
  elements.get(`tab-${tab}`).listeners.click();
}

test('leaving the Charts tab destroys its controller and returning mounts a fresh one', async () => {
  const { charts, elements } = await boot();
  assert.equal(charts.mounts, 0, 'the charts tab is not mounted at startup');

  click('chart', elements);
  await settle();
  assert.equal(charts.mounts, 1);
  assert.equal(charts.destroys, 0);
  assert.equal(charts.panel.children.length, 1, 'the chart is in the panel');
  assert.equal(charts.panel.className, 'chart-fill', 'the filled panel is the live tab');

  click('metrics', elements);
  await settle();
  assert.equal(charts.destroys, 1, 'leaving the tab tears the chart down');
  assert.equal(charts.panel.children.length, 0, 'the panel is emptied by the destroy path');
  assert.equal(charts.panel.className, '', 'the fill class does not outlive the tab');

  click('chart', elements);
  await settle();
  assert.equal(charts.mounts, 2, 'coming back mounts a new chart instead of reusing a stale one');
  assert.equal(charts.destroys, 1);
  assert.equal(charts.panel.children.length, 1);
});

test('leaving the Charts tab while its first mount is pending leaves the tab mountable again', async () => {
  let release;
  const pending = new Promise((resolve) => { release = resolve; });
  const late = { mounts: 0, destroys: 0, panel: null };
  const { elements } = await boot({
    mountCharts: async (panel) => {
      late.mounts += 1;
      late.panel = panel;
      await pending;
      panel.className = 'chart-fill';
      panel.append(new StubElement('chart-stub'));
      return {
        destroy() {
          late.destroys += 1;
          panel.className = '';
          panel.replaceChildren();
        }
      };
    }
  });

  click('chart', elements);
  await settle();
  assert.equal(late.mounts, 1, 'the first visit is still waiting for its chart');

  click('metrics', elements);
  await settle();
  release();
  await settle();
  await settle();

  assert.equal(late.destroys, 1, 'a chart that resolves after the reader left is destroyed');
  assert.equal(late.panel.children.length, 0, 'and nothing of it is left in the panel');

  click('chart', elements);
  await settle();
  assert.equal(late.mounts, 2, 'coming back mounts again instead of trusting the discarded mount');
  assert.equal(late.panel.children.length, 1, 'the second visit shows a chart');
});

test('the tab quiet period keeps one chart per visit, not a pile of them', async () => {
  const { charts, elements } = await boot();
  for (let visit = 1; visit <= 3; visit += 1) {
    click('chart', elements);
    await settle();
    assert.equal(charts.panel.children.length, 1, `visit ${visit} leaves exactly one chart`);
    click('equity', elements);
    await settle();
    assert.equal(charts.panel.children.length, 0, `visit ${visit} tears the chart down again`);
  }
  assert.equal(charts.mounts, 3);
  assert.equal(charts.destroys, 3);
});

test('changing the result while the Charts tab is open rebuilds it for the new run', async () => {
  const { charts, elements } = await boot();
  click('chart', elements);
  await settle();
  assert.equal(charts.mounts, 1);
  assert.deepEqual(charts.ids, ['run-a']);

  const select = elements.get('result-select');
  select.value = 'run-b';
  select.listeners.change({ target: { value: 'run-b' } });
  await settle();
  await settle();

  assert.equal(charts.destroys, 1, 'the previous run’s chart is destroyed by the result change');
  assert.equal(charts.mounts, 2, 'the visible Charts tab mounts for the new run');
  assert.deepEqual(charts.ids, ['run-a', 'run-b']);
  assert.equal(charts.panel.children.length, 1);
});

test('a chart left behind by a tab switch is gone before the next result loads', async () => {
  const { charts, elements } = await boot();
  click('chart', elements);
  await settle();
  click('metrics', elements);
  await settle();
  assert.equal(charts.destroys, 1, 'the tab switch already tore it down');

  const select = elements.get('result-select');
  select.value = 'run-b';
  select.listeners.change({ target: { value: 'run-b' } });
  await settle();
  await settle();

  assert.equal(charts.mounts, 1, 'no chart is mounted while another tab is open');
  assert.equal(charts.panel.children.length, 0, 'nothing of the old chart survives in the panel');

  click('chart', elements);
  await settle();
  assert.deepEqual(charts.ids, ['run-a', 'run-b'], 'the next visit builds the new run’s chart');
  assert.equal(charts.panel.children.length, 1);
});

test('a result change while another tab is open mounts nothing', async () => {
  const { charts, elements } = await boot();
  const select = elements.get('result-select');
  select.value = 'run-b';
  select.listeners.change({ target: { value: 'run-b' } });
  await settle();
  await settle();

  assert.equal(charts.mounts, 0);
  assert.equal(charts.destroys, 0);
});
