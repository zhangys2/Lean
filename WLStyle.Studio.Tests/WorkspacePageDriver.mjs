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

/** Clicks the element through the DOM; refuses disabled or hidden ones. */
async function click(selector) {
  const state = await evaluate(`(() => {
    const element = document.querySelector(${JSON.stringify(selector)});
    if (!element) return null;
    if (element.disabled || element.closest('[hidden]')) return 'unclickable';
    element.click();
    return 'clicked';
  })()`);
  if (!state) fail(`no element ${selector}`);
  if (state === 'unclickable') fail(`${selector} is not clickable`);
}

/** Clicks the tree item (or other button) whose label text equals the given name. */
async function clickLabel(selector, name) {
  const state = await evaluate(`(() => {
    const element = [...document.querySelectorAll(${JSON.stringify(selector)})]
      .find((node) => node.firstChild && node.firstChild.textContent === ${JSON.stringify(name)});
    if (!element) return null;
    element.click();
    return 'clicked';
  })()`);
  if (!state) fail(`no ${selector} labelled ${name}`);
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
  await waitFor('the New dialog', `!!document.querySelector('.workspace-dialog-card input')`);
  await typeInto('.workspace-dialog-card input', 'Created.cs');
  await click('.workspace-dialog-card button[type="submit"]');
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
  await waitFor('the rename dialog', `!!document.querySelector('.workspace-dialog-card input')`);
  await typeInto('.workspace-dialog-card input', 'Renamed.cs');
  await click('.workspace-dialog-card button[type="submit"]');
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
  await waitFor('the restore dialog', `!!document.querySelector('.workspace-dialog-card input')`);
  await typeInto('.workspace-dialog-card input', 'Restored.cs');
  await click('.workspace-dialog-card button[type="submit"]');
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
} else if (scenario === 'screenshots') {
  // Capture every tab and result sub-tab at 1600px and 400px. The shots directory is
  // argv[0]; when it is empty nothing is captured and nothing is written.
  const shotsDir = args[0] ?? '';
  await navigate(`${base}/workspace/`);
  await waitFor('the strategy tree', `document.querySelectorAll('#tree-groups .workspace-tree-group').length > 0`);
  await openFromTree('PageStrategy.cs');
  await fillRequiredRunFields();
  await click('#strategy-run');
  await waitRunCompleted();
  step('run completed for the screenshots');

  if (shotsDir === '') {
    step('no shots directory given; capturing nothing');
  } else {
    mkdirSync(shotsDir, { recursive: true });
    const tabs = ['settings', 'code', 'results', 'chart'];
    const subtabs = ['metrics', 'equity', 'positions', 'returns', 'bysymbol', 'distributions'];
    for (const width of [1600, 400]) {
      await send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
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
    step(`captured tabs at 1600px and 400px into ${shotsDir}`);
  }
  assertNoConsoleErrors();
} else {
  fail(`unknown scenario ${scenario}`);
}

socket.close();
console.log(`scenario passed: ${scenario}`);
process.exit(0);
