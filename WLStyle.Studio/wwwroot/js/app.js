import { getResult, isFixtureMode, listResults, login, selectedResultId } from './api.js';
import { captureSessionGeneration, isSessionCurrent, isStaleSessionRequest } from './auth-session.js';
import { dateTime, pick } from './format.js';
import { clear, sourceSpan } from './ui.js';
import { renderMetrics } from './sections/metrics.js';
import { renderEquity } from './sections/equity.js';
import { renderTrades } from './sections/trades.js';
import { renderNsf } from './sections/nsf.js';
import { renderReturns } from './sections/returns.js';
import { mountOptimizer } from '/optimizer/optimizer.js';
import { mountCharts } from './sections/chart.js';
import { selection } from './selection.js';
import { forgetTrades, retainTrades } from './trade-data.js';
import { forgetCurve, retainCurve } from './api.js';
import { forgetCharts, retainCharts } from './chart-data.js';
import { beginResultLoad, isCurrentResult, resultGeneration } from './result-generation.js';
import { mountInspector } from './sections/inspector.js';

const tabNames = ['metrics', 'equity', 'trades', 'nsf', 'returns', 'optimizer', 'chart'];
const state = { id: '', doc: null, rendered: new Set(), activeTab: '' };

/** A load is current while it still belongs to the result on screen and to the same session. */
function isCurrentLoad(generation, requestGeneration) {
  return isCurrentResult(generation) && isSessionCurrent(requestGeneration);
}
let optimizerController = null;
let optimizerMountGeneration = 0;
let chartsController = null;
let chartsMountGeneration = 0;
let equityController = null;
let equityMountGeneration = 0;
const panels = new Map(tabNames.map((name) => [name, document.getElementById(`panel-${name}`)]));
const tabs = new Map(tabNames.map((name) => [name, document.getElementById(`tab-${name}`)]));

function showError(message) {
  const box = document.getElementById('error');
  box.hidden = false;
  box.textContent = message;
}

function clearError() {
  const box = document.getElementById('error');
  box.hidden = true;
  box.textContent = '';
}

async function mountOptimizerTab(panel) {
  const mine = ++optimizerMountGeneration;
  if (optimizerController) {
    optimizerController.destroy();
    optimizerController = null;
  }
  clear(panel);
  const root = document.createElement('div');
  root.id = 'optimizer-root';
  panel.append(root);
  const controller = await mountOptimizer(root, { id: state.id });
  if (mine !== optimizerMountGeneration) {
    controller.destroy();
    return;
  }
  optimizerController = controller;
}

async function mountEquityTab(panel) {
  destroyEquityTab();
  const mine = ++equityMountGeneration;
  const controller = await renderEquity(panel, state.doc, state.id);
  if (mine !== equityMountGeneration) {
    controller.destroy();
    return;
  }
  equityController = controller;
}

/**
 * Tears down the Equity tab the way the Charts tab is torn down: its two charts, their resize
 * observers, the shade primitives and its selection subscription belong to the mounted tab and must
 * not outlive it. Forgetting the rendered key lets the tab mount again from scratch when reopened.
 */
function destroyEquityTab() {
  equityMountGeneration += 1;
  if (equityController) {
    equityController.destroy();
    equityController = null;
  }
  state.rendered.delete(`${state.id}:equity`);
}

/**
 * Mounts the Charts tab. Returns whether the controller was kept: a mount that resolves after the
 * reader left the tab or changed the result is destroyed and reported as discarded, so the caller
 * must not record the tab as rendered for it.
 */
async function mountChartsTab(panel) {
  destroyChartsTab();
  const mine = ++chartsMountGeneration;
  const controller = await mountCharts(panel, { id: state.id });
  if (mine !== chartsMountGeneration) {
    controller.destroy();
    return false;
  }
  chartsController = controller;
  return true;
}

/**
 * Tears the chart tab down: its chart, resize observer, window listener and the panel height it
 * measured all belong to the mounted tab and must not outlive it. Forgetting the rendered key lets
 * the tab mount again from scratch the next time it is opened.
 */
function destroyChartsTab() {
  chartsMountGeneration += 1;
  if (chartsController) {
    chartsController.destroy();
    chartsController = null;
  }
  state.rendered.delete(`${state.id}:chart`);
}

function activeTab() {
  const fromHash = window.location.hash.replace('#', '');
  return tabNames.includes(fromHash) ? fromHash : 'metrics';
}

function setUrl(id, tab) {
  const url = new URL(window.location.href);
  if (id) url.searchParams.set('result', id);
  else url.searchParams.delete('result');
  url.hash = tab;
  window.history.replaceState(null, '', url);
}

function shortLabel(label, maximum = 28) {
  const value = String(label || '');
  return value.length > maximum ? `${value.slice(0, maximum - 1)}…` : value;
}

