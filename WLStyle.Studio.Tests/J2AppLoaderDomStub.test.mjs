import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import path from 'node:path';
import test from 'node:test';
import { fileURLToPath } from 'node:url';
import vm from 'node:vm';

const testsDirectory = path.dirname(fileURLToPath(import.meta.url));
import { createSelectionStore } from '../WLStyle.Studio/wwwroot/js/selection.js';

const appPath = path.join(testsDirectory, '..', 'WLStyle.Studio', 'wwwroot', 'js', 'app.js');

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

async function boot({ populated = false, fixture = false } = {}) {
  const source = (await readFile(appPath, 'utf8'))
    .replace(/^import .*;[ \t]*\r?\n/gm, '') + '\nglobalThis.__appState = state;';
  const elements = new Map();
  const getElementById = (id) => {
    if (!elements.has(id)) elements.set(id, new StubElement(id));
    return elements.get(id);
  };
  const document = { getElementById, createElement: (tag) => new StubElement(tag) };
  const window = {
    location: { href: 'http://studio.local/#optimizer', hash: '#optimizer' },
    addEventListener() {},
    history: {
      replaceState(_state, _title, value) {
        const next = new URL(value);
        window.location.href = next.href;
        window.location.hash = next.hash;
      }
    }
  };
  const calls = { list: 0, getResult: [], login: 0 };
  const context = {
    document,
    window,
    URL,
    Map,
    Set,
    captureSessionGeneration: () => 0,
    isSessionCurrent: () => true,
    isStaleSessionRequest: (error) => error?.name === 'StaleSessionRequestError',
    getResult: async (id) => {
      calls.getResult.push(id);
      return { run: { id: 'sample-result', status: 'completed' }, configuration: {} };
    },
    isFixtureMode: () => fixture,
    listResults: async () => {
      calls.list++;
      if (!fixture && calls.list === 1) throw new Error('authentication required');
      return populated ? [{ id: 'run-available', label: 'Available run' }] : [];
    },
    login: async (credential) => {
      calls.login++;
      if (!credential) throw new Error('missing test credential');
    },
    selectedResultId: () => '',
    dateTime: (value) => value || '',
    pick: (object, camel, pascal) => object?.[camel] ?? object?.[pascal],
    clear: (element) => { element.children = []; element.textContent = ''; element.innerHTML = ''; },
    sourceSpan: () => new StubElement('source'),
    renderMetrics() {},
    renderEquity() {},
    renderTrades() {},
    renderNsf() {},
    renderReturns() {},
    mountOptimizer: async (root, { id }) => {
      root.textContent = populated
        ? `run-available: populated optimizer table (selected result ${id || 'none'})`
        : 'No optimizer output beneath the configured results root.';
      return { destroy() {} };
    },
    selection: createSelectionStore(),
    forgetTrades() {},
    forgetCharts() {},
    mountInspector: () => ({ destroy() {} }),
    mountCharts: async () => ({ destroy() {} })
  };
  vm.runInNewContext(source, context, { filename: appPath });
  await new Promise((resolve) => setImmediate(resolve));
  return { calls, elements, window };
}

for (const populated of [false, true]) {
  test(`remote sign-in retries the no-selection loader (${populated ? 'populated' : 'empty'} optimizer)`, async () => {
    const { calls, elements, window } = await boot({ populated });
    assert.equal(elements.get('tab-optimizer').attributes['aria-selected'], 'true');
    assert.equal(window.location.hash, '#optimizer');
    assert.equal(elements.get('result-status').textContent, 'No result selected');

    elements.get('login-credential').value = 'test-credential';
    await elements.get('login-form').listeners.submit({ preventDefault() {} });

    assert.equal(calls.login, 1);
    assert.equal(calls.list, 2, 'the result list is retried after sign-in');
    assert.equal(elements.get('result-select').value, '');
    assert.equal(elements.get('result-status').textContent, 'No result selected');
    assert.equal(elements.get('tab-optimizer').attributes['aria-selected'], 'true');
    assert.equal(window.location.hash, '#optimizer');
    assert.equal(elements.get('error').hidden, true);
    assert.equal(elements.get('panel-optimizer').children[0].textContent.includes(
      populated ? 'populated optimizer table' : 'No optimizer output beneath'), true);
  });
}

test('fixture startup loads the sample when no result is selected', async () => {
  const { calls, elements } = await boot({ fixture: true });
  assert.deepEqual(calls.getResult, ['']);
  assert.equal(elements.get('result-status').textContent,
    'Fixture mode — reading fixtures/sample-result-v1.json');
});
