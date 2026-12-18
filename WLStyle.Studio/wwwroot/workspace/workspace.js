// The workspace page controller: the strategy tree, the top bar (Save, Clone, Run, Cancel),
// the Settings / Code / Results / Chart tabs, the run dropdown with the Outdated badge, and
// the bottom summary bar. The open strategy and tab live in the URL.
//
// Late answers never paint: every async load captures the strategy-load generation
// (result-generation.js) and the session generation (auth-session.js) and checks both before
// touching the DOM, the selection store or the caches — nothing from a previous strategy, run
// or session may paint or save into the current one.

import { login } from '../js/api.js';
import { captureSessionGeneration, isSessionCurrent, isStaleSessionRequest } from '../js/auth-session.js';
import { beginResultLoad, isCurrentResult, resultGeneration } from '../js/result-generation.js';
import { selection } from '../js/selection.js';
import { forgetTrades, retainTrades } from '../js/trade-data.js';
import { forgetCharts, retainCharts } from '../js/chart-data.js';
import { forgetCurve, retainCurve } from '../js/api.js';
import { mountCharts } from '../js/sections/chart.js';
import { mountEditor } from '../editor/editor.js';
import { metric, pick } from '../js/format.js';
import { clear } from '../js/ui.js';
import { workspaceApi, WorkspaceApiError } from './api.js';
import { askConfirm, askText } from './ask.js';
import { loadTree, renderTree, renderTrash } from './tree.js';
import { createSettingsTab } from './settings-tab.js';
import { createResultsTab } from './results-tab.js';
import { compareCode, compareSettings } from '../js/outdated.js';
import { createUnsavedStore } from '../js/unsaved.js';

const Tabs = ['settings', 'code', 'results', 'chart'];
const TerminalStatuses = new Set(['completed', 'failed', 'cancelled', 'interrupted', 'persistence-fault']);

const state = {
  listing: null,
  trash: [],
  openPath: '',
  openBuiltIn: '',
  builtInInfo: null,
  tab: 'settings',
  filter: '',
  settings: null,        // { id, revision, settings }
  parameters: null,      // parameters endpoint response
  runs: [],
  shownRun: null,        // the run row shown (from /api/workspace/runs)
  runSource: null,       // recorded source of the shown run
  sourceState: null,     // current scoped hashes
  resultDoc: null,
  resultId: '',
  activeRun: null,       // { id, label } while a run is active
  editor: null,
  editorPromise: null,
  chartsController: null,
  pollTimer: null,
  unsaved: createUnsavedStore(),
  settingsTab: null,
  resultsTab: null
};

const elements = {};
let loadGeneration = 0;

function $(id) {
  return document.getElementById(id);
}

function showError(message) {
  const box = $('workspace-error');
  box.hidden = false;
  box.textContent = message;
}

function clearError() {
  const box = $('workspace-error');
  box.hidden = true;
  box.textContent = '';
}

function isCurrent(generation, sessionGeneration) {
  return isCurrentResult(generation) && isSessionCurrent(sessionGeneration);
}

/** The scoped file set of a strategy path: the file itself plus shared/**. */
function scopeOf(path, listing) {
  const shared = (listing?.workspace ?? [])
    .map((file) => file.path)
    .filter((p) => typeof p === 'string' && p.startsWith('shared/'));
  return new Set([path, ...shared]);
}

/** All file paths with unsaved editor text (mirrored into the unsaved store by file path). */
function dirtyCodeMap() {
  const map = {};
  if (!state.editor) return map;
  for (const path of state.editor.dirtyPaths()) {
    map[path] = state.editor.getText(path);
  }
  return map;
}

function isStrategyDirty(path) {
  const scope = scopeOf(path, state.listing);
  for (const dirtyPath of Object.keys(dirtyCodeMap())) {
    if (scope.has(dirtyPath)) return true;
  }
  return state.unsaved.isSettingsDirty(path);
}

function setUrl() {
  const url = new URL(window.location.href);
  if (state.openPath) url.searchParams.set('strategy', state.openPath);
  else url.searchParams.delete('strategy');
  if (state.openBuiltIn) url.searchParams.set('builtIn', state.openBuiltIn);
  else url.searchParams.delete('builtIn');
  url.searchParams.set('tab', state.tab);
  if (state.shownRun?.id) url.searchParams.set('run', state.shownRun.id);
  else url.searchParams.delete('run');
  const subtab = state.resultsTab?.getActive?.();
  if (subtab && state.tab === 'results') url.searchParams.set('sub', subtab);
  else url.searchParams.delete('sub');
  window.history.replaceState(null, '', url);
}

function readUrl() {
  const params = new URLSearchParams(window.location.search);
  return {
    strategy: params.get('strategy') ?? '',
    builtIn: params.get('builtIn') ?? '',
    tab: Tabs.includes(params.get('tab')) ? params.get('tab') : 'settings',
    run: params.get('run') ?? '',
    sub: params.get('sub') ?? ''
  };
}

// ---------------------------------------------------------------- tree

