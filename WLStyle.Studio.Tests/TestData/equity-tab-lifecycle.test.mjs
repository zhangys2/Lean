// App-level test for the workspace Results tab's Equity sub-tab lifecycle (PR4 port): the old
// shell's app.js boot this drove is removed, so the test now drives the real
// workspace/results-tab.js createResultsTab factory in a VM against a stubbed DOM. Leaving the
// sub-tab or changing the shown run must tear the mounted equity view down (controller destroy)
// and returning must mount a fresh one.
// Run with: node --test WLStyle.Studio.Tests/TestData/equity-tab-lifecycle.test.mjs

import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const testsDirectory = path.dirname(fileURLToPath(import.meta.url));
import {
  beginResultLoad,
  isCurrentResult,
  resultGeneration
} from '../../WLStyle.Studio/wwwroot/js/result-generation.js';

const tabPath = path.join(testsDirectory, '..', '..', 'WLStyle.Studio', 'wwwroot', 'workspace', 'results-tab.js');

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

  setAttribute(name, value) { this.attributes[name] = value; }
  addEventListener(name, callback) { this.listeners[name] = callback; }
  append(...children) { this.children.push(...children); }
  replaceChildren(...children) { this.children = [...children]; }
  getClientRects() { return [1]; }
  focus() {}
}

const flush = async () => {
  for (let index = 0; index < 20; index += 1) await new Promise((resolve) => setImmediate(resolve));
};

async function boot({ holdEquity = false } = {}) {
  const source = (await readFile(tabPath, 'utf8'))
    .replace(/^import .*;[ \t]*\r?\n/gm, '')
    .replace(/^export /gm, '') + '\nglobalThis.__createResultsTab = createResultsTab;';
  const document = { createElement: (tag) => new StubElement(tag) };
  const equity = { mounts: 0, destroys: 0, ids: [], panel: null, holding: null };
  const context = {
    document,
    URL,
    Map,
    Set,
    Promise,
    console,
    beginResultLoad,
    isCurrentResult,
    resultGeneration,
    getResult: async () => ({}),
    edgeNumber: (value) => value,
    metric: (value) => String(value),
    number: (value) => String(value),
    pick: (object, camel, pascal) => object?.[camel] ?? object?.[pascal],
    text: (value) => String(value ?? ''),
    clear: (element) => { element.children = []; element.textContent = ''; },
    section: () => new StubElement('section'),
    table: () => new StubElement('table'),
    unavailable: () => new StubElement('unavailable'),
    selection: { clear() {}, setTrades() {}, list: () => [], get: () => null },
    loadTrades: async () => [],
    tradesLimit: 100,
    renderMetrics() {},
    renderTrades: async () => {},
    renderReturns() {},
    bySymbol: () => [],
    distribution: () => ({}),
    DistributionMetrics: class {},
    symbolLabels: () => ({}),
    renderEquity: async (panel, _doc, id) => {
      equity.mounts += 1;
      equity.ids.push(id);
      equity.panel = panel;
      panel.append(new StubElement('chart-stub'));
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
  vm.runInNewContext(source, context, { filename: tabPath });
  const subtabButtons = new Map();
  const subpanels = new Map();
  for (const name of ['metrics', 'equity', 'positions', 'returns', 'bysymbol', 'distributions']) {
    subtabButtons.set(name, new StubElement(`subtab-${name}`));
    subpanels.set(name, new StubElement(`subpanel-${name}`));
  }
  const controller = context.__createResultsTab(
    { panel: new StubElement('panel-results'), subtabButtons, subpanels },
    { isCurrent: () => true, onSubtabChange: () => {} });
  return { equity, controller, subtabButtons, subpanels };
}

function click(subtabButtons, name) {
  subtabButtons.get(name).listeners.click();
}

test('leaving the Equity sub-tab destroys it, and returning mounts a fresh one', async () => {
  const { equity, controller, subtabButtons } = await boot();
  controller.show('run-a', { scoreCard: {} });
  await flush();
  assert.equal(equity.mounts, 0, 'the equity sub-tab is not mounted at startup');

  click(subtabButtons, 'equity');
  await flush();
  assert.equal(equity.mounts, 1);
  assert.equal(equity.destroys, 0);
  assert.equal(equity.panel.children.length, 1, 'the curves are in the panel');

  click(subtabButtons, 'metrics');
  await flush();
  assert.equal(equity.destroys, 1, 'leaving the sub-tab tears the equity view down');
  assert.equal(equity.panel.children.length, 0, 'the destroy path empties the panel');

  click(subtabButtons, 'equity');
  await flush();
  assert.equal(equity.mounts, 2, 'coming back mounts a new view instead of reusing a stale one');
  assert.equal(equity.destroys, 1);
  assert.equal(equity.panel.children.length, 1);
});

test('changing the shown run destroys the equity view and remounts it for the new run', async () => {
  const { equity, controller, subtabButtons } = await boot();
  controller.show('run-a', { scoreCard: {} });
  await flush();
  click(subtabButtons, 'equity');
  await flush();
  assert.deepEqual(equity.ids, ['run-a']);

  controller.show('run-b', { scoreCard: {} });
  await flush();
  assert.equal(equity.destroys, 1, 'the previous run’s equity view is destroyed');
  assert.equal(equity.mounts, 2);
  assert.deepEqual(equity.ids, ['run-a', 'run-b']);
  assert.equal(equity.panel.children.length, 1);
});

test('a result change while another sub-tab is open mounts no equity view', async () => {
  const { equity, controller, subtabButtons } = await boot();
  controller.show('run-a', { scoreCard: {} });
  await flush();
  click(subtabButtons, 'equity');
  await flush();
  click(subtabButtons, 'positions');
  await flush();
  assert.equal(equity.destroys, 1);

  controller.show('run-b', { scoreCard: {} });
  await flush();
  assert.equal(equity.mounts, 1, 'nothing is mounted while another sub-tab is open');
  assert.equal(equity.destroys, 1, 'and there is nothing left to destroy');
  assert.equal(equity.panel.children.length, 0);
});

test('a render abandoned by a sub-tab switch is destroyed when it answers and not remembered', async () => {
  const { equity, controller, subtabButtons } = await boot({ holdEquity: true });
  controller.show('run-a', { scoreCard: {} });
  await flush();
  click(subtabButtons, 'equity');
  await flush();
  assert.equal(equity.mounts, 1, 'the first visit is in flight');

  // The reader leaves while the sub-tab is still rendering.
  click(subtabButtons, 'metrics');
  await flush();
  equity.holding();
  await flush();

  assert.equal(equity.destroys, 1, 'an abandoned render is destroyed as soon as it answers');

  click(subtabButtons, 'equity');
  await flush();
  assert.equal(equity.mounts, 2, 'reopening builds the curves again rather than trusting the stale key');
  assert.equal(equity.panel.children.length, 1);
});
