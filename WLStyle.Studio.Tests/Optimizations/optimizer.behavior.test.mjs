import assert from 'node:assert/strict';
import test from 'node:test';
import { resolve } from 'node:path';
import { pathToFileURL } from 'node:url';
import { markAuthenticated } from '../../WLStyle.Studio/wwwroot/js/auth-session.js';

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
    this.parentElement = null;
  }

  get options() { return this.tagName === 'select' ? this.children : undefined; }
  append(...nodes) {
    for (const node of nodes) node.parentElement = this;
    this.children.push(...nodes);
  }
  prepend(node) {
    node.parentElement = this;
    this.children.unshift(node);
  }
  replaceChildren(...nodes) {
    for (const child of this.children) child.parentElement = null;
    for (const node of nodes) node.parentElement = this;
    this.children = [...nodes];
  }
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

function findElement(root, predicate) {
  if (!root) return null;
  if (predicate(root)) return root;
  for (const child of root.children) {
    const match = findElement(child, predicate);
    if (match) return match;
  }
  return null;
}

function findElements(root, predicate, matches = []) {
  if (predicate(root)) matches.push(root);
  for (const child of root.children) findElements(child, predicate, matches);
  return matches;
}

function sectionByHeading(host, heading) {
  const title = findElement(host, (node) => node.tagName === 'h2' && node.textContent.startsWith(heading));
  assert.ok(title, `missing section heading: ${heading}`);
  return title.parentElement;
}

function tableByHeading(host, heading) {
  const table = findElement(sectionByHeading(host, heading), (node) => node.tagName === 'table');
  assert.ok(table, `missing table for section: ${heading}`);
  return table;
}

function tableHeader(host, sectionHeading, column) {
  const table = tableByHeading(host, sectionHeading);
  const headerRow = findElements(table, (node) => node.tagName === 'tr')
    .find((row) => row.children.length && row.children.every((cell) => cell.tagName === 'th'));
  assert.ok(headerRow, `missing header row for section: ${sectionHeading}`);
  const header = headerRow.children.find((cell) => cell.textContent.startsWith(column));
  assert.ok(header, `missing column ${column} in section: ${sectionHeading}`);
  return header;
}

function tableRows(host, sectionHeading) {
  const table = tableByHeading(host, sectionHeading);
  const body = findElement(table, (node) => node.tagName === 'tbody');
  if (body) return body.children;
  const rows = findElements(table, (node) => node.tagName === 'tr');
  return rows.slice(1);
}

function tableCell(host, sectionHeading, row, column) {
  const header = tableHeader(host, sectionHeading, column);
  return row.children[header.parentElement.children.indexOf(header)];
}

function attemptRows(host) {
  return tableRows(host, 'Attempts (this page only)');
}

function attemptCell(host, row, column) {
  return tableCell(host, 'Attempts (this page only)', row, column);
}

function metricsHeader(host) {
  return tableHeader(host, 'Attempts (this page only)', 'Metrics');
}

function runSelect(host) {
  const toolbar = findElement(host, (node) => node.className.split(/\s+/).includes('opt-toolbar'));
  return findElement(toolbar, (node) => node.tagName === 'select');
}