function activate(tab, { render = true } = {}) {
  if (state.activeTab === 'chart' && tab !== 'chart') destroyChartsTab();
  if (state.activeTab === 'equity' && tab !== 'equity') destroyEquityTab();
  state.activeTab = tab;
  for (const name of tabNames) {
    const selected = name === tab;
    tabs.get(name).setAttribute('aria-selected', String(selected));
    panels.get(name).hidden = !selected;
  }
  setUrl(state.id, tab);
  if (render) renderTab(tab);
}

async function renderTab(tab) {
  const doc = state.doc;
  if (!doc && tab !== 'optimizer') return;
  const key = `${state.id}:${tab}`;
  if (state.rendered.has(key)) return;
  const generation = resultGeneration();
  try {
    let kept = true;
    if (tab === 'metrics') renderMetrics(panels.get(tab), doc);
    else if (tab === 'equity') await mountEquityTab(panels.get(tab));
    else if (tab === 'trades') await renderTrades(panels.get(tab), doc, state.id, {
      // Choosing a trade row is a request to look at it on the chart; the rest of the page follows
      // the shared selection.
      onOpen: () => activate('chart')
    });
    else if (tab === 'nsf') await renderNsf(panels.get(tab), doc);
    else if (tab === 'returns') renderReturns(panels.get(tab), doc);
    else if (tab === 'optimizer') await mountOptimizerTab(panels.get(tab));
    else if (tab === 'chart') kept = await mountChartsTab(panels.get(tab));
    // A render that finished after the reader left the tab or changed the result, or whose mount
    // was discarded, must not mark the panel as drawn: coming back has to build it again.
    if (!kept || resultGeneration() !== generation || state.activeTab !== tab) return;
    state.rendered.add(key);
  } catch (error) {
    if (!isStaleSessionRequest(error)) showError(`Could not render ${tab}: ${error.message}`);
  }
}

function renderHeader(doc) {
  const header = document.getElementById('run-header');
  clear(header);
  const run = doc.run || {};
  const strategy = doc.strategy || {};
  const config = doc.configuration || {};
  const title = document.createElement('h1');
  title.textContent = pick(run, 'id', 'Id') || 'Result';
  header.append(title);
  const facts = [
    ['Strategy', pick(strategy, 'name', 'Name')],
    ['Status', pick(run, 'status', 'Status')],
    ['Interval', `${dateTime(pick(config, 'startDate', 'StartDate'))} → ${dateTime(pick(config, 'endDate', 'EndDate'))}`],
    ['Schema', pick(doc, 'schemaVersion', 'SchemaVersion')]
  ];
  for (const [label, value] of facts) {
    const item = document.createElement('div');
    item.className = 'kv';
    const name = document.createElement('span');
    name.className = 'kv-label';
    name.textContent = `${label}:`;
    const data = document.createElement('span');
    data.className = 'kv-value';
    data.textContent = value === undefined || value === null || value === '' ? '—' : String(value);
    item.append(name, data);
    header.append(item);
  }
  const capital = document.createElement('div');
  capital.className = 'kv';
  const capitalLabel = document.createElement('span');
  capitalLabel.className = 'kv-label';
  capitalLabel.textContent = 'Starting capital:';
  const capitalValue = document.createElement('span');
  capitalValue.className = 'kv-value';
  capitalValue.append(sourceSpan(pick(config, 'startingCapital', 'StartingCapital')));
  capital.append(capitalLabel, capitalValue);
  header.append(capital);
}

async function populateList(selected, generation, requestGeneration) {
  const results = await listResults();
  if (!isCurrentLoad(generation, requestGeneration)) return false;

  const list = document.getElementById('result-list');
  const select = document.getElementById('result-select');
  clear(list);
  select.replaceChildren();
  for (const item of results) {
    const li = document.createElement('li');
    const button = document.createElement('button');
    button.type = 'button';
    button.textContent = shortLabel(item.label);
    button.title = item.label;
    button.setAttribute('aria-current', String(item.id === selected));
    button.addEventListener('click', () => loadSelectedResult(item.id));
    li.append(button);
    list.append(li);
    const option = document.createElement('option');
    option.value = item.id;
    option.textContent = item.label;
    select.append(option);
  }
  select.value = selected;
  if (!results.length) {
    const empty = document.createElement('li');
    empty.textContent = 'No results available.';
    list.append(empty);
  }
  return true;
}

