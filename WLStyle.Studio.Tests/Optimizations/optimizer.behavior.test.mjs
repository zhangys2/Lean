import assert from 'node:assert/strict';
import test from 'node:test';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';

class Element {
  constructor(tagName) {
    this.tagName = tagName;
    this.children = [];
    this.attributes = new Map();
    this.listeners = new Map();
    this.className = '';
    this.textContent = '';
    this.value = '';
    this.disabled = false;
  }

  get options() { return this.tagName === 'select' ? this.children : undefined; }
  append(...nodes) { this.children.push(...nodes); }
  prepend(node) { this.children.unshift(node); }
  replaceChildren(...nodes) { this.children = [...nodes]; }
  setAttribute(name, value) { this.attributes.set(name, value); }
  addEventListener(name, listener) { this.listeners.set(name, listener); }
  querySelectorAll(selector) {
    if (selector !== '.pager button') return [];
    const matches = [];
    const visit = (node, underPager) => {
      const inPager = underPager || node.className.split(/\s+/).includes('pager');
      if (inPager && node.tagName === 'button') matches.push(node);
      for (const child of node.children) visit(child, inPager);
    };
    visit(this, false);
    return matches;
  }
}

function descendantText(node) {
  return `${node.textContent || ''}${node.children.map(descendantText).join('')}`;
}

function click(node) {
  return node.disabled ? Promise.resolve() : node.listeners.get('click')();
}

function attemptRows(host) {
  return host.children[1].children[0].children[1].children[0].children[1].children;
}

function metricsHeader(host) {
  return host.children[1].children[0].children[1].children[0].children[0].children[4];
}

globalThis.document = { createElement: (name) => new Element(name) };
const moduleSpecifier = process.env.OPTIMIZER_MODULE_PATH
  ? pathToFileURL(resolve(process.env.OPTIMIZER_MODULE_PATH)).href
  : '../../WLStyle.Studio/wwwroot/optimizer/optimizer.js';
const { createOptimizerApi, mountOptimizer } = await import(moduleSpecifier);

test('mounts only the selected result id', async () => {
  const requestedGets = [];
  const requestedPages = [];
  const api = {
    list: async () => [
      { id: 'a-first', label: 'first', availability: 'available' },
      { id: 'selected-run', label: 'selected', availability: 'available' },
    ],
    get: async (id) => {
      requestedGets.push(id);
      return {
        id, availability: 'available', numericAxes: [], gridReason: 'grid sidecar is malformed',
        walkForwardWindows: [], walkForwardReason: 'walk-forward summary has invalid dates',
      };
    },
    table: async (id) => {
      requestedPages.push(id);
      return { rows: [{
        rank: 1, displayOrder: 1, status: 'completed',
        parameters: { source: 'valid-table-row' }, metrics: {}, objectiveValue: 4,
      }], total: 1 };
    },
  };
  const host = new Element('div');

  const controller = await mountOptimizer(host, { api, id: 'selected-run' });

  assert.deepEqual(requestedGets, ['selected-run']);
  assert.deepEqual(requestedPages, ['selected-run']);
  assert.equal(host.children[0].children[0].value, 'selected-run');
  assert.equal(controller.document.id, 'selected-run');
  assert.match(descendantText(host), /grid sidecar is malformed/);
  assert.match(descendantText(host), /walk-forward summary has invalid dates/);
  assert.match(descendantText(host), /valid-table-row/);
});

test('shows the selected result id and its unavailable reason when absent from optimizer list', async () => {
  const requestedGets = [];
  const reason = 'optimizer table artifact is missing for selected-run';
  const api = {
    list: async () => [{ id: 'a-first', label: 'first', availability: 'available' }],
    get: async (id) => {
      requestedGets.push(id);
      throw new Error(reason);
    },
    table: async () => { throw new Error('table should not be requested'); },
  };
  const host = new Element('div');

  await mountOptimizer(host, { api, id: 'selected-run' });

  assert.deepEqual(requestedGets, ['selected-run']);
  assert.equal(host.children[0].children[0].value, 'selected-run');
  assert.match(descendantText(host), new RegExp(reason));
});

test('failed page requests show the reason and leave valid pager controls enabled', async () => {
  let pageCalls = 0;
  const api = {
    list: async () => [{ id: 'run', label: 'run', availability: 'available' }],
    get: async (id) => ({ id, availability: 'available', numericAxes: [], walkForwardWindows: [] }),
    table: async () => {
      pageCalls += 1;
      if (pageCalls === 1) return { rows: [], total: 201 };
      throw new Error('temporary page failure');
    },
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });
  const next = host.querySelectorAll('.pager button')[1];
  assert.equal(next.disabled, false);

  await assert.doesNotReject(next.listeners.get('click')());

  assert.match(descendantText(host), /temporary page failure/);
  const rebuiltNext = host.querySelectorAll('.pager button')[1];
  assert.equal(rebuiltNext.disabled, false);
  await assert.doesNotReject(rebuiltNext.listeners.get('click')());
  assert.equal(pageCalls, 3);
});