function axisSelect(host, axis) {
  const section = sectionByHeading(host, '2-D grid');
  const controls = findElement(section, (node) => node.className.split(/\s+/).includes('opt-controls'));
  const label = findElement(controls, (node) => node.tagName === 'span' && node.textContent === `${axis}:`);
  assert.ok(label, `missing ${axis}-axis label`);
  const select = controls.children.slice(controls.children.indexOf(label) + 1)
    .find((node) => node.tagName === 'select');
  assert.ok(select, `missing selector for ${axis}-axis`);
  return select;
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
  assert.equal(runSelect(host).value, 'selected-run');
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
  assert.equal(runSelect(host).value, 'selected-run');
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
    assert.equal(runSelect(host).value, 'run-b');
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

test('overlapping run selections keep only the newest table', async () => {
  const deferred = () => {
    let resolve;
    const promise = new Promise((resolvePromise) => { resolve = resolvePromise; });
    return { promise, resolve };
  };
  const gets = new Map();
  const tables = new Map();
  const api = {
    list: async () => [],
    get: (id) => {
      const pending = deferred();
      gets.set(id, pending);
      return pending.promise;
    },
    table: (id) => {
      const pending = deferred();
      tables.set(id, pending);
      return pending.promise;
    },
  };
  const host = new Element('div');
  const controller = await mountOptimizer(host, { api });
  const first = controller.choose('run-a');
  gets.get('run-a').resolve({ id: 'run-a', numericAxes: [], walkForwardWindows: [] });
  await new Promise((resolve) => setImmediate(resolve));
  const second = controller.choose('run-b');
  gets.get('run-b').resolve({ id: 'run-b', numericAxes: [], walkForwardWindows: [] });
  await new Promise((resolve) => setImmediate(resolve));
  tables.get('run-b').resolve({ rows: [{
    rank: 1, displayOrder: 1, status: 'completed',
    parameters: { source: 'newest-run' }, metrics: {}, objectiveValue: 2,
  }], total: 1 });
  await second;
  tables.get('run-a').resolve({ rows: [{
    rank: 1, displayOrder: 1, status: 'completed',
    parameters: { source: 'older-run' }, metrics: {}, objectiveValue: 1,
  }], total: 1 });
  await first;

  assert.equal(runSelect(host).value, 'run-b');
  assert.match(descendantText(host), /newest-run/);
  assert.doesNotMatch(descendantText(host), /older-run/);
});

test('sorts the first objective view according to maximize metadata', async () => {
  const api = {
    list: async () => [{ id: 'run', availability: 'available' }],
    get: async (id) => ({ id, maximize: true, numericAxes: [], walkForwardWindows: [] }),
    table: async () => ({ rows: [
      { rank: 1, displayOrder: 1, status: 'completed', parameters: { source: 'lower' }, metrics: {}, objectiveValue: 1, objectiveSortValue: '1' },
      { rank: 2, displayOrder: 2, status: 'completed', parameters: { source: 'higher' }, metrics: {}, objectiveValue: 2, objectiveSortValue: '2' },
    ], total: 2 }),
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });
  const objectiveHeader = tableHeader(host, 'Attempts (this page only)', 'Objective');
  objectiveHeader.listeners.get('click')();

  assert.deepEqual(attemptRows(host).map((row) => attemptCell(host, row, 'Parameters').textContent), ['source=higher', 'source=lower']);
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

  assert.deepEqual(attemptRows(host).map((row) => attemptCell(host, row, 'Metrics').textContent), ['Alpha=2', 'Zulu=1']);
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

  const status = attemptCell(host, attemptRows(host)[0], 'Status');
  assert.equal(findElement(status, (node) => node.className.split(/\s+/).includes('opt-flag')).textContent, 'FAILED');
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

test('a pre-login 401 is silent after the session changes', async () => {
  const previousFetch = globalThis.fetch;
  const previousWindow = globalThis.window;
  const previousCustomEvent = globalThis.CustomEvent;
  const events = [];
  let releaseFetch;
  globalThis.window = { dispatchEvent: (event) => events.push(event) };
  globalThis.CustomEvent = class {
    constructor(type, options) { this.type = type; this.detail = options?.detail; }
  };
  globalThis.fetch = () => new Promise((resolve) => { releaseFetch = resolve; });
  try {
    const request = createOptimizerApi().get('run');
    await new Promise((resolve) => setImmediate(resolve));
    markAuthenticated();
    releaseFetch({
      status: 401,
      ok: false,
      json: async () => ({ error: 'authentication required' }),
    });
    await assert.rejects(request, (error) => error.name === 'StaleSessionRequestError');
    assert.equal(events.filter((event) => event.type === 'studio:auth-required').length, 0);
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
  const heading = 'Walk-forward windows';
  const windowRow = tableRows(host, heading)[0];
  assert.equal(tableCell(host, heading, windowRow, 'Window').textContent, '0');

  for (const column of ['OOS start', 'OOS end excl.', 'OOS Lean end', 'OOS annual']) {
    assert.match(tableCell(host, heading, windowRow, column).className, /opt-oos-cell/);
  }
  for (const column of ['IS start', 'IS end excl.', 'IS Lean end', 'IS annual', 'Efficiency ratio', 'Native selection warning']) {
    assert.doesNotMatch(tableCell(host, heading, windowRow, column).className, /opt-oos-cell/);
  }
  assert.equal(tableCell(host, heading, windowRow, 'Efficiency ratio').textContent, '0.75');
  assert.equal(tableCell(host, heading, windowRow, 'Native selection warning').textContent, 'native selected failed child');
});

test('preserves selected heat-map axes across table renders', async () => {
  const api = {
    list: async () => [{ id: 'run', availability: 'available' }],
    get: async (id) => ({ id, numericAxes: ['Period', 'FastPeriod', 'SlowPeriod'], walkForwardWindows: [] }),
    table: async () => ({ rows: [], total: 0 }),
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });
  const xAxis = axisSelect(host, 'X');
  const yAxis = axisSelect(host, 'Y');
  xAxis.value = 'FastPeriod';
  yAxis.value = 'SlowPeriod';
  xAxis.listeners.get('change')();
  yAxis.listeners.get('change')();
  metricsHeader(host).listeners.get('click')();

  assert.equal(axisSelect(host, 'X').value, 'FastPeriod');
  assert.equal(axisSelect(host, 'Y').value, 'SlowPeriod');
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
  const xAxis = axisSelect(host, 'X');
  const yAxis = axisSelect(host, 'Y');
  xAxis.value = 'X';
  yAxis.value = 'Y';
  xAxis.listeners.get('change')();
  const section = sectionByHeading(host, '2-D grid');
  assert.match(findElement(section, (node) => node.tagName === 'h2').textContent, /this page only/);
  const table = findElement(section, (node) => node.tagName === 'table' && node.className.split(/\s+/).includes('opt-heat'));
  assert.equal(findElement(table, (node) => node.tagName === 'td' && node.textContent === 'not on this page').textContent, 'not on this page');
});