async function loadSelectedResult(id, { refresh = false, startup = false } = {}) {
  const requestGeneration = captureSessionGeneration();
  clearError();
  optimizerMountGeneration++;
  destroyChartsTab();
  destroyEquityTab();

  const resultId = id || '';
  // Every read started from here on belongs to this result, and every read still in flight belongs
  // to the one the page is leaving: bump the generation before anything is fetched.
  const generation = beginResultLoad(resultId);
  // A selection belongs to one result's trades, so it never survives a result change. A refresh
  // re-reads the artifacts from disk, so the cached trade rows go with it. Either way the caches keep
  // only the result on screen, so a session that visits many runs does not accumulate them.
  selection.clear();
  selection.setTrades([]);
  retainTrades(resultId);
  retainCharts(resultId);
  retainCurve(resultId);
  if (refresh) {
    forgetTrades(resultId);
    forgetCharts(resultId);
    forgetCurve(resultId);
  }
  if (!resultId && !(startup && isFixtureMode())) {
    state.id = '';
    state.doc = null;
    state.rendered = new Set();
    for (const panel of panels.values()) clear(panel);
    clear(document.getElementById('run-header'));

    const tab = activeTab();
    document.getElementById('result-select').value = '';
    document.getElementById('result-status').textContent = 'No result selected';
    activate(tab);
    try {
      if (!await populateList('', generation, requestGeneration)) return;
      document.getElementById('result-status').textContent = 'No result selected';
    } catch (error) {
      if (!isCurrentLoad(generation, requestGeneration)) return;
      showError('Could not load results: ' + error.message);
    }
    return;
  }

  const select = document.getElementById('result-select');
  select.value = resultId;
  document.getElementById('result-status').textContent = refresh ? 'Refreshing…' : 'Loading…';
  try {
    const doc = await getResult(resultId);
    if (!isCurrentLoad(generation, requestGeneration)) return;
    state.doc = doc;
    state.id = resultId || doc.run?.id || '';
    state.rendered = new Set();
    for (const panel of panels.values()) clear(panel);
    renderHeader(doc);
    if (!await populateList(state.id, generation, requestGeneration)) return;
    document.getElementById('result-status').textContent = isFixtureMode()
      ? 'Fixture mode — reading fixtures/sample-result-v1.json'
      : 'Loaded ' + state.id;
    activate(activeTab());
  } catch (error) {
    if (!isCurrentLoad(generation, requestGeneration)) return;
    showError('Could not load result: ' + error.message);
    document.getElementById('result-status').textContent = 'Load failed';
  }
}

for (const [name, button] of tabs) {
  button.addEventListener('click', () => activate(name));
  button.addEventListener('keydown', (event) => {
    const index = tabNames.indexOf(name);
    let next = index;
    if (event.key === 'ArrowRight') next = (index + 1) % tabNames.length;
    else if (event.key === 'ArrowLeft') next = (index - 1 + tabNames.length) % tabNames.length;
    else return;
    event.preventDefault();
    tabs.get(tabNames[next]).focus();
    activate(tabNames[next]);
  });
}

document.getElementById('result-select').addEventListener('change', (event) => loadSelectedResult(event.target.value));
document.getElementById('refresh').addEventListener('click', () => loadSelectedResult(state.id, { refresh: true }));
window.addEventListener('hashchange', () => activate(activeTab()));

/**
 * True for the controls that already own arrow keys and Escape. Tab buttons move between tabs with
 * the arrows, selects and inputs use them inside their own widget, and none of that is a trade step.
 */
function ownsNavigationKeys(target) {
  if (!target || typeof target.closest !== 'function') return false;
  return Boolean(target.closest('input, select, textarea, [role="tab"], [contenteditable="true"]'));
}

/**
 * Trade navigation from the keyboard, so a trade can be reviewed without reaching for the mouse:
 * the arrows step through the ordered trades and Escape drops the selection. Both act only while a
 * trade is selected, which keeps the page's own arrow behaviour intact everywhere else.
 */
window.addEventListener('keydown', (event) => {
  if (event.defaultPrevented || event.altKey || event.ctrlKey || event.metaKey) return;
  if (ownsNavigationKeys(event.target)) return;
  if (!selection.get()) return;
  if (event.key === 'Escape') {
    event.preventDefault();
    selection.clear();
    return;
  }
  if (event.key === 'ArrowRight' || event.key === 'ArrowLeft') {
    event.preventDefault();
    if (event.key === 'ArrowRight') selection.next();
    else selection.previous();
  }
});

// The inspector belongs to the page, not to a tab: one selected trade stays readable whichever tab
// is open, so it is mounted once and follows the shared selection.
mountInspector(document.getElementById('trade-inspector'), {
  context: () => ({ id: state.id, doc: state.doc })
});

const loginOverlay = document.getElementById('login-overlay');
const loginForm = document.getElementById('login-form');
const loginMessage = document.getElementById('login-message');
const credentialInput = document.getElementById('login-credential');

window.addEventListener('studio:auth-required', () => {
  loginMessage.textContent = 'This instance requires a credential. The credential is never stored in the browser.';
  loginOverlay.hidden = false;
  credentialInput.focus();
});

loginForm.addEventListener('submit', async (event) => {
  event.preventDefault();
  const credential = credentialInput.value;
  loginMessage.textContent = 'Signing in…';
  try {
    await login(credential);
    credentialInput.value = '';
    loginOverlay.hidden = true;
    await loadSelectedResult(state.id, { refresh: true });
  } catch (error) {
    credentialInput.value = '';
    loginMessage.textContent = error.message;
  }
});

{
  const startupResultId = selectedResultId();
  void loadSelectedResult(startupResultId, { startup: true });
}
