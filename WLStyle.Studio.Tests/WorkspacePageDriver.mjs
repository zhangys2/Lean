// M3 PR3 workspace-page browser driver. Drives the shipped workspace page through the Chrome
// DevTools Protocol; the page has no test hooks. One scenario per invocation, chosen by argv;
// the C# fixture (WorkspacePageBrowserTests) starts the host and Chromium and asserts on the
// driver's exit code and stdout.
//
// Input note: clicks go through the DOM (the repo's J2 browser-driver pattern) and text entry
// sets the field value and fires the input/change events the page listens to; code edits write
// the Monaco model through the editor's own exposed monaco global, whose change event drives
// the page's dirty tracking exactly as typing would. Tab and Shift+Tab use CDP Input, and the
// layout scenario proves that they move focus in both directions.
//
// Usage: node WorkspacePageDriver.mjs <devtools-port> <base-url> <scenario> [args...]
// Node >= 22 (built-in WebSocket and fetch); no packages.
import { writeFileSync, mkdirSync } from 'node:fs';
import { join } from 'node:path';

const [port, base, scenario, ...args] = process.argv.slice(2);
if (!port || !base || !scenario) {
  console.error('usage: node WorkspacePageDriver.mjs <devtools-port> <base-url> <scenario> [args...]');
  process.exit(2);
}

const step = (text) => console.log(`driver: ${text}`);
const fail = (text) => { console.error(`driver FAILED: ${text}`); process.exit(1); };

const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const page = targets.find((target) => target.type === 'page');
if (!page) fail('no page target');
const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });

let nextId = 0;
const pending = new Map();
const consoleErrors = [];
const heldRequests = new Map();
let fetchHandler = null;
socket.onmessage = (message) => {
  const data = JSON.parse(message.data);
  if (data.id && pending.has(data.id)) {
    const { resolve, reject } = pending.get(data.id);
    pending.delete(data.id);
    if (data.error) reject(new Error(JSON.stringify(data.error))); else resolve(data.result);
  } else if (data.method === 'Runtime.exceptionThrown') {
    consoleErrors.push(`exception: ${JSON.stringify(data.params.exceptionDetails).slice(0, 400)}`);
  } else if (data.method === 'Runtime.consoleAPICalled' && data.params.type === 'error') {
    consoleErrors.push(`console.error: ${data.params.args.map((a) => a.value ?? a.description ?? '').join(' ').slice(0, 400)}`);
  } else if (data.method === 'Log.entryAdded'
    && data.params.entry.level === 'error' && data.params.entry.source !== 'network') {
    consoleErrors.push(`log: ${data.params.entry.text.slice(0, 400)}`);
  } else if (data.method === 'Fetch.requestPaused') {
    if (fetchHandler) fetchHandler(data.params);
    else send('Fetch.continueRequest', { requestId: data.params.requestId });
  }
};

const send = (method, params = {}) => new Promise((resolve, reject) => {
  const id = ++nextId;
  pending.set(id, { resolve, reject });
  socket.send(JSON.stringify({ id, method, params }));
});

const evaluate = async (expression) => {
  const result = await send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails).slice(0, 600));
  return result.result.value;
};

async function waitFor(description, expression, seconds = 30) {
  const deadline = Date.now() + seconds * 1000;
  let lastError = '';
  let lastValue = '<never evaluated>';
  while (Date.now() < deadline) {
    try {
      const value = await evaluate(expression);
      lastValue = JSON.stringify(value);
      if (value) return value;
    } catch (error) {
      lastError = String(error && error.message || error).slice(0, 300);
    }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  let diagnostics = '';
  try {
    diagnostics = await evaluate(`JSON.stringify({
      name: document.getElementById('strategy-name')?.textContent,
      error: document.getElementById('workspace-error')?.hidden ? '' : document.getElementById('workspace-error')?.textContent,
      tree: document.getElementById('tree-groups')?.textContent?.slice(0, 200),
      url: location.href,
      editorStatus: document.querySelector('#code-editor-root [data-role="status"]')?.textContent,
      viewLines: document.querySelectorAll('#code-editor-root .view-line').length,
      linesText: document.querySelector('#code-editor-root .view-lines')?.textContent?.slice(0, 300),
      subpanels: [...document.querySelectorAll('[id^="subpanel-"]')].map((panel) => ({
        id: panel.id, hidden: panel.hidden, text: panel.textContent?.slice(0, 400)
      })),
      positionsRows: document.querySelectorAll('#subpanel-positions tbody tr').length
    })`);
  } catch { /* page gone */ }
  fail(`timed out waiting for ${description}; page state: ${diagnostics}; last value: ${lastValue}; last error: ${lastError}; console: ${consoleErrors.join(' | ').slice(0, 600)}`);
}

async function navigate(url) {
  await send('Page.navigate', { url });
  await waitFor(`load of ${url}`, 'document.readyState === "complete"');
}

/**
 * Waits until the fetch handler has held a request of the given kind (stored in heldRequests).
 * Node-side poll: the held map lives in this process, not in the page.
 */
async function waitHeld(kind, seconds = 120) {
  const deadline = Date.now() + seconds * 1000;
  while (!heldRequests.get(kind) && Date.now() < deadline) {
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  if (!heldRequests.get(kind)) fail(`the ${kind} request was never held`);
}

/**
 * Clicks the element through the DOM, but only when it is really clickable: present, not
 * disabled, not inside a hidden subtree, visible, and not covered at its centre (the topmost
 * element at the centre point must be the element or one of its descendants). This is what
 * catches a dialog or overlay covering the page — a plain .click() would sail past it.
 */
async function click(selector) {
  const state = await evaluate(`(() => {
    const element = document.querySelector(${JSON.stringify(selector)});
    if (!element) return null;
    if (element.disabled || element.closest('[hidden]')) return 'unclickable';
    const style = getComputedStyle(element);
    if (style.display === 'none' || style.visibility === 'hidden') return 'unclickable';
    element.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    const rect = element.getBoundingClientRect();
    if (rect.width === 0 || rect.height === 0) return 'unclickable';
    const cx = rect.left + rect.width / 2;
    const cy = rect.top + rect.height / 2;
    if (cx < 0 || cy < 0 || cx >= window.innerWidth || cy >= window.innerHeight) return 'offscreen';
    const top = document.elementFromPoint(cx, cy);
    if (!top || (top !== element && !element.contains(top))) {
      return 'covered by ' + (top ? (top.id || top.className || top.tagName) : 'nothing');
    }
    element.click();
    return 'clicked';
  })()`);
  if (!state) fail(`no element ${selector}`);
  if (state === 'unclickable') fail(`${selector} is not clickable (hidden or disabled)`);
  if (state === 'offscreen') fail(`${selector} is offscreen`);
  if (state.startsWith('covered')) fail(`${selector} is ${state}`);
}

/** Clicks the tree item (or other button) whose label text equals the given name. */
async function clickLabel(selector, name) {
  const state = await evaluate(`(() => {
    const element = [...document.querySelectorAll(${JSON.stringify(selector)})]
      .find((node) => node.firstChild && node.firstChild.textContent === ${JSON.stringify(name)});
    if (!element) return null;
    if (element.disabled || element.closest('[hidden]')) return 'unclickable';
    const style = getComputedStyle(element);
    if (style.display === 'none' || style.visibility === 'hidden') return 'unclickable';
    element.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    const rect = element.getBoundingClientRect();
    if (rect.width === 0 || rect.height === 0) return 'unclickable';
    const cx = rect.left + rect.width / 2;
    const cy = rect.top + rect.height / 2;
    if (cx < 0 || cy < 0 || cx >= window.innerWidth || cy >= window.innerHeight) return 'offscreen';
    const top = document.elementFromPoint(cx, cy);
    if (!top || (top !== element && !element.contains(top))) return 'covered';
    element.click();
    return 'clicked';
  })()`);
  if (!state) fail(`no ${selector} labelled ${name}`);
  if (state !== 'clicked') fail(`${selector} labelled ${name} is not clickable (${state})`);
}

/**
 * Clicks the row whose FIRST cell's text equals the given text exactly, through the same checked
 * click as click(): the row must be present, visible, on screen and not covered at its centre — a
 * plain row.click() would sail past a dialog or overlay covering it, and a substring match would
 * confuse SPY with SPYG.
 */
async function clickRow(selector, firstCellText) {
  const state = await evaluate(`(() => {
    const element = [...document.querySelectorAll(${JSON.stringify(selector)})]
      .find((node) => (node.cells?.[0]?.textContent ?? node.textContent).trim() === ${JSON.stringify(firstCellText)});
    if (!element) return 'missing';
    if (element.closest('[hidden]')) return 'hidden';
    const style = getComputedStyle(element);
    if (style.display === 'none' || style.visibility === 'hidden') return 'hidden';
    element.scrollIntoView({ block: 'nearest', inline: 'nearest' });
    const rect = element.getBoundingClientRect();
    if (rect.width === 0 || rect.height === 0) return 'zero-size';
    const cx = rect.left + rect.width / 2;
    const cy = rect.top + rect.height / 2;
    if (cx < 0 || cy < 0 || cx >= window.innerWidth || cy >= window.innerHeight) return 'offscreen';
    const top = document.elementFromPoint(cx, cy);
    if (!top || (top !== element && !element.contains(top))) {
      return 'covered by ' + (top ? (top.id || top.className || top.tagName) : 'nothing');
    }
    element.click();
    return 'clicked';
  })()`);
  if (state !== 'clicked') fail(`row ${selector} with first cell "${firstCellText}" is not clickable (${state})`);
}

/**
 * Sets a form field's value and fires the input/change events the page listens to. The settings
 * tab reads .value directly and reacts to input/change; the ask dialogs read .value on submit.
 * The field must not be disabled, and when it is visible it must not be covered at its centre —
 * so a test that types into a disabled field or into a field a dialog covers fails here instead of
 * passing vacuously. A field on an inactive tab panel is neither disabled nor covered (the page
 * reads .value and reacts to the events exactly as it would visible), so it stays typable.
 */
async function typeInto(selector, text) {
  const state = await evaluate(`(() => {
    const element = document.querySelector(${JSON.stringify(selector)});
    if (!element) return 'missing';
    if (element.disabled) return 'disabled';
    const style = getComputedStyle(element);
    const rect = element.getBoundingClientRect();
    const visible = style.display !== 'none' && style.visibility !== 'hidden'
      && !element.closest('[hidden]') && rect.width > 0 && rect.height > 0;
    if (visible) {
      element.scrollIntoView({ block: 'nearest', inline: 'nearest' });
      const cx = rect.left + rect.width / 2;
      const cy = rect.top + rect.height / 2;
      if (cx < 0 || cy < 0 || cx >= window.innerWidth || cy >= window.innerHeight) return 'offscreen';
      const top = document.elementFromPoint(cx, cy);
      if (!top || (top !== element && !element.contains(top))) {
        return 'covered by ' + (top ? (top.id || top.className || top.tagName) : 'nothing');
      }
    }
    element.focus();
    const setter = Object.getOwnPropertyDescriptor(element.constructor.prototype, 'value')?.set;
    if (setter) setter.call(element, ${JSON.stringify(text)});
    else element.value = ${JSON.stringify(text)};
    element.dispatchEvent(new Event('input', { bubbles: true }));
    element.dispatchEvent(new Event('change', { bubbles: true }));
    return 'typed';
  })()`);
  if (state !== 'typed') fail(`cannot type into ${selector}: ${state}`);
}

/** Sets a select's value and fires the change event the page listens to; same checks as typeInto. */
async function selectOption(selector, value) {
  const state = await evaluate(`(() => {
    const element = document.querySelector(${JSON.stringify(selector)});
    if (!element) return 'missing';
    if (element.disabled) return 'disabled';
    const style = getComputedStyle(element);
    const rect = element.getBoundingClientRect();
    const visible = style.display !== 'none' && style.visibility !== 'hidden'
      && !element.closest('[hidden]') && rect.width > 0 && rect.height > 0;
    if (visible) {
      element.scrollIntoView({ block: 'nearest', inline: 'nearest' });
      const cx = rect.left + rect.width / 2;
      const cy = rect.top + rect.height / 2;
      if (cx < 0 || cy < 0 || cx >= window.innerWidth || cy >= window.innerHeight) return 'offscreen';
      const top = document.elementFromPoint(cx, cy);
      if (!top || (top !== element && !element.contains(top))) {
        return 'covered by ' + (top ? (top.id || top.className || top.tagName) : 'nothing');
      }
    }
    element.value = ${JSON.stringify(value)};
    element.dispatchEvent(new Event('change', { bubbles: true }));
    return 'selected';
  })()`);
  if (state !== 'selected') fail(`cannot select in ${selector}: ${state}`);
}

/** The Monaco model's current text (the editor exposes the monaco global). */
async function readEditorText() {
  return evaluate(`window.monaco?.editor?.getModels?.()?.[0]?.getValue?.() ?? null`);
}

/** Replaces the Monaco model's content; its change event drives the page's dirty tracking. */
async function setEditorText(text) {
  const ok = await evaluate(`(() => {
    const model = window.monaco?.editor?.getModels?.()?.[0];
    if (!model) return false;
    model.setValue(${JSON.stringify(text)});
    return true;
  })()`);
  if (!ok) fail('no Monaco model to edit');
}

/** The Monaco model's text for the file whose URI contains the given part (several files open). */
async function readEditorTextOf(pathPart) {
  return evaluate(`(() => {
    const model = (window.monaco?.editor?.getModels?.() ?? [])
      .find((m) => m.uri.toString().includes(${JSON.stringify(pathPart)}));
    return model ? model.getValue() : null;
  })()`);
}

/** Replaces the content of the model whose URI contains the given part. */
async function setEditorTextOf(pathPart, text) {
  const ok = await evaluate(`(() => {
    const model = (window.monaco?.editor?.getModels?.() ?? [])
      .find((m) => m.uri.toString().includes(${JSON.stringify(pathPart)}));
    if (!model) return false;
    model.setValue(${JSON.stringify(text)});
    return true;
  })()`);
  if (!ok) fail(`no Monaco model for ${pathPart} to edit`);
}

/** Presses a key on the focused element as a DOM keydown the page's handlers read. */
async function pressKey(key) {
  await evaluate(`document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: ${JSON.stringify(key)}, bubbles: true, cancelable: true }))`);
}

async function pressTab(shift = false) {
  const modifiers = shift ? 8 : 0;
  await send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'Tab', code: 'Tab', modifiers,
    windowsVirtualKeyCode: 9 });
  await send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'Tab', code: 'Tab', modifiers,
    windowsVirtualKeyCode: 9 });
}

/** Fetches JSON from the page's own API (same origin, with the session cookie). */
async function apiJson(path) {
  return evaluate(`(async () => {
    const response = await fetch(${JSON.stringify(path)}, { credentials: 'same-origin' });
    return { status: response.status, total: response.headers.get('X-Total-Count'),
      body: await response.json() };
  })()`);
}

/** The Monaco cursor position of the first editor, or null. */
async function editorPosition() {
  return evaluate(`(() => {
    const editors = window.monaco?.editor?.getEditors?.() ?? [];
    const position = editors[0]?.getPosition?.();
    return position ? { line: position.lineNumber, column: position.column } : null;
  })()`);
}

/**
 * A wait expression for text rendered in the Monaco view: Monaco writes spaces
 * as non-breaking spaces (U+00A0), so the rendered text is normalized before
 * the substring check.
 */
const editorViewIncludes = (needle) => `(() => {
  const el = document.querySelector('#code-editor-root .view-lines');
  if (!el) return false;
  return el.textContent.split(String.fromCharCode(160)).join(' ').includes(${JSON.stringify(needle)});
})()`;

