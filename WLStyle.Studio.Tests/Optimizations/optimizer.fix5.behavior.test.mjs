import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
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

function tableFor(host, heading) {
  const title = findElement(host, (node) => node.tagName === 'h2' && node.textContent.startsWith(heading));
  assert.ok(title, `missing section heading: ${heading}`);
  const table = findElement(title.parentElement, (node) => node.tagName === 'table');
  assert.ok(table, `missing table for section: ${heading}`);
  return table;
}

function tableHeader(host, heading, column) {
  const table = tableFor(host, heading);
  const headRow = findElements(table, (node) => node.tagName === 'tr')
    .find((row) => row.children.length && row.children.every((cell) => cell.tagName === 'th'));
  assert.ok(headRow, `missing table header for ${heading}`);
  const header = headRow.children.find((cell) => cell.textContent.startsWith(column));
  assert.ok(header, `missing ${column} column for ${heading}`);
  return header;
}

function attemptRows(host) {
  const table = tableFor(host, 'Attempts (this page only)');
  const body = findElement(table, (node) => node.tagName === 'tbody');
  return body ? body.children : [];
}

function cell(host, row, column) {
  const header = tableHeader(host, 'Attempts (this page only)', column);
  return row.children[header.parentElement.children.indexOf(header)];
}

function parametersInOrder(host) {
  return attemptRows(host).map((row) => cell(host, row, 'Parameters').textContent);
}

globalThis.document = { createElement: (name) => new Element(name) };
const moduleSpecifier = process.env.OPTIMIZER_MODULE_PATH
  ? pathToFileURL(resolve(process.env.OPTIMIZER_MODULE_PATH)).href
  : '../../WLStyle.Studio/wwwroot/optimizer/optimizer.js';
const { mountOptimizer } = await import(moduleSpecifier);

function apiWithRows(rows, maximize = true) {
  return {
    list: async () => [{ id: 'run', label: 'run', availability: 'available' }],
    get: async (id) => ({ id, maximize, numericAxes: [], walkForwardWindows: [] }),
    table: async () => ({ rows, total: rows.length }),
  };
}

test('renders distinct windows and child run ids from the real two-window fixture', async () => {
  const tables = ['window-00', 'window-01'].map((windowName) => JSON.parse(readFileSync(
    new URL(`../Fixtures/optimizer/walk-forward/${windowName}/wl-optimization-table.json`, import.meta.url),
    'utf8')));
  const rows = tables.flatMap((table, windowIndex) => table.rows.map((row, ordinal) => ({
    rank: row.rank,
    displayOrder: windowIndex * table.rows.length + ordinal,
    status: row.processStatus,
    parameters: row.parameters,
    metrics: row.metrics,
    objectiveValue: row.objective,
    objectiveSortValue: String(row.objective),
    windowIndex,
    runId: row.runId,
    isFlagged: row.processStatus === 'out-of-sample',
    isOutOfSample: row.processStatus === 'out-of-sample',
  }))).reverse();
  const host = new Element('div');

  await mountOptimizer(host, { api: apiWithRows(rows), id: 'run' });

  assert.deepEqual(attemptRows(host).map((row) => [
    cell(host, row, 'Window').textContent,
    cell(host, row, 'Run ID').textContent,
    cell(host, row, 'Parameters').textContent,
  ]), [
    ['0', 'ba7f3c9d-9db1-4a3a-95e6-3d800d2633c4', 'Period=1'],
    ['0', '51fdc9c4-290d-47cd-a808-944c41252608', 'Period=2'],
    ['0', '107f8867-2fb4-4f18-aa2d-7c6ed8039aa4', 'Period=3'],
    ['1', '999c80fa-9fda-4007-a002-9c801b625262', 'Period=1'],
    ['1', 'e755c27b-a30b-4d9f-91c5-72f42b6a6086', 'Period=2'],
    ['1', '704870ad-5e46-49c2-9a83-62abfc3ac050', 'Period=3'],
    ['0', 'oos-00', 'Period=1'],
    ['1', 'oos-01', 'Period=1'],
  ]);
});

test('leaves an enabled retry control after the first table request fails', async () => {
  let calls = 0;
  const api = {
    ...apiWithRows([]),
    table: async () => {
      calls += 1;
      if (calls === 1) throw new Error('temporary first-page failure');
      return { rows: [{ rank: 1, displayOrder: 1, status: 'completed', parameters: { source: 'retried' }, metrics: {}, objectiveValue: 1 }], total: 1 };
    },
  };
  const host = new Element('div');

  await mountOptimizer(host, { api, id: 'run' });

  const retry = findElements(host, (node) => node.tagName === 'button' && node.textContent === 'Retry')[0];
  assert.ok(retry, 'failed first page must offer Retry');
  assert.equal(retry.disabled, false);
  await retry.listeners.get('click')();
  assert.equal(calls, 2);
  assert.deepEqual(parametersInOrder(host), ['source=retried']);
});