async function refreshTree() {
  const sessionGeneration = captureSessionGeneration();
  const generation = resultGeneration();
  try {
    const { listing, trash } = await loadTree($('tree-groups'), $('trash-list'), {
      openPath: state.openPath,
      openBuiltIn: state.openBuiltIn,
      filter: state.filter,
      isDirty: isStrategyDirty,
      onOpenWorkspace: (path) => { void openStrategy(path); },
      onOpenBuiltIn: (typeName) => { void openBuiltIn(typeName); },
      onRestoreTrash: (entry) => { void restoreTrashEntry(entry); }
    }, $('tree-status'));
    if (!isCurrent(generation, sessionGeneration)) return;
    state.listing = listing;
    state.trash = trash?.entries ?? [];
  } catch (error) {
    if (isStaleSessionRequest(error)) return;
    showError(`Could not load the strategy tree: ${error.message}`);
  }
}

function rerenderTree() {
  if (!state.listing) return;
  renderTree($('tree-groups'), state.listing, {
    openPath: state.openPath,
    openBuiltIn: state.openBuiltIn,
    filter: state.filter,
    isDirty: isStrategyDirty,
    onOpenWorkspace: (path) => { void openStrategy(path); },
    onOpenBuiltIn: (typeName) => { void openBuiltIn(typeName); }
  });
  renderTrash($('trash-list'), state.trash, (entry) => { void restoreTrashEntry(entry); });
}

async function restoreTrashEntry(entry) {
  clearError();
  try {
    const restored = await workspaceApi.restoreTrash({ id: entry.id });
    await refreshTree();
    await openStrategy(restored.path);
  } catch (error) {
    showError(`Could not restore: ${error.message}`);
  }
}

// ---------------------------------------------------------------- tree drawer (narrow screens)

function setTreeDrawer(open) {
  document.body.classList.toggle('tree-open', open);
  const toggle = $('tree-toggle');
  if (toggle) toggle.setAttribute('aria-expanded', String(open));
}

function treeDrawerOpen() {
  return document.body.classList.contains('tree-open');
}

// ---------------------------------------------------------------- editor

/** Shows the read-only notice in the Code panel (the editor root stays mounted underneath). */
function showCodeNotice(text) {
  $('code-notice').textContent = text;
  $('code-notice').hidden = false;
  $('code-editor-root').hidden = true;
}

/** Hides the Code panel notice and shows the editor again. */
function hideCodeNotice() {
  $('code-notice').hidden = true;
  $('code-notice').textContent = '';
  $('code-editor-root').hidden = false;
}

async function ensureEditor() {
  if (state.editor) return state.editor;
  if (state.editorPromise) return state.editorPromise;
  state.editorPromise = (async () => {
    const controller = await mountEditor($('code-editor-root'), {
      hideFiles: true,
      initialPath: state.openPath || undefined,
      onDirtyChange: (path, dirty) => {
        // Mirror the editor's dirty state into the unsaved store (keyed by file path) so the
        // tree marking and the Outdated comparison see unsaved edits.
        if (!state.openPath) return;
        if (dirty) {
          state.unsaved.setCode(path, path, controller.getText(path) ?? '', controller.savedText(path) ?? '');
        } else {
          state.unsaved.clearCode(path, path);
        }
        rerenderTree();
        void updateOutdated();
      }
    });
    state.editor = controller;
    return controller;
  })();
  try {
    return await state.editorPromise;
  } finally {
    state.editorPromise = null;
  }
}

// ---------------------------------------------------------------- open strategy

