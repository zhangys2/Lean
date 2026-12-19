// M3 PR3 workspace-page browser driver. Drives the shipped workspace page through the Chrome
// DevTools Protocol; the page has no test hooks. One scenario per invocation, chosen by argv;
// the C# fixture (WorkspacePageBrowserTests) starts the host and Chromium and asserts on the
// driver's exit code and stdout.
//
// Input note: the CDP Input domain (mouse, key, insertText) does not deliver events in this
// headless Chromium environment, so clicks go through the DOM (the repo's J2 browser-driver
// pattern) and text entry sets the field value and fires the input/change events the page
// listens to; code edits write the Monaco model through the editor's own exposed monaco
// global, whose change event drives the page's dirty tracking exactly as typing would.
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
 * Sets a form field's value and fires the input/change events the page listens to. The settings
 * tab reads .value directly and reacts to input/change; the ask dialogs read .value on submit.
 */
async function typeInto(selector, text) {
  const ok = await evaluate(`(() => {
    const element = document.querySelector(${JSON.stringify(selector)});
    if (!element) return false;
    element.focus();
    const setter = Object.getOwnPropertyDescriptor(element.constructor.prototype, 'value')?.set;
    if (setter) setter.call(element, ${JSON.stringify(text)});
    else element.value = ${JSON.stringify(text)};
    element.dispatchEvent(new Event('input', { bubbles: true }));
    element.dispatchEvent(new Event('change', { bubbles: true }));
    return true;
  })()`);
  if (!ok) fail(`no element ${selector} to type into`);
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

/** Presses a key on the focused element as a DOM keydown the page's handlers read. */
async function pressKey(key) {
  await evaluate(`document.activeElement.dispatchEvent(new KeyboardEvent('keydown', { key: ${JSON.stringify(key)}, bubbles: true, cancelable: true }))`);
}

/** Sets a select's value and fires the change event the page listens to. */
async function selectOption(selector, value) {
  const ok = await evaluate(`(() => {
    const element = document.querySelector(${JSON.stringify(selector)});
    if (!element) return false;
    element.value = ${JSON.stringify(value)};
    element.dispatchEvent(new Event('change', { bubbles: true }));
    return true;
  })()`);
  if (!ok) fail(`no element ${selector} to select in`);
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

/**
 * Rewrites the saved source of a file through the editor API (another client would do the
 * same), replacing one exact snippet. The page keeps one editor model per path, so the
 * caller must reload the page before the run to make the editor read the saved text.
 */
async function externalRewrite(path, find, replace) {
  const result = await evaluate(`(async () => {
    const csrf = document.cookie.split(';').map((c) => c.trim())
      .find((c) => c.startsWith('studio-csrf='))?.slice('studio-csrf='.length);
    const file = await (await fetch('/api/editor/files/${path}', { credentials: 'same-origin' })).json();
    if (typeof file.text !== 'string' || !file.text.includes(${JSON.stringify(find)})) return -1;
    const response = await fetch('/api/editor/files/${path}', {
      method: 'PUT', credentials: 'same-origin',
      headers: { 'Content-Type': 'application/json', 'X-CSRF-Token': csrf },
      body: JSON.stringify({
        text: file.text.replace(${JSON.stringify(find)}, ${JSON.stringify(replace)}),
        baseSourceHash: file.sourceHash
      })
    });
    return response.status;
  })()`);
  if (result !== 200) fail(`external rewrite of ${path} returned ${result}`);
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
  await click('#subtab-positions');
  await waitFor('six position rows', `document.querySelectorAll('#subpanel-positions tbody tr').length === 6`);
  await typeInto('#subpanel-positions .symbol-filter input', 'SPY');
  await waitFor('the filter applied',
    `document.querySelector('#subpanel-positions .symbol-filter-count').textContent === '3 of 6'`);
  step('positions filtered to SPY');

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
    await waitFor('the runs still listed by path', `document.getElementById('run-select').options.length === 2`, 60);
    await click('#tab-code');
    await waitEditorLoaded(60);
    const source = await readEditorText();
    if (!source.includes('WLStrategyBase')) fail('the code did not load for the corrupt-settings strategy');
    step('a corrupt settings file still opens code and runs, with the problem shown and the form disabled');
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
  // C7+A7: a By Symbol row filters Positions to exactly that symbol; the tables show the ticker
  // with the full symbol id in the tooltip.
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted();
  await click('#tab-results');
  await click('#subtab-bysymbol');
  await waitFor('the by-symbol table', `document.querySelectorAll('#subpanel-bysymbol table tbody tr').length >= 3`);
  const cell = await evaluate(`(() => {
    const row = [...document.querySelectorAll('#subpanel-bysymbol table tbody tr')]
      .find((r) => r.textContent.includes('SPY'));
    const span = row ? row.querySelector('td span') : null;
    return span ? { text: span.textContent, title: span.title } : null;
  })()`);
  if (!cell || cell.text !== 'SPY') fail(`the by-symbol cell does not show the ticker: ${JSON.stringify(cell)}`);
  if (!cell.title.includes('R735QTJ8XC9X')) fail(`the full symbol id is not in the tooltip: ${JSON.stringify(cell)}`);
  await evaluate(`(() => {
    const row = [...document.querySelectorAll('#subpanel-bysymbol table tbody tr')]
      .find((r) => r.textContent.includes('SPY'));
    row.click();
  })()`);
  await waitFor('positions filtered exactly', `(() => {
    const input = document.querySelector('#subpanel-positions .symbol-filter input');
    const count = document.querySelector('#subpanel-positions .symbol-filter-count');
    return !!input && input.value === 'SPY R735QTJ8XC9X' && !!count && count.textContent === '3 of 6';
  })()`);
  const rows = await evaluate(`document.querySelectorAll('#subpanel-positions tbody tr').length`);
  if (rows !== 3) fail(`the exact filter shows ${rows} rows, expected 3`);
  step('a By Symbol row filters Positions to exactly that symbol; the ticker shows with the id in the tooltip');

  assertNoConsoleErrors();
} else if (scenario === 'layout') {
  // D2: layout checks at 1600x900 and 400x900 on each tab.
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
        return {
          dialogsOpen: dialogs.length,
          conflictOpen: !!conflict && getComputedStyle(conflict).display !== 'none',
          barTop: bar.top, barBottom: bar.bottom, runBottom: run.bottom, runRight: run.right,
          innerHeight: window.innerHeight, innerWidth: window.innerWidth,
          scrollWidth: document.documentElement.scrollWidth,
          monacoWidth: monacoRect ? monacoRect.width : 0, panelWidth: panel.width
        };
      })()`);
      if (report.dialogsOpen > 0) fail(`${width}px ${tab}: a dialog is open`);
      if (report.conflictOpen) fail(`${width}px ${tab}: the editor conflict box is open`);
      if (report.barBottom > report.innerHeight + 1 || report.barTop < 0) {
        fail(`${width}px ${tab}: the summary bar is outside the window: ${JSON.stringify(report)}`);
      }
      if (report.runBottom > report.innerHeight + 1 || report.runRight > report.innerWidth + 1) {
        fail(`${width}px ${tab}: Run is outside the window: ${JSON.stringify(report)}`);
      }
      if (report.scrollWidth > report.innerWidth + 1) {
        fail(`${width}px ${tab}: the page scrolls sideways (${report.scrollWidth} > ${report.innerWidth})`);
      }
      if (width === 1600 && tab === 'code' && report.monacoWidth < 0.7 * report.panelWidth) {
        fail(`desktop code editor is ${report.monacoWidth}px of a ${report.panelWidth}px panel (under 70%)`);
      }
      step(`layout ok at ${width}px on ${tab}`);
    }
  }
  assertNoConsoleErrors();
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
  // The template does not opt in to the WL scorecard (EnableWLScoreCard is opt-in), so a real
  // run of it writes no scorecard artifacts and the summary bar honestly shows "not available".
  // D4 compares real numbers, so opt the created strategy in through the editor API, as
  // another client would, and reload the page: the editor keeps one model per path, so only
  // a fresh load reads the saved text.
  await externalRewrite('RealSma.cs', 'SetCash(100000);',
    'SetCash(100000);\n            EnableWLScoreCard(new WLScoreCardOptions());');
  await navigate(`${base}/workspace/?strategy=RealSma.cs`);
  await waitFor('RealSma.cs reopened with the opted-in source', `(() => {
    const name = document.getElementById('strategy-name').textContent === 'RealSma.cs';
    const model = window.monaco?.editor?.getModels?.()?.[0];
    return name && !!model && model.getValue().includes('EnableWLScoreCard');
  })()`, 60);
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
} else {
  fail(`unknown scenario ${scenario}`);
}

socket.close();
console.log(`scenario passed: ${scenario}`);
process.exit(0);
