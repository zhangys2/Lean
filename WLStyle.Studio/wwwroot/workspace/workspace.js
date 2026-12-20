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
import { beginResultLoad, currentResultId, isCurrentResult, resultGeneration } from '../js/result-generation.js';
import { selection } from '../js/selection.js';
import { forgetTrades, retainTrades } from '../js/trade-data.js';
import { forgetCharts, retainCharts } from '../js/chart-data.js';
import { forgetCurve, retainCurve } from '../js/api.js';
import { mountCharts } from '../js/sections/chart.js';
import { mountEditor } from '../editor/editor.js';
import { metric, pick } from '../js/format.js';
import { clear } from '../js/ui.js';
import { workspaceApi, WorkspaceApiError } from './api.js';
import { askConfirm, askText, trapDialogKeys } from './ask.js';
import { loadTree, renderTree, renderTrash } from './tree.js';
import { createSettingsTab } from './settings-tab.js';
import { createResultsTab } from './results-tab.js';
import { compareCode, compareSettings } from '../js/outdated.js';
import { createUnsavedStore, deepEqual } from '../js/unsaved.js';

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
  loading: false,        // a strategy open is in flight: the form and Save/Run are disabled
  openReady: false,      // the open completed: settings and code are loaded and usable
  pendingDelete: '',     // a delete POST in flight for this path: the target is protected
  pendingRename: null,   // { from, to } while a rename POST is in flight
  saving: null,          // { path, promise } for same-path reopens
  settings: null,        // { id, revision, settings }
  settingsProblem: '',   // a corrupt settings file: the form stays visible but disabled
  parameters: null,      // parameters endpoint response
  runs: [],
  shownRun: null,        // the run row shown (from /api/workspace/runs)
  runSource: null,       // recorded source of the shown run
  sourceState: null,     // current scoped hashes
  resultDoc: null,
  resultId: '',
  resultNote: '',        // why the figures are unavailable ('loading…', a load error, …)
  activeRun: null,       // { id, label } while a run is active
  actionPending: false,  // a save or run click is in flight: Run and Save are disabled
  editor: null,
  editorPromise: null,
  chartsController: null,
  pollTimer: null,
  unsaved: createUnsavedStore(),
  settingsTab: null,
  resultsTab: null
};

const elements = {};
// Every strategy open (and the delete that clears the open strategy) takes the next sequence
// number; an async action checks after every await that its open is still the current one, so a
// late answer never paints or saves into a strategy the reader has since left. This token is
// independent of the result generation, which showRun and the run poll bump on their own.
let openSequence = 0;
// Every setActiveRun call (a run became active or ended) takes the next number, so a run-list
// answer that was already in flight when the active run changed can be recognized as stale.
let activeRunSequence = 0;
let runSelectionSequence = 0;
let treeSequence = 0;
// Cleanup invalidates every pending chart mount, including mounts whose DOM was already cleared.
let chartMountSequence = 0;

function beginOpen() {
  openSequence += 1;
  return openSequence;
}