test('failed run selection invalidates a pending page from the prior view', async () => {
  const requestedPages = [];
  let rejectRunB;
  let resolveRunAPage;
  let runACalls = 0;
  const api = {
    list: async () => [
      { id: 'run-a', label: 'A', availability: 'available' },
      { id: 'run-b', label: 'B', availability: 'available' },
    ],
    get: (id) => id === 'run-a'
      ? Promise.resolve({ id, objectiveName: 'run-a objective', numericAxes: [], walkForwardWindows: [] })
      : new Promise((_, reject) => { rejectRunB = reject; }),
    table: (id) => {
      requestedPages.push(id);
      if (id === 'run-a' && runACalls++ === 0) return Promise.resolve({ rows: [{
        rank: 1, displayOrder: 1, status: 'completed',
        parameters: { source: 'run-a-row' }, metrics: {}, objectiveValue: 3,
      }], total: 201 });
      return new Promise((resolvePage) => { resolveRunAPage = resolvePage; });
    },
  };
  const host = new Element('div');
  const controller = await mountOptimizer(host, { api, id: 'run-a' });

  assert.match(descendantText(host), /run-a-row/);
  const next = host.querySelectorAll('.pager button')[1];
  const pagerClick = next.listeners.get('click')();
  const switchRun = controller.choose('run-b');
  let selectionFailure;
  try {
    assert.equal(host.children[0].children[0].value, 'run-b');
    assert.doesNotMatch(descendantText(host), /run-a-row/);
  } catch (error) {
    selectionFailure = error;
  }
  rejectRunB(new Error('selected run is unavailable'));
  await switchRun;
  resolveRunAPage({ rows: [{ rank: 1, status: 'completed', displayOrder: 1, parameters: { source: 'late-run-a-row' }, metrics: {}, objectiveValue: 8 }], total: 201 });
  await pagerClick;
  if (selectionFailure) throw selectionFailure;

  assert.deepEqual(requestedPages, ['run-a', 'run-a']);
  assert.match(descendantText(host), /selected run is unavailable/);
  assert.doesNotMatch(descendantText(host), /run-b-row/);
  assert.doesNotMatch(descendantText(host), /late-run-a-row/);
});

test('sorts the first objective view according to maximize metadata', async () => {
  const api = {
    list: async () => [{ id: 'run', availability: 'available' }],
    get: async (id) => ({ id, maximize: true, numericAxes: [], walkForwardWindows: [] }),
    table: async () => ({ rows: [
      { rank: 1, displayOrder: 1, status: 'completed', parameters: { source: 'lower' }, metrics: {}, objectiveValue: 1 },
      { rank: 2, displayOrder: 2, status: 'completed', parameters: { source: 'higher' }, metrics: {}, objectiveValue: 2 },
    ], total: 2 }),
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });
  const objectiveHeader = host.children[1].children[0].children[1].children[0].children[0].children[3];
  objectiveHeader.listeners.get('click')();

  assert.deepEqual(attemptRows(host).map((row) => row.children[2].textContent), ['source=higher', 'source=lower']);
});

test('sorts metrics by their rendered text', async () => {
  const api = {
    list: async () => [{ id: 'run', availability: 'available' }],
    get: async (id) => ({ id, numericAxes: [], walkForwardWindows: [] }),
    table: async () => ({ rows: [
      { rank: 1, displayOrder: 1, status: 'completed', parameters: {}, metrics: { Zulu: '1' }, objectiveValue: 1 },
      { rank: 2, displayOrder: 2, status: 'completed', parameters: {}, metrics: { Alpha: '2' }, objectiveValue: 2 },
    ], total: 2 }),
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });

  metricsHeader(host).listeners.get('click')();

  assert.deepEqual(attemptRows(host).map((row) => row.children[4].textContent), ['Alpha=2', 'Zulu=1']);
});

test('shows failed badge before the non-ranking badge', async () => {
  const api = {
    list: async () => [{ id: 'run', availability: 'available' }],
    get: async (id) => ({ id, numericAxes: [], walkForwardWindows: [] }),
    table: async () => ({ rows: [{
      rank: 1, displayOrder: 1, status: 'failed', isFlagged: true, isFailed: true,
      isNonRanking: true, parameters: {}, metrics: {}, objectiveValue: null,
    }], total: 1 }),
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });

  assert.equal(attemptRows(host)[0].children[1].children[0].textContent, 'FAILED');
});