test('keeps an unknown objective direction neutral instead of implying minimize', async () => {
  const host = new Element('div');
  const rows = [
    { rank: 1, displayOrder: 1, status: 'completed', parameters: { source: 'producer-first' }, metrics: {}, objectiveValue: 2, objectiveSortValue: '2' },
    { rank: 2, displayOrder: 2, status: 'completed', parameters: { source: 'producer-second' }, metrics: {}, objectiveValue: 1, objectiveSortValue: '1' },
  ];
  await mountOptimizer(host, { api: apiWithRows(rows, null), id: 'run' });

  const heading = tableHeader(host, 'Attempts (this page only)', 'Objective');
  assert.match(heading.textContent, /direction unknown/i);
  heading.listeners.get('click')();
  assert.deepEqual(parametersInOrder(host), ['source=producer-first', 'source=producer-second']);
  heading.listeners.get('click')();
  assert.deepEqual(parametersInOrder(host), ['source=producer-second', 'source=producer-first']);
});

test('sorts objectives by canonical decimal strings without Number precision loss', async () => {
  const rows = [
    { rank: 1, displayOrder: 1, status: 'completed', parameters: { source: 'higher' }, metrics: {}, objectiveValue: 9007199254740992, objectiveSortValue: '9007199254740993' },
    { rank: 2, displayOrder: 2, status: 'completed', parameters: { source: 'lower' }, metrics: {}, objectiveValue: 9007199254740992, objectiveSortValue: '9007199254740992' },
  ];
  const host = new Element('div');
  await mountOptimizer(host, { api: apiWithRows(rows, false), id: 'run' });

  tableHeader(host, 'Attempts (this page only)', 'Objective').listeners.get('click')();

  assert.deepEqual(parametersInOrder(host), ['source=lower', 'source=higher']);
});

test('renders canonical objectives in attempt and heat-map cells', async () => {
  const higher = '9007199254740993.123456789123456789';
  const lower = '9007199254740992.123456789123456789';
  const roundedObjective = 9007199254740992;
  const rows = [
    { rank: 1, displayOrder: 1, status: 'completed', parameters: { X: 'A', Y: '1' }, metrics: {}, objectiveValue: roundedObjective, objectiveSortValue: higher },
    { rank: 2, displayOrder: 2, status: 'completed', parameters: { X: 'B', Y: '1' }, metrics: {}, objectiveValue: roundedObjective, objectiveSortValue: lower },
  ];
  const api = apiWithRows(rows);
  api.get = async (id) => ({ id, maximize: true, numericAxes: ['X', 'Y'], walkForwardWindows: [] });
  const host = new Element('div');

  await mountOptimizer(host, { api, id: 'run' });

  assert.deepEqual(attemptRows(host).map((row) => cell(host, row, 'Objective').textContent), [higher, lower]);
  const heatMap = findElement(host, (node) => node.tagName === 'table' && node.className.split(/\s+/).includes('opt-heat'));
  assert.ok(heatMap, 'numeric axes should render a heat map');
  assert.deepEqual(findElements(heatMap, (node) => node.tagName === 'td').map((node) => node.textContent), [higher, lower]);
});

test('retry after failed Next requests the failed offset', async () => {
  const offsets = [];
  let failedNext = false;
  const api = {
    list: async () => [{ id: 'run', label: 'run', availability: 'available' }],
    get: async (id) => ({ id, maximize: true, numericAxes: [], walkForwardWindows: [] }),
    table: async (id, offset) => {
      offsets.push(offset);
      if (offset === 100 && !failedNext) {
        failedNext = true;
        throw new Error('temporary next-page failure');
      }
      return {
        rows: [{ rank: 1, displayOrder: 1, status: 'completed', parameters: { page: String(offset) }, metrics: {}, objectiveValue: 1 }],
        total: 201,
      };
    },
  };
  const host = new Element('div');
  await mountOptimizer(host, { api, id: 'run' });

  const next = findElements(host, (node) => node.tagName === 'button' && node.textContent === 'Next')[0];
  await next.listeners.get('click')();
  const retry = findElements(host, (node) => node.tagName === 'button' && node.textContent === 'Retry')[0];
  assert.ok(retry, 'a failed Next request should offer Retry');
  await retry.listeners.get('click')();

  assert.deepEqual(offsets, [0, 100, 100]);
});

test('sorts two-digit window indices numerically', async () => {
  const rows = Array.from({ length: 12 }, (_, ordinal) => {
    const windowIndex = 11 - ordinal;
    return {
      rank: 1, displayOrder: ordinal, status: 'completed',
      parameters: { window: String(windowIndex) }, metrics: {}, objectiveValue: 1, windowIndex,
    };
  });
  const host = new Element('div');

  await mountOptimizer(host, { api: apiWithRows(rows), id: 'run' });
  tableHeader(host, 'Attempts (this page only)', 'Window').listeners.get('click')();

  assert.deepEqual(attemptRows(host).map((row) => cell(host, row, 'Window').textContent),
    Array.from({ length: 12 }, (_, index) => String(index)));
});