function isOpenCurrent(sequence, sessionGeneration) {
  return sequence === openSequence && isSessionCurrent(sessionGeneration);
}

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
  const sequence = ++treeSequence;
  const current = () => sequence === treeSequence && isSessionCurrent(sessionGeneration);
  try {
    const { listing, trash } = await loadTree();
    if (!current()) return;
    state.listing = listing;
    state.trash = trash?.entries ?? [];
    rerenderTree();
    const status = $('tree-status');
    if (status) status.textContent = '';
  } catch (error) {
    if (!current() || isStaleSessionRequest(error)) return;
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
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  try {
    const restored = await workspaceApi.restoreTrash({ id: entry.id });
    if (!isOpenCurrent(sequence, sessionGeneration)) return;
    await refreshTree();
    if (!isOpenCurrent(sequence, sessionGeneration)) return;
    await openStrategy(restored.path);
  } catch (error) {
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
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
        scheduleOutdated();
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
  // A delete or rename in flight protects its target: opening it now could create new edits
  // that the completing operation would then drop, or models the move would overwrite.
  if (path === state.pendingDelete) {
    showError(`${path} is being deleted; wait for the delete to finish before opening it.`);
    return;
  }
  if (state.pendingRename && (path === state.pendingRename.from || path === state.pendingRename.to)) {
    showError(`A rename is in flight; wait for it to finish before opening ${path}.`);
    return;
  }
  setTreeDrawer(false);
  const sessionGeneration = captureSessionGeneration();
  const sequence = beginOpen();
  // Invalidate every result read of the previous strategy; this open's own flow is tracked by the
  // sequence token above (showRun bumps the result generation on its own).
  beginResultLoad(`strategy:${path}`);
  const stillHere = () => isOpenCurrent(sequence, sessionGeneration) && state.openPath === path;
  state.openPath = path;
  state.openBuiltIn = '';
  state.builtInInfo = null;
  state.loading = true;
  state.openReady = false;
  state.settings = null;
  state.settingsProblem = '';
  state.parameters = null;
  state.runs = [];
  state.shownRun = null;
  state.runSource = null;
  state.sourceState = null;
  state.resultDoc = null;
  state.resultId = '';
  state.resultNote = '';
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
  showCodeNotice(`Loading ${path}…`);
  // While the strategy loads, its form and Save/Run are disabled (B3).
  state.settingsTab.setEnabled(false);
  updateRunButtons();
  rerenderTree();
  setUrl();

  try {
    // Reopen against the saved revision even when the file PUT precedes the settings PUT.
    if (state.saving?.path === path) {
      await state.saving.promise;
      if (!stillHere()) return;
    }
    const [file, settingsResult, parameters, editor] = await Promise.all([
      workspaceApi.getFile(path),
      workspaceApi.getSettings(path).catch((error) => {
        if (error instanceof WorkspaceApiError && error.status === 422) return { corrupt: error };
        throw error;
      }),
      workspaceApi.getParameters(path),
      ensureEditor()
    ]);
    if (!stillHere()) return;
    const corrupt = settingsResult && settingsResult.corrupt instanceof WorkspaceApiError
      ? settingsResult.corrupt : null;
    const settings = corrupt ? null : settingsResult;
    state.settings = settings;
    state.parameters = parameters;

    editor.show(file);
    hideCodeNotice();
    const stored = state.unsaved.codeText(path, path);
    if (typeof stored === 'string' && stored !== editor.getText(path)) {
      editor.editor.getModel()?.setValue(stored);
    }

    if (corrupt) {
      // A corrupt settings file never blocks the open: the problem is shown and the form stays
      // visible but disabled. Without a readable id, historical runs are not guessed by path.
      state.settingsProblem = `The settings file of ${path} is corrupt (${corrupt.message}); `
        + 'the settings form is disabled and past runs are not reachable until the settings file is readable. '
        + 'Fix or remove .studio/strategies/' + path + '.json to edit settings again.';
      state.settingsTab.showSettingsProblem(state.settingsProblem, parameters);
      showError(state.settingsProblem);
    } else {
      state.settingsTab.load(settings, parameters);
      // Unsaved settings survive switching: a stored draft goes back into the form, still marked
      // unsaved, with the server's saved values and revision as the baseline (B1).
      const draft = state.unsaved.settings(path);
      if (draft && !deepEqual(draft.values, state.settingsTab.getSavedValues())) {
        state.settingsTab.restoreDraft(draft.values);
        state.unsaved.setSettings(path, state.settingsTab.getValues(), state.settingsTab.getSavedValues());
      } else if (draft) {
        state.unsaved.clearSettings(path);
      }
      state.settingsTab.setEnabled(true);
    }
    state.loading = false;
    state.openReady = true;
    updateRunButtons();

    // Runs belong to a stable strategy id. A path fallback could attach an old strategy's runs
    // to a new file that reuses the path, so an unreadable id means no historical runs are shown.
    const runsResponse = settings?.id
      ? await workspaceApi.listRuns(settings.id).catch(() => null)
      : null;
    if (!stillHere()) return;
    if (runsResponse) {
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
      await showRun(shown.id, { sequence, sessionGeneration });
      if (!stillHere()) return;
    } else {
      updateBottomBar();
      updateOutdatedBadge();
    }
    if (state.tab === 'code') await ensureEditor();
    if (!stillHere()) return;
    activateTab(state.tab, { render: false });
    if (state.tab === 'results' || state.tab === 'chart') await renderActiveTab();
    if (!stillHere()) return;
    rerenderTree();
  } catch (error) {
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
    state.loading = false;
    if (!state.openReady) {
      // The open failed before the strategy became usable. Nothing of a previous strategy may
      // stay editable or saveable against it: the form is blanked behind the notice (showNotice
      // clears the values), the editor is hidden until a strategy opens, and Save/Run stay off.
      state.settingsTab.showNotice(path, `Could not open: ${error.message}`);
      showCodeNotice(`Could not open ${path}: ${error.message}`);
    }
    updateRunButtons();
    showError(`Could not open ${path}: ${error.message}`);
  }
}

async function openBuiltIn(typeName) {
  clearError();
  setTreeDrawer(false);
  const sessionGeneration = captureSessionGeneration();
  const sequence = beginOpen();
  beginResultLoad(`builtIn:${typeName}`);
  const stillHere = () => isOpenCurrent(sequence, sessionGeneration) && state.openBuiltIn === typeName;
  state.openPath = '';
  state.openBuiltIn = typeName;
  state.loading = true;
  state.openReady = false;
  state.settings = null;
  state.settingsProblem = '';
  state.parameters = null;
  state.runs = [];
  state.shownRun = null;
  state.runSource = null;
  state.resultDoc = null;
  state.resultId = '';
  state.resultNote = '';
  selection.clear();
  selection.setTrades([]);
  destroyCharts();
  state.resultsTab?.show('', null);
  updateBottomBar();
  renderRunSelect();
  updateOutdatedBadge();
  rerenderTree();
  setUrl();
  state.settingsTab.setEnabled(false);
  updateRunButtons();
  try {
    if (!state.listing) await refreshTree();
    if (!stillHere()) return;
    const info = (state.listing?.builtIns ?? []).find((entry) => entry.typeName === typeName) ?? null;
    state.builtInInfo = info;
    $('strategy-name').textContent = info?.displayName ?? typeName;
    const reason = info?.cloneable
      ? 'Built-in strategies are read-only. Clone this strategy to edit and run it.'
      : `Built-in strategies are read-only. ${info?.reason ?? 'This built-in cannot be cloned.'}`;
    state.settingsTab.showNotice(`${info?.displayName ?? typeName} (read-only built-in)`, reason);
    showCodeNotice(reason);
    state.resultsTab?.show('', null);
    state.loading = false;
    updateRunButtons();
    activateTab(state.tab, { render: false });
    await renderActiveTab();
  } catch (error) {
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
    state.loading = false;
    updateRunButtons();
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
  none.textContent = state.settingsProblem
    ? 'runs unavailable (settings unreadable)'
    : runs.length === 0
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
  const sequence = context.sequence ?? openSequence;
  // The caller's read must still belong to the strategy and session on screen: an answer that
  // started under an earlier one must not paint into the current one.
  if (context.sequence !== undefined && !isOpenCurrent(context.sequence, sessionGeneration)) return;
  // Showing a run is a result load of its own. The result sections compare the generation
  // module's current result id with the run's result id, so the load is marked with that id;
  // the strategy open marked `strategy:<path>`, which no run result id ever equals.
  const generation = beginResultLoad(run.resultId ?? '');
  const stillHere = () => isOpenCurrent(sequence, sessionGeneration) && isCurrent(generation, sessionGeneration);
  state.shownRun = run;
  state.runSource = null;
  state.resultDoc = null;
  state.resultId = '';
  // Choosing a run clears the old numbers at once: the panels and the bottom bar are cleared
  // before any await, so a slow or failed load never leaves the previous run's figures under
  // the new run's name (B6).
  state.resultNote = 'loading the run…';
  selection.clear();
  selection.setTrades([]);
  retainTrades(run.resultId ?? '');
  retainCharts(run.resultId ?? '');
  retainCurve(run.resultId ?? '');
  destroyCharts();
  state.resultsTab?.show('', null);
  updateBottomBar();
  renderRunSelect();
  setUrl();

  try {
    const path = state.openPath;
    const [source, sourceState, doc] = await Promise.all([
      workspaceApi.getRunSource(run.id).catch((error) => {
        if (error instanceof WorkspaceApiError && error.status === 404) return null;
        throw error;
      }),
      path ? workspaceApi.getSourceState(path).catch(() => null) : Promise.resolve(null),
      run.resultId ? workspaceApi.getResult(run.resultId).catch(() => null) : Promise.resolve(null)
    ]);
    if (!stillHere()) return;
    state.runSource = source;
    state.sourceState = sourceState;
    state.resultDoc = doc;
    state.resultId = run.resultId && doc ? run.resultId : '';
    state.resultNote = doc ? '' : `the result document of run ${run.id} could not be loaded`;
    state.resultsTab?.show(state.resultId, state.resultDoc);
    if (state.tab === 'results' || state.tab === 'chart') await renderActiveTab();
    if (!stillHere()) return;
    updateBottomBar();
    await updateOutdated();
  } catch (error) {
    if (!stillHere() || isStaleSessionRequest(error)) return;
    // A failed load leaves "not available" with the reason, never the previous run's numbers.
    state.resultNote = `the run could not be loaded: ${error.message}`;
    updateBottomBar();
    showError(`Could not load the run: ${error.message}`);
  }
}

async function updateOutdated() {
  const badge = $('outdated-badge');
  // Capture what the comparison is about at the start; after every await only these captured
  // values are used, never a re-read state.openPath (B2).
  const path = state.openPath;
  const shownRun = state.shownRun;
  if (!path || !shownRun) {
    badge.hidden = true;
    badge.textContent = '';
    badge.title = '';
    return;
  }
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  const generation = resultGeneration();
  const stillHere = () => isOpenCurrent(sequence, sessionGeneration)
    && isCurrent(generation, sessionGeneration)
    && state.openPath === path
    && state.shownRun?.id === shownRun.id;
  try {
    // Refresh the current scoped hashes (the file may have been saved since the run loaded).
    const sourceState = await workspaceApi.getSourceState(path).catch(() => state.sourceState);
    if (!stillHere()) return;
    state.sourceState = sourceState;
    const runSource = state.runSource ?? await workspaceApi.getRunSource(shownRun.id).catch(() => null);
    if (!stillHere()) return;
    state.runSource = runSource;

    const code = compareCode(
      runSource ? { workspacePath: runSource.workspacePath, files: runSource.files } : null,
      state.sourceState ? { path: state.sourceState.path, files: state.sourceState.files } : null,
      dirtyCodeMap()
    );
    const settings = compareSettings(shownRun.settings ?? null, state.settingsTab?.getValues() ?? null);
    if (!stillHere()) return;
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
    if (!stillHere() || isStaleSessionRequest(error)) return;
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

// The Outdated check issues a request, so typing must not fire one per keystroke: edits
// schedule it with a debounce (C9); saves, runs and opens still await it directly.
let outdatedTimer = null;

function scheduleOutdated() {
  if (outdatedTimer) clearTimeout(outdatedTimer);
  outdatedTimer = setTimeout(() => {
    outdatedTimer = null;
    void updateOutdated();
  }, 400);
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

/**
 * Captures everything a save or a run uses, once, at the click: the path, the code text of every
 * dirty file of the compile set, the settings values and the revision. The form values are read
 * synchronously, before any await; after this only the captured values are used, so a switch or
 * typing while the requests are in flight can never change what is saved or started (B1/B2).
 * Returns null when the open strategy changed while the editor was mounting.
 */
async function captureSaveIntention(path, sequence, sessionGeneration) {
  const values = state.settingsTab.getValues();
  // The run omits a capability-disabled setting (C1); the settings save keeps the full values,
  // so a saved value is never silently erased.
  const runValues = state.settingsTab.getValues({ includeDisabled: false });
  const revision = state.settings?.revision ?? '';
  const editor = await ensureEditor();
  if (!isOpenCurrent(sequence, sessionGeneration) || state.openPath !== path) return null;
  // A run compiles the selected file plus shared/**, so every dirty file of that set is saved
  // first: the run must compile exactly the code that was captured, not a stale shared file.
  const scope = scopeOf(path, state.listing);
  const dirty = editor.dirtyPaths().filter((filePath) => scope.has(filePath));
  return {
    path,
    editor,
    sequence,
    codeTexts: new Map(dirty.map((filePath) => [filePath, editor.getText(filePath) ?? ''])),
    sourceHash: editor.sourceHashOf?.(path) ?? null,
    values,
    runValues,
    revision
  };
}

/**
 * Saves the captured code texts and settings of one click and returns the source hash to run, or
 * null when stopped. Only the captured values are used after the awaits: the save belongs to the
 * click, not to whatever strategy is open when an answer arrives, so a switch mid-save can never
 * write one strategy's values into another's file (B2). Text typed while a save is in flight
 * stays in the editor and the form, marked unsaved against the sent baseline.
 */
async function saveAll(captured, sessionGeneration) {
  const promise = saveCaptured(captured, sessionGeneration);
  state.saving = { path: captured.path, promise };
  try {
    return await promise;
  } finally {
    state.saving = null;
  }
}

async function saveCaptured(captured, sessionGeneration) {
  const { path, editor, codeTexts, revision, values } = captured;
  let sourceHash = captured.sourceHash;
  for (const [filePath, text] of codeTexts) {
    const result = await editor.saveFile(filePath, text);
    if (!isSessionCurrent(sessionGeneration)) return null;
    if (!result.ok) {
      if (result.conflict) {
        showError(`Save conflict in ${filePath}: the file changed on the server. Your edits are kept; reload before saving again. The run was not started.`);
      } else {
        showError(`Save failed in ${filePath}: ${result.message ?? 'unknown error'}. The run was not started.`);
      }
      return null;
    }
    // The sent text is the new baseline; text typed meanwhile keeps the model dirty and marked.
    if (!editor.isDirty(filePath)) state.unsaved.clearCode(filePath, filePath);
    if (filePath === path) sourceHash = result.sourceHash;
  }
  if (!sourceHash) {
    const file = await workspaceApi.getFile(path);
    if (!isSessionCurrent(sessionGeneration)) return null;
    sourceHash = file.sourceHash;
  }
  let saved;
  try {
    saved = await workspaceApi.putSettings(path, revision, values);
  } catch (error) {
    if (!isSessionCurrent(sessionGeneration) || isStaleSessionRequest(error)) return null;
    if (error instanceof WorkspaceApiError && error.status === 409) {
      showError(`Settings conflict in ${path}: ${error.message}. The run was not started; reload the settings before saving again.`);
      if (isOpenCurrent(captured.sequence, sessionGeneration) && state.openPath === path) {
        state.settingsTab.setSavedNote('Settings changed on the server; reload before saving.');
      }
    } else {
      showError(`Could not save settings of ${path}: ${error.message}. The run was not started.`);
    }
    return null;
  }
  if (!isSessionCurrent(sessionGeneration)) return null;
  if (state.openPath === path && state.openReady) {
    state.settings = saved;
    state.settingsTab.markSaved({ values, revision: saved?.revision ?? revision });
  } else {
    // Another strategy is open (or this one is still loading): the form is not touched. The
    // captured path's baseline moves to the sent values; a draft typed meanwhile stays marked
    // against them.
    const draft = state.unsaved.settings(path);
    state.unsaved.setSettings(path, draft ? draft.values : values, values);
  }
  return sourceHash;
}

async function onSave() {
  const path = state.openPath;
  if (!state.openReady || state.actionPending || pathPending(path)) return;
  clearError();
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  // Save and Run are disabled from the click until the answer: no double save, no double run.
  state.actionPending = true;
  updateRunButtons();
  try {
    const captured = await captureSaveIntention(path, sequence, sessionGeneration);
    if (!captured) return;
    const hash = await saveAll(captured, sessionGeneration);
    if (!hash) return;
    if (!isOpenCurrent(sequence, sessionGeneration) || state.openPath !== path) return;
    rerenderTree();
    await updateOutdated();
  } catch (error) {
    if (!isSessionCurrent(sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not save ${path}: ${error.message}.`);
  } finally {
    state.actionPending = false;
    updateRunButtons();
  }
}

async function onRun() {
  const path = state.openPath;
  if (!state.openReady || state.activeRun || state.actionPending || pathPending(path)) return;
  clearError();
  state.settingsTab.clearFieldErrors();
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  const stillHere = () => isOpenCurrent(sequence, sessionGeneration) && state.openPath === path;
  // Run and Save are disabled from the click until the start answer: no double run (B1).
  state.actionPending = true;
  updateRunButtons();
  try {
    const captured = await captureSaveIntention(path, sequence, sessionGeneration);
    if (!captured) return;
    const sourceHash = await saveAll(captured, sessionGeneration);
    if (!sourceHash) return;
    let started;
    try {
      started = await workspaceApi.startRun({
        path,
        sourceHash,
        settings: buildRunSettings(captured.runValues)
      });
    } catch (error) {
      if (!isSessionCurrent(sessionGeneration) || isStaleSessionRequest(error)) return;
      // A start that fails after a switch says which strategy it was; only the painting (the
      // form, the Code tab) depends on what is open by then.
      if (error instanceof WorkspaceApiError) {
        if (error.status === 422 && error.body?.diagnostics) {
          // A compile error stops the run and opens Code at the first error; earlier results stay.
          if (stillHere()) {
            const editor = await ensureEditor();
            if (stillHere()) {
              activateTab('code');
              editor.showDiagnostics(error.body.diagnostics);
              editor.revealFirstError();
            }
          }
          showError(`Compile failed for ${path}; the run was not started. ${error.body.diagnostics.length} diagnostic(s)${stillHere() ? ' — the first error is shown in Code' : ''}.`);
          return;
        }
        if (error.status === 400 && Array.isArray(error.body?.errors)) {
          if (stillHere()) {
            state.settingsTab.setFieldErrors(error.body.errors);
            activateTab('settings');
          }
          showError(`The run of ${path} was refused; ${stillHere() ? 'the field errors are shown beside the fields.' : 'the strategy is no longer open.'}`);
          return;
        }
        if (error.status === 409 && error.body?.error === 'source-changed') {
          showError(`The source of ${path} changed since it was read; the run was not started. Reload and run again.`);
          return;
        }
      }
      showError(`The run of ${path} was not started: ${error.message}`);
      return;
    }
    // The run exists server-side now: set the active run and start polling whatever strategy is
    // open by then — a start made just before a switch is never forgotten (B1).
    setActiveRun({ id: started.id, label: path });
    pollActiveRun(started.id);
  } catch (error) {
    if (!isSessionCurrent(sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not save ${path}: ${error.message}. The run was not started.`);
  } finally {
    state.actionPending = false;
    updateRunButtons();
  }
}

function setActiveRun(active) {
  activeRunSequence += 1;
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

function pathPending(path) {
  return Boolean(path && (path === state.pendingDelete || path === state.pendingRename?.from || path === state.pendingRename?.to));
}

function updateRunButtons() {
  const run = $('strategy-run');
  const fileBusy = Boolean(state.pendingRename || state.pendingDelete);
  const busy = fileBusy || state.actionPending;
  $('tree-rename').disabled = $('tree-delete').disabled = !state.openReady || busy;
  $('tree-new').disabled = $('tree-clone').disabled = $('strategy-clone').disabled = fileBusy;
  const save = $('strategy-save');
  save.disabled = !state.openReady || state.actionPending || pathPending(state.openPath);
  let reason = '';
  if (state.loading) reason = 'The strategy is still loading.';
  else if (state.openBuiltIn) reason = 'Built-in strategies are read-only; clone to edit and run.';
  else if (!state.openReady) reason = 'Open a strategy first.';
  else if (save.disabled) reason = 'A file operation is still in flight.';
  else if (state.openPath.startsWith('shared/')) reason = 'Shared files are compiled with every strategy; select the strategy file to run.';
  else if (state.activeRun) reason = 'A run is active.';
  run.disabled = Boolean(reason);
  run.title = reason;
}

/**
 * Polls the active run until it ends. The poll is tracked independently of the open strategy and
 * the shown run: switching strategy or run does not stop it, a reload starts it again (boot calls
 * it for a run it finds active), and every ending — completed, failed, cancelled, unknown (404)
 * or unreachable — leaves Run enabled again (B5).
 */
async function pollActiveRun(runId) {
  if (state.pollTimer) clearTimeout(state.pollTimer);
  const sessionGeneration = captureSessionGeneration();
  // What was on screen when the poll started: the run's result is shown only when its strategy
  // is still open and the reader has not picked another run since.
  const selectionAtStart = runSelectionSequence;
  let failures = 0;
  const tick = async () => {
    if (!state.activeRun || state.activeRun.id !== runId) return;
    if (!isSessionCurrent(sessionGeneration)) {
      setActiveRun(null);
      return;
    }
    try {
      const view = await workspaceApi.getRun(runId);
      if (!state.activeRun || state.activeRun.id !== runId) return;
      if (!isSessionCurrent(sessionGeneration)) {
        setActiveRun(null);
        return;
      }
      failures = 0;
      const status = view?.status ?? '';
      if (!TerminalStatuses.has(status)) {
        state.pollTimer = setTimeout(tick, 1000);
        return;
      }
      // The run ended: Run is enabled again whatever the reader is looking at.
      setActiveRun(null);
      await refreshTree();
      // The run's strategy path: listed by the run's strategy id (a rename keeps it findable).
      let runPath = null;
      let runs = null;
      if (view?.strategyId) {
        runs = await workspaceApi.listRuns(view.strategyId).catch(() => null);
        const row = Array.isArray(runs?.runs) ? runs.runs.find((entry) => entry.id === runId) : null;
        runPath = row?.workspacePath ?? null;
      }
      if (!isSessionCurrent(sessionGeneration)) return;
      // Only the stable strategy id proves ownership. Neither a recorded path nor a corrupt
      // settings file's path fallback may paint a result into a different strategy.
      const stillOpen = state.openReady && Boolean(view?.strategyId)
        && view.strategyId === state.settings?.id;
      if (stillOpen && runs) {
        state.runs = Array.isArray(runs.runs) ? runs.runs : [];
        renderRunSelect();
        if (status === 'completed' && selectionAtStart === runSelectionSequence) {
          await showRun(runId);
          return;
        }
      }
      // Otherwise just say it finished; nothing of it paints into what is on screen now.
      showError(`Run ${runId}${runPath ? ` (${runPath})` : ''} finished with status ${status}.`);
      updateBottomBar();
      return;
    } catch (error) {
      if (isStaleSessionRequest(error)) {
        setActiveRun(null);
        return;
      }
      if (error instanceof WorkspaceApiError && error.status === 404) {
        // An unknown run ends the active state.
        setActiveRun(null);
        showError(`Run ${runId} is unknown to the server (404); the active run state was cleared.`);
        return;
      }
      // Repeated poll failures say so and keep retrying.
      failures += 1;
      if (failures >= 3) {
        showError(`Could not read the status of run ${runId} (${failures} attempts so far); retrying.`);
      }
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
    if (state.activeRun?.id !== runId) return;
    clearError();
    $('run-active').textContent = `Cancelling ${runId}…`;
  } catch (error) {
    if (state.activeRun?.id === runId) showError(`Could not cancel: ${error.message}`);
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

/**
 * The Chart tab's own "nothing was captured" message, built from the shown run's chartCapture
 * projection: it names the symbols left out and why, and never sends the reader to another page.
 */
function chartCaptureMessage(listReason) {
  const capture = state.shownRun?.chartCapture ?? null;
  const parts = [];
  if (capture?.offReason) parts.push(String(capture.offReason));
  const leftOut = Array.isArray(capture?.leftOut) ? capture.leftOut : [];
  if (leftOut.length > 0) {
    parts.push('left out: '
      + leftOut.map((entry) => `${entry.symbol} (${entry.reason})`).join('; '));
  }
  const detail = parts.length > 0 ? parts.join('; ') : (listReason || 'no chart data was recorded');
  return `Chart data was not captured for this run: ${detail}.`;
}

/** Names the symbols left out of the capture next to a chart that did capture the others. */
function renderCaptureNote(host) {
  const capture = state.shownRun?.chartCapture ?? null;
  const leftOut = Array.isArray(capture?.leftOut) ? capture.leftOut : [];
  if (capture?.enabled !== true || leftOut.length === 0) return;
  const note = document.createElement('p');
  note.className = 'workspace-distribution-note';
  note.textContent = 'No chart was captured for: '
    + leftOut.map((entry) => `${entry.symbol} (${entry.reason})`).join('; ') + '.';
  host.append(note);
}

async function renderChartTab() {
  destroyCharts();
  const mountSequence = chartMountSequence;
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
  // not shown here (one set on this page); the not-captured message is this page's own (C2).
  const controller = await mountCharts(host, {
    id: state.resultId,
    tradeNav: false,
    notCapturedText: chartCaptureMessage
  });
  if (mountSequence !== chartMountSequence || resultGeneration() !== generation || state.tab !== 'chart') {
    controller.destroy();
    return;
  }
  state.chartsController = controller;
  renderCaptureNote(host);
  updateTradeNav();
}

function destroyCharts() {
  chartMountSequence += 1;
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

function bottomItem(id, label, value, formatter, naReason = '') {
  const el = $(id);
  el.replaceChildren();
  const labelSpan = document.createElement('span');
  labelSpan.className = 'workspace-bottom-label';
  labelSpan.textContent = label;
  el.append(labelSpan);
  if (value === null || value === undefined) {
    // "not available" carries its reason as text that also works on a phone (no hover), for
    // every figure (C4) — never a 0 or a guess.
    const na = document.createElement('span');
    na.className = 'workspace-bottom-na';
    na.textContent = 'not available';
    el.append(na);
    const reason = naReason || 'not recorded in this result';
    const reasonSpan = document.createElement('span');
    reasonSpan.className = 'workspace-bottom-na-reason';
    reasonSpan.textContent = ` (${reason})`;
    reasonSpan.title = reason;
    el.append(reasonSpan);
    return;
  }
  const valueSpan = document.createElement('span');
  valueSpan.textContent = formatter(value);
  el.append(valueSpan);
}

/**
 * The same run's Lean "Sharpe Ratio" from the Lean statistics section, or null when it is not
 * available: the section must be available, the entry must exist and the value must be finite.
 * The parsed value wins; when the importer left it unparsed (it only parses % and $ values, so
 * a plain ratio like "-44.943" arrives unparsed), a plain numeric raw text is read. Anything
 * else — missing, unparseable, a formatted string — is null, never a guessed zero, and a
 * percent or currency value is never read as the ratio.
 */
function leanSharpeRatio(doc) {
  const lean = doc?.leanStatistics ?? doc?.LeanStatistics ?? null;
  if (!lean || pick(lean, 'availability', 'Availability') !== 'available') return null;
  const values = pick(lean, 'values', 'Values');
  const entry = values && typeof values === 'object' ? values['Sharpe Ratio'] ?? null : null;
  if (!entry) return null;
  const unit = pick(entry, 'unit', 'Unit');
  if (unit && unit !== 'ratio') return null;
  const parsed = pick(entry, 'parsedValue', 'ParsedValue');
  if (typeof parsed === 'number' && Number.isFinite(parsed)) return parsed;
  const raw = pick(entry, 'rawValue', 'RawValue');
  const text = typeof raw === 'number' ? String(raw) : (typeof raw === 'string' ? raw.trim() : '');
  if (!/^[+-]?(\d+(\.\d+)?|\.\d+)([eE][+-]?\d+)?$/.test(text)) return null;
  const value = Number(text);
  return Number.isFinite(value) ? value : null;
}

/**
 * The reason no Sharpe is shown when neither the ScoreCard nor the Lean statistics recorded a
 * finite ratio: the load note, the scorecard's own reason, that the Lean statistics are
 * unavailable, or that neither calculator recorded one — never a 0 or a guess.
 */
function sharpeNaReason() {
  const doc = state.resultDoc;
  if (state.resultNote) return state.resultNote;
  const scoreReason = doc?.scoreCard ? pick(doc.scoreCard, 'reason', 'Reason') || '' : '';
  if (scoreReason) return scoreReason;
  const lean = doc?.leanStatistics ?? doc?.LeanStatistics ?? null;
  if (lean && pick(lean, 'availability', 'Availability') !== 'available') {
    return 'the Lean statistics of this run are unavailable';
  }
  return 'not recorded by the ScoreCard or the Lean statistics of this run';
}

function updateBottomBar() {
  const run = state.shownRun;
  bottomItem('bottom-status', 'Status', run ? (run.status ?? 'unknown') : null, String,
    run ? '' : (state.resultNote || 'no run shown'));
  const doc = state.resultDoc;
  const scoreCard = doc?.scoreCard ?? null;
  const available = scoreCard && pick(scoreCard, 'availability', 'Availability') === 'available';
  const scoreReason = scoreCard ? (pick(scoreCard, 'reason', 'Reason') || '') : '';
  const currency = pick(doc?.configuration ?? {}, 'accountCurrency', 'AccountCurrency') || 'USD';
  const scalar = (camel, pascal) => (available ? pick(scoreCard, camel, pascal) ?? null : null);
  // The reason a figure is unavailable: the load note (loading, a load error), the scorecard's
  // own reason, or that the field is not recorded — never a guessed zero.
  const naReason = () => state.resultNote || scoreReason || 'not recorded in this result';
  const profit = scalar('netProfit', 'NetProfit');
  const profitPct = scalar('netProfitPercent', 'NetProfitPercent');
  bottomItem('bottom-profit', 'Net profit',
    profit === null ? null : { value: profit, pct: profitPct },
    ({ value, pct }) => `${metric(value, currency)}${pct === null ? '' : ` (${metric(pct, 'percent')})`}`,
    profit === null ? naReason() : '');
  const drawdown = scalar('maximumDrawdown', 'MaximumDrawdown');
  const drawdownPct = scalar('maximumDrawdownPercent', 'MaximumDrawdownPercent');
  bottomItem('bottom-drawdown', 'Max drawdown',
    drawdown === null ? null : { value: drawdown, pct: drawdownPct },
    ({ value, pct }) => `${metric(value, currency)}${pct === null ? '' : ` (${metric(pct, 'percent')})`}`,
    drawdown === null ? naReason() : '');
  const scoreSharpe = scalar('sharpeRatio', 'SharpeRatio');
  const sharpe = Number.isFinite(scoreSharpe) ? scoreSharpe : null;
  // The ScoreCard's own ratio wins when the scorecard recorded one (zero included). Otherwise
  // the same run's Lean "Sharpe Ratio" is used when it is finite and available, explicitly
  // labelled with its source: the two are different calculators and are never conflated, and a
  // missing value is never parsed as zero. When neither exists the reason is shown.
  const leanSharpe = sharpe === null ? leanSharpeRatio(doc) : null;
  bottomItem('bottom-sharpe', 'Sharpe',
    sharpe ?? leanSharpe ?? null,
    sharpe !== null
      ? (value) => metric(value, 'ratio')
      : (value) => `${metric(value, 'ratio')} (Lean statistics)`,
    sharpe === null && leanSharpe === null ? sharpeNaReason() : '');
  const trades = scalar('tradeCount', 'TradeCount');
  bottomItem('bottom-trades', 'Trades', trades,
    (value) => String(value),
    trades === null ? naReason() : '');
}

// ---------------------------------------------------------------- top bar actions

async function onClone() {
  clearError();
  if (state.pendingRename || state.pendingDelete) {
    showError('Wait for the rename or delete to finish before cloning.');
    return;
  }
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  if (state.openBuiltIn) {
    const info = state.builtInInfo;
    if (!info?.cloneable) {
      showError(info?.reason ?? 'This built-in cannot be cloned.');
      return;
    }
    const target = await askText('Clone built-in', 'New file path (the class name comes from the file name):', 'MyStrategy.cs');
    if (!target || !isOpenCurrent(sequence, sessionGeneration)) return;
    try {
      const created = await workspaceApi.cloneStrategy({ path: target, builtIn: state.openBuiltIn });
      if (!isOpenCurrent(sequence, sessionGeneration)) return;
      await refreshTree();
      await openStrategy(created.path);
    } catch (error) {
      if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
      showError(`Could not clone: ${error.message}`);
    }
    return;
  }
  const path = state.openPath;
  if (!path) {
    showError('Open a strategy first.');
    return;
  }
  const target = await askText('Clone strategy', 'New file path (the class name comes from the file name):', path);
  if (!target || target === path || !isOpenCurrent(sequence, sessionGeneration)) return;
  try {
    const created = await workspaceApi.cloneStrategy({ path: target, sourcePath: path });
    if (!isOpenCurrent(sequence, sessionGeneration)) return;
    await refreshTree();
    await openStrategy(created.path);
  } catch (error) {
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not clone: ${error.message}`);
  }
}

async function onNew() {
  clearError();
  if (state.pendingRename || state.pendingDelete) {
    showError('Wait for the rename or delete to finish before creating a file.');
    return;
  }
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  const target = await askText('New strategy', 'File path for the new strategy (the class name comes from the file name):', 'NewStrategy.cs');
  if (!target || !isOpenCurrent(sequence, sessionGeneration)) return;
  try {
    const created = await workspaceApi.createStrategy(target);
    if (!isOpenCurrent(sequence, sessionGeneration)) return;
    await refreshTree();
    await openStrategy(created.path);
  } catch (error) {
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not create: ${error.message}`);
  }
}

async function onRename() {
  const path = state.openPath;
  if (!path) {
    showError('Open a workspace strategy first (built-ins are read-only).');
    return;
  }
  if (state.pendingRename || state.pendingDelete) {
    showError('A rename or delete is already in flight; wait for it to finish.');
    return;
  }
  clearError();
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  const stillHere = () => isOpenCurrent(sequence, sessionGeneration) && state.openPath === path;
  const target = await askText('Rename or move', 'New path:', path);
  if (!target || target === path || !stillHere()) return;
  // Both paths are protected while the rename is in flight: opening either could create edits
  // the completing move would overwrite or drop (openStrategy refuses them).
  state.pendingRename = { from: path, to: target };
  updateRunButtons();
  try {
    const editor = await ensureEditor();
    if (!stillHere()) return;
    const hash = editor.sourceHashOf?.(path) ?? (await workspaceApi.getFile(path)).sourceHash;
    if (!stillHere()) return;
    const moved = await workspaceApi.renameStrategy({ path, newPath: target, sourceHash: hash });
    // The server confirmed the rename: the code model and the drafts of the captured paths move
    // whatever strategy is open by now (B3); only the painting below depends on what is open.
    // The renamed file's server text becomes the model's saved baseline; when it cannot be
    // re-read, the old baseline is kept so the unsaved text stays marked instead of silently
    // becoming "saved".
    let baselineText = editor.savedText(path);
    let baselineHash = editor.sourceHashOf?.(path) ?? hash;
    try {
      const file = await workspaceApi.getFile(moved.path);
      baselineText = file.text;
      baselineHash = file.sourceHash;
    } catch {
      // Keep the old baseline (see above).
    }
    if (!editor.moveModel(path, moved.path, baselineText, baselineHash)) {
      // The move was refused: a different file's unsaved edits sit at the target path (a file
      // created there while the rename was in flight). They are never overwritten, so the
      // drafts stay at the old key too; the server side is renamed and the message says so.
      showError(`Renamed on the server, but unsaved edits at ${moved.path} were kept in the editor; `
        + 'save or discard them, then reopen the strategy.');
    } else {
      state.unsaved.move(path, moved.path);
    }
    // The tree is refreshed whatever strategy is open: a rename confirmed while another
    // strategy is open must not leave a stale entry for the old path (it would open a 404).
    // Only the re-open below depends on what is open; the tree repaint never touches it.
    await refreshTree();
    if (!stillHere()) return;
    state.pendingRename = null;
    await openStrategy(moved.path);
  } catch (error) {
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not rename: ${error.message}`);
  } finally {
    state.pendingRename = null;
    updateRunButtons();
  }
}

async function onDelete() {
  const path = state.openPath;
  if (!path) {
    showError('Open a workspace strategy first (built-ins are read-only).');
    return;
  }
  if (state.pendingDelete || state.pendingRename) {
    showError('A delete or rename is already in flight; wait for it to finish.');
    return;
  }
  clearError();
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  // Delete asks first. Its own unsaved code and settings are dropped with it, but unsaved edits
  // in shared/** files are not: they stay and remain marked (B4), so the dialog must not promise
  // they are lost.
  const dirty = isStrategyDirty(path);
  const scope = scopeOf(path, state.listing);
  const sharedDirty = Object.keys(dirtyCodeMap())
    .some((filePath) => filePath.startsWith('shared/') && scope.has(filePath));
  const unsavedNote = !dirty ? ''
    : sharedDirty
      ? ' Its own unsaved edits are dropped with it; unsaved edits in shared/** files stay and remain marked.'
      : ' Its unsaved edits are dropped with it.';
  const ok = await askConfirm('Delete strategy',
    `Move ${path} to the trash?${unsavedNote}`
    + ' Past runs are kept and the strategy can be restored from the trash.',
    'Move to trash');
  if (!ok || !isOpenCurrent(sequence, sessionGeneration)) return;
  // While the POST is in flight the target is protected: the editor refuses new edits to the
  // shown file, the settings form is disabled, opening the path is refused (openStrategy) and
  // Save/Run are off — so a completing delete cannot drop edits made meanwhile. Any other
  // strategy stays openable and editable.
  const editor = state.editor;
  state.pendingDelete = path;
  editor.protect(path);
  state.settingsTab.setEnabled(false);
  updateRunButtons();
  try {
    await workspaceApi.deleteStrategy({ path, sourceHash: editor.sourceHashOf(path) });
    // The server confirmed the delete: the code model and the drafts of the captured path are
    // dropped whatever strategy is open by now (B3), so a new file created at the old path never
    // shows this strategy's old text. Unsaved shared/** edits are not touched (B4).
    editor.dropModel(path);
    state.unsaved.drop(path);
    const clearsOpen = state.openPath === path && isOpenCurrent(sequence, sessionGeneration);
    let afterDelete = 0;
    if (clearsOpen) {
      state.openPath = '';
      state.loading = false;
      state.openReady = false;
      state.settings = null;
      state.settingsProblem = '';
      state.parameters = null;
      state.runs = [];
      state.shownRun = null;
      state.runSource = null;
      state.resultDoc = null;
      state.resultId = '';
      state.resultNote = '';
      afterDelete = beginOpen();
      // Invalidate every in-flight result read of the deleted run: its generation is stale now,
      // so a late trades walk or chart answer cannot paint under the no-run note. The selection
      // and the trade navigation are cleared with it, and every Results sub-tab keeps a useful
      // no-run state (results-tab shows the note instead of rendering a null document).
      beginResultLoad(`deleted:${path}`);
      selection.clear();
      selection.setTrades([]);
      retainTrades('');
      retainCharts('');
      retainCurve('');
      destroyCharts();
      updateTradeNav();
    }
    await refreshTree();
    if (!clearsOpen) return;
    // Check again after the tree refresh: another strategy may have been opened meanwhile, and
    // the delete must not paint over it.
    if (!isOpenCurrent(afterDelete, sessionGeneration) || state.openPath !== '') return;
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
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
    if (!state.settingsProblem) state.settingsTab.setEnabled(true);
    showError(`Could not delete: ${error.message}`);
  } finally {
    state.pendingDelete = '';
    editor.protect(null);
    updateRunButtons();
  }
}

async function onViewSource() {
  if (!state.shownRun) return;
  clearError();
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  const runId = state.shownRun.id;
  try {
    const source = state.runSource ?? await workspaceApi.getRunSource(runId);
    if (!isOpenCurrent(sequence, sessionGeneration) || state.shownRun?.id !== runId) return;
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
    openSourceDialog();
  } catch (error) {
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not load the recorded source: ${error.message}`);
  }
}

async function onRestoreRun() {
  if (!state.shownRun) return;
  clearError();
  if (state.pendingRename || state.pendingDelete) {
    showError('Wait for the rename or delete to finish before restoring a file.');
    return;
  }
  const sessionGeneration = captureSessionGeneration();
  const sequence = openSequence;
  const runId = state.shownRun.id;
  const target = await askText('Restore run source', 'New file path for the restored copy:', state.openPath || 'Restored.cs');
  if (!target || !isOpenCurrent(sequence, sessionGeneration)) return;
  try {
    const created = await workspaceApi.restoreRun({ runId, path: target });
    if (!isOpenCurrent(sequence, sessionGeneration)) return;
    await refreshTree();
    await openStrategy(created.path);
    if (Array.isArray(created.differingShared) && created.differingShared.length > 0) {
      showError(`Restored ${created.path}. Shared files that now differ from the run: ${created.differingShared.join(', ')}.`);
    }
  } catch (error) {
    if (!isOpenCurrent(sequence, sessionGeneration) || isStaleSessionRequest(error)) return;
    showError(`Could not restore the run source: ${error.message}`);
  }
}

// ---------------------------------------------------------------- source dialog

let sourceDialogUntrap = null;

/** Opens the recorded-source dialog: Escape closes it, the focus stays inside and returns. */
function openSourceDialog() {
  const dialog = $('source-dialog');
  dialog.hidden = false;
  const card = dialog.querySelector('.workspace-dialog-card');
  sourceDialogUntrap = trapDialogKeys(card, closeSourceDialog);
  $('source-dialog-close').focus();
}

function closeSourceDialog() {
  const dialog = $('source-dialog');
  if (dialog.hidden) return;
  dialog.hidden = true;
  if (sourceDialogUntrap) {
    sourceDialogUntrap();
    sourceDialogUntrap = null;
  }
  // The focus returns to the button that opened the dialog.
  $('run-view-source').focus();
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
    if (runId) {
      runSelectionSequence++;
      void showRun(runId);
    }
  });
  $('source-dialog-close').addEventListener('click', closeSourceDialog);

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

  // Leaving the page with unsaved edits triggers the browser's warning (B7).
  window.addEventListener('beforeunload', (event) => {
    const dirty = state.unsaved.dirtyStrategies().length > 0
      || (state.editor?.dirtyPaths().length ?? 0) > 0;
    if (!dirty) return;
    event.preventDefault();
    event.returnValue = '';
  });
}

async function boot() {
  elements.settingsTab = createSettingsTab($('panel-settings'), {
    onChange: () => {
      if (state.openPath) {
        state.unsaved.setSettings(state.openPath, state.settingsTab.getValues(), state.settingsTab.getSavedValues());
        rerenderTree();
        scheduleOutdated();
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
      // A render that started under an earlier result must not paint into the current one.
      isCurrent: () => state.resultId === '' || currentResultId() === state.resultId,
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
  if (url.strategy) {
    await openStrategy(url.strategy, { runId: url.run });
  } else if (url.builtIn) {
    await openBuiltIn(url.builtIn);
  } else {
    showCodeNotice('No strategy open. Open a strategy from the tree, or create one with New.');
    activateTab(url.tab, { render: false });
    await renderActiveTab();
    setUrl();
  }
  if (url.sub) state.resultsTab.activate(url.sub);
  // Reflect a run that is active (started here or elsewhere) so Cancel is available, and start
  // polling it: after a reload the poll must run again and end with Run enabled (B5). The list
  // answer is adopted only when no run became active or ended since the list began: a stale
  // snapshot must never replace a newer active run or clear its Cancel.
  const listSequence = activeRunSequence;
  try {
    const runs = await workspaceApi.listAllRuns();
    if (activeRunSequence !== listSequence) return;
    const active = (Array.isArray(runs) ? runs : []).find((run) => !TerminalStatuses.has(run.status));
    if (active) {
      setActiveRun({ id: active.id, label: active.strategy ?? active.id });
      pollActiveRun(active.id);
    }
  } catch (error) {
    if (!isStaleSessionRequest(error)) showError(`Could not list runs: ${error.message}`);
  }
}

void boot();