async function openStrategy(path, options = {}) {
  clearError();
  setTreeDrawer(false);
  const sessionGeneration = captureSessionGeneration();
  const generation = beginResultLoad(`strategy:${path}`);
  state.openPath = path;
  state.openBuiltIn = '';
  state.builtInInfo = null;
  state.settings = null;
  state.parameters = null;
  state.runs = [];
  state.shownRun = null;
  state.runSource = null;
  state.sourceState = null;
  state.resultDoc = null;
  state.resultId = '';
  selection.clear();
  selection.setTrades([]);
  retainTrades('');
  retainCharts('');
  retainCurve('');
  destroyCharts();
  state.resultsTab?.show('', null);
  updateBottomBar();
  renderRunSelect();
  updateOutdatedBadge();
  $('strategy-name').textContent = path;
  hideCodeNotice();
  updateRunButtons();
  rerenderTree();
  setUrl();

  try {
    const [file, settings, parameters] = await Promise.all([
      workspaceApi.getFile(path),
      workspaceApi.getSettings(path),
      workspaceApi.getParameters(path)
    ]);
    if (!isCurrent(generation, sessionGeneration)) return;
    state.settings = settings;
    state.parameters = parameters;

    // The editor keeps one model per path, so unsaved code survives switching; restore any
    // unsaved text the store holds for this file (e.g. after a reload of the page).
    const editor = await ensureEditor();
    if (!isCurrent(generation, sessionGeneration)) return;
    await editor.open(path);
    const stored = state.unsaved.codeText(path, path);
    if (typeof stored === 'string' && stored !== editor.getText(path)) {
      // The store holds unsaved text for this file (page reload): put it back into the model.
      editor.editor.getModel()?.setValue(stored);
    }

    state.settingsTab.load(settings, parameters);
    state.settingsTab.setEnabled(true);

    // Runs of this strategy id (created on first settings write or first run).
    if (settings?.id) {
      const runsResponse = await workspaceApi.listRuns(settings.id);
      if (!isCurrent(generation, sessionGeneration)) return;
      state.runs = Array.isArray(runsResponse?.runs) ? runsResponse.runs : [];
    }
    // Only a completed run holds results to show; a cancelled or failed run has none.
    const wantedRunId = options.runId || readUrl().run;
    const completed = state.runs.filter((run) => run.status === 'completed');
    const shown = (wantedRunId && completed.find((run) => run.id === wantedRunId))
      || completed[0]
      || null;
    renderRunSelect();
    if (shown) {
      await showRun(shown.id, { generation, sessionGeneration });
    } else {
      updateBottomBar();
      updateOutdatedBadge();
    }
    if (state.tab === 'code') await ensureEditor();
    activateTab(state.tab, { render: false });
    if (state.tab === 'results' || state.tab === 'chart') await renderActiveTab();
    rerenderTree();
  } catch (error) {
    if (!isCurrent(generation, sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not open ${path}: ${error.message}`);
  }
}

async function openBuiltIn(typeName) {
  clearError();
  setTreeDrawer(false);
  const sessionGeneration = captureSessionGeneration();
  const generation = beginResultLoad(`builtIn:${typeName}`);
  state.openPath = '';
  state.openBuiltIn = typeName;
  state.settings = null;
  state.parameters = null;
  state.runs = [];
  state.shownRun = null;
  state.runSource = null;
  state.resultDoc = null;
  state.resultId = '';
  selection.clear();
  selection.setTrades([]);
  destroyCharts();
  state.resultsTab?.show('', null);
  updateBottomBar();
  renderRunSelect();
  updateOutdatedBadge();
  rerenderTree();
  setUrl();
  try {
    if (!state.listing) await refreshTree();
    if (!isCurrent(generation, sessionGeneration)) return;
    const info = (state.listing?.builtIns ?? []).find((entry) => entry.typeName === typeName) ?? null;
    state.builtInInfo = info;
    $('strategy-name').textContent = info?.displayName ?? typeName;
    const reason = info?.cloneable
      ? 'Built-in strategies are read-only. Clone this strategy to edit and run it.'
      : `Built-in strategies are read-only. ${info?.reason ?? 'This built-in cannot be cloned.'}`;
    state.settingsTab.showNotice(`${info?.displayName ?? typeName} (read-only built-in)`, reason);
    showCodeNotice(reason);
    state.resultsTab?.show('', null);
    updateRunButtons();
    activateTab(state.tab, { render: false });
  } catch (error) {
    if (!isCurrent(generation, sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not open ${typeName}: ${error.message}`);
  }
}

// ---------------------------------------------------------------- runs

function renderRunSelect() {
  const select = $('run-select');
  select.replaceChildren();
  // The dropdown lists the runs that hold results: completed ones only. A cancelled or
  // failed run has no result document, so offering it would open an empty view.
  const runs = state.runs.filter((run) => run.status === 'completed');
  const none = document.createElement('option');
  none.value = '';
  none.textContent = runs.length === 0
    ? (state.runs.length === 0 ? 'no runs yet' : 'no completed runs yet')
    : 'no run shown';
  select.append(none);
  for (const run of runs) {
    const option = document.createElement('option');
    option.value = run.id;
    const when = run.completedUtc ?? run.createdUtc ?? '';
    option.textContent = `${String(when).replace('T', ' ').slice(0, 19)} · ${run.status}`
      + (run.id === state.shownRun?.id ? ' (shown)' : '');
    select.append(option);
  }
  select.value = state.shownRun?.id ?? '';
  select.disabled = runs.length === 0;
  $('run-view-source').disabled = !state.shownRun;
  $('run-restore').disabled = !state.shownRun;
}

async function showRun(runId, context = {}) {
  const run = state.runs.find((entry) => entry.id === runId) ?? null;
  if (!run) return;
  const sessionGeneration = context.sessionGeneration ?? captureSessionGeneration();
  // The caller's read must still belong to the strategy and session on screen: an answer that
  // started under an earlier one must not paint into the current one.
  if (context.generation !== undefined && !isCurrent(context.generation, sessionGeneration)) return;
  // Showing a run is a result load of its own. The result sections compare the generation
  // module's current result id with the run's result id, so the load is marked with that id;
  // the strategy open marked `strategy:<path>`, which no run result id ever equals.
  const generation = beginResultLoad(run.resultId ?? '');
  state.shownRun = run;
  state.runSource = null;
  state.resultDoc = null;
  state.resultId = '';
  selection.clear();
  selection.setTrades([]);
  retainTrades(run.resultId ?? '');
  retainCharts(run.resultId ?? '');
  retainCurve(run.resultId ?? '');
  destroyCharts();
  renderRunSelect();
  setUrl();

  try {
    const [source, sourceState, doc] = await Promise.all([
      workspaceApi.getRunSource(run.id).catch((error) => {
        if (error instanceof WorkspaceApiError && error.status === 404) return null;
        throw error;
      }),
      state.openPath ? workspaceApi.getSourceState(state.openPath).catch(() => null) : Promise.resolve(null),
      run.resultId ? workspaceApi.getResult(run.resultId).catch(() => null) : Promise.resolve(null)
    ]);
    if (!isCurrent(generation, sessionGeneration)) return;
    state.runSource = source;
    state.sourceState = sourceState;
    state.resultDoc = doc;
    state.resultId = run.resultId && doc ? run.resultId : '';
    state.resultsTab?.show(state.resultId, state.resultDoc);
    if (state.tab === 'results' || state.tab === 'chart') await renderActiveTab();
    updateBottomBar();
    await updateOutdated();
  } catch (error) {
    if (!isCurrent(generation, sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not load the run: ${error.message}`);
  }
}

async function updateOutdated() {
  const badge = $('outdated-badge');
  if (!state.openPath || !state.shownRun) {
    badge.hidden = true;
    badge.textContent = '';
    badge.title = '';
    return;
  }
  const sessionGeneration = captureSessionGeneration();
  const generation = resultGeneration();
  try {
    // Refresh the current scoped hashes (the file may have been saved since the run loaded).
    const sourceState = await workspaceApi.getSourceState(state.openPath).catch(() => state.sourceState);
    if (!isCurrent(generation, sessionGeneration)) return;
    state.sourceState = sourceState;
    const runSource = state.runSource ?? await workspaceApi.getRunSource(state.shownRun.id).catch(() => null);
    if (!isCurrent(generation, sessionGeneration)) return;
    state.runSource = runSource;

    const code = compareCode(
      runSource ? { workspacePath: runSource.workspacePath, files: runSource.files } : null,
      state.sourceState ? { path: state.sourceState.path, files: state.sourceState.files } : null,
      dirtyCodeMap()
    );
    const settings = compareSettings(state.shownRun?.settings ?? null, state.settingsTab?.getValues() ?? null);
    const parts = [];
    if (code.status === 'outdated') {
      parts.push(`code changed${code.changedFiles.length ? ` (${code.changedFiles.join(', ')})` : ''}`);
    }
    if (settings.status === 'outdated') {
      parts.push(`settings changed${settings.fields.length ? ` (${settings.fields.join(', ')})` : ''}`);
    }
    if (parts.length === 0) {
      badge.hidden = true;
      badge.textContent = '';
      badge.title = code.status === 'unknown' || settings.status === 'unknown'
        ? [code.reason, settings.reason].filter(Boolean).join('; ')
        : '';
      return;
    }
    badge.hidden = false;
    badge.textContent = `Outdated: ${parts.join('; ')}`;
    badge.title = 'The shown run was produced by different code or settings than the current ones (unsaved edits included).';
  } catch (error) {
    if (isStaleSessionRequest(error)) return;
    // The badge fails open: no badge rather than a wrong one.
    badge.hidden = true;
  }
}

function updateOutdatedBadge() {
  const badge = $('outdated-badge');
  badge.hidden = true;
  badge.textContent = '';
  if (state.openPath && state.shownRun) void updateOutdated();
}

// ---------------------------------------------------------------- save and run

/** Builds the run request settings from the Settings tab form values. */
function buildRunSettings(values) {
  const settings = {
    dataset: 'local-lean',
    symbols: values.symbols,
    resolution: values.resolution,
    startDate: values.startDate,
    endDate: values.endDate,
    startingCapital: values.startingCapital,
    marginFactor: values.marginFactor,
    sizer: values.sizer,
    sizerAmount: values.sizerAmount,
    commissionPerShare: values.commissionPerShare,
    slippagePercent: values.slippagePercent,
    parameters: values.parameters
  };
  for (const key of Object.keys(settings)) {
    if (settings[key] === null || settings[key] === '' || (Array.isArray(settings[key]) && settings[key].length === 0)) {
      delete settings[key];
    }
  }
  if (settings.parameters && Object.keys(settings.parameters).length === 0) delete settings.parameters;
  return settings;
}

/** Saves code (every dirty file of the compile set) and settings; returns the source hash to run, or null when stopped. */
async function saveAll() {
  const editor = await ensureEditor();
  // A run compiles the selected file plus shared/**, so every dirty file of that set is saved
  // first: the run must compile exactly the code the editor shows, not a stale shared file.
  const scope = scopeOf(state.openPath, state.listing);
  const dirty = editor.dirtyPaths().filter((path) => scope.has(path));
  let sourceHash = editor.sourceHashOf?.(state.openPath) ?? null;
  for (const path of dirty) {
    const result = await editor.saveFile(path);
    if (!result.ok) {
      if (result.conflict) {
        showError(`Save conflict in ${path}: the file changed on the server. Your edits are kept; reload before saving again. The run was not started.`);
      } else {
        showError(`Save failed in ${path}: ${result.message ?? 'unknown error'}. The run was not started.`);
      }
      return null;
    }
    state.unsaved.clearCode(path, path);
    if (path === state.openPath) sourceHash = result.sourceHash;
  }
  if (!sourceHash && state.openPath) {
    const file = await workspaceApi.getFile(state.openPath);
    sourceHash = file.sourceHash;
  }
  // Settings are saved on the server; a 409 is shown, never silently overwritten.
  const values = state.settingsTab.getValues();
  const revision = state.settings?.revision ?? '';
  try {
    const saved = await workspaceApi.putSettings(state.openPath, revision, values);
    state.settings = saved;
    state.settingsTab.markSaved(saved);
    state.unsaved.setSettings(state.openPath, values, values);
  } catch (error) {
    if (error instanceof WorkspaceApiError && error.status === 409) {
      showError(`Settings conflict: ${error.message}. The run was not started; reload the settings before saving again.`);
      state.settingsTab.setSavedNote('Settings changed on the server; reload before saving.');
    } else {
      showError(`Could not save settings: ${error.message}. The run was not started.`);
    }
    return null;
  }
  return sourceHash;
}

async function onSave() {
  if (!state.openPath) return;
  clearError();
  const hash = await saveAll();
  if (hash) {
    rerenderTree();
    await updateOutdated();
  }
}

async function onRun() {
  if (!state.openPath || state.activeRun) return;
  clearError();
  state.settingsTab.clearFieldErrors();
  const sessionGeneration = captureSessionGeneration();
  const generation = resultGeneration();
  let sourceHash;
  try {
    sourceHash = await saveAll();
  } catch (error) {
    if (isStaleSessionRequest(error)) return;
    showError(`Could not save: ${error.message}. The run was not started.`);
    return;
  }
  if (!sourceHash) return;
  if (!isCurrent(generation, sessionGeneration)) return;
  const values = state.settingsTab.getValues();
  try {
    const started = await workspaceApi.startRun({
      path: state.openPath,
      sourceHash,
      settings: buildRunSettings(values)
    });
    if (!isCurrent(generation, sessionGeneration)) return;
    setActiveRun({ id: started.id, label: state.openPath });
    pollActiveRun(started.id, generation, sessionGeneration);
  } catch (error) {
    if (!isCurrent(generation, sessionGeneration) || isStaleSessionRequest(error)) return;
    if (error instanceof WorkspaceApiError) {
      if (error.status === 422 && error.body?.diagnostics) {
        // A compile error stops the run and opens Code at the first error; earlier results stay.
        const editor = await ensureEditor();
        activateTab('code');
        editor.showDiagnostics(error.body.diagnostics);
        editor.revealFirstError();
        showError(`Compile failed; the run was not started. ${error.body.diagnostics.length} diagnostic(s) — the first error is shown in Code.`);
        return;
      }
      if (error.status === 400 && Array.isArray(error.body?.errors)) {
        state.settingsTab.setFieldErrors(error.body.errors);
        activateTab('settings');
        showError('The run was refused; the field errors are shown beside the fields.');
        return;
      }
      if (error.status === 409 && error.body?.error === 'source-changed') {
        showError('The source changed since it was read; the run was not started. Reload and run again.');
        return;
      }
    }
    showError(`The run was not started: ${error.message}`);
  }
}

function setActiveRun(active) {
  state.activeRun = active;
  const bar = $('run-active');
  const cancel = $('run-cancel');
  if (active) {
    bar.hidden = false;
    bar.textContent = `Running ${active.label} (${active.id})…`;
    cancel.hidden = false;
  } else {
    bar.hidden = true;
    bar.textContent = '';
    cancel.hidden = true;
    if (state.pollTimer) {
      clearTimeout(state.pollTimer);
      state.pollTimer = null;
    }
  }
  updateRunButtons();
}

function updateRunButtons() {
  const run = $('strategy-run');
  const shared = state.openPath.startsWith('shared/');
  const reason = !state.openPath && !state.openBuiltIn
    ? 'Open a strategy first.'
    : state.openBuiltIn
      ? 'Built-in strategies are read-only; clone to edit and run.'
      : shared
        ? 'Shared files are compiled with every strategy; select the strategy file to run.'
        : state.activeRun
          ? 'A run is active.'
          : '';
  run.disabled = Boolean(reason);
  run.title = reason;
}

async function pollActiveRun(runId, generation, sessionGeneration) {
  if (state.pollTimer) clearTimeout(state.pollTimer);
  const tick = async () => {
    if (!state.activeRun || state.activeRun.id !== runId) return;
    try {
      const view = await workspaceApi.getRun(runId);
      if (!isCurrent(generation, sessionGeneration)) return;
      const status = view?.status ?? '';
      if (TerminalStatuses.has(status)) {
        setActiveRun(null);
        await refreshTree();
        // Reload the runs of the open strategy and show the new run when it completed.
        if (state.openPath && state.settings?.id) {
          const runsResponse = await workspaceApi.listRuns(state.settings.id).catch(() => null);
          if (isCurrent(generation, sessionGeneration) && runsResponse) {
            state.runs = Array.isArray(runsResponse.runs) ? runsResponse.runs : [];
            renderRunSelect();
            if (status === 'completed') {
              await showRun(runId, { generation, sessionGeneration });
            } else {
              showError(`The run ended with status ${status}.`);
              updateBottomBar();
            }
          }
        }
        return;
      }
    } catch (error) {
      if (isStaleSessionRequest(error)) return;
    }
    state.pollTimer = setTimeout(tick, 1000);
  };
  state.pollTimer = setTimeout(tick, 1000);
}

async function onCancel() {
  if (!state.activeRun) return;
  const runId = state.activeRun.id;
  try {
    await workspaceApi.cancelRun(runId);
    showError('');
    clearError();
    $('run-active').textContent = `Cancelling ${runId}…`;
  } catch (error) {
    showError(`Could not cancel: ${error.message}`);
  }
}

// ---------------------------------------------------------------- tabs

function activateTab(name, { render = true } = {}) {
  if (!Tabs.includes(name)) return;
  if (state.tab === 'chart' && name !== 'chart') destroyCharts();
  state.tab = name;
  for (const tab of Tabs) {
    const selected = tab === name;
    $(`tab-${tab}`).setAttribute('aria-selected', String(selected));
    $(`panel-${tab}`).hidden = !selected;
  }
  setUrl();
  if (render) void renderActiveTab();
}

async function renderActiveTab() {
  if (state.tab === 'code') {
    if (state.openPath) await ensureEditor();
    return;
  }
  if (state.tab === 'chart') {
    await renderChartTab();
    return;
  }
  if (state.tab === 'results') {
    state.resultsTab?.activate(state.resultsTab.getActive());
  }
}

async function renderChartTab() {
  destroyCharts();
  const host = $('chart-root');
  clear(host);
  if (!state.resultId) {
    const note = document.createElement('p');
    note.className = 'workspace-distribution-note';
    note.textContent = state.shownRun
      ? 'The shown run has no result document, so there is no chart.'
      : 'No run shown. Run the strategy, or pick one of its earlier runs.';
    host.append(note);
    updateTradeNav();
    return;
  }
  const generation = resultGeneration();
  // The page owns the trade navigation above the chart, so the chart's own previous/next set is
  // not shown here (one set on this page).
  const controller = await mountCharts(host, { id: state.resultId, tradeNav: false });
  if (resultGeneration() !== generation || state.tab !== 'chart') {
    controller.destroy();
    return;
  }
  state.chartsController = controller;
  updateTradeNav();
}

function destroyCharts() {
  if (state.chartsController) {
    state.chartsController.destroy();
    state.chartsController = null;
  }
  clear($('chart-root'));
}

function updateTradeNav() {
  const current = selection.get();
  const count = current?.count ?? selection.list().length;
  const position = $('trade-position');
  position.textContent = current
    ? `Trade ${current.index + 1} of ${current.count}`
    : (count > 0 ? `0 of ${count} — select a trade` : 'no trades');
  const disabled = count === 0;
  for (const id of ['trade-first', 'trade-prev', 'trade-next', 'trade-last']) {
    $(id).disabled = disabled;
  }
}

// ---------------------------------------------------------------- bottom bar

function bottomItem(id, label, value, formatter) {
  const el = $(id);
  el.replaceChildren();
  const labelSpan = document.createElement('span');
  labelSpan.className = 'workspace-bottom-label';
  labelSpan.textContent = label;
  el.append(labelSpan);
  if (value === null || value === undefined) {
    const na = document.createElement('span');
    na.className = 'workspace-bottom-na';
    na.textContent = 'not available';
    el.append(na);
    return;
  }
  const valueSpan = document.createElement('span');
  valueSpan.textContent = formatter(value);
  el.append(valueSpan);
}

function updateBottomBar() {
  const run = state.shownRun;
  bottomItem('bottom-status', 'Status', run ? (run.status ?? 'unknown') : null, String);
  const doc = state.resultDoc;
  const scoreCard = doc?.scoreCard ?? null;
  const available = scoreCard && pick(scoreCard, 'availability', 'Availability') === 'available';
  const reason = scoreCard ? (pick(scoreCard, 'reason', 'Reason') || '') : 'no result document';
  const currency = pick(doc?.configuration ?? {}, 'accountCurrency', 'AccountCurrency') || 'USD';
  const scalar = (camel, pascal) => (available ? pick(scoreCard, camel, pascal) ?? null : null);
  const naReason = available ? '' : reason;
  const profit = scalar('netProfit', 'NetProfit');
  const profitPct = scalar('netProfitPercent', 'NetProfitPercent');
  bottomItem('bottom-profit', 'Net profit',
    profit === null ? null : { value: profit, pct: profitPct },
    ({ value, pct }) => `${metric(value, currency)}${pct === null ? '' : ` (${metric(pct, 'percent')})`}`);
  if (profit === null && naReason) $('bottom-profit').title = naReason;
  const drawdown = scalar('maximumDrawdown', 'MaximumDrawdown');
  const drawdownPct = scalar('maximumDrawdownPercent', 'MaximumDrawdownPercent');
  bottomItem('bottom-drawdown', 'Max drawdown',
    drawdown === null ? null : { value: drawdown, pct: drawdownPct },
    ({ value, pct }) => `${metric(value, currency)}${pct === null ? '' : ` (${metric(pct, 'percent')})`}`);
  if (drawdown === null && naReason) $('bottom-drawdown').title = naReason;
  bottomItem('bottom-sharpe', 'Sharpe', scalar('sharpeRatio', 'SharpeRatio'),
    (value) => metric(value, 'ratio'));
  bottomItem('bottom-trades', 'Trades', scalar('tradeCount', 'TradeCount'),
    (value) => String(value));
}

// ---------------------------------------------------------------- top bar actions

async function onClone() {
  clearError();
  if (state.openBuiltIn) {
    const info = state.builtInInfo;
    if (!info?.cloneable) {
      showError(info?.reason ?? 'This built-in cannot be cloned.');
      return;
    }
    const target = await askText('Clone built-in', 'New file path (the class name comes from the file name):', 'MyStrategy.cs');
    if (!target) return;
    try {
      const created = await workspaceApi.cloneStrategy({ path: target, builtIn: state.openBuiltIn });
      await refreshTree();
      await openStrategy(created.path);
    } catch (error) {
      showError(`Could not clone: ${error.message}`);
    }
    return;
  }
  if (!state.openPath) {
    showError('Open a strategy first.');
    return;
  }
  const target = await askText('Clone strategy', 'New file path (the class name comes from the file name):', state.openPath);
  if (!target || target === state.openPath) return;
  try {
    const created = await workspaceApi.cloneStrategy({ path: target, sourcePath: state.openPath });
    await refreshTree();
    await openStrategy(created.path);
  } catch (error) {
    showError(`Could not clone: ${error.message}`);
  }
}

async function onNew() {
  clearError();
  const target = await askText('New strategy', 'File path for the new strategy (the class name comes from the file name):', 'NewStrategy.cs');
  if (!target) return;
  try {
    const created = await workspaceApi.createStrategy(target);
    await refreshTree();
    await openStrategy(created.path);
  } catch (error) {
    showError(`Could not create: ${error.message}`);
  }
}

async function onRename() {
  if (!state.openPath) {
    showError('Open a workspace strategy first (built-ins are read-only).');
    return;
  }
  clearError();
  const target = await askText('Rename or move', 'New path:', state.openPath);
  if (!target || target === state.openPath) return;
  try {
    const editor = await ensureEditor();
    const hash = editor.sourceHashOf?.(state.openPath) ?? (await workspaceApi.getFile(state.openPath)).sourceHash;
    const moved = await workspaceApi.renameStrategy({ path: state.openPath, newPath: target, sourceHash: hash });
    await refreshTree();
    await openStrategy(moved.path);
  } catch (error) {
    showError(`Could not rename: ${error.message}`);
  }
}

async function onDelete() {
  if (!state.openPath) {
    showError('Open a workspace strategy first (built-ins are read-only).');
    return;
  }
  clearError();
  const ok = await askConfirm('Delete strategy', `Move ${state.openPath} to the trash? Past runs are kept and the strategy can be restored from the trash.`, 'Move to trash');
  if (!ok) return;
  try {
    const editor = await ensureEditor();
    const hash = editor.sourceHashOf?.(state.openPath) ?? (await workspaceApi.getFile(state.openPath)).sourceHash;
    await workspaceApi.deleteStrategy({ path: state.openPath, sourceHash: hash });
    state.unsaved.drop(state.openPath);
    await refreshTree();
    state.openPath = '';
    $('strategy-name').textContent = 'No strategy open';
    state.settingsTab.showNotice('No strategy open', 'Open a strategy from the tree, or create one with New.');
    showCodeNotice('No strategy open. Open a strategy from the tree, or create one with New.');
    state.resultsTab?.show('', null);
    updateBottomBar();
    renderRunSelect();
    updateOutdatedBadge();
    updateRunButtons();
    setUrl();
    rerenderTree();
  } catch (error) {
    showError(`Could not delete: ${error.message}`);
  }
}

async function onViewSource() {
  if (!state.shownRun) return;
  clearError();
  try {
    const source = state.runSource ?? await workspaceApi.getRunSource(state.shownRun.id);
    state.runSource = source;
    const body = $('source-dialog-body');
    body.textContent = '';
    if (!source) {
      body.textContent = 'This run recorded no source.';
    } else {
      for (const file of source.files ?? []) {
        const heading = document.createElement('div');
        heading.className = 'workspace-field-note';
        heading.textContent = `--- ${file.path} ---`;
        body.append(heading, document.createTextNode(`${file.text ?? ''}\n`));
      }
    }
    $('source-dialog').hidden = false;
  } catch (error) {
    showError(`Could not load the recorded source: ${error.message}`);
  }
}

async function onRestoreRun() {
  if (!state.shownRun) return;
  clearError();
  const target = await askText('Restore run source', 'New file path for the restored copy:', state.openPath || 'Restored.cs');
  if (!target) return;
  try {
    const created = await workspaceApi.restoreRun({ runId: state.shownRun.id, path: target });
    await refreshTree();
    await openStrategy(created.path);
    if (Array.isArray(created.differingShared) && created.differingShared.length > 0) {
      showError(`Restored ${created.path}. Shared files that now differ from the run: ${created.differingShared.join(', ')}.`);
    }
  } catch (error) {
    showError(`Could not restore the run source: ${error.message}`);
  }
}

// ---------------------------------------------------------------- boot

function wireEvents() {
  for (const tab of Tabs) {
    $(`tab-${tab}`).addEventListener('click', () => activateTab(tab));
    $(`tab-${tab}`).addEventListener('keydown', (event) => {
      const index = Tabs.indexOf(tab);
      let next = index;
      if (event.key === 'ArrowRight') next = (index + 1) % Tabs.length;
      else if (event.key === 'ArrowLeft') next = (index - 1 + Tabs.length) % Tabs.length;
      else return;
      event.preventDefault();
      $(`tab-${Tabs[next]}`).focus();
      activateTab(Tabs[next]);
    });
  }

  $('tree-filter').addEventListener('input', (event) => {
    state.filter = event.target.value;
    rerenderTree();
  });
  $('tree-toggle').addEventListener('click', () => setTreeDrawer(!treeDrawerOpen()));
  $('tree-backdrop').addEventListener('click', () => setTreeDrawer(false));
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && treeDrawerOpen()) setTreeDrawer(false);
  });
  $('tree-new').addEventListener('click', () => { void onNew(); });
  $('tree-clone').addEventListener('click', () => { void onClone(); });
  $('tree-rename').addEventListener('click', () => { void onRename(); });
  $('tree-delete').addEventListener('click', () => { void onDelete(); });
  $('strategy-save').addEventListener('click', () => { void onSave(); });
  $('strategy-clone').addEventListener('click', () => { void onClone(); });
  $('strategy-run').addEventListener('click', () => { void onRun(); });
  $('run-cancel').addEventListener('click', () => { void onCancel(); });
  $('run-view-source').addEventListener('click', () => { void onViewSource(); });
  $('run-restore').addEventListener('click', () => { void onRestoreRun(); });
  $('run-select').addEventListener('change', (event) => {
    const runId = event.target.value;
    if (runId) void showRun(runId);
  });
  $('source-dialog-close').addEventListener('click', () => { $('source-dialog').hidden = true; });

  $('trade-first').addEventListener('click', () => { selection.select(0); });
  $('trade-prev').addEventListener('click', () => selection.previous());
  $('trade-next').addEventListener('click', () => selection.next());
  $('trade-last').addEventListener('click', () => {
    const count = selection.list().length;
    if (count > 0) selection.select(count - 1);
  });
  selection.subscribe(() => updateTradeNav());

  window.addEventListener('popstate', () => {
    const url = readUrl();
    if (url.strategy && url.strategy !== state.openPath) void openStrategy(url.strategy, { runId: url.run });
    else if (url.builtIn && url.builtIn !== state.openBuiltIn) void openBuiltIn(url.builtIn);
    activateTab(url.tab, { render: false });
    if (url.sub) state.resultsTab?.activate(url.sub);
    void renderActiveTab();
  });

  // Login overlay.
  window.addEventListener('studio:auth-required', () => {
    $('login-message').textContent = 'This instance requires a credential. The credential is never stored in the browser.';
    $('login-overlay').hidden = false;
    $('login-credential').focus();
  });
  $('login-form').addEventListener('submit', async (event) => {
    event.preventDefault();
    const credential = $('login-credential').value;
    $('login-message').textContent = 'Signing in…';
    try {
      await login(credential);
      $('login-credential').value = '';
      $('login-overlay').hidden = true;
      if (state.openPath) await openStrategy(state.openPath);
      else await refreshTree();
    } catch (error) {
      $('login-credential').value = '';
      $('login-message').textContent = error.message;
    }
  });
  window.addEventListener('studio:authenticated', () => {
    $('login-overlay').hidden = true;
  });
}

async function boot() {
  elements.settingsTab = createSettingsTab($('panel-settings'), {
    onChange: () => {
      if (state.openPath) {
        state.unsaved.setSettings(state.openPath, state.settingsTab.getValues(), state.settingsTab.getSavedValues());
        rerenderTree();
        void updateOutdated();
      }
    }
  });
  state.settingsTab = elements.settingsTab;
  state.settingsTab.showNotice('No strategy open', 'Open a strategy from the tree, or create one with New.');

  const subtabButtons = new Map();
  const subpanels = new Map();
  for (const name of ['metrics', 'equity', 'positions', 'returns', 'bysymbol', 'distributions']) {
    subtabButtons.set(name, $(`subtab-${name}`));
    subpanels.set(name, $(`subpanel-${name}`));
  }
  state.resultsTab = createResultsTab(
    { panel: $('panel-results'), subtabButtons, subpanels },
    {
      isCurrent: () => true,
      onOpenChart: () => activateTab('chart'),
      onFilterPositions: (symbol) => {
        activateTab('results');
        state.resultsTab.filterPositions(symbol);
        setUrl();
      },
      onSubtabChange: () => setUrl()
    }
  );

  wireEvents();
  updateRunButtons();
  updateTradeNav();
  updateBottomBar();

  const url = readUrl();
  state.tab = url.tab;
  await refreshTree();
  // Reflect a run that is active (started here or elsewhere) so Cancel is available.
  try {
    const runs = await workspaceApi.listAllRuns();
    const active = (Array.isArray(runs) ? runs : []).find((run) => !TerminalStatuses.has(run.status));
    if (active) setActiveRun({ id: active.id, label: active.strategy ?? active.id });
  } catch (error) {
    if (!isStaleSessionRequest(error)) showError(`Could not list runs: ${error.message}`);
  }
  if (url.strategy) {
    await openStrategy(url.strategy, { runId: url.run });
  } else if (url.builtIn) {
    await openBuiltIn(url.builtIn);
  } else {
    showCodeNotice('No strategy open. Open a strategy from the tree, or create one with New.');
    activateTab(url.tab, { render: false });
    setUrl();
  }
  if (url.sub) state.resultsTab.activate(url.sub);
}

void boot();