const text = (selector) => evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? ''`);

/** The tree label of a workspace path: the file name without its extension. */
const treeLabel = (path) => path.split('/').pop().replace(/\.cs$/, '');

async function openFromTree(path) {
  await clickLabel('#tree-groups button', treeLabel(path));
  await waitFor(`strategy ${path} open`, `document.getElementById('strategy-name').textContent === ${JSON.stringify(path)}`);
  await waitFor(`settings form of ${path} loaded`, `(() => {
    const field = document.querySelector('[data-field="symbols"]');
    const notice = document.querySelector('#panel-settings > .card');
    return !!field && !field.disabled && (!notice || notice.hidden);
  })()`);
}

/** Opens a strategy from the tree and waits for the load to finish (Save enabled again),
 *  without requiring the form to be enabled — a capability-disabled or corrupt-settings
 *  strategy keeps fields disabled. */
async function openFromTreeLoaded(path) {
  await clickLabel('#tree-groups button', treeLabel(path));
  await waitFor(`strategy ${path} open`, `document.getElementById('strategy-name').textContent === ${JSON.stringify(path)}`);
  await waitFor(`strategy ${path} finished loading`, `!document.getElementById('strategy-save').disabled`);
}

/** Waits until the workspace shows a completed run in the bottom bar. */
async function waitRunCompleted(seconds = 300) {
  await waitFor('a completed run in the bottom bar',
    `document.getElementById('bottom-status').textContent.includes('completed')`, seconds);
}

/** The run ids currently offered in the run dropdown. */
const runOptions = () => evaluate(`[...document.getElementById('run-select').options].map((o) => o.value).filter((v) => v !== '')`);

/** Waits until the editor has loaded the open file (its status line says Loaded). */
async function waitEditorLoaded(seconds = 60) {
  await waitFor('the editor loaded the file',
    `document.querySelector('#code-editor-root [data-role="status"]')?.textContent.includes('Loaded')`, seconds);
}

/**
 * Fills the run fields the template strategy requires: it opts in to the symbols and sizer
 * overrides, so the run gate refuses a request without them (400 field errors beside the
 * fields) until they are supplied.
 */
async function fillRequiredRunFields() {
  await click('#tab-settings');
  await waitFor('the settings form', `(() => {
    const field = document.querySelector('[data-field="symbols"]');
    return !!field && !field.disabled;
  })()`);
  await typeInto('[data-field="symbols"]', 'SPY');
  await typeInto('[data-field="sizer"]', 'Quantity');
}

/** Saves the open file from outside the page (another client) through the real API. */
async function externalSave(path, appendText) {
  const result = await evaluate(`(async () => {
    const csrf = document.cookie.split(';').map((c) => c.trim())
      .find((c) => c.startsWith('studio-csrf='))?.slice('studio-csrf='.length);
    const file = await (await fetch('/api/editor/files/${path}', { credentials: 'same-origin' })).json();
    const response = await fetch('/api/editor/files/${path}', {
      method: 'PUT', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrf },
      body: JSON.stringify({ text: file.text + ${JSON.stringify(appendText)}, baseSourceHash: file.sourceHash })
    });
    return response.status;
  })()`);
  if (result !== 200) fail(`external save of ${path} returned ${result}`);
}

async function openWorkspace() {
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `!!document.querySelector('#tree-groups button')`);
}

async function confirmDelete() {
  await click('#tree-delete');
  const confirm = '.workspace-ask-dialog .workspace-settings-actions button:first-child';
  await waitFor('delete confirmation', `!!document.querySelector('${confirm}')`);
  await click(confirm);
}

async function nameStrategy(action, path) {
  await click(`#tree-${action}`);
  await waitFor(`${action} dialog`, `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', path);
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitFor(`${path} loaded`, `document.getElementById('strategy-name').textContent === ${JSON.stringify(path)}
    && !document.getElementById('strategy-save').disabled`);
}

// Wait for the held response to reach the page before inspecting the model or run bar.
async function releaseResponse(request, body) {
  const count = `performance.getEntriesByName(${JSON.stringify(request.request.url)}).length`;
  const before = await evaluate(count);
  if (body === undefined) {
    await send('Fetch.continueRequest', { requestId: request.requestId });
  } else {
    await send('Fetch.fulfillRequest', { requestId: request.requestId, responseCode: 200,
      responseHeaders: [{ name: 'Content-Type', value: 'application/json' }],
      body: Buffer.from(JSON.stringify(body)).toString('base64') });
  }
  await waitFor('held response delivered', `${count} > ${before}`);
  await evaluate('new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))');
}

function assertNoConsoleErrors() {
  if (consoleErrors.length > 0) fail(`console errors: ${consoleErrors.join(' | ')}`);
}

await send('Page.enable');
await send('Runtime.enable');
await send('Log.enable');
await send('Page.bringToFront');
await send('Emulation.setDeviceMetricsOverride', { width: 1600, height: 900, deviceScaleFactor: 1, mobile: false });

// ---------------------------------------------------------------- scenarios

if (scenario === 'page-flow') {
  // Create from the template, edit, run, read every result view, mark Outdated on a
  // parameter change, run again, and use the keyboard for the tabs.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  step('tree loaded');

  await click('#tree-new');
  await waitFor('the New dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', 'Created.cs');
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitFor('Created.cs open', `document.getElementById('strategy-name').textContent === 'Created.cs'`);
  await waitFor('the template parameters listed', `!!document.querySelector('[data-field="parameter:Fast"]')`);
  step('created Created.cs from the template');

  // Edit the code: a comment line at the top of the file.
  await click('#tab-code');
  await waitFor('Monaco mounted', `!!document.querySelector('#code-editor-root .monaco-editor textarea')`);
  await waitEditorLoaded();
  const original = await readEditorText();
  if (!original || !original.includes('WLStrategyBase')) fail('the template source did not load into the editor');
  await setEditorText(`// edited in the browser\n${original}`);
  await waitFor('the dirty mark in the tree', `document.getElementById('tree-groups').textContent.includes('•')`);
  step('edited the code; the tree marks the strategy dirty');

  await click('#strategy-run');
  // The template strategy opts in to the symbols and sizer overrides, so the run gate
  // refuses an empty request: the field errors land beside the fields at run time.
  await waitFor('the run refused with field errors', `(() => {
    const box = document.getElementById('workspace-error');
    return !box.hidden && box.textContent.includes('refused');
  })()`, 120);
  await waitFor('the Settings tab active with the errors',
    `document.getElementById('tab-settings').getAttribute('aria-selected') === 'true'`);
  const fieldErrors = await evaluate(`document.querySelectorAll('#panel-settings .workspace-field-error').length`);
  if (fieldErrors < 2) fail(`expected field errors beside symbols and sizer, got ${fieldErrors}`);
  step('empty run fields are refused with errors beside the fields');

  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted();
  const firstRuns = await runOptions();
  if (firstRuns.length !== 1) fail(`expected one run after the first Run, got ${firstRuns.length}`);
  step(`first run completed (${firstRuns[0]})`);

  // Results: metrics, positions, by symbol, distributions.
  await click('#tab-results');
  await waitFor('metrics rendered', `document.getElementById('subpanel-metrics').textContent.includes('24.5')`);
  await click('#subtab-positions');
  await waitFor('six position rows', `document.querySelectorAll('#subpanel-positions tbody tr').length === 6`);
  const positionsText = await text('#subpanel-positions');
  for (const symbol of ['SPY', 'QQQ', 'IWM']) {
    if (!positionsText.includes(symbol)) fail(`positions do not list ${symbol}`);
  }
  step('positions list the six closed trades');

  await click('#subtab-bysymbol');
  await waitFor('the by-symbol table', `document.querySelectorAll('#subpanel-bysymbol table tbody tr').length >= 3`);
  const totals = await evaluate(`(() => {
    const row = document.querySelector('#subpanel-bysymbol .workspace-totals-row');
    return row ? [...row.children].map((cell) => cell.textContent) : null;
  })()`);
  if (!totals) fail('no totals row in By Symbol');
  const totalsText = totals.join(' | ');
  for (const expected of ['6', '3', '2', '1', '24.5']) {
    if (!totalsText.includes(expected)) fail(`By Symbol totals lack ${expected}: ${totalsText}`);
  }
  step(`by-symbol totals match the trade list: ${totalsText}`);

  await click('#subtab-distributions');
  await waitFor('the histogram', `!!document.querySelector('#subpanel-distributions svg rect')`);
  const distribution = await evaluate(`(() => {
    const rows = [...document.querySelectorAll('#subpanel-distributions table tbody tr')];
    const counts = rows.map((row) => Number(row.children[row.children.length - 1].textContent));
    const sides = [...document.querySelectorAll('#subpanel-distributions svg text')].map((t) => t.textContent);
    return { sum: counts.reduce((a, b) => a + b, 0), bins: rows.length,
             hasLoss: sides.includes('loss'), hasGain: sides.includes('gain') };
  })()`);
  if (distribution.sum !== 6) fail(`distribution bins count ${distribution.sum} trades, expected 6`);
  if (!distribution.hasLoss || !distribution.hasGain) fail('histogram does not state loss and gain sides as text');
  step(`distribution counts sum to the trade list (${distribution.sum} over ${distribution.bins} bins)`);

  // The chart tab mounts the captured chart of the shown run.
  await click('#tab-chart');
  await waitFor('the chart mounted', `(() => {
    const root = document.getElementById('chart-root');
    return root.children.length > 0 && !root.textContent.includes('no chart');
  })()`);
  step('chart tab mounted the captured chart');

  // The bottom bar carries the summary on every tab.
  const profit = await text('#bottom-profit');
  if (!profit.includes('24.5')) fail(`bottom bar profit lacks 24.5: ${profit}`);
  const trades = await text('#bottom-trades');
  if (!trades.includes('6')) fail(`bottom bar trades lack 6: ${trades}`);
  step('bottom bar shows profit and trade count');

  // A parameter change marks the shown run Outdated; running again clears it.
  await click('#tab-settings');
  await waitFor('the settings form', `!!document.querySelector('[data-field="parameter:Fast"]')`);
  await typeInto('[data-field="parameter:Fast"]', '12');
  await waitFor('the Outdated badge', `(() => {
    const badge = document.getElementById('outdated-badge');
    return !badge.hidden && badge.textContent.includes('settings changed');
  })()`);
  step('parameter change marks the shown run Outdated');

  await click('#strategy-run');
  await waitFor('the second run completed', `(() => {
    const status = document.getElementById('bottom-status').textContent;
    return status.includes('completed') && document.getElementById('run-select').options.length === 3;
  })()`, 300);
  await waitFor('the Outdated badge cleared', `document.getElementById('outdated-badge').hidden`);
  step('second run completed and the badge cleared');

  // Keyboard: ArrowRight on a focused tab activates the next tab.
  await evaluate(`document.getElementById('tab-settings').focus()`);
  await pressKey('ArrowRight');
  await waitFor('the Code tab selected by keyboard', `document.getElementById('tab-code').getAttribute('aria-selected') === 'true'`);
  step('keyboard arrows move the tabs');

  assertNoConsoleErrors();
} else if (scenario === 'unsaved-switch') {
  // Unsaved code survives switching strategies; an external save conflicts with Save.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('Alpha.cs');
  await click('#tab-code');
  await waitFor('Monaco mounted', `!!document.querySelector('#code-editor-root .monaco-editor textarea')`);
  await waitEditorLoaded();
  const original = await readEditorText();
  await setEditorText(`// unsaved edit of Alpha\n${original}`);
  await waitFor('Alpha marked dirty', `document.getElementById('tree-groups').textContent.includes('•')`);
  step('Alpha edited and marked dirty');

  await openFromTree('Beta.cs');
  if (!(await text('#strategy-name')).includes('Beta.cs')) fail('Beta did not open');
  await waitFor('Alpha still marked dirty', `(() => {
    const button = [...document.querySelectorAll('#tree-groups button')]
      .find((node) => node.firstChild && node.firstChild.textContent === 'Alpha');
    return !!button && button.textContent.includes('•');
  })()`);
  step('switching to Beta keeps Alpha marked dirty');

  await openFromTree('Alpha.cs');
  await waitEditorLoaded();
  await waitFor('the unsaved edit restored in the editor',
    editorViewIncludes('// unsaved edit of Alpha'));
  step('switching back restores the unsaved edit');

  // Another client saves Alpha through the real API; the page's Save must conflict.
  await externalSave('Alpha.cs', '\n// saved by another client\n');
  await click('#strategy-save');
  await waitFor('the save conflict shown', `(() => {
    const box = document.getElementById('workspace-error');
    return !box.hidden && box.textContent.includes('conflict');
  })()`);
  await waitFor('the unsaved edit kept after the conflict',
    editorViewIncludes('// unsaved edit of Alpha'));
  step('external save conflicts; the page keeps the unsaved edit');

  assertNoConsoleErrors();
} else if (scenario === 'compile-error') {
  // A broken edit stops the run and lands the error on its line in the Code tab.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await click('#tab-code');
  await waitFor('Monaco mounted', `!!document.querySelector('#code-editor-root .monaco-editor textarea')`);
  await waitEditorLoaded();
  const broken = [
    'using QuantConnect.Algorithm.WLStyle;',
    '',
    'namespace WorkspaceStrategies',
    '{',
    '    public sealed class PageStrategy : WLStrategyBase',
    '    {',
    '        public override void Initialize()',
    '        {',
    '            SetStartDate(2013, 10, 7)',
    '        }',
    '    }',
    '}',
    ''
  ].join('\n');
  await setEditorText(broken);
  await click('#strategy-run');
  await waitFor('the compile failure shown', `(() => {
    const box = document.getElementById('workspace-error');
    return !box.hidden && box.textContent.includes('Compile failed');
  })()`, 120);
  await waitFor('the Code tab active', `document.getElementById('tab-code').getAttribute('aria-selected') === 'true'`);
  const diagnostics = await evaluate(`(() => {
    const list = document.querySelector('#code-editor-root [data-role="diagnostics"]');
    return list ? list.textContent : '';
  })()`);
  if (!diagnostics.includes('PageStrategy.cs') || !diagnostics.includes('CS1002')) {
    fail(`diagnostics do not name the file and error: ${diagnostics.slice(0, 300)}`);
  }
  const runs = await runOptions();
  if (runs.length !== 0) fail('a compile error must not start a run');
  // The editor really moved to the error line: the cursor sits on the line of the first error
  // diagnostic, not just the list naming it (the diagnostic text names file:line:column).
  const firstErrorLine = await evaluate(`(() => {
    const button = document.querySelector('#code-editor-root [data-role="diagnostics"] button');
    const match = button && button.textContent.match(/error\\s+\\S+\\s+\\S+:(\\d+):/);
    return match ? Number(match[1]) : null;
  })()`);
  if (!firstErrorLine) fail('no error diagnostic line to compare the cursor against');
  const position = await editorPosition();
  if (!position || position.line !== firstErrorLine) {
    fail(`the editor cursor is at ${JSON.stringify(position)}, not the first error line ${firstErrorLine}`);
  }
  step(`compile error lands on the line: ${diagnostics.slice(0, 160)}`);

  assertNoConsoleErrors();
} else if (scenario === 'cancel') {
  // A running run is cancelled from the page and ends cancelled with no result.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  // The run request compiles before it answers, so the active bar appears only
  // after the (real) compile finishes and the run is admitted.
  await waitFor('the run active bar', `!document.getElementById('run-active').hidden`, 240);
  // Wait until the launcher actually holds the run (status running), then cancel.
  await waitFor('the run running', `(async () => {
    const runs = await (await fetch('/api/runs', { credentials: 'same-origin' })).json();
    return runs.some((run) => run.status === 'running');
  })()`, 180);
  await click('#run-cancel');
  await waitFor('the run cancelled', `(() => {
    const box = document.getElementById('workspace-error');
    return !box.hidden && box.textContent.includes('cancelled');
  })()`, 60);
  const runs = await runOptions();
  if (runs.length !== 0) fail('a cancelled run must not be offered as a result run');
  step('cancel stops the run; it ends cancelled with no result');

  assertNoConsoleErrors();
} else if (scenario === 'rename-restore') {
  // A rename keeps the runs and does not by itself mark the code Outdated; the recorded
  // source can be viewed and restored as a new copy.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted();
  step('run completed before the rename');

  await click('#tree-rename');
  await waitFor('the rename dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', 'Renamed.cs');
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitFor('Renamed.cs open', `document.getElementById('strategy-name').textContent === 'Renamed.cs'`);
  await waitFor('the runs kept after the rename', `document.getElementById('run-select').options.length === 2`);
  await new Promise((resolve) => setTimeout(resolve, 1500));
  const badgeHidden = await evaluate(`document.getElementById('outdated-badge').hidden`);
  if (!badgeHidden) fail(`a bare rename must not mark the code Outdated: ${await text('#outdated-badge')}`);
  step('rename keeps the runs and does not mark the code Outdated');

  await click('#run-view-source');
  await waitFor('the source dialog', `!document.getElementById('source-dialog').hidden`);
  const source = await text('#source-dialog-body');
  if (!source.includes('PageStrategy')) fail('the recorded source does not name the strategy class');
  await click('#source-dialog-close');
  step('view source shows the recorded source');

  await click('#run-restore');
  await waitFor('the restore dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', 'Restored.cs');
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitFor('Restored.cs open', `document.getElementById('strategy-name').textContent === 'Restored.cs'`);
  await waitFor('the restored file in the tree', `(() => {
    return [...document.querySelectorAll('#tree-groups button')]
      .some((node) => node.firstChild && node.firstChild.textContent === 'Restored');
  })()`);
  step('restore as new copy creates Restored.cs from the recorded source');

  assertNoConsoleErrors();
} else if (scenario === 'reload-restart') {
  // Phase 'before': run once and reload the page; the runs survive the reload.
  // Phase 'after' (after the C# fixture restarts the host): the runs survive the restart.
  const phase = args[0] ?? 'before';
  await navigate(`${base}/workspace/?strategy=PageStrategy.cs`);
  await waitFor('PageStrategy.cs open', `document.getElementById('strategy-name').textContent === 'PageStrategy.cs'`);
  await waitFor('the settings form', `(() => {
    const field = document.querySelector('[data-field="symbols"]');
    return !!field && !field.disabled;
  })()`);
  if (phase === 'before') {
    await fillRequiredRunFields();
    await click('#strategy-run');
    await waitRunCompleted();
    await navigate(`${base}/workspace/?strategy=PageStrategy.cs`);
    await waitFor('PageStrategy.cs open after reload', `document.getElementById('strategy-name').textContent === 'PageStrategy.cs'`);
    await waitFor('the run offered after reload', `document.getElementById('run-select').options.length === 2`);
    await waitFor('the completed run shown after reload',
      `document.getElementById('bottom-status').textContent.includes('completed')`);
    step('reload keeps the runs and shows the completed run');
  } else {
    await waitFor('the run offered after the restart', `document.getElementById('run-select').options.length === 2`, 60);
    await waitFor('the completed run shown after the restart',
      `document.getElementById('bottom-status').textContent.includes('completed')`, 60);
    step('server restart keeps the runs and shows the completed run');
  }
  assertNoConsoleErrors();
} else if (scenario === 'late-answers') {
  // A late answer from the previously open strategy must never paint over the current one.
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/workspace/settings*', requestStage: 'Request' }] });
  fetchHandler = (params) => {
    if (params.request.url.includes('path=Alpha.cs')) {
      heldRequests.set('alpha-settings', params.requestId);
      step('held Alpha settings response');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await clickLabel('#tree-groups button', 'Alpha');
  await waitFor('Alpha named open', `document.getElementById('strategy-name').textContent === 'Alpha.cs'`);
  await new Promise((resolve) => setTimeout(resolve, 500));
  await clickLabel('#tree-groups button', 'Beta');
  await waitFor('Beta open with its own settings', `(() => {
    const field = document.querySelector('[data-field="startingCapital"]');
    return document.getElementById('strategy-name').textContent === 'Beta.cs' && field && field.value === '54321';
  })()`);
  step('Beta open with its own settings while Alpha answer is held');
  const held = heldRequests.get('alpha-settings');
  if (!held) fail('Alpha settings request was never held');
  await send('Fetch.continueRequest', { requestId: held });
  await new Promise((resolve) => setTimeout(resolve, 1500));
  const state = await evaluate(`(() => ({
    name: document.getElementById('strategy-name').textContent,
    capital: document.querySelector('[data-field="startingCapital"]')?.value,
    error: document.getElementById('workspace-error').hidden ? '' : document.getElementById('workspace-error').textContent
  }))()`);
  if (state.name !== 'Beta.cs' || state.capital !== '54321') {
    fail(`the late Alpha answer painted over Beta: ${JSON.stringify(state)}`);
  }
  if (state.error) fail(`unexpected error box: ${state.error}`);
  step('the late answer never painted');

  assertNoConsoleErrors();
} else if (scenario === 'settings-draft') {
  // B1: unsaved settings survive switching, restored as a draft against the server baseline.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('Alpha.cs');
  await waitFor('Alpha settings loaded', `document.querySelector('[data-field="startingCapital"]').value === '11111'`);
  await typeInto('[data-field="startingCapital"]', '50000');
  await waitFor('Alpha marked dirty', `document.getElementById('tree-groups').textContent.includes('•')`);
  step('Alpha settings edited and marked dirty');

  await openFromTree('Beta.cs');
  await openFromTree('Alpha.cs');
  await waitFor('the draft restored', `document.querySelector('[data-field="startingCapital"]').value === '50000'`);
  const dot = await evaluate(`(() => {
    const button = [...document.querySelectorAll('#tree-groups button')]
      .find((node) => node.firstChild && node.firstChild.textContent === 'Alpha');
    return !!button && button.textContent.includes('•');
  })()`);
  if (!dot) fail('Alpha lost its unsaved mark after the switch back');
  step('switching back restores the settings draft, still marked unsaved');

  await click('#strategy-save');
  await waitFor('the draft saved', `!document.getElementById('tree-groups').textContent.includes('•')`);
  const saved = await apiJson('/api/workspace/settings?path=Alpha.cs');
  if (saved.body?.settings?.startingCapital !== 50000) {
    fail(`the saved settings are ${JSON.stringify(saved.body?.settings)}`);
  }
  step('save persists the restored draft');

  assertNoConsoleErrors();
} else if (scenario === 'loading-disables') {
  // B3: while a strategy loads, its form and Save/Run are disabled.
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/workspace/settings*', requestStage: 'Request' }] });
  fetchHandler = (params) => {
    if (params.request.url.includes('path=Beta.cs')) {
      heldRequests.set('beta-settings', params.requestId);
      step('held Beta settings response');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('Alpha.cs');
  await clickLabel('#tree-groups button', 'Beta');
  await waitFor('Beta named open', `document.getElementById('strategy-name').textContent === 'Beta.cs'`);
  await waitFor('the form and buttons disabled while loading', `(() => {
    const field = document.querySelector('[data-field="symbols"]');
    return !!field && field.disabled
      && document.getElementById('strategy-save').disabled
      && document.getElementById('strategy-run').disabled;
  })()`);
  step('form and Save/Run are disabled while Beta loads');
  const held = heldRequests.get('beta-settings');
  if (!held) fail('Beta settings request was never held');
  await send('Fetch.continueRequest', { requestId: held });
  await waitFor('the form enabled after the load', `(() => {
    const field = document.querySelector('[data-field="symbols"]');
    return !!field && !field.disabled && !document.getElementById('strategy-save').disabled;
  })()`);
  step('the form and Save are enabled once Beta has loaded');

  assertNoConsoleErrors();
} else if (scenario === 'late-answers-2') {
  // B2: late file and parameters answers from the previous strategy never paint over the current one.
  await send('Fetch.enable', { patterns: [
    { urlPattern: '*api/editor/files/Alpha.cs*', requestStage: 'Request' },
    { urlPattern: '*api/workspace/parameters*', requestStage: 'Request' }
  ] });
  fetchHandler = (params) => {
    if (params.request.url.includes('Alpha.cs')) {
      const key = params.request.url.includes('parameters') ? 'alpha-parameters' : 'alpha-file';
      heldRequests.set(key, params.requestId);
      step(`held an Alpha answer (${key})`);
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await clickLabel('#tree-groups button', 'Alpha');
  await waitFor('Alpha named open', `document.getElementById('strategy-name').textContent === 'Alpha.cs'`);
  await new Promise((resolve) => setTimeout(resolve, 400));
  await clickLabel('#tree-groups button', 'Beta');
  await waitFor('Beta open with its own settings', `(() => {
    const field = document.querySelector('[data-field="startingCapital"]');
    return document.getElementById('strategy-name').textContent === 'Beta.cs' && field && field.value === '54321';
  })()`);
  step('Beta open while Alpha answers are held');
  for (const key of ['alpha-file', 'alpha-parameters']) {
    const held = heldRequests.get(key);
    if (held) await send('Fetch.continueRequest', { requestId: held });
  }
  await new Promise((resolve) => setTimeout(resolve, 1500));
  const state = await evaluate(`(() => ({
    name: document.getElementById('strategy-name').textContent,
    capital: document.querySelector('[data-field="startingCapital"]')?.value,
    betaText: (window.monaco?.editor?.getModels?.() ?? [])
      .find((model) => model.uri.toString().includes('Beta.cs'))?.getValue?.() ?? '',
    error: document.getElementById('workspace-error').hidden ? '' : document.getElementById('workspace-error').textContent
  }))()`);
  if (state.name !== 'Beta.cs' || state.capital !== '54321') {
    fail(`the late Alpha answer painted over Beta: ${JSON.stringify(state)}`);
  }
  if (!state.betaText.includes('class Beta')) {
    fail(`the editor does not show Beta's text: ${state.betaText.slice(0, 80)}`);
  }
  if (state.error) fail(`unexpected error box: ${state.error}`);
  step('the late file and parameters answers never painted over Beta');

  assertNoConsoleErrors();
} else if (scenario === 'rename-delete-drafts') {
  // B4: rename moves the unsaved code and settings; delete warns and drops them; a new file at
  // the old path never shows the old text.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('Alpha.cs');
  await click('#tab-code');
  await waitFor('Monaco mounted', `!!document.querySelector('#code-editor-root .monaco-editor textarea')`);
  await waitEditorLoaded();
  const original = await readEditorText();
  await setEditorText(`// unsaved edit of Alpha\n${original}`);
  await typeInto('[data-field="startingCapital"]', '50000');
  await waitFor('Alpha marked dirty', `document.getElementById('tree-groups').textContent.includes('•')`);
  step('Alpha edited (code and settings) and marked dirty');

  await click('#tree-rename');
  await waitFor('the rename dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', 'Gamma.cs');
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitFor('Gamma.cs open', `document.getElementById('strategy-name').textContent === 'Gamma.cs'`);
  await waitEditorLoaded();
  await waitFor('the unsaved code moved to Gamma', editorViewIncludes('// unsaved edit of Alpha'));
  await waitFor('the unsaved settings moved to Gamma',
    `document.querySelector('[data-field="startingCapital"]').value === '50000'`);
  step('rename moved the unsaved code and settings to the new path');

  await click('#tree-delete');
  await waitFor('the delete dialog', `!!document.querySelector('.workspace-ask-dialog .workspace-dialog-card')`);
  const message = await text('.workspace-ask-dialog .workspace-dialog-card');
  if (!message.includes('unsaved')) fail(`the delete dialog does not warn about unsaved edits: ${message}`);
  await click('.workspace-ask-dialog .workspace-settings-actions button:first-child');
  await waitFor('nothing open after the delete',
    `document.getElementById('strategy-name').textContent === 'No strategy open'`);
  step('delete asked first, warned about the unsaved edits, and dropped them');

  await click('#tree-new');
  await waitFor('the New dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', 'Gamma.cs');
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitFor('Gamma.cs open again', `document.getElementById('strategy-name').textContent === 'Gamma.cs'`);
  await click('#tab-code');
  await waitFor('the editor model of the new file', `(() => {
    const models = window.monaco?.editor?.getModels?.() ?? [];
    return models.some((model) => model.uri.toString().includes('Gamma.cs'));
  })()`, 60);
  const created = await evaluate(`(() => {
    const model = (window.monaco?.editor?.getModels?.() ?? [])
      .find((m) => m.uri.toString().includes('Gamma.cs'));
    return model ? model.getValue() : null;
  })()`);
  if (!created) fail('no editor model for the new file');
  if (!created.includes('WLStrategyBase')) fail('the new file did not load the template text');
  if (created.includes('// unsaved edit of Alpha')) fail('the new file at the old path shows the old unsaved text');
  const capital = await evaluate(`document.querySelector('[data-field="startingCapital"]').value`);
  if (capital !== '') fail(`the new file inherited old settings: ${capital}`);
  step('a new file at the old path shows clean text and settings');

  assertNoConsoleErrors();
} else if (scenario === 'run-tracking') {
  // B5: the active run is tracked independently of the open strategy and survives a reload.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitFor('the run active bar', `!document.getElementById('run-active').hidden`, 240);
  step('run started on PageStrategy');

  await openFromTree('Beta.cs');
  step('switched to Beta while the run is active');
  await waitFor('the run finished server-side', `(async () => {
    const runs = await (await fetch('/api/runs', { credentials: 'same-origin' })).json();
    return runs.some((run) => ['completed', 'failed', 'cancelled'].includes(run.status));
  })()`, 300);
  await waitFor('the active bar cleared and Run enabled', `(() => {
    return document.getElementById('run-active').hidden && !document.getElementById('strategy-run').disabled;
  })()`, 60);
  const state = await evaluate(`(() => ({
    name: document.getElementById('strategy-name').textContent,
    error: document.getElementById('workspace-error').hidden ? '' : document.getElementById('workspace-error').textContent,
    status: document.getElementById('bottom-status').textContent
  }))()`);
  if (state.name !== 'Beta.cs') fail(`the finished run painted over Beta: ${JSON.stringify(state)}`);
  if (!state.error.includes('finished')) fail(`the page does not say the run finished: ${JSON.stringify(state)}`);
  if (state.status.includes('completed')) fail(`Beta's bottom bar shows the other strategy's run: ${state.status}`);
  step('the finished run is only announced; Beta stays on screen with Run enabled');

  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitFor('the second run active', `!document.getElementById('run-active').hidden`, 240);
  await navigate(`${base}/workspace/?strategy=PageStrategy.cs`);
  await waitFor('the active run reflected after reload', `!document.getElementById('run-active').hidden`, 60);
  step('a reload during the run shows the active bar again');
  await waitFor('the run completed after reload', `(() => {
    return document.getElementById('run-select').options.length === 3
      && document.getElementById('bottom-status').textContent.includes('completed');
  })()`, 300);
  await waitFor('Run enabled after the run', `!document.getElementById('strategy-run').disabled`, 60);
  step('after the reload the poll ran to the end: the result is shown and Run is enabled');

  assertNoConsoleErrors();
} else if (scenario === 'run-switch-clears') {
  // B6: choosing a run clears the old numbers at once; a failed load leaves 'not available'
  // with the reason; the Positions filter resets with the run.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted();
  await click('#strategy-run');
  await waitFor('the second run completed', `document.getElementById('run-select').options.length === 3`, 300);
  step('two completed runs');

  await click('#tab-results');
  await click('#subtab-bysymbol');
  await waitFor('the by-symbol table', `document.querySelectorAll('#subpanel-bysymbol table tbody tr').length >= 3`);
  // The filter is set the way a reader sets it — by clicking a By Symbol row — so the stored
  // positionsFilter really holds it (typing into the box alone never reaches that state, which
  // made the old reset assertion pass vacuously).
  await clickRow('#subpanel-bysymbol table tbody tr', 'SPY');
  await waitFor('the filter applied by the By Symbol row', `(() => {
    const input = document.querySelector('#subpanel-positions .symbol-filter input');
    const count = document.querySelector('#subpanel-positions .symbol-filter-count');
    return !!input && input.value === 'SPY R735QTJ8XC9X' && !!count && count.textContent === '3 of 6';
  })()`);
  step('positions filtered to exactly SPY by a By Symbol row click');

  const runs = await runOptions();
  const shown = await evaluate(`document.getElementById('run-select').value`);
  const other = runs.find((id) => id !== shown);
  if (!other) fail('no other run to pick');
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/results/*', requestStage: 'Request' }] });
  fetchHandler = (params) => {
    const path = new URL(params.request.url).pathname;
    if (/\/api\/results\/[^/]+$/.test(path) && params.request.url.includes(other)) {
      heldRequests.set('other-result', params.requestId);
      step('held the other run result document');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await selectOption('#run-select', other);
  await waitFor('the old numbers cleared at once', `(() => {
    const profit = document.getElementById('bottom-profit').textContent;
    return !profit.includes('24.5') && profit.includes('not available');
  })()`);
  step('choosing a run clears the previous numbers immediately');

  await send('Fetch.continueRequest', { requestId: heldRequests.get('other-result') });
  await waitFor('the picked run loaded with the filter reset', `(() => {
    const input = document.querySelector('#subpanel-positions .symbol-filter input');
    return document.getElementById('bottom-profit').textContent.includes('24.5')
      && !!input && input.value === ''
      && document.querySelectorAll('#subpanel-positions tbody tr').length === 6;
  })()`, 60);
  step('the loaded run shows its own numbers and the Positions filter reset');

  // Now fail a load: 'not available' with the reason, never the previous run's numbers.
  const shownNow = await evaluate(`document.getElementById('run-select').value`);
  const failing = runs.find((id) => id !== shownNow);
  fetchHandler = (params) => {
    const path = new URL(params.request.url).pathname;
    if (/\/api\/results\/[^/]+$/.test(path) && params.request.url.includes(failing)) {
      heldRequests.set('failing-result', params.requestId);
      step('held the result document to fail');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await selectOption('#run-select', failing);
  await waitFor('the numbers cleared again', `(() => {
    const profit = document.getElementById('bottom-profit').textContent;
    return !profit.includes('24.5') && profit.includes('not available');
  })()`);
  await send('Fetch.failRequest', { requestId: heldRequests.get('failing-result'), errorReason: 'Failed' });
  await waitFor('the failed load leaves not available with the reason', `(() => {
    const profit = document.getElementById('bottom-profit').textContent;
    return profit.includes('not available') && profit.includes('could not be loaded') && !profit.includes('24.5');
  })()`, 30);
  step('a failed load leaves not available with the reason, never the previous numbers');

  assertNoConsoleErrors();
} else if (scenario === 'beforeunload') {
  // B7: leaving the page with unsaved edits triggers the browser's warning.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('Alpha.cs');
  const clean = await evaluate(`(() => {
    const event = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(event);
    return event.defaultPrevented;
  })()`);
  if (clean) fail('the beforeunload warning fires with no unsaved edits');
  await click('#tab-code');
  await waitFor('Monaco mounted', `!!document.querySelector('#code-editor-root .monaco-editor textarea')`);
  await waitEditorLoaded();
  const original = await readEditorText();
  await setEditorText(`// unsaved\n${original}`);
  await waitFor('Alpha marked dirty', `document.getElementById('tree-groups').textContent.includes('•')`);
  const dirty = await evaluate(`(() => {
    const event = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(event);
    return event.defaultPrevented;
  })()`);
  if (!dirty) fail('the beforeunload warning does not fire with unsaved edits');
  step('the browser warning fires exactly when there are unsaved edits');

  assertNoConsoleErrors();
} else if (scenario === 'corrupt-settings') {
  // B8: a corrupt settings file still opens (code and runs), with the problem shown and the
  // settings form disabled. Phase 'before' runs once; the C# fixture then corrupts the settings
  // file; phase 'after' reloads and checks the open.
  const phase = args[0] ?? 'before';
  if (phase === 'before') {
    await navigate(`${base}/workspace/`);
    await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
    await openFromTree('PageStrategy.cs');
    await fillRequiredRunFields();
    await click('#strategy-run');
    await waitRunCompleted();
    step('run completed before the settings file is corrupted');
  } else {
    await navigate(`${base}/workspace/?strategy=PageStrategy.cs`);
    await waitFor('PageStrategy.cs open despite the corrupt settings',
      `document.getElementById('strategy-name').textContent === 'PageStrategy.cs'`, 60);
    await waitFor('the corrupt settings problem shown', `(() => {
      const box = document.getElementById('workspace-error');
      return !box.hidden && box.textContent.includes('corrupt');
    })()`, 60);
    await waitFor('the settings form disabled', `document.querySelector('[data-field="symbols"]').disabled`, 30);
    await waitFor('unavailable runs are not misreported as no runs',
      `document.getElementById('run-select').options.length === 1 && document.getElementById('run-select').disabled
        && document.getElementById('run-select').options[0].textContent === 'runs unavailable (settings unreadable)'
        && document.getElementById('workspace-error').textContent.includes('past runs are not reachable until the settings file is readable')`, 10);
    await click('#tab-code');
    await waitEditorLoaded(60);
    const source = await readEditorText();
    if (!source.includes('WLStrategyBase')) fail('the code did not load for the corrupt-settings strategy');
    step('corrupt settings open code with the form disabled; historical runs are not guessed by path');
  }
  assertNoConsoleErrors();
} else if (scenario === 'capabilities') {
  // C1+C3: unsupported settings are disabled with the reason and not sent to the run; a saved
  // value in them is shown as ignored; parameter defaults are placeholders, not values.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTreeLoaded('Plain.cs');
  await waitFor('the unsupported settings disabled with the reason', `(() => {
    const symbols = document.querySelector('[data-field="symbols"]');
    const sizer = document.querySelector('[data-field="sizer"]');
    const capital = document.querySelector('[data-field="startingCapital"]');
    return !!symbols && symbols.disabled && !!sizer && sizer.disabled && !!capital && !capital.disabled
      && document.getElementById('panel-settings').textContent.includes('Not sent to the run');
  })()`);
  const symbolsValue = await evaluate(`document.querySelector('[data-field="symbols"]').value`);
  if (symbolsValue !== 'SPY') fail(`the saved value is not shown in the disabled field: ${symbolsValue}`);
  const ignored = await evaluate(`document.getElementById('panel-settings').textContent.includes('saved value is ignored')`);
  if (!ignored) fail('the disabled field with a saved value does not say it is ignored');
  step('unsupported settings are disabled with the reason; the saved value is shown as ignored');

  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/workspace/runs', requestStage: 'Request' }] });
  fetchHandler = (params) => {
    if (params.request.method === 'POST') {
      heldRequests.set('run-request', params.requestId);
      heldRequests.set('run-body', params.request.postData ?? '');
      step('held the run request');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await click('#strategy-run');
  const deadline = Date.now() + 120000;
  while (!heldRequests.get('run-request') && Date.now() < deadline) {
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  const body = heldRequests.get('run-body');
  if (!body) fail('the run request was never held');
  const parsed = JSON.parse(body);
  if ('symbols' in (parsed.settings ?? {})) fail(`the disabled symbols setting was sent: ${body}`);
  if (parsed.settings?.startingCapital !== 7777) fail(`the enabled capital setting was not sent: ${body}`);
  step('the disabled setting is not sent to the run; the enabled one is');
  await send('Fetch.continueRequest', { requestId: heldRequests.get('run-request') });
  await waitRunCompleted(300);
  await send('Fetch.disable');
  fetchHandler = null;

  await openFromTree('PageStrategy.cs');
  await waitFor('the template parameters listed', `!!document.querySelector('[data-field="parameter:Fast"]')`);
  const fast = await evaluate(`(() => {
    const input = document.querySelector('[data-field="parameter:Fast"]');
    return { value: input.value, placeholder: input.placeholder };
  })()`);
  if (fast.value !== '') fail(`the parameter default was filled in as a value: ${JSON.stringify(fast)}`);
  if (!fast.placeholder.includes('10')) fail(`the default is not shown as a placeholder: ${JSON.stringify(fast)}`);
  await click('#strategy-save');
  await waitFor('the settings saved',
    `document.querySelector('#panel-settings .workspace-settings-actions').textContent.includes('Saved on the server')`);
  const settings = await apiJson('/api/workspace/settings?path=PageStrategy.cs');
  const parameters = settings.body?.settings?.parameters ?? {};
  if (Object.keys(parameters).length !== 0) {
    fail(`parameter defaults were saved as values: ${JSON.stringify(parameters)}`);
  }
  step('parameter defaults are placeholders; nothing was stored');

  assertNoConsoleErrors();
} else if (scenario === 'capture-left-out') {
  // C2+A9: the Chart tab names the symbols left out of capture and why, and shows one trade
  // navigation set.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await typeInto('[data-field="symbols"]', 'SPY, QQQ, IWM, AAPL, MSFT, AMZN, NVDA, TSLA, META, GOOG');
  await click('#strategy-run');
  await waitRunCompleted(300);
  step('run with ten symbols completed');

  await click('#tab-chart');
  await waitFor('the chart tab names the left-out symbols', `(() => {
    const text = document.getElementById('chart-root').textContent;
    return text.includes('META') && text.includes('GOOG') && text.includes('limit of 8');
  })()`, 60);
  const ownNav = await evaluate(`!!document.querySelector('#chart-root .chart-trade-nav')`);
  if (ownNav) fail('the chart still shows its own previous/next set next to the page one');
  step('the chart tab names the left-out symbols and why, with one trade navigation set');

  assertNoConsoleErrors();
} else if (scenario === 'bysymbol-exact') {
  // C7+A7+B5: a By Symbol row filters Positions to exactly that symbol — SPY does not include
  // SPYG (the fixture trades both) — through the checked row click; the tables show the ticker
  // with the full symbol id in the tooltip; and while the filter narrows only Positions, the
  // chart's "n of N" and its buttons still cover every trade of the run.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted();
  await click('#tab-results');
  await click('#subtab-bysymbol');
  await waitFor('the by-symbol table with SPY and SPYG rows',
    `document.querySelectorAll('#subpanel-bysymbol table tbody tr').length >= 4`);
  const cell = await evaluate(`(() => {
    const row = [...document.querySelectorAll('#subpanel-bysymbol table tbody tr')]
      .find((r) => (r.cells?.[0]?.textContent ?? '').trim() === 'SPY');
    const span = row ? row.querySelector('td span') : null;
    return span ? { text: span.textContent, title: span.title } : null;
  })()`);
  if (!cell || cell.text !== 'SPY') fail(`the by-symbol cell does not show the ticker: ${JSON.stringify(cell)}`);
  if (!cell.title.includes('R735QTJ8XC9X')) fail(`the full symbol id is not in the tooltip: ${JSON.stringify(cell)}`);
  // The checked row click: a covered row would fail here instead of passing through row.click().
  await clickRow('#subpanel-bysymbol table tbody tr', 'SPY');
  await waitFor('positions filtered exactly', `(() => {
    const input = document.querySelector('#subpanel-positions .symbol-filter input');
    const count = document.querySelector('#subpanel-positions .symbol-filter-count');
    return !!input && input.value === 'SPY R735QTJ8XC9X' && !!count && count.textContent === '3 of 8';
  })()`);
  const rows = await evaluate(`document.querySelectorAll('#subpanel-positions tbody tr').length`);
  if (rows !== 3) fail(`the exact filter shows ${rows} rows, expected 3 (SPYG must not match SPY)`);
  step('a By Symbol row filters Positions to exactly that symbol (SPY, not SPYG), via the checked click');

  // Editing the filter text turns the exact match back into a substring search, which DOES match
  // SPYG — proving the exact behaviour above was exact and not a substring coincidence.
  await typeInto('#subpanel-positions .symbol-filter input', 'SPY');
  await waitFor('the substring filter matches SPY and SPYG',
    `document.querySelector('#subpanel-positions .symbol-filter-count').textContent === '5 of 8'`);
  step('typing SPY as a substring matches SPY and SPYG (5 of 8), unlike the exact row filter');

  // B5: with the Positions filter active, the chart still counts every trade of the run.
  await click('#tab-chart');
  await waitFor('the chart counts all trades, not the filtered ones',
    `document.getElementById('trade-position').textContent.includes('of 8')`, 60);
  await click('#trade-next');
  await waitFor('the first trade selected', `document.getElementById('trade-position').textContent.includes('Trade 1 of 8')`, 30);
  for (let index = 0; index < 4; index++) await click('#trade-next');
  await waitFor('the buttons reach trades beyond the filtered set',
    `document.getElementById('trade-position').textContent.includes('Trade 5 of 8')`, 30);
  step('the chart "n of N" and its buttons cover all 8 trades while Positions shows 3');

  assertNoConsoleErrors();
} else if (scenario === 'layout') {
  // D2/D4 (E): layout checks at 1600x900 and 400x900 on each tab. Sideways scrolling is measured
  // per visible panel and per table (the document element cannot move: body overflow is hidden),
  // the summary bar and Run must have a non-zero size inside the window, the metrics tables must
  // fit without sideways scrolling at both widths, and the closed phone drawer must be invisible
  // to keyboard focus.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted();
  for (const width of [1600, 400]) {
    await send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
    await new Promise((resolve) => setTimeout(resolve, 300)); // let the drawer transition settle
    for (const tab of ['settings', 'code', 'results', 'chart']) {
      await click(`#tab-${tab}`);
      if (tab === 'results') {
        // The metrics tables (D2) and a wide table (positions) both get measured.
        await click('#subtab-metrics');
        await waitFor(`visible metric values at ${width}px`, `(() => {
          const sections = [...document.querySelectorAll('#subpanel-metrics section')];
          const expected = [['Lean statistics', 'Start Equity', '100000'], ['WL_* statistics', 'WL_NetProfit', '24.5']];
          return expected.every(([title, key, amount]) => {
            const section = sections.find(s => s.querySelector('h2')?.textContent.startsWith(title));
            const row = [...(section?.querySelectorAll('tbody tr') ?? [])].find(r => r.cells[0]?.textContent.trim() === key);
            const value = row?.cells[1];
            if (!value || value.textContent.trim() !== amount) return false;
            const rect = value.getBoundingClientRect();
            return rect.width > 0 && rect.height > 0
              && rect.left >= 0 && rect.right <= innerWidth && value.scrollWidth <= value.clientWidth + 1
              && getComputedStyle(value).visibility === 'visible';
          });
        })()`);
        // D2: the Parsed column repeats the raw cell's tooltip and is hidden on this page.
        const parsedHeader = await evaluate(`(() => {
          const headers = [...document.querySelectorAll('#subpanel-metrics th')]
            .map((th) => th.textContent.trim());
          return headers.includes('Parsed') ? headers : null;
        })()`);
        if (parsedHeader) {
          fail(`${width}px results: the metrics table still shows the Parsed column: ${JSON.stringify(parsedHeader)}`);
        }
        // The raw cells must show the values themselves, never a stringified object.
        const objectCells = await evaluate(`(() => {
          const bad = [...document.querySelectorAll('#subpanel-metrics td')]
            .filter((td) => td.textContent.includes('[object'))
            .map((td) => td.textContent.trim());
          return bad.length > 0 ? bad.slice(0, 3) : null;
        })()`);
        if (objectCells) {
          fail(`${width}px results: a metrics cell shows a stringified object: ${JSON.stringify(objectCells)}`);
        }
      }
      await new Promise((resolve) => setTimeout(resolve, 600));
      const report = await evaluate(`(() => {
        const dialogs = [...document.querySelectorAll('.workspace-dialog')]
          .filter((d) => getComputedStyle(d).display !== 'none');
        const conflict = document.querySelector('#code-editor-root [data-role="conflict"]');
        const bar = document.querySelector('.workspace-bottombar').getBoundingClientRect();
        const run = document.getElementById('strategy-run').getBoundingClientRect();
        const panel = document.getElementById('panel-code').getBoundingClientRect();
        const monaco = document.querySelector('#code-editor-root .monaco-editor');
        const monacoRect = monaco ? monaco.getBoundingClientRect() : null;
        const visible = (el) => !el.hidden && el.getBoundingClientRect().width > 0
          && getComputedStyle(el).display !== 'none' && getComputedStyle(el).visibility !== 'hidden';
        // Per panel and per table, not the document element (body overflow is hidden, so that
        // number can never move and the old assertion was dead).
        const panels = [...document.querySelectorAll('[id^="panel-"], [id^="subpanel-"]')]
          .filter(visible)
          .map((el) => ({ id: el.id, over: el.scrollWidth - el.clientWidth }));
        const tables = [...document.querySelectorAll('.table-scroll')]
          .filter(visible)
          .map((el) => ({
            panel: el.closest('[id^="panel-"], [id^="subpanel-"]')?.id ?? '',
            over: el.scrollWidth - el.clientWidth,
            scrolls: ['auto', 'scroll'].includes(getComputedStyle(el).overflowX)
          }));
        const tree = document.querySelector('.workspace-tree');
        return {
          dialogsOpen: dialogs.length,
          conflictOpen: !!conflict && getComputedStyle(conflict).display !== 'none',
          barTop: bar.top, barBottom: bar.bottom, barWidth: bar.width, barHeight: bar.height,
          runBottom: run.bottom, runRight: run.right, runWidth: run.width, runHeight: run.height,
          innerHeight: window.innerHeight, innerWidth: window.innerWidth,
          bodyScrollWidth: document.body.scrollWidth,
          panels, tables,
          treeVisibility: tree ? getComputedStyle(tree).visibility : '',
          monacoWidth: monacoRect ? monacoRect.width : 0, panelWidth: panel.width
        };
      })()`);
      if (report.dialogsOpen > 0) fail(`${width}px ${tab}: a dialog is open`);
      if (report.conflictOpen) fail(`${width}px ${tab}: the editor conflict box is open`);
      // The summary bar and Run must be really visible (a display:none bar has a zero rect and
      // used to pass the inside-the-window check) and inside the window.
      if (report.barWidth <= 0 || report.barHeight <= 0) {
        fail(`${width}px ${tab}: the summary bar has no visible size: ${JSON.stringify(report)}`);
      }
      if (report.barBottom > report.innerHeight + 1 || report.barTop < 0) {
        fail(`${width}px ${tab}: the summary bar is outside the window: ${JSON.stringify(report)}`);
      }
      if (report.runWidth <= 0 || report.runHeight <= 0) {
        fail(`${width}px ${tab}: Run has no visible size: ${JSON.stringify(report)}`);
      }
      if (report.runBottom > report.innerHeight + 1 || report.runRight > report.innerWidth + 1) {
        fail(`${width}px ${tab}: Run is outside the window: ${JSON.stringify(report)}`);
      }
      if (report.bodyScrollWidth > report.innerWidth + 1) {
        fail(`${width}px ${tab}: the body scrolls sideways (${report.bodyScrollWidth} > ${report.innerWidth})`);
      }
      if (!report.panels.some(p => p.id === `panel-${tab}`)) fail(`missing visible ${tab} panel`);
      if (tab === 'results' && !report.tables.some(t => t.panel === 'subpanel-metrics')) fail('no metric tables measured');
      const overflowingPanels = report.panels.filter((p) => p.over > 1);
      if (overflowingPanels.length > 0) {
        fail(`${width}px ${tab}: panels scroll sideways: ${JSON.stringify(overflowingPanels)}`);
      }
      const metricsOverflow = report.tables.filter((t) => t.panel === 'subpanel-metrics' && t.over > 1);
      if (metricsOverflow.length > 0) {
        fail(`${width}px ${tab}: a metrics table needs sideways scrolling: ${JSON.stringify(metricsOverflow)}`);
      }
      const clippedTables = report.tables.filter((t) => t.over > 1 && !t.scrolls);
      if (clippedTables.length > 0) {
        fail(`${width}px ${tab}: a table overflows without a scrolling container: ${JSON.stringify(clippedTables)}`);
      }
      if (width === 1600 && tab === 'code' && report.monacoWidth < 0.7 * report.panelWidth) {
        fail(`desktop code editor is ${report.monacoWidth}px of a ${report.panelWidth}px panel (under 70%)`);
      }
      step(`layout ok at ${width}px on ${tab} (${report.panels.length} panels, ${report.tables.length} tables measured)`);
    }
    if (width === 400) {
      // D4: the closed phone drawer is invisible to keyboard focus (visibility, not just the
      // transform), so Tab never reaches an off-screen control; the open drawer is visible.
      const closedVisibility = await evaluate(`getComputedStyle(document.querySelector('.workspace-tree')).visibility`);
      if (closedVisibility !== 'hidden') {
        fail(`the closed phone drawer is still visible to keyboard focus: ${closedVisibility}`);
      }
      await click('#tree-toggle');
      await waitFor('the drawer open', `document.body.classList.contains('tree-open')`);
      const openVisibility = await evaluate(`getComputedStyle(document.querySelector('.workspace-tree')).visibility`);
      if (openVisibility !== 'visible') fail(`the open drawer is not visible: ${openVisibility}`);
      await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))`);
      await waitFor('the drawer closed', `!document.body.classList.contains('tree-open')`);
      await new Promise((resolve) => setTimeout(resolve, 400)); // let the visibility transition finish
      const reclosedVisibility = await evaluate(`getComputedStyle(document.querySelector('.workspace-tree')).visibility`);
      if (reclosedVisibility !== 'hidden') {
        fail(`the closed drawer stays visible to Tab after closing: ${reclosedVisibility}`);
      }
      await evaluate(`document.getElementById('tree-toggle').focus()`);
      await pressTab(true);
      const backward = await evaluate(`document.activeElement.id`);
      if (backward === 'tree-toggle') fail('Shift+Tab did not move focus');
      if (backward !== 'nav-history') fail(`Shift+Tab entered or skipped the wrong focus target: ${backward}`);
      await pressTab();
      const forward = await evaluate(`document.activeElement.id`);
      if (forward !== 'tree-toggle') fail(`Tab did not skip the closed drawer back to Strategies: ${forward}`);
      step('Shift+Tab and Tab skip the closed phone drawer in both directions; keys move focus');
    }
  }
  assertNoConsoleErrors();
} else if (scenario === 'chart-pending') {
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted(300);
  await waitFor('the result document finished loading', `document.getElementById('bottom-profit').textContent.includes('24.5')`, 60);
  await evaluate('new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))');
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/results/*/charts', requestStage: 'Request' }] });
  fetchHandler = (params) => {
    if (new URL(params.request.url).pathname.endsWith('/charts') && !heldRequests.has('chart-list')) {
      heldRequests.set('chart-list', params);
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await evaluate(`(() => {
    const host = document.getElementById('chart-root');
    window.__chartMountStarts = 0;
    const append = host.append.bind(host);
    host.append = (...nodes) => {
      window.__chartMountStarts += 1;
      for (const node of nodes) {
        if (node.nodeType === 1) node.dataset.mount = String(window.__chartMountStarts);
      }
      return append(...nodes);
    };
    window.__chartResizeListeners = new Set();
    const add = window.addEventListener.bind(window);
    const remove = window.removeEventListener.bind(window);
    window.addEventListener = (type, listener, options) => {
      if (type === 'resize') window.__chartResizeListeners.add(listener);
      return add(type, listener, options);
    };
    window.removeEventListener = (type, listener, options) => {
      if (type === 'resize') window.__chartResizeListeners.delete(listener);
      return remove(type, listener, options);
    };
  })()`);
  for (let visit = 0; visit < 3; visit += 1) {
    await click('#tab-chart');
    if (visit === 0) await waitHeld('chart-list');
    await click('#tab-settings');
  }
  await click('#tab-chart');
  const starts = await evaluate('window.__chartMountStarts');
  if (starts !== 4) fail(`the scenario started ${starts} chart mounts instead of four`);
  await releaseResponse(heldRequests.get('chart-list'));
  await waitFor('the shared chart list resolved', `document.querySelectorAll('#chart-root .chart-toolbar').length >= 1`, 60);
  await evaluate('new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))');
  const mounted = await evaluate(`document.querySelectorAll('#chart-root .chart-toolbar').length`);
  if (mounted !== 1) fail(`four rapid visits piled up ${mounted} charts instead of one`);
  const identity = await evaluate(`document.querySelector('#chart-root .chart-toolbar')?.closest('[data-mount]')?.dataset.mount`);
  if (identity !== '4') fail(`the surviving panel belongs to mount ${identity}, not the latest mount 4`);
  const listResponses = await evaluate(`performance.getEntriesByType('resource').filter((entry) =>
    new URL(entry.name).pathname.endsWith('/charts')).length`);
  if (listResponses !== 1) fail(`the four mounts used ${listResponses} chart-list responses instead of one shared response`);
  const listeners = await evaluate('window.__chartResizeListeners.size');
  if (listeners !== 1) fail(`discarded mounts left ${listeners} live resize listeners instead of one`);
  step('four rapid visits sharing one response leave the latest chart and one listener');
  await click('#tab-settings');
  await waitFor('leaving emptied every pending chart', `document.getElementById('chart-root').children.length === 0`);
  if (await evaluate('window.__chartResizeListeners.size') !== 0) fail('leaving the tab leaked a discarded chart listener');
  await click('#tab-chart');
  await waitFor('returning still mounts exactly one chart', `document.querySelectorAll('#chart-root .chart-toolbar').length === 1`, 60);
  step('the tab remains mountable after the discarded pending visits');
  await send('Fetch.disable');
  fetchHandler = null;
  assertNoConsoleErrors();
} else if (scenario === 'navigation-surfaces') {
  const shotsDir = args[0] ?? '';
  if (shotsDir) mkdirSync(shotsDir, { recursive: true });
  for (const width of [1600, 400]) {
    await send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
    for (const page of ['workspace', 'optimizer', 'history']) {
      await navigate(`${base}/${page}/`);
      if (page === 'workspace') {
        await waitFor('the Workspace tree mounted', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
      } else if (page === 'optimizer') {
        await waitFor('the dedicated Optimizer table mounted', `document.querySelector('#optimizer-root select[aria-label="Optimizer run"]')?.value === 'optimizer-run'
          && document.querySelectorAll('#optimizer-root tbody tr').length > 0`, 60);
      } else {
        await waitFor('History loaded its populated run list', `document.getElementById('list-status').textContent.includes('imported run(s)')
          && document.querySelectorAll('#run-table tbody tr').length > 0`, 60);
      }
      const navigation = await evaluate(`[...document.querySelectorAll('header a')].map((link) => ({
        label: link.textContent.trim(), path: new URL(link.href).pathname
      }))`);
      for (const target of ['/workspace/', '/optimizer/', '/history/']) {
        if (!navigation.some((link) => link.path === target)) {
          fail(`${page} at ${width}px lacks navigation to ${target}: ${JSON.stringify(navigation)}`);
        }
      }
      const overflow = await evaluate('document.documentElement.scrollWidth - innerWidth');
      if (overflow > 1) {
        const offenders = await evaluate(`[...document.querySelectorAll('body *')].filter((element) => {
          const rect = element.getBoundingClientRect();
          return rect.right > innerWidth + 1 && rect.width > 0;
        }).slice(0, 12).map((element) => ({
          tag: element.tagName, id: element.id, class: element.className,
          right: Math.round(element.getBoundingClientRect().right), width: Math.round(element.getBoundingClientRect().width)
        }))`);
        fail(`${page} overflows the ${width}px viewport by ${overflow}px: ${JSON.stringify(offenders)}`);
      }
      if (shotsDir) {
        const shot = await send('Page.captureScreenshot', { format: 'png' });
        writeFileSync(join(shotsDir, `${width}-${page}.png`), Buffer.from(shot.data, 'base64'));
      }
      step(`${page} rendered with complete navigation at ${width}px`);
    }
  }
  assertNoConsoleErrors();
} else if (scenario === 'final-flow') {
  const phase = args[0] ?? 'before';
  const completedRuns = async () => {
    const response = await apiJson('/api/runs');
    return (Array.isArray(response.body) ? response.body : []).filter((run) => run.status === 'completed');
  };
  if (phase === 'before') {
    await navigate(`${base}/`);
    await waitFor('the root redirect opened Workspace', `location.pathname === '/workspace/'
      && document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
    step('the root URL redirected to Workspace');

    await click('#tree-new');
    await waitFor('the New dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
    await typeInto('.workspace-ask-dialog input', 'FinalSma.cs');
    await click('.workspace-ask-dialog button[type="submit"]');
    await waitFor('FinalSma.cs open', `document.getElementById('strategy-name').textContent === 'FinalSma.cs'`);
    await waitFor('the template parameters listed', `!!document.querySelector('[data-field="parameter:Fast"]')`);
    await click('#tab-code');
    await waitFor('Monaco mounted', `!!document.querySelector('#code-editor-root .monaco-editor textarea')`);
    await waitEditorLoaded();
    const original = await readEditorText();
    if (!original?.includes('class FinalSma')) fail('the FinalSma template did not load');
    await setEditorText(`// final-flow edited source\n${original}`);
    step('created FinalSma.cs from the template and edited it');

    await fillRequiredRunFields();
    await click('#strategy-run');
    await waitFor('the first real run completed', `(async () => {
      const runs = await (await fetch('/api/runs', { credentials: 'same-origin' })).json();
      return runs.filter((run) => run.status === 'completed').length === 1;
    })()`, 600);
    await waitFor('the first real result loaded', `document.getElementById('run-select').value !== ''
      && !document.getElementById('bottom-profit').textContent.includes('not available')`, 120);
    const firstRuns = await completedRuns();
    if (firstRuns.length !== 1) fail(`expected one real run, got ${firstRuns.length}`);
    const firstRunId = firstRuns[0].id;
    const firstDoc = (await apiJson(`/api/results/${firstRunId}`)).body;
    const scoreCard = firstDoc?.scoreCard ?? firstDoc?.ScoreCard ?? {};
    const pick = (object, camel, pascal) => object?.[camel] ?? object?.[pascal];
    const netProfit = pick(scoreCard, 'netProfit', 'NetProfit');
    const tradeCount = pick(scoreCard, 'tradeCount', 'TradeCount');
    if (typeof netProfit !== 'number' || typeof tradeCount !== 'number') {
      fail(`the first real ScoreCard lacks numbers: ${JSON.stringify(scoreCard).slice(0, 200)}`);
    }
    const currency = pick(firstDoc?.configuration ?? {}, 'accountCurrency', 'AccountCurrency') || 'USD';
    const expected = await evaluate(`(() => ({
      profit: new Intl.NumberFormat(undefined, { style: 'currency', currency: ${JSON.stringify(currency)} }).format(${netProfit}),
      trades: String(${tradeCount})
    }))()`);
    if (!(await text('#bottom-profit')).includes(expected.profit)
      || !(await text('#bottom-trades')).includes(expected.trades)) {
      fail(`the real summary disagrees with the API: ${JSON.stringify(expected)}`);
    }
    const tradesResponse = await apiJson(`/api/results/${firstRunId}/trades?offset=0&limit=200`);
    const trades = Array.isArray(tradesResponse.body) ? tradesResponse.body : (tradesResponse.body?.rows ?? []);
    const totalTrades = Number(tradesResponse.total ?? trades.length);
    if (trades.length === 0) fail('the first real run returned no closed trades');
    await click('#tab-results');
    await click('#subtab-positions');
    await waitFor('the real closed trades rendered', `document.querySelectorAll('#subpanel-positions tbody tr').length === Math.min(${totalTrades}, 25)`, 60);
    await click('#tab-chart');
    await waitFor('the real chart mounted', `!!document.querySelector('#chart-root .chart-toolbar')
      && !!document.querySelector('#chart-root canvas')`, 120);
    await waitFor('the chart received the real trades', `document.getElementById('trade-position').textContent.includes('of ${totalTrades}')`, 60);
    step(`first real run showed API-matched summary, ${totalTrades} closed trades and a chart`);

    await click('#tab-settings');
    await typeInto('[data-field="parameter:Fast"]', '12');
    await waitFor('the parameter change marked Outdated', `(() => {
      const badge = document.getElementById('outdated-badge');
      return !badge.hidden && badge.textContent.includes('settings changed');
    })()`);
    await click('#strategy-run');
    await waitFor('the second real run completed', `(async () => {
      const runs = await (await fetch('/api/runs', { credentials: 'same-origin' })).json();
      return runs.filter((run) => run.status === 'completed').length === 2;
    })()`, 600);
    const secondRuns = await completedRuns();
    const secondRunId = secondRuns.find((run) => run.id !== firstRunId)?.id;
    if (!secondRunId) fail('the second real run id was not distinct');
    await waitFor('the second real result loaded', `document.getElementById('run-select').value === ${JSON.stringify(secondRunId)}
      && !document.getElementById('bottom-profit').textContent.includes('not available')
      && document.getElementById('outdated-badge').hidden`, 120);
    step('the parameter change was Outdated and the second real run cleared it');

    await click('#tab-code');
    await waitFor('the live editor model loaded', editorViewIncludes('// final-flow edited source'));
    const liveText = await readEditorText();
    await setEditorText(`${liveText}\n// live-only after the second run\n`);
    await click('#strategy-save');
    await waitFor('the live-only edit saved', `!document.getElementById('strategy-save').disabled
      && !document.getElementById('tree-groups').textContent.includes('•')`, 60);
    await selectOption('#run-select', firstRunId);
    await waitFor('the first real run was selected again', `document.getElementById('run-select').value === ${JSON.stringify(firstRunId)}
      && !document.getElementById('bottom-profit').textContent.includes('not available')`, 120);
    await click('#run-restore');
    await waitFor('the restore dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
    await typeInto('.workspace-ask-dialog input', 'FinalRestored.cs');
    await click('.workspace-ask-dialog button[type="submit"]');
    await waitFor('FinalRestored.cs open', `document.getElementById('strategy-name').textContent === 'FinalRestored.cs'`);

    const createdFile = (await apiJson('/api/editor/files/FinalSma.cs')).body;
    const restoredFile = (await apiJson('/api/editor/files/FinalRestored.cs')).body;
    const settings = (await apiJson('/api/workspace/settings?path=FinalSma.cs')).body;
    const recorded = (await apiJson(`/api/runs/${firstRunId}/source`)).body;
    const recordedFile = recorded?.files?.find((file) => file.path === 'FinalSma.cs');
    if (!createdFile.text.includes('// final-flow edited source')
      || !createdFile.text.includes('// live-only after the second run')) {
      fail('the live source did not save both edits');
    }
    if (restoredFile.text !== recordedFile?.text || restoredFile.text.includes('// live-only after the second run')) {
      fail('restore did not copy the first run snapshot instead of the live file');
    }
    if (!recordedFile?.text.includes('// final-flow edited source')) fail('the first run did not record the edited source');
    if (String(settings.settings?.parameters?.Fast ?? '') !== '12') fail('Fast=12 was not saved before restart');
    const expectedState = {
      firstRunId,
      runIds: secondRuns.map((run) => run.id).sort(),
      createdText: createdFile.text,
      restoredText: restoredFile.text,
      fast: String(settings.settings?.parameters?.Fast ?? ''),
      symbols: settings.settings?.symbols ?? [],
      recordedFile
    };
    const serialized = JSON.stringify(expectedState);
    await evaluate(`localStorage.setItem('__pr4FinalFlow', ${JSON.stringify(serialized)})`);
    await evaluate('window.__pr4BeforeRestart = true');
    step('final-flow before restart complete');
    assertNoConsoleErrors();
  } else {
    await navigate(`${base}/`);
    await waitFor('a fresh Workspace document opened after the host restart', `location.pathname === '/workspace/'
      && window.__pr4BeforeRestart === undefined
      && document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`, 60);
    const serialized = await evaluate(`localStorage.getItem('__pr4FinalFlow')`);
    if (!serialized) fail('the first phase left no expected state');
    const expectedState = JSON.parse(serialized);
    const createdFile = (await apiJson('/api/editor/files/FinalSma.cs')).body;
    const restoredFile = (await apiJson('/api/editor/files/FinalRestored.cs')).body;
    if (createdFile.text !== expectedState.createdText || restoredFile.text !== expectedState.restoredText) {
      fail('created or restored source changed across the host restart');
    }
    const runs = await completedRuns();
    if (JSON.stringify(runs.map((run) => run.id).sort()) !== JSON.stringify(expectedState.runIds)) {
      fail(`runs did not persist: ${JSON.stringify(runs.map((run) => run.id))}`);
    }
    const recorded = (await apiJson(`/api/runs/${expectedState.firstRunId}/source`)).body;
    const expectedRecorded = expectedState.recordedFile;
    const actualRecorded = recorded?.files?.find((file) => file.path === expectedRecorded.path);
    if (actualRecorded?.text !== expectedRecorded.text || actualRecorded?.sourceHash !== expectedRecorded.sourceHash) {
      fail('the recorded first-run source changed across the host restart');
    }

    await openFromTree('FinalSma.cs');
    const settings = (await apiJson('/api/workspace/settings?path=FinalSma.cs')).body;
    if (String(settings.settings?.parameters?.Fast ?? '') !== '12'
      || String(settings.settings?.parameters?.Fast ?? '') !== expectedState.fast
      || JSON.stringify(settings.settings?.symbols ?? []) !== JSON.stringify(expectedState.symbols)) {
      fail('the created strategy settings did not persist');
    }
    const offered = await runOptions();
    if (JSON.stringify([...offered].sort()) !== JSON.stringify(expectedState.runIds)) {
      fail(`the run selector did not persist both runs: ${JSON.stringify(offered)}`);
    }
    for (const id of offered) {
      await selectOption('#run-select', id);
      await waitFor('a persisted run loaded', `document.getElementById('run-select').value === ${JSON.stringify(id)}
        && document.getElementById('bottom-status').textContent.includes('completed')
        && !document.getElementById('bottom-profit').textContent.includes('not available')`, 120);
    }
    await clickLabel('#tree-groups button', 'FinalRestored');
    await waitFor('the restored file opened after restart', `document.getElementById('strategy-name').textContent === 'FinalRestored.cs'`);
    step('final-flow after restart verified');
    assertNoConsoleErrors();
  }
} else if (scenario === 'real-run') {
  // D4+D5: one scenario on the result of a real local Lean run (the data and settings
  // WorkspaceRunRealEngineTests uses), comparing summary, By Symbol and Positions with the
  // result API. The screenshots come from this run.
  const shotsDir = args[0] ?? '';
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await click('#tree-new');
  await waitFor('the New dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', 'RealSma.cs');
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitFor('RealSma.cs open', `document.getElementById('strategy-name').textContent === 'RealSma.cs'`);
  await waitFor('the template parameters listed', `!!document.querySelector('[data-field="parameter:Fast"]')`);
  // The template stays unchanged: Studio sends the reserved wl-scorecard switch with every
  // workspace run, so the engine turns the opt-in ScoreCard on with default options after
  // Initialize and the page shows the run's real figures without any source edit.
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted(600);
  // The bottom status flips to completed when the run is shown, before its result document
  // has loaded (showRun clears the figures first, B6), so wait for the load to finish:
  // a real run's document import is slow enough to lose that race otherwise.
  await waitFor('the bottom bar finished loading the result',
    `!document.getElementById('bottom-profit').textContent.includes('not available')`, 120);
  step('the real local Lean run completed');

  const runs = await apiJson('/api/runs');
  const completed = (Array.isArray(runs.body) ? runs.body : []).filter((run) => run.status === 'completed');
  if (completed.length !== 1) fail(`expected one completed real run, got ${completed.length}`);
  const runId = completed[0].id;
  const doc = await apiJson(`/api/results/${runId}`);
  const scoreCard = doc.body?.scoreCard ?? doc.body?.ScoreCard ?? {};
  const pick = (obj, camel, pascal) => obj[camel] ?? obj[pascal];
  const netRaw = pick(scoreCard, 'netProfit', 'NetProfit');
  const countRaw = pick(scoreCard, 'tradeCount', 'TradeCount');
  // Number(null) is 0, so test the raw JSON types: an unavailable scorecard must fail here
  // with its own message, not later as a "$0.00" mismatch in the bottom bar.
  if (typeof netRaw !== 'number' || typeof countRaw !== 'number') {
    fail(`the result API scorecard lacks numbers: ${JSON.stringify(scoreCard).slice(0, 200)}`);
  }
  const netProfit = netRaw;
  const tradeCount = countRaw;
  const leanRatio = doc.body.leanStatistics.values['Sharpe Ratio']?.rawValue;
  const scoreSharpe = pick(scoreCard, 'sharpeRatio', 'SharpeRatio');
  if (scoreSharpe == null) {
    const expectedSharpe = new Intl.NumberFormat(undefined, { maximumFractionDigits: 6 }).format(Number(leanRatio));
    if (!leanRatio || await text('#bottom-sharpe span:nth-child(2)') !== `${expectedSharpe} (Lean statistics)`) {
      fail(`real run: Lean Sharpe ${leanRatio} disagrees with ${await text('#bottom-sharpe')}`);
    }
    step('real-run Sharpe checked against Lean statistics (ScoreCard value absent)');
  } else {
    const expectedSharpe = new Intl.NumberFormat(undefined, { maximumFractionDigits: 6 }).format(Number(scoreSharpe));
    if (await text('#bottom-sharpe span:nth-child(2)') !== expectedSharpe) {
      fail(`real run: ScoreCard Sharpe ${scoreSharpe} disagrees with ${await text('#bottom-sharpe')}`);
    }
    step(`real-run Sharpe checked against ScoreCard value ${scoreSharpe}`);
  }
  // The same formatting the page uses, computed inside the page (same engine, same locale),
  // with the same account-currency fallback the bottom bar uses.
  const currency = pick(doc.body?.configuration ?? {}, 'accountCurrency', 'AccountCurrency') || 'USD';
  const expected = await evaluate(`(() => ({
    currency: new Intl.NumberFormat(undefined, { style: 'currency', currency: ${JSON.stringify(currency)} }).format(${netProfit}),
    count: String(${tradeCount})
  }))()`);
  const profit = await text('#bottom-profit');
  if (!profit.includes(expected.currency)) {
    fail(`bottom profit "${profit}" does not show the API net profit ${expected.currency}`);
  }
  const tradesText = await text('#bottom-trades');
  if (!tradesText.includes(expected.count)) {
    fail(`bottom trades "${tradesText}" does not show the API count ${expected.count}`);
  }
  step(`summary matches the result API (net profit ${expected.currency}, ${tradeCount} trades)`);

  const tradesApi = await apiJson(`/api/results/${runId}/trades?offset=0&limit=200`);
  const tradeRows = Array.isArray(tradesApi.body) ? tradesApi.body : (tradesApi.body?.rows ?? []);
  const totalTrades = Number(tradesApi.total ?? tradeRows.length);
  if (tradeRows.length === 0) fail('the trades API returned no closed trades');
  await click('#tab-results');
  await click('#subtab-positions');
  await waitFor('the positions rows match the trades API',
    `document.querySelectorAll('#subpanel-positions tbody tr').length === Math.min(${totalTrades}, 25)`, 60);
  step(`positions rows match the trades API (${totalTrades} trades)`);
  // E10: the rows are compared by CONTENT with the trades the page itself loaded — symbol id,
  // entry and exit price, net profit, cell by cell — not only by count. The expected strings come
  // from the page's own loader and formatters, so the comparison cannot drift from the render.
  const content = await evaluate(`(async () => {
    const { loadTrades } = await import('/js/trade-data.js');
    const { number, metric } = await import('/js/format.js');
    const trades = await loadTrades(${JSON.stringify(runId)});
    const rows = [...document.querySelectorAll('#subpanel-positions tbody tr')];
    return rows.map((row, index) => {
      const trade = trades[index];
      const symbolSpan = row.cells[0].querySelector('span');
      return {
        symbolOk: !!trade && (symbolSpan ? symbolSpan.title : row.cells[0].textContent.trim()) === trade.symbol,
        entryOk: !!trade && row.cells[4].textContent === number(trade.entryPrice),
        exitOk: !!trade && row.cells[5].textContent === number(trade.exitPrice),
        netOk: !!trade && row.cells[8].textContent === metric(trade.netProfit, ${JSON.stringify(currency)}),
        symbol: row.cells[0].textContent.trim(),
        entry: row.cells[4].textContent,
        net: row.cells[8].textContent
      };
    });
  })()`);
  const mismatched = content.filter((cell) => !cell.symbolOk || !cell.entryOk || !cell.exitOk || !cell.netOk);
  if (mismatched.length > 0) {
    fail(`positions rows do not match the trades by content: ${JSON.stringify(mismatched.slice(0, 3))}`);
  }
  step(`positions rows match the trades by content (${content.length} rows: symbol id, prices, net)`);
  await click('#subtab-bysymbol');
  // The by-symbol totals count every closed trade the page loaded (all pages), so compare
  // with the API's total, not with the first page this scenario fetched.
  await waitFor('the by-symbol totals match the trades API', `(() => {
    const row = document.querySelector('#subpanel-bysymbol .workspace-totals-row');
    return !!row && row.children[1] && row.children[1].textContent === '${totalTrades}';
  })()`, 60);
  step('by-symbol totals match the trades API');

  if (shotsDir === '') {
    step('no shots directory given; capturing nothing');
  } else {
    mkdirSync(shotsDir, { recursive: true });
    const tabs = ['settings', 'code', 'results', 'chart'];
    const subtabs = ['metrics', 'equity', 'positions', 'returns', 'bysymbol', 'distributions'];
    for (const width of [1600, 400]) {
      await send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
      await new Promise((resolve) => setTimeout(resolve, 300)); // let the drawer transition settle
      for (const tab of tabs) {
        await click(`#tab-${tab}`);
        await new Promise((resolve) => setTimeout(resolve, 700));
        if (tab === 'results') {
          for (const sub of subtabs) {
            await click(`#subtab-${sub}`);
            await new Promise((resolve) => setTimeout(resolve, 700));
            const shot = await send('Page.captureScreenshot', { format: 'png' });
            writeFileSync(join(shotsDir, `${width}-results-${sub}.png`), Buffer.from(shot.data, 'base64'));
          }
        } else {
          const shot = await send('Page.captureScreenshot', { format: 'png' });
          writeFileSync(join(shotsDir, `${width}-${tab}.png`), Buffer.from(shot.data, 'base64'));
        }
      }
    }
    // The tree drawer open on the phone.
    await send('Emulation.setDeviceMetricsOverride', { width: 400, height: 900, deviceScaleFactor: 1, mobile: false });
    await new Promise((resolve) => setTimeout(resolve, 300)); // let the drawer transition settle
    await click('#tree-toggle');
    await waitFor('the drawer open', `document.body.classList.contains('tree-open')`);
    await new Promise((resolve) => setTimeout(resolve, 400));
    let shot = await send('Page.captureScreenshot', { format: 'png' });
    writeFileSync(join(shotsDir, '400-tree-drawer.png'), Buffer.from(shot.data, 'base64'));
    await evaluate(`document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }))`);
    await waitFor('the drawer closed', `!document.body.classList.contains('tree-open')`);
    // A trade selected on the chart.
    await send('Emulation.setDeviceMetricsOverride', { width: 1600, height: 900, deviceScaleFactor: 1, mobile: false });
    await new Promise((resolve) => setTimeout(resolve, 300)); // let the drawer transition settle
    await click('#tab-chart');
    await waitFor('the chart mounted', `(() => {
      return !!document.querySelector('#chart-root .chart-toolbar')
        || !!document.querySelector('#chart-root .unavailable');
    })()`, 60);
    await click('#trade-next');
    await waitFor('a trade selected', `document.getElementById('trade-position').textContent.includes('Trade 1 of')`, 30);
    await new Promise((resolve) => setTimeout(resolve, 700));
    shot = await send('Page.captureScreenshot', { format: 'png' });
    writeFileSync(join(shotsDir, '1600-chart-trade-selected.png'), Buffer.from(shot.data, 'base64'));
    step(`captured 20 screenshots from the real run into ${shotsDir}`);
  }
  assertNoConsoleErrors();
} else if (scenario === 'builtin-boot' || scenario === 'empty-boot') {
  const builtIn = encodeURIComponent('QuantConnect.Algorithm.CSharp.WLStyle.SmaCrossWLStyle');
  const query = scenario === 'builtin-boot' ? `builtIn=${builtIn}&tab=results` : 'tab=results';
  await navigate(`${base}/workspace/?${query}`);
  await waitFor(`${scenario} paints the no-run note`, `(() => {
    const panel = document.getElementById('panel-results');
    return !panel.hidden && document.getElementById('subpanel-metrics').textContent.includes('No run shown');
  })()`, 10);
  for (const tab of ['equity', 'positions', 'returns', 'bysymbol', 'distributions']) {
    await click(`#subtab-${tab}`);
    if (!(await text(`#subpanel-${tab}`)).includes('No run shown')) fail(`${scenario} left ${tab} blank`);
  }
  assertNoConsoleErrors();
} else if (scenario === 'editor-identity') {
  await openWorkspace();
  await send('Fetch.enable', { patterns: [{ urlPattern: '*vs/loader.js' }, { urlPattern: '*api/editor/files/Alpha.cs' }] });
  let phase = 'mount';
  fetchHandler = (request) => {
    if (request.request.url.endsWith('loader.js')) heldRequests.set('mount', request);
    else if (phase === 'late') heldRequests.set('file', request);
    else if (phase === 'fail') send('Fetch.failRequest', { requestId: request.requestId, errorReason: 'Failed' });
    else send('Fetch.continueRequest', { requestId: request.requestId });
  };
  await clickLabel('#tree-groups button', 'Alpha');
  await waitHeld('mount');
  await clickLabel('#tree-groups button', 'Beta');
  await send('Fetch.continueRequest', { requestId: heldRequests.get('mount').requestId });
  await click('#tab-code');
  await waitFor('Beta selected during editor mount', editorViewIncludes('class Beta'));
  phase = 'late';
  await clickLabel('#tree-groups button', 'Alpha');
  await waitHeld('file');
  await openFromTreeLoaded('Beta.cs');
  await releaseResponse(heldRequests.get('file'));
  await waitFor('Beta painted after the switch', editorViewIncludes('class Beta'));
  const active = `window.monaco.editor.getEditors()[0].getModel()`;
  if (!await evaluate(`${active}.uri.path.endsWith('/Beta.cs')`) || !await evaluate(editorViewIncludes('class Beta'))) {
    fail('late Alpha response replaced Beta in the active editor');
  }
  const edited = '// saved in Beta\n' + await readEditorTextOf('Beta.cs');
  await setEditorTextOf('Beta.cs', edited);
  await click('#strategy-save');
  await waitFor('Beta save complete', `!document.getElementById('strategy-save').disabled`);
  if ((await apiJson('/api/editor/files/Beta.cs')).body.text !== edited) fail('visible Beta edit not saved');
  heldRequests.delete('file');
  await clickLabel('#tree-groups button', 'Alpha');
  await waitHeld('file');
  await click('.workspace-tree-builtins summary');
  await click('.workspace-tree-builtins button');
  await releaseResponse(heldRequests.get('file'));
  if (!await evaluate(`document.getElementById('code-editor-root').hidden
    && document.getElementById('code-notice').textContent.includes('read-only')
    && document.getElementById('strategy-run').disabled && document.getElementById('strategy-save').disabled`)) {
    fail('late strategy load exposed an editable file on a built-in');
  }
  phase = 'fail';
  await clickLabel('#tree-groups button', 'Alpha');
  await waitFor('failed open hides the previous file and disables actions', `
    document.getElementById('code-editor-root').hidden && document.getElementById('code-notice').textContent.includes('Could not open')
    && document.getElementById('strategy-save').disabled && document.getElementById('strategy-run').disabled
    && document.querySelector('[data-field="startingCapital"]').disabled`);
  phase = 'normal';
  await openFromTreeLoaded('Alpha.cs');
  await waitFor('Alpha opens after recovery', editorViewIncludes('class Alpha'));
  await send('Fetch.disable');
  assertNoConsoleErrors();
} else if (scenario === 'delete-failure') {
  await openWorkspace();
  await openFromTree('Alpha.cs');
  await click('#tab-code');
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/workspace/strategies/delete*' }] });
  fetchHandler = (request) => heldRequests.set('delete', request);
  await confirmDelete();
  await waitHeld('delete');
  const locked = `window.monaco.editor.getEditors()[0].getOption(window.monaco.editor.EditorOption.readOnly)`;
  const disabled = ['#strategy-save', '#strategy-run', '[data-field="startingCapital"]']
    .map((selector) => `document.querySelector('${selector}').disabled`);
  if (!await evaluate([locked, ...disabled].join(' && '))) fail('delete target can still be edited');
  const creationBlocked = await evaluate(`(() => {
    const buttons = ['tree-new', 'tree-clone', 'strategy-clone'].map(id => document.getElementById(id));
    const disabled = buttons.every(button => button.disabled);
    buttons.forEach(button => button.click());
    return disabled && !document.querySelector('.workspace-ask-dialog');
  })()`);
  if (!creationBlocked) fail('a new file or clone can be started during delete');
  await send('Fetch.failRequest', { requestId: heldRequests.get('delete').requestId, errorReason: 'Failed' });
  await waitFor('failed delete restores editing', `document.getElementById('workspace-error').textContent.includes('Could not delete')
    && !document.getElementById('tree-new').disabled
    && !(${[locked, ...disabled].join(' || ')})`);
  await send('Fetch.disable');
  assertNoConsoleErrors();
} else if (scenario === 'reopen-save') {
  await openWorkspace();
  await openFromTree('Alpha.cs');
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/workspace/settings*' }] });
  fetchHandler = (request) => {
    if (request.request.method === 'PUT') heldRequests.set('save', request);
    else send('Fetch.continueRequest', { requestId: request.requestId });
  };
  const capital = '[data-field="startingCapital"]';
  await typeInto(capital, '22222');
  await click('#strategy-save');
  await waitHeld('save');
  await typeInto(capital, '33333');
  await openFromTree('Beta.cs');
  await clickLabel('#tree-groups button', 'Alpha');
  await send('Fetch.continueRequest', { requestId: heldRequests.get('save').requestId });
  await send('Fetch.disable');
  await waitFor('newer draft survives reopening', `!document.getElementById('strategy-save').disabled
    && document.querySelector('${capital}').value === '33333' && document.getElementById('tree-groups').textContent.includes('•')`);
  await click('#strategy-save');
  await waitFor('second save finished', `!document.getElementById('strategy-save').disabled`);
  const saved = await apiJson('/api/workspace/settings?path=Alpha.cs');
  if (saved.body.settings.startingCapital !== 33333) fail(`stale revision: ${await text('#workspace-error')}`);
  const conflictStatus = await evaluate(`(async () => {
    const { csrfToken } = await import('/js/api.js');
    const current = await (await fetch('/api/workspace/settings?path=Alpha.cs')).json();
    const response = await fetch('/api/workspace/settings?path=Alpha.cs', { method: 'PUT',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrfToken() },
      body: JSON.stringify({ baseRevision: current.revision,
        settings: { ...current.settings, startingCapital: 55555 } }) });
    return response.status;
  })()`);
  if (conflictStatus !== 200) fail(`could not set up the settings conflict: HTTP ${conflictStatus}`);
  await typeInto(capital, '44444');
  await click('#strategy-save');
  await waitFor('settings conflict is shown without losing the draft', `document.getElementById('workspace-error').textContent.includes('Settings conflict')
    && document.querySelector('${capital}').value === '44444'`);
  assertNoConsoleErrors();
} else if (scenario === 'boot-race') {
  await send('Fetch.enable', { patterns: [{ urlPattern: '*/api/runs' }] });
  fetchHandler = (request) => heldRequests.set('boot', request);
  await openWorkspace();
  await waitHeld('boot');
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitFor('new active run', `!document.getElementById('run-active').hidden`, 180);
  const active = await text('#run-active');
  await releaseResponse(heldRequests.get('boot'), [{ id: 'older-run', strategy: 'Alpha', status: 'running' }]);
  if (await text('#run-active') !== active) fail('boot snapshot displaced the newly started run');
  await send('Fetch.disable');
  await click('#run-cancel');
  await waitFor('new run cancelled', `document.getElementById('run-active').hidden`);
  const runs = (await apiJson('/api/runs')).body;
  if (runs.length !== 1 || runs[0].status !== 'cancelled') fail('Cancel did not reach the new run');
  assertNoConsoleErrors();
} else if (scenario === 'rename-active') {
  await openWorkspace();
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitFor('active run before rename', `!document.getElementById('run-active').hidden`, 180);
  await waitFor('launcher running before rename', `(async () =>
    (await (await fetch('/api/runs')).json()).some(r => r.status === 'running'))()`, 60);
  await nameStrategy('rename', 'Moved.cs');
  if (args[0] === 'reused') await nameStrategy('new', 'PageStrategy.cs');
  if (await evaluate(`document.getElementById('run-active').hidden`)) fail('rename lost the active run');
  assertNoConsoleErrors();
} else if (scenario === 'after-rename') {
  if (args[0] === 'reused') {
    await waitFor('old path does not adopt finished run', `document.getElementById('workspace-error').textContent.includes('finished')`);
    if ((await runOptions()).length || (await text('#bottom-status')).includes('completed')) fail('new file inherited old run');
    await openFromTreeLoaded('Moved.cs');
  }
  await waitFor('renamed strategy shows its own completed run', `document.getElementById('run-select').value !== ''
    && document.getElementById('bottom-profit').textContent.includes('24.5')`);
  if (await text('#strategy-name') !== 'Moved.cs') fail('wrong strategy after completion');
  assertNoConsoleErrors();
} else if (scenario === 'period-runs') {
  await openWorkspace();
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted();
  await click('#strategy-run');
  await waitFor('both staged runs', `document.querySelector('#run-select').options.length === 3
    && document.querySelector('#bottom-profit').textContent.includes('24.5')`, 300);
  assertNoConsoleErrors();
} else if (scenario === 'period-returns') {
  const [old, selected] = args;
  await click('#tab-results');
  await click('#subtab-returns');
  await send('Fetch.enable', { patterns: [{ urlPattern: `*/api/results/${old}`, requestStage: 'Response' }] });
  fetchHandler = request => heldRequests.set('old', request);
  await selectOption('#run-select', old);
  await waitHeld('old');
  const held = heldRequests.get('old');
  const response = await send('Fetch.getResponseBody', { requestId: held.requestId });
  const stale = JSON.parse(response.base64Encoded ? Buffer.from(response.body, 'base64').toString() : response.body);
  if (stale.monthlyReturns.tzdbVersion !== '2025a' || stale.monthlyReturns.periods[0].return !== 0.25) fail('wrong held document');
  await selectOption('#run-select', selected);
  await waitFor('selected result loaded', `document.querySelector('#bottom-profit').textContent.includes('24.5')`);
  const panel = '#subpanel-returns';
  const before = await text(panel);
  if (!before.includes(selected) || !before.includes('2025b') || !before.includes('10%')) fail(`selected result: ${before}`);
  await evaluate(`window.stalePaint = false;
    new MutationObserver(records => {
      if (records.some(r => [...r.addedNodes].some(n => /2025a|25%/.test(n.textContent)))) window.stalePaint = true;
    }).observe(document.querySelector('${panel}'), { subtree: true, childList: true })`);
  await releaseResponse(held);
  await send('Fetch.disable');
  if (await evaluate(`window.stalePaint || document.querySelector('#run-select').value !== ${JSON.stringify(selected)}`)
    || await text(panel) !== before) fail('held period result repainted the selected run');

  for (const width of [1600, 400]) {
    await send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
    if (width === 400) await waitFor('closed phone drawer',
      `getComputedStyle(document.querySelector('.workspace-tree')).visibility === 'hidden'`);
    const report = await evaluate(`(() => {
      const panel = document.querySelector('${panel}');
      const tables = [...panel.querySelectorAll('table')].map(t => {
        const wrap = t.closest('.table-scroll');
        const rect = wrap.getBoundingClientRect();
        const visible = cell => {
          cell.scrollIntoView({ block: 'center', inline: 'nearest' });
          const r = cell.getBoundingClientRect();
          return r.width > 0 && r.height > 0 && document.elementFromPoint(r.x + r.width/2, r.y + r.height/2) === cell;
        };
        return { label: t.getAttribute('aria-label'), left: rect.left, right: rect.right,
          width: wrap.clientWidth, content: wrap.scrollWidth, scroll: getComputedStyle(wrap).overflowX,
          cells: [...t.querySelectorAll('td')].filter(visible).map(td => td.innerText),
          metadata: t.closest('section').querySelector('dl')?.innerText };
      });
      const overflow = [document.documentElement, document.body, panel, panel.closest('.workspace-panels')]
        .map(el => el.scrollWidth - el.clientWidth);
      return { viewport: innerWidth, overflow, tables };
    })()`);
    step(JSON.stringify(report));
    if (report.viewport !== width || report.overflow.some(n => n > 0) || report.tables.length !== 2) fail('period layout');
    const [monthly, annual] = report.tables;
    for (const t of report.tables) {
      if (t.left < 0 || t.right > width || t.width <= 0 || !['auto', 'scroll'].includes(t.scroll)
        || (width === 400 && t.content <= t.width)) fail(`uncontained ${t.label}`);
      for (const value of [selected, 'ScoreCard', 'UTC', '2025b', 'partial', '2024-04-30T20:00:00', '0.2%']) {
        if (!t.metadata?.includes(value)) fail(`missing ${value} from ${t.label}`);
      }
    }
    if (monthly.label !== 'Monthly returns' || annual.label !== 'Annual returns'
      || monthly.cells.length !== 40 || annual.cells.length !== 10
      || !['10%', '-10%', 'N/A', 'missing-current-close', 'missing-previous-close', '2024-02-29'].every(v => monthly.cells.includes(v))
      || !['Partial', '-10%', 'missing-monthly-boundary, reconciliation-exception'].every(v => annual.cells.includes(v))) fail('missing visible period cells');
    const selector = `${panel} table[aria-label="Monthly returns"]`;
    await evaluate(`document.querySelector('${selector} th:nth-child(3)').focus()`);
    for (const [key, code, direction, first, second] of [['Enter', 'Enter', 'ascending', '-10%', '10%'], [' ', 'Space', 'descending', '10%', '-10%']]) {
      for (const type of ['keyDown', 'keyUp']) await send('Input.dispatchKeyEvent', { type, key, code });
      const sorted = await evaluate(`(() => {
        const table = document.querySelector('${selector}');
        return [table.querySelector('th:nth-child(3)').getAttribute('aria-sort'),
          ...[...table.tBodies[0].rows].map(row => row.cells[2].innerText)];
      })()`);
      if (sorted.join() !== [direction, first, second, 'N/A', 'N/A'].join()) fail(`keyboard sort: ${sorted}`);
    }
  }
  assertNoConsoleErrors();
} else if (scenario === 'result-identity') {
  await openWorkspace();
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitFor('staged result', `document.getElementById('bottom-profit').textContent.includes('24.5')`, 180);
  const run = (await runOptions())[0];
  const result = (await apiJson(`/api/results/${run}`)).body;
  await send('Fetch.enable', { patterns: [{ urlPattern: `*/api/results/${run}` }] });
  fetchHandler = (request) => heldRequests.set('result', request);
  for (const [score, raw, expected] of [[1.5, '2', '1.5'], [0, '2', '0'], [null, '-44.943', '-44.943 (Lean statistics)'],
    [null, '', null], [null, 'invalid', null]]) {
    result.scoreCard.sharpeRatio = score;
    result.leanStatistics.values['Sharpe Ratio'] = { rawValue: raw, parsedValue: null };
    heldRequests.delete('result');
    await openFromTreeLoaded('PageStrategy.cs');
    await waitHeld('result');
    await releaseResponse(heldRequests.get('result'), result);
    await waitFor('result loaded', `document.getElementById('bottom-profit').textContent.includes('24.5')`);
    const shown = await text('#bottom-sharpe span:nth-child(2)');
    if (expected === null ? shown !== 'not available' || !(await text('#bottom-sharpe .workspace-bottom-na-reason')) : shown !== expected) {
      fail(`unexpected summary Sharpe ${shown} for ScoreCard ${score}, Lean ${raw}`);
    }
  }
  await send('Fetch.disable');
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/results/*/trades*' }] });
  fetchHandler = (request) => heldRequests.set('trades', request);
  await click('#tab-results');
  await click('#subtab-positions');
  await waitHeld('trades');
  await confirmDelete();
  await waitFor('strategy closed', `document.getElementById('strategy-name').textContent === 'No strategy open'`);
  await releaseResponse(heldRequests.get('trades'));
  if (await evaluate(`!!document.querySelector('#subpanel-positions table')`)) fail('deleted trades painted after release');
  for (const tab of ['positions', 'metrics', 'returns', 'equity', 'distributions', 'bysymbol']) {
    await click(`#subtab-${tab}`);
    if (!(await text(`#subpanel-${tab}`)).includes('No run shown') || await evaluate(`!!document.querySelector('#subpanel-${tab} table')`)) {
      fail(`stale results after delete on ${tab}`);
    }
  }
  if (await text('#trade-position') !== 'no trades') fail('stale trade count after delete');
  await send('Fetch.disable');
  assertNoConsoleErrors();
} else if (scenario === 'held-run-switch') {
  // B1/B2 (E): hold the file PUT, the settings PUT and the run POST, switch strategy while they
  // are in flight, and release them one by one. Run and Save stay disabled from the click until
  // the start answer; the saved code is exactly what was captured at the click; the started run is
  // tracked and polled for the captured path whatever strategy is open by then; the open
  // strategy's form is never painted over; and only one run POST is ever made.
  await send('Fetch.enable', { patterns: [
    { urlPattern: '*api/editor/files*', requestStage: 'Request' },
    { urlPattern: '*api/workspace/settings*', requestStage: 'Request' },
    { urlPattern: '*api/workspace/runs*', requestStage: 'Request' }
  ] });
  let runPosts = 0;
  const bodies = {};
  fetchHandler = (params) => {
    const method = params.request.method;
    const url = params.request.url;
    if (method === 'PUT' || method === 'POST') bodies[new URL(url).pathname] = JSON.parse(params.request.postData);
    if (method === 'PUT' && url.includes('/api/editor/files/')) {
      heldRequests.set('file-put', params.requestId);
      step('held the file PUT');
    } else if (method === 'PUT' && url.includes('/api/workspace/settings')) {
      heldRequests.set('settings-put', params.requestId);
      step('held the settings PUT');
    } else if (method === 'POST' && url.includes('/api/workspace/runs')) {
      runPosts += 1;
      heldRequests.set('run-post', params.requestId);
      step('held the run POST');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#tab-code');
  await waitEditorLoaded();
  const original = await readEditorText();
  const captured = `// captured at the click\n${original}`;
  const later = `// written after click\n${captured}`;
  await setEditorText(captured);
  await click('#tab-settings');
  await typeInto('[data-field="parameter:Fast"]', '12');
  await click('#strategy-run');
  await waitHeld('file-put');
  await typeInto('[data-field="parameter:Fast"]', '13');
  await click('#tab-code');
  await setEditorText(later);
  const duringFlight = await evaluate(`(() => ({
    run: document.getElementById('strategy-run').disabled,
    save: document.getElementById('strategy-save').disabled
  }))()`);
  if (!duringFlight.run || !duringFlight.save) {
    fail(`Run and Save are not disabled while the click is in flight: ${JSON.stringify(duringFlight)}`);
  }
  step('Run and Save are disabled from the click while the requests are held');
  // Switch strategy while every request of the click is still held.
  await clickLabel('#tree-groups button', 'Beta');
  await waitFor('Beta open while the click is in flight', `(() => {
    const field = document.querySelector('[data-field="startingCapital"]');
    return document.getElementById('strategy-name').textContent === 'Beta.cs'
      && !!field && field.value === '54321' && !field.disabled;
  })()`, 60);
  await send('Fetch.continueRequest', { requestId: heldRequests.get('file-put') });
  await waitHeld('settings-put');
  await send('Fetch.continueRequest', { requestId: heldRequests.get('settings-put') });
  await waitHeld('run-post');
  const midFlight = await evaluate(`(() => ({
    run: document.getElementById('strategy-run').disabled,
    save: document.getElementById('strategy-save').disabled,
    name: document.getElementById('strategy-name').textContent,
    capital: document.querySelector('[data-field="startingCapital"]')?.value
  }))()`);
  if (!midFlight.run || !midFlight.save) {
    fail(`Run and Save re-enabled before the start answer: ${JSON.stringify(midFlight)}`);
  }
  if (midFlight.name !== 'Beta.cs' || midFlight.capital !== '54321') {
    fail(`the in-flight save painted over Beta: ${JSON.stringify(midFlight)}`);
  }
  await send('Fetch.continueRequest', { requestId: heldRequests.get('run-post') });
  // The start answer arrives with Beta open: the run is tracked for PageStrategy anyway (B1).
  await waitFor('the active run tracked across the switch', `(() => {
    const bar = document.getElementById('run-active');
    return !bar.hidden && bar.textContent.includes('PageStrategy.cs');
  })()`, 60);
  if (runPosts !== 1) fail(`expected exactly one run POST (no double run), got ${runPosts}`);
  const afterStart = await evaluate(`(() => ({
    name: document.getElementById('strategy-name').textContent,
    capital: document.querySelector('[data-field="startingCapital"]')?.value,
    error: document.getElementById('workspace-error').hidden ? '' : document.getElementById('workspace-error').textContent
  }))()`);
  if (afterStart.name !== 'Beta.cs' || afterStart.capital !== '54321') {
    fail(`the start answer painted over Beta: ${JSON.stringify(afterStart)}`);
  }
  if (afterStart.error) fail(`unexpected error box: ${afterStart.error}`);
  step('the started run is tracked and polled for PageStrategy while Beta stays open; one run POST');
  // The saved code is exactly the text captured at the click.
  const savedFile = await apiJson('/api/editor/files/PageStrategy.cs');
  const start = bodies['/api/workspace/runs'];
  if (bodies['/api/editor/files/PageStrategy.cs']?.text !== captured || savedFile.body?.text !== captured
    || start.path !== 'PageStrategy.cs' || start.sourceHash !== savedFile.body.sourceHash
    || bodies['/api/workspace/settings']?.settings.parameters.Fast !== '12' || start.settings.parameters.Fast !== '12') {
    fail(`the run did not use the click-time file and settings: ${JSON.stringify(start)}`);
  }
  await openFromTreeLoaded('PageStrategy.cs');
  if (await readEditorTextOf('PageStrategy.cs') !== later
    || !await evaluate(`document.querySelector('[data-field="parameter:Fast"]').value === '13'
      && document.getElementById('tree-groups').textContent.includes('•')`)) fail('post-click edits lost or marked saved');
  step('the file saved for the run is exactly the text captured at the click');
  await click('#run-cancel');
  await waitFor('the run cancelled', `document.getElementById('run-active').hidden`, 60);
  await send('Fetch.disable');
  fetchHandler = null;
  assertNoConsoleErrors();
} else if (scenario === 'save-typed-meanwhile') {
  // B2/K2 (E): hold the settings PUT, type while it is in flight, and release it. The saved
  // baseline is the values that were sent, never the live form: the text typed meanwhile stays in
  // the form, marked unsaved, and survives a switch as a draft against the sent baseline.
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/workspace/settings*', requestStage: 'Request' }] });
  fetchHandler = (params) => {
    if (params.request.method === 'PUT') {
      heldRequests.set('settings-put', params.requestId);
      step('held the settings PUT');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('Alpha.cs');
  await waitFor('Alpha settings loaded', `document.querySelector('[data-field="startingCapital"]').value === '11111'`);
  await typeInto('[data-field="startingCapital"]', '50000');
  await click('#strategy-save');
  await waitHeld('settings-put');
  const duringFlight = await evaluate(`(() => ({
    run: document.getElementById('strategy-run').disabled,
    save: document.getElementById('strategy-save').disabled
  }))()`);
  if (!duringFlight.run || !duringFlight.save) {
    fail(`Run and Save are not disabled while the save is in flight: ${JSON.stringify(duringFlight)}`);
  }
  await typeInto('[data-field="startingCapital"]', '60000');
  await send('Fetch.continueRequest', { requestId: heldRequests.get('settings-put') });
  await waitFor('the save finished', `!document.getElementById('strategy-save').disabled`, 60);
  const server = await apiJson('/api/workspace/settings?path=Alpha.cs');
  if (server.body?.settings?.startingCapital !== 50000) {
    fail(`the server holds ${JSON.stringify(server.body?.settings)}, not the sent 50000`);
  }
  const form = await evaluate(`(() => ({
    capital: document.querySelector('[data-field="startingCapital"]')?.value,
    dirty: document.getElementById('tree-groups').textContent.includes('•')
  }))()`);
  if (form.capital !== '60000') fail(`the text typed during the save was lost: ${JSON.stringify(form)}`);
  if (!form.dirty) fail('the text typed during the save is not marked unsaved');
  step('the server holds the sent 50000; the typed 60000 stays in the form, marked unsaved');
  await openFromTree('Beta.cs');
  await openFromTree('Alpha.cs');
  await waitFor('the draft restored against the sent baseline',
    `document.querySelector('[data-field="startingCapital"]').value === '60000'`);
  const dot = await evaluate(`(() => {
    const button = [...document.querySelectorAll('#tree-groups button')]
      .find((node) => node.firstChild && node.firstChild.textContent === 'Alpha');
    return !!button && button.textContent.includes('•');
  })()`);
  if (!dot) fail('Alpha lost its unsaved mark after the switch back');
  step('the typed-meanwhile text survives a switch as a draft, still marked unsaved');
  await send('Fetch.disable');
  fetchHandler = null;
  assertNoConsoleErrors();
} else if (scenario === 'held-rename-switch') {
  // B3 (E): hold the rename POST, switch strategy, and release it. After the server confirms, the
  // code model and the drafts of the captured paths move whatever strategy is open by then; only
  // the painting (the tree, the open strategy) waits.
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/workspace/strategies/rename*', requestStage: 'Request' }] });
  fetchHandler = (params) => {
    if (params.request.method === 'POST') {
      heldRequests.set('rename-post', params.requestId);
      step('held the rename POST');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('Alpha.cs');
  await click('#tab-code');
  await waitEditorLoaded();
  const original = await readEditorText();
  await setEditorText(`// unsaved edit of Alpha\n${original}`);
  await typeInto('[data-field="startingCapital"]', '50000');
  await waitFor('Alpha marked dirty', `document.getElementById('tree-groups').textContent.includes('•')`);
  await click('#tree-rename');
  await waitFor('the rename dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', 'Gamma.cs');
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitHeld('rename-post');
  await openFromTreeLoaded('Beta.cs');
  await send('Fetch.continueRequest', { requestId: heldRequests.get('rename-post') });
  await waitFor('the rename answered', `(() => {
    const models = window.monaco?.editor?.getModels?.() ?? [];
    return models.some((model) => model.uri.toString().includes('Gamma.cs'));
  })()`, 60);
  const state = await evaluate(`(() => ({
    name: document.getElementById('strategy-name').textContent,
    capital: document.querySelector('[data-field="startingCapital"]')?.value,
    error: document.getElementById('workspace-error').hidden ? '' : document.getElementById('workspace-error').textContent,
    models: (window.monaco?.editor?.getModels?.() ?? []).map((model) => ({
      uri: model.uri.toString(), head: model.getValue().slice(0, 60)
    }))
  }))()`);
  if (state.name !== 'Beta.cs' || state.capital !== '54321') {
    fail(`the rename answer painted over Beta: ${JSON.stringify(state)}`);
  }
  if (state.error) fail(`unexpected error box: ${state.error}`);
  const moved = state.models.find((model) => model.uri.includes('Gamma.cs'));
  if (!moved || !moved.head.includes('// unsaved edit of Alpha')) {
    fail(`the code model did not move to Gamma with its unsaved text: ${JSON.stringify(state.models)}`);
  }
  if (state.models.some((model) => model.uri.includes('Alpha.cs'))) {
    fail(`the old Alpha model was not re-keyed: ${JSON.stringify(state.models)}`);
  }
  step('the code model moved to Gamma with its unsaved text while Beta stayed open');
  await waitFor('rename refreshed the tree without a second action', `!!document.querySelector('#tree-groups button[title="Gamma.cs"]')
    && !document.querySelector('#tree-groups button[title="Alpha.cs"]')
    && document.getElementById('strategy-name').textContent === 'Beta.cs'`);
  await openFromTree('Gamma.cs');
  await waitFor('the unsaved settings moved to Gamma',
    `document.querySelector('[data-field="startingCapital"]').value === '50000'`);
  await click('#tab-code');
  await waitEditorLoaded();
  await waitFor('the unsaved code moved to Gamma', editorViewIncludes('// unsaved edit of Alpha'));
  const dot = await evaluate(`(() => {
    const button = [...document.querySelectorAll('#tree-groups button')]
      .find((node) => node.firstChild && node.firstChild.textContent === 'Gamma');
    return !!button && button.textContent.includes('•');
  })()`);
  if (!dot) fail('Gamma lost its unsaved mark after the switch');
  step('the settings and code drafts moved to Gamma across the switch, still marked unsaved');
  await send('Fetch.disable');
  fetchHandler = null;
  assertNoConsoleErrors();
} else if (scenario === 'held-delete-switch') {
  // B3/B4 (E): hold the delete POST, switch strategy, and release it. The model and drafts of the
  // captured path are dropped whatever is open; a new file at the old path never shows the old
  // text; unsaved shared/** edits are not dropped and the dialog does not promise they are.
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/workspace/strategies/delete*', requestStage: 'Request' }] });
  fetchHandler = (params) => {
    if (params.request.method === 'POST') {
      heldRequests.set('delete-post', params.requestId);
      step('held the delete POST');
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  // A dirty shared file first: its unsaved edits must survive the delete and stay marked (B4).
  await clickLabel('#tree-groups button', 'Helper');
  await waitFor('the shared file open', `document.getElementById('strategy-name').textContent === 'shared/Helper.cs'`);
  await click('#tab-code');
  await waitFor('the Helper model loaded', `!!(window.monaco?.editor?.getModels?.() ?? [])
    .find((m) => m.uri.toString().includes('Helper.cs'))`, 60);
  const helperOriginal = await readEditorTextOf('Helper.cs');
  await setEditorTextOf('Helper.cs', `// unsaved shared edit\n${helperOriginal}`);
  await openFromTree('Alpha.cs');
  await click('#tab-code');
  await waitEditorLoaded();
  const original = await readEditorTextOf('Alpha.cs');
  await setEditorTextOf('Alpha.cs', `// unsaved edit of Alpha\n${original}`);
  await typeInto('[data-field="startingCapital"]', '50000');
  await waitFor('Alpha marked dirty', `document.getElementById('tree-groups').textContent.includes('•')`);
  await click('#tree-delete');
  await waitFor('the delete dialog', `!!document.querySelector('.workspace-ask-dialog .workspace-dialog-card')`);
  const message = await text('.workspace-ask-dialog .workspace-dialog-card');
  if (!message.includes('shared/** files stay and remain marked')) {
    fail(`the delete dialog promises the shared edits are lost: ${message}`);
  }
  step('the delete dialog says shared/** unsaved edits stay and remain marked');
  await click('.workspace-ask-dialog .workspace-settings-actions button:first-child');
  await waitHeld('delete-post');
  await openFromTreeLoaded('Beta.cs');
  await clickLabel('#tree-groups button', 'Alpha');
  await waitFor('the deleting file cannot be reopened', `document.getElementById('workspace-error').textContent.includes('being deleted')
    && document.getElementById('strategy-name').textContent === 'Beta.cs'`);
  await openFromTreeLoaded('Beta.cs');
  await setEditorTextOf('Beta.cs', '// independent edit\n' + await readEditorTextOf('Beta.cs'));
  await send('Fetch.continueRequest', { requestId: heldRequests.get('delete-post') });
  await waitFor('the tree refreshed without Alpha', `(() => {
    const buttons = [...document.querySelectorAll('#tree-groups button')]
      .map((node) => node.firstChild?.textContent ?? '');
    return !buttons.includes('Alpha') && buttons.includes('Beta');
  })()`, 60);
  const state = await evaluate(`(() => ({
    name: document.getElementById('strategy-name').textContent,
    capital: document.querySelector('[data-field="startingCapital"]')?.value,
    error: document.getElementById('workspace-error').hidden ? '' : document.getElementById('workspace-error').textContent
  }))()`);
  if (state.name !== 'Beta.cs' || state.capital !== '54321') {
    fail(`the delete answer painted over Beta: ${JSON.stringify(state)}`);
  }
  if (state.error) fail(`unexpected error box: ${state.error}`);
  if (!(await readEditorTextOf('Beta.cs')).startsWith('// independent edit')) fail('delete discarded a different strategy draft');
  step('the delete dropped Alpha across the switch; Beta stayed open and untouched');
  // A new file at the old path never shows the deleted strategy's old text (the model was dropped).
  await click('#tree-new');
  await waitFor('the New dialog', `!!document.querySelector('.workspace-ask-dialog input')`);
  await typeInto('.workspace-ask-dialog input', 'Alpha.cs');
  await click('.workspace-ask-dialog button[type="submit"]');
  await waitFor('Alpha.cs open again', `document.getElementById('strategy-name').textContent === 'Alpha.cs'`);
  await click('#tab-code');
  await waitFor('the new file loaded the template text', `(() => {
    const model = (window.monaco?.editor?.getModels?.() ?? [])
      .find((m) => m.uri.toString().includes('Alpha.cs'));
    return !!model && model.getValue().includes('WLStrategyBase');
  })()`, 60);
  const created = await readEditorTextOf('Alpha.cs');
  if (created.includes('// unsaved edit of Alpha')) fail('the new file at the old path shows the old unsaved text');
  step('a new file at the old path shows clean text: the deleted model was dropped');
  // The shared file's unsaved edit survived the delete and is still there (B4).
  await clickLabel('#tree-groups button', 'Helper');
  await waitFor('the shared file open again', `document.getElementById('strategy-name').textContent === 'shared/Helper.cs'`);
  await click('#tab-code');
  await waitEditorLoaded();
  await waitFor('the shared unsaved edit survived', editorViewIncludes('// unsaved shared edit'));
  step('the unsaved shared/** edit survived the delete');
  await send('Fetch.disable');
  fetchHandler = null;
  assertNoConsoleErrors();
} else if (scenario === 'poll-failures') {
  // B5 (E): the run poll's 404 and repeated-failure branches. A 404 ends the active state with its
  // own message; repeated failures say so and keep retrying; a later good answer keeps polling.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitFor('the run active bar', `!document.getElementById('run-active').hidden`, 240);
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/runs/*', requestStage: 'Request' }] });
  let pollMode = '404';
  let polls = 0;
  fetchHandler = (params) => {
    if (params.request.method !== 'GET') {
      send('Fetch.continueRequest', { requestId: params.requestId });
      return;
    }
    polls += 1;
    if (pollMode === '404') {
      send('Fetch.fulfillRequest', { requestId: params.requestId, responseCode: 404,
        responseHeaders: [{ name: 'Content-Type', value: 'application/json' }],
        body: Buffer.from('{"error":"no such run"}').toString('base64') });
    } else if (pollMode === 'fail') {
      send('Fetch.failRequest', { requestId: params.requestId, errorReason: 'Failed' });
    } else {
      send('Fetch.continueRequest', { requestId: params.requestId });
    }
  };
  await waitFor('the 404 ends the active state with its own message', `(() => {
    const bar = document.getElementById('run-active');
    const box = document.getElementById('workspace-error');
    return bar.hidden && !box.hidden && box.textContent.includes('404');
  })()`, 60);
  step('a poll 404 clears the active run with its own message');
  // The 404 was intercepted, so the run still exists server-side and holds the active slot.
  // Cancel it through the API before starting the second run.
  const runsList = await apiJson('/api/runs');
  const firstRun = (Array.isArray(runsList.body) ? runsList.body : [])[0];
  if (!firstRun) fail('no run to cancel after the 404');
  const cancelStatus = await evaluate(`(async () => {
    const csrf = document.cookie.split(';').map((c) => c.trim())
      .find((c) => c.startsWith('studio-csrf='))?.slice('studio-csrf='.length);
    const response = await fetch('/api/runs/${firstRun.id}/cancel', {
      method: 'POST', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrf }, body: '{}'
    });
    return response.status;
  })()`);
  if (cancelStatus !== 200 && cancelStatus !== 202) fail(`cancelling the first run returned ${cancelStatus}`);
  // A second run whose poll keeps failing: the page says so and keeps retrying.
  pollMode = 'fail';
  polls = 0;
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitFor('the second run active', `!document.getElementById('run-active').hidden`, 240);
  await waitFor('the repeated failures said so', `(() => {
    const box = document.getElementById('workspace-error');
    return !box.hidden && box.textContent.includes('retrying');
  })()`, 60);
  if (polls < 3) fail(`the retry message appeared after only ${polls} polls`);
  const stillActive = await evaluate(`!document.getElementById('run-active').hidden`);
  if (!stillActive) fail('the active run was dropped on repeated poll failures instead of retrying');
  step(`repeated poll failures say so and keep retrying (after ${polls} polls)`);
  // A later good answer keeps the poll alive: the run is still active and polled.
  pollMode = 'good';
  const pollsBefore = polls;
  await new Promise((resolve) => setTimeout(resolve, 2500));
  if (polls <= pollsBefore) fail('the poll stopped after the failures instead of recovering');
  const activeAfterRecovery = await evaluate(`!document.getElementById('run-active').hidden`);
  if (!activeAfterRecovery) fail('the active run was lost when the poll recovered');
  step('the poll recovers on a good answer and keeps the run active');
  await send('Fetch.disable');
  fetchHandler = null;
  await click('#run-cancel');
  await waitFor('the run cancelled', `document.getElementById('run-active').hidden`, 60);
  assertNoConsoleErrors();
} else if (scenario === 'pick-run-while-active') {
  // B5 (E): another run picked while one is active. Phase 'first' completes a run; the fixture then
  // stops the stager; phase 'second' starts a run that stays active, picks the completed run, and
  // checks the active run keeps polling independently of what is shown.
  const phase = args[0] ?? 'first';
  if (phase !== 'after-completion') {
    await navigate(`${base}/workspace/`);
    await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
    await openFromTree('PageStrategy.cs');
    await fillRequiredRunFields();
  }
  if (phase === 'first') {
    await click('#strategy-run');
    await waitRunCompleted(300);
    step('the first run completed and is shown');
  } else if (phase === 'second') {
    await click('#strategy-run');
    await waitFor('the second run active', `!document.getElementById('run-active').hidden`, 240);
    const allRuns = await apiJson('/api/runs');
    const completedRun = (Array.isArray(allRuns.body) ? allRuns.body : [])
      .find((run) => run.status === 'completed');
    if (!completedRun) fail('no completed run to pick');
    const completed = completedRun.id;
    await selectOption('#run-select', completed);
    await waitFor('the picked run shown while another is active',
      `document.getElementById('bottom-profit').textContent.includes('24.5')`, 60);
    const state = await evaluate(`(() => ({
      active: !document.getElementById('run-active').hidden,
      activeText: document.getElementById('run-active').textContent,
      runDisabled: document.getElementById('strategy-run').disabled,
      shown: document.getElementById('run-select').value
    }))()`);
    if (!state.active || !state.activeText.includes('PageStrategy.cs')) {
      fail(`picking a run dropped the active run: ${JSON.stringify(state)}`);
    }
    if (!state.runDisabled) fail('Run is enabled while a run is active');
    if (state.shown !== completed) fail(`the picked run is not the shown one: ${JSON.stringify(state)}`);
    step('the picked run is shown while the active run keeps its bar and Run stays disabled');
    // The poll keeps running independently of the shown run.
    await new Promise((resolve) => setTimeout(resolve, 2500));
    const stillActive = await evaluate(`(() => ({
      active: !document.getElementById('run-active').hidden,
      shown: document.getElementById('run-select').value,
      profit: document.getElementById('bottom-profit').textContent
    }))()`);
    if (!stillActive.active) fail('the active run was dropped while another run is shown');
    if (stillActive.shown !== completed || !stillActive.profit.includes('24.5')) {
      fail(`the active run painted over the picked run: ${JSON.stringify(stillActive)}`);
    }
    step('the active run keeps polling without painting over the picked run');
  } else {
    const picked = await evaluate(`document.getElementById('run-select').value`);
    const before = await evaluate(`document.getElementById('run-select').options.length`);
    if (!picked) fail('no earlier run remained picked before the active run completed');
    await waitFor('the active completion is processed',
      `document.getElementById('workspace-error').textContent.includes('finished with status completed')
        && document.getElementById('run-select').options.length > ${before}`, 60);
    if (await evaluate(`document.getElementById('run-select').value`) !== picked
      || !(await text('#bottom-profit')).includes('24.5')) {
      fail('the active completion replaced the run the reader explicitly picked');
    }
    step('completion leaves the explicitly picked run and its figures unchanged');
  }
  assertNoConsoleErrors();
} else if (scenario === 'distribution-axis') {
  const minimum = args[0];
  const expectedLabel = args[1];
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted(180);
  await click('#tab-results');
  await click('#subtab-distributions');
  await waitFor('distribution axis labels', `document.querySelectorAll('#subpanel-distributions svg text[y="292"]').length >= 2`, 60);
  const checkLabels = async () => {
    const labels = await evaluate(`[...document.querySelectorAll('#subpanel-distributions svg text[y="292"]')].map(node => {
      const rect = node.getBoundingClientRect();
      return { text: node.textContent, left: rect.left, right: rect.right, width: rect.width };
    })`);
    if (!labels.some(label => label.text === expectedLabel)) fail(`edge ${minimum} is hidden or rounded; expected ${expectedLabel}: ${JSON.stringify(labels)}`);
    if (labels.some(label => label.text === '-0' || label.text === '−0')) fail(`negative zero is displayed: ${JSON.stringify(labels)}`);
    for (let left = 0; left < labels.length; left += 1) {
      for (let right = left + 1; right < labels.length; right += 1) {
        const a = labels[left], b = labels[right];
        if (a.left < b.right - 1 && a.right > b.left + 1) fail(`axis labels overlap: ${JSON.stringify([a, b])}`);
      }
    }
    step(`axis labels are distinct and preserve ${minimum} as ${expectedLabel}: ${JSON.stringify(labels)}`);
  };
  await checkLabels();
  const firstRun = await evaluate(`document.getElementById('run-select').value`);
  // A completion can paint Results while its main panel is hidden. Activation must render the
  // new result again with live measurements rather than cache zero-width axis labels.
  await click('#tab-chart');
  await click('#strategy-run');
  await waitFor('the second run completed while Results was hidden',
    `document.getElementById('panel-results').hidden
      && document.getElementById('run-select').value !== ${JSON.stringify(firstRun)}
      && document.getElementById('run-select').options.length === 3
      && document.getElementById('bottom-status').textContent.includes('completed')`, 180);
  const secondRun = await evaluate(`document.getElementById('run-select').value`);
  await waitFor('the second result document reached the hidden page',
    `performance.getEntriesByName(${JSON.stringify(`${base}/api/results/${secondRun}`)}).length > 0`, 60);
  await evaluate('new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve(true))))');
  await click('#tab-results');
  // Check the paint made on activation before changing any control that could render it again.
  await waitFor('the visible distribution axis', `document.querySelectorAll('#subpanel-distributions svg text[y="292"]').length >= 2`, 60);
  await checkLabels();
  // Hide while a new result's trades are still in flight. The post-await layout check must not
  // cache the hidden paint; returning to Results must render it again with real measurements.
  await send('Fetch.enable', { patterns: [{ urlPattern: '*api/results/*/trades*' }] });
  fetchHandler = (params) => {
    if (new URL(params.request.url).pathname.includes('/trades')) heldRequests.set('inflight-trades', params);
    else send('Fetch.continueRequest', { requestId: params.requestId });
  };
  await click('#strategy-run');
  await waitHeld('inflight-trades');
  await click('#tab-chart');
  await releaseResponse(heldRequests.get('inflight-trades'));
  await send('Fetch.disable');
  fetchHandler = null;
  await click('#tab-results');
  await waitFor('the post-await distribution axis', `document.querySelectorAll('#subpanel-distributions svg text[y="292"]').length >= 2`, 60);
  await checkLabels();
  await selectOption('select[aria-label="Distribution metric"]', 'netProfit');
  await waitFor('the metric control re-renders the histogram', `document.querySelector('#subpanel-distributions svg').getAttribute('aria-label').includes('Net profit')`);
  assertNoConsoleErrors();
} else if (scenario === 'nothing-captured') {
  // C2 (E): a run with no capturable symbol shows the page's own "nothing was captured" message
  // with the reason, never an empty chart and never a false grammar blame.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTreeLoaded('Plain.cs');
  await click('#strategy-run');
  await waitRunCompleted(300);
  await click('#tab-chart');
  await waitFor('the nothing-captured message with its reason', `(() => {
    const text = document.getElementById('chart-root').textContent;
    return text.includes('Chart data was not captured for this run')
      && text.includes('no symbols were chosen for this run');
  })()`, 60);
  step('the chart tab says nothing was captured and why (no symbols were chosen)');
  assertNoConsoleErrors();
} else if (scenario === 'compile-error-second-file') {
  // C6 (E): an error behind a warning and in a second file. The strategy file carries only a
  // warning; the error sits in shared/Helper.cs. The run is refused, and Code opens the SECOND
  // file at the first severity-error — not the warning, not the open file.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  // The error in the second file first.
  await clickLabel('#tree-groups button', 'Helper');
  await waitFor('the shared file open', `document.getElementById('strategy-name').textContent === 'shared/Helper.cs'`);
  await click('#tab-code');
  await waitFor('the Helper model loaded', `!!(window.monaco?.editor?.getModels?.() ?? [])
    .find((m) => m.uri.toString().includes('Helper.cs'))`, 60);
  await setEditorTextOf('Helper.cs', [
    'namespace WorkspaceStrategies',
    '{',
    '    public static class Helper',
    '    {',
    '        public static int Broken()',
    '        {',
    '            return missingName;',   // the error: CS0103, a name that does not exist
    '        }',
    '    }',
    '}',
    ''
  ].join('\n'));
  // The warning in the strategy file: an assigned-but-never-used local (CS0219).
  await openFromTree('PageStrategy.cs');
  await click('#tab-code');
  await waitEditorLoaded();
  const original = await readEditorTextOf('PageStrategy.cs');
  await setEditorTextOf('PageStrategy.cs', original.replace('SetCash(100000);',
    'SetCash(100000);\n            int unused = 5;'));
  await click('#strategy-run');
  await waitFor('the compile failure shown', `(() => {
    const box = document.getElementById('workspace-error');
    return !box.hidden && box.textContent.includes('Compile failed for PageStrategy.cs');
  })()`, 120);
  await waitFor('the Code tab active', `document.getElementById('tab-code').getAttribute('aria-selected') === 'true'`);
  // The editor opened the second file at the error, not the warning in the open file.
  await waitFor('the second file opened at the error', `(() => {
    const active = document.querySelector('#code-editor-root [data-role="files"] button.is-active');
    const status = document.querySelector('#code-editor-root [data-role="status"]')?.textContent ?? '';
    return !!active && active.dataset.path === 'shared/Helper.cs' && status.includes('shared/Helper.cs');
  })()`, 60);
  const diagnostics = await evaluate(`(() => {
    const list = document.querySelector('#code-editor-root [data-role="diagnostics"]');
    return list ? list.textContent : '';
  })()`);
  if (!diagnostics.includes('shared/Helper.cs')) fail(`the diagnostics do not name the second file: ${diagnostics.slice(0, 300)}`);
  if (!diagnostics.includes('warning')) fail(`the warning in the strategy file is not listed: ${diagnostics.slice(0, 300)}`);
  // The cursor sits on the first severity-error of the second file, not on the warning.
  const errorLine = await evaluate(`(() => {
    const button = [...document.querySelectorAll('#code-editor-root [data-role="diagnostics"] button')]
      .find((node) => node.textContent.startsWith('error') && node.textContent.includes('shared/Helper.cs'));
    const match = button && button.textContent.match(/:(\\d+):/);
    return match ? Number(match[1]) : null;
  })()`);
  if (!errorLine) fail(`no error diagnostic line for the second file: ${diagnostics.slice(0, 300)}`);
  const position = await editorPosition();
  if (!position || position.line !== errorLine) {
    fail(`the editor cursor is at ${JSON.stringify(position)}, not the second file's error line ${errorLine}`);
  }
  const runs = await runOptions();
  if (runs.length !== 0) fail('a compile error must not start a run');
  step(`the error behind a warning and in a second file opens that file at the error (line ${errorLine})`);
  assertNoConsoleErrors();
} else if (scenario === 'workspace-symbols') {
  // PR4 port of the old Results page check (D1): that page is removed; the workspace Positions
  // list keeps the full symbol id in each row's tooltip while the cell text shows the ticker.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted(300);
  await click('#tab-results');
  await click('#subtab-positions');
  await waitFor('the positions rows', `document.querySelectorAll('#subpanel-positions tbody tr').length >= 3`, 60);
  const cells = await evaluate(`[...document.querySelectorAll('#subpanel-positions tbody tr')]
    .slice(0, 3).map((row) => {
      const span = row.cells[0].querySelector('span');
      return { text: row.cells[0].textContent.trim(), title: span ? span.title : '' };
    })`);
  for (const cell of cells) {
    if (!cell.title.includes('R735QTJ8XC9X')) {
      fail(`the workspace positions row lost the full symbol id: ${JSON.stringify(cells)}`);
    }
  }
  step(`workspace positions keep the full symbol id in the tooltip: ${JSON.stringify(cells)}`);
  assertNoConsoleErrors();
} else if (scenario === 'chart-lifecycle') {
  // PR4 port of the app.js Charts-tab VM lifecycle tests: the old shell is removed, so the
  // chart tab lifecycle is proven on the real workspace page. Phases around the fixture's
  // per-run staging: 'first' starts run 1 and waits for it to be allocated; 'second' (run 1
  // staged with six trades) proves mount/teardown/remount and starts run 2; 'third' (run 2
  // staged with two trades) proves the rebuild on a result change, distinguished by the
  // chart's own trade count.
  const phase = args[0] ?? 'first';
  const chartMounted = `(() => {
    const root = document.getElementById('chart-root');
    return root.children.length > 0 && !!root.querySelector('.chart-toolbar');
  })()`;
  const chartEmptied = `document.getElementById('chart-root').children.length === 0`;
  const tradeCount = (n) => `document.getElementById('trade-position').textContent.includes('of ${n}')`;
  if (phase === 'first') {
    await navigate(`${base}/workspace/`);
    await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
    await openFromTree('PageStrategy.cs');
    await fillRequiredRunFields();
    await click('#strategy-run');
    const deadline = Date.now() + 240000;
    let runs = [];
    while (Date.now() < deadline) {
      const listed = await apiJson('/api/runs');
      runs = Array.isArray(listed.body) ? listed.body : (listed.body?.runs ?? []);
      if (runs.length === 1) break;
      await new Promise((resolve) => setTimeout(resolve, 500));
    }
    if (runs.length !== 1) fail(`expected one allocated run, got ${runs.length}`);
    step('first run allocated and held at the gate');
  } else if (phase === 'second') {
    await navigate(`${base}/workspace/?strategy=PageStrategy.cs`);
    await waitFor('PageStrategy.cs open', `document.getElementById('strategy-name').textContent === 'PageStrategy.cs'`);
    await waitRunCompleted(300);
    await click('#tab-chart');
    await waitFor('the chart mounted for the first run', chartMounted, 60);
    await waitFor('the chart trade nav counts six trades', tradeCount(6), 30);
    step('chart mounted for the first run (six trades)');
    await click('#tab-settings');
    await waitFor('leaving the tab emptied the chart root', chartEmptied, 30);
    step('leaving the Chart tab tore the chart down');
    await click('#tab-chart');
    await waitFor('returning mounted a fresh chart', chartMounted, 60);
    const toolbars = await evaluate(`document.querySelectorAll('#chart-root .chart-toolbar').length`);
    if (toolbars !== 1) fail(`expected exactly one chart after returning, got ${toolbars}`);
    step('returning mounted exactly one fresh chart');
    await click('#strategy-run');
    const deadline = Date.now() + 240000;
    let runs = [];
    while (Date.now() < deadline) {
      const listed = await apiJson('/api/runs');
      runs = Array.isArray(listed.body) ? listed.body : (listed.body?.runs ?? []);
      if (runs.length === 2) break;
      await new Promise((resolve) => setTimeout(resolve, 500));
    }
    if (runs.length !== 2) fail(`expected two allocated runs, got ${runs.length}`);
    step('second run allocated and held at the gate');
  } else {
    await navigate(`${base}/workspace/?strategy=PageStrategy.cs`);
    await waitFor('PageStrategy.cs open', `document.getElementById('strategy-name').textContent === 'PageStrategy.cs'`);
    await waitRunCompleted(300);
    // The reload shows the latest completed run — the second one, staged with two trades.
    await click('#tab-chart');
    await waitFor('the chart mounted for the second run', chartMounted, 60);
    await waitFor('the chart trade nav counts two trades', tradeCount(2), 30);
    step('chart rebuilt for the second run (two trades)');
    // Pick the first run while the Chart tab is open: the chart must rebuild for it.
    const runs = await runOptions();
    if (runs.length !== 2) fail(`expected two runs offered, got ${runs.length}`);
    const shown = await evaluate(`document.getElementById('run-select').value`);
    const first = runs.find((id) => id !== shown);
    await selectOption('#run-select', first);
    await waitFor('the chart rebuilt for the first run', tradeCount(6), 60);
    await waitFor('the rebuilt chart mounted', chartMounted, 60);
    const toolbars = await evaluate(`document.querySelectorAll('#chart-root .chart-toolbar').length`);
    if (toolbars !== 1) fail(`expected exactly one chart after the run change, got ${toolbars}`);
    step('picking the first run rebuilt the chart (six trades, still exactly one chart)');
    // A run change while another tab is open must mount nothing.
    await click('#tab-settings');
    await waitFor('leaving the tab emptied the chart root', chartEmptied, 30);
    const other = runs.find((id) => id !== first);
    await selectOption('#run-select', other);
    await new Promise((resolve) => setTimeout(resolve, 1500));
    const stillEmpty = await evaluate(chartEmptied);
    if (!stillEmpty) fail('a run change while another tab is open mounted a chart');
    step('a run change while another tab is open mounted nothing');
    await click('#tab-chart');
    await waitFor('the chart mounted again', chartMounted, 60);
    const finalToolbars = await evaluate(`document.querySelectorAll('#chart-root .chart-toolbar').length`);
    if (finalToolbars !== 1) fail(`expected exactly one chart at the end, got ${finalToolbars}`);
    step('no pile-up: exactly one chart after every switch');
  }
  assertNoConsoleErrors();
} else {
  fail(`unknown scenario ${scenario}`);
}

socket.close();
console.log(`scenario passed: ${scenario}`);
process.exit(0);