test('includes API error reason in optimizer failure messages', async () => {
  const previousFetch = globalThis.fetch;
  globalThis.fetch = async () => ({
    status: 404,
    ok: false,
    json: async () => ({ section: 'optimizerTable', reason: 'table is over the configured limit' }),
  });
  try {
    await assert.rejects(createOptimizerApi().get('run'), /table is over the configured limit/);
  } finally {
    globalThis.fetch = previousFetch;
  }
});

test('dispatches the shared authentication event on optimizer 401', async () => {
  const previousFetch = globalThis.fetch;
  const previousWindow = globalThis.window;
  const previousCustomEvent = globalThis.CustomEvent;
  const events = [];
  globalThis.window = { dispatchEvent: (event) => events.push(event) };
  globalThis.CustomEvent = class {
    constructor(type, options) { this.type = type; this.detail = options.detail; }
  };
  globalThis.fetch = async () => ({
    status: 401,
    ok: false,
    json: async () => ({ error: 'authentication required' }),
  });
  try {
    await assert.rejects(createOptimizerApi().get('run'));
    assert.equal(events.length, 1);
    assert.equal(events[0].type, 'studio:auth-required');
    assert.deepEqual(events[0].detail, { url: '/api/optimizations/run' });
  } finally {
    globalThis.fetch = previousFetch;
    if (previousWindow === undefined) delete globalThis.window;
    else globalThis.window = previousWindow;
    if (previousCustomEvent === undefined) delete globalThis.CustomEvent;
    else globalThis.CustomEvent = previousCustomEvent;
  }
});

test('walk-forward rows do not color in-sample cells as out-of-sample', async () => {
  const api = {
    list: async () => [{ id: 'run', availability: 'available' }],
    get: async (id) => ({ id, numericAxes: [], walkForwardWindows: [{
      index: 0, inSampleStart: '2024-01-01', inSampleEndExclusive: '2024-02-01',
      inSampleLeanEnd: '2024-01-31', outOfSampleStart: '2024-02-01',
      outOfSampleEndExclusive: '2024-03-01', outOfSampleLeanEnd: '2024-02-29',
      selectedParameters: {}, inSampleAnnualReturn: 1, outOfSampleAnnualReturn: 2,
      efficiencyRatio: 0.75, nativeSelectionWarning: 'native selected failed child',
    }] }),
    table: async () => ({ rows: [], total: 0 }),
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });
  const windowRow = host.children[1].children[2].children[1].children[0].children[1];
  assert.equal(windowRow.children[0].textContent, "0");

  for (const index of [4, 5, 6, 9]) {
    assert.match(windowRow.children[index].className, /opt-oos-cell/);
  }
  for (const index of [1, 2, 3, 8, 10, 11]) {
    assert.doesNotMatch(windowRow.children[index].className, /opt-oos-cell/);
  }
  assert.equal(windowRow.children[10].textContent, '0.75');
  assert.equal(windowRow.children[11].textContent, 'native selected failed child');
});

test('preserves selected heat-map axes across table renders', async () => {
  const api = {
    list: async () => [{ id: 'run', availability: 'available' }],
    get: async (id) => ({ id, numericAxes: ['Period', 'FastPeriod', 'SlowPeriod'], walkForwardWindows: [] }),
    table: async () => ({ rows: [], total: 0 }),
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });
  let controls = host.children[1].children[1].children[1];
  controls.children[1].value = 'FastPeriod';
  controls.children[3].value = 'SlowPeriod';
  controls.children[1].listeners.get('change')();
  controls.children[3].listeners.get('change')();
  metricsHeader(host).listeners.get('click')();

  controls = host.children[1].children[1].children[1];
  assert.equal(controls.children[1].value, 'FastPeriod');
  assert.equal(controls.children[3].value, 'SlowPeriod');
});

test('labels absent heat-map pairs as page-only gaps', async () => {
  const api = {
    list: async () => [{ id: 'run', availability: 'available' }],
    get: async (id) => ({ id, numericAxes: ['X', 'Y'], walkForwardWindows: [] }),
    table: async () => ({ rows: [
      { rank: 1, displayOrder: 1, status: 'completed', parameters: { X: 'A', Y: '1' }, objectiveValue: 5 },
      { rank: 2, displayOrder: 2, status: 'completed', parameters: { X: 'B', Y: '2' }, objectiveValue: 7 },
    ], total: 2 }),
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });
  let heatMap = host.children[1].children[1];
  const controls = heatMap.children[1];
  controls.children[1].value = 'X';
  controls.children[3].value = 'Y';
  controls.children[1].listeners.get('change')();
  const table = heatMap.children[2].children[0];

  assert.match(heatMap.children[0].textContent, /this page only/);
  assert.equal(table.children[1].children[2].textContent, 'not on this page');
});
