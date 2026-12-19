// Studio strategy editor front-end.
//
// Mount with:
//   import { mountEditor } from './editor/editor.js';
//   const editor = await mountEditor(document.getElementById('editor-root'));
//
// The module owns only the DOM inside the host element. It uses the API in
// P5-D2 exactly; no other endpoints are assumed.

const MONACO_BASE = new URL('../vendor/monaco/min/vs/', import.meta.url).href.replace(/\/$/, '');

let monacoLoad = null;

function loadMonaco() {
  if (monacoLoad) return monacoLoad;
  monacoLoad = new Promise((resolve, reject) => {
    if (globalThis.monaco && globalThis.require?.config) {
      resolve(globalThis.monaco);
      return;
    }
    const loader = document.createElement('script');
    loader.src = `${MONACO_BASE}/loader.js`;
    loader.onload = () => {
      try {
        globalThis.require.config({ paths: { vs: MONACO_BASE } });
        globalThis.require(['vs/editor/editor.main'], () => resolve(globalThis.monaco), reject);
      } catch (error) {
        reject(error);
      }
    };
    loader.onerror = () => reject(new Error('Could not load the local Monaco loader.'));
    document.head.appendChild(loader);
  });
  return monacoLoad;
}

function apiError(status, message) {
  const error = new Error(message || `Request failed with status ${status}`);
  error.status = status;
  return error;
}

function csrfToken() {
  const prefix = 'studio-csrf=';
  const entry = (globalThis.document?.cookie || '').split(';')
    .map((part) => part.trim())
    .find((part) => part.startsWith(prefix));
  return entry ? decodeURIComponent(entry.slice(prefix.length)) : '';
}

export function createApi(baseUrl = '/api/editor') {
  const root = baseUrl.replace(/\/$/, '');

  async function request(path, init = {}) {
    const method = String(init.method || 'GET').toUpperCase();
    const headers = new Headers(init.headers || {});
    if (method === 'PUT' || method === 'POST') headers.set('X-CSRF-Token', csrfToken());
    const url = `${root}${path}`;
    const response = await fetch(url, { ...init, headers, credentials: 'same-origin' });
    if (response.status === 401 && typeof globalThis.CustomEvent === 'function') {
      globalThis.window?.dispatchEvent?.(
        new globalThis.CustomEvent('studio:auth-required', { detail: { url } }),
      );
    }

    if (!response.ok) {
      let detail = null;
      try { detail = await response.json(); } catch { /* non-JSON error */ }
      if (response.status === 409) {
        const conflict = apiError(409, detail?.error || 'Conflict');
        conflict.currentSourceHash = detail?.currentSourceHash || null;
        throw conflict;
      }
      throw apiError(response.status, detail?.error || `HTTP ${response.status}`);
    }

    const contentType = response.headers.get('content-type') || '';
    return contentType.includes('json') ? response.json() : null;
  }

  // Keep path separators intact for the server's {path} route, but encode each
  // segment so spaces, '#' and other special characters cannot change the URL.
  const fileUrl = (path) => `/files/${String(path).split('/').map(encodeURIComponent).join('/')}`;

  return {
    async listFiles() {
      // P5-D1 shape: { "files": ["AlphaOne.cs", ...] } — plain path strings.
      const data = await request('/files');
      return (data?.files || []).map((path) => ({ path: String(path), label: String(path) }));
    },
    getFile(path) {
      return request(fileUrl(path));
    },
    putFile(path, text, baseSourceHash) {
      return request(fileUrl(path), {
        method: 'PUT',
        headers: { 'content-type': 'application/json' },
        body: JSON.stringify({ text, baseSourceHash }),
      });
    },
    compile() {
      // The request body is optional; P5-D1 computes the workspace hash itself.
      // Sending '{}' avoids claiming a per-file hash is the workspace revision.
      return request('/compile', {
        method: 'POST',
        headers: { 'content-type': 'application/json' },
        body: '{}',
      });
    },
  };
}

// Deterministic stand-in hash for fixture mode only; real hashes come from the API.
function fixtureHash(text) {
  let hash = 0x811c9dc5;
  for (let index = 0; index < text.length; index += 1) {
    hash ^= text.charCodeAt(index);
    hash = Math.imul(hash, 0x01000193) >>> 0;
  }
  return hash.toString(16).padStart(8, '0');
}

export function createFixtureApi() {
  const path = 'Strategies/ExampleStrategy.cs';
  let text = [
    'using System;',
    '',
    'public class ExampleStrategy',
    '{',
    '    public void OnBar()',
    '    {',
    '        Log("hello") // BROKEN: missing semicolon',
    '    }',
    '}',
    '',
  ].join('\n');
  let sourceHash = fixtureHash(text);

  return {
    async listFiles() {
      return [{ path, label: path }];
    },
    async getFile(requested) {
      if (requested !== path) throw apiError(404, `Unknown fixture file: ${requested}`);
      return { path, text, sourceHash };
    },
    async putFile(requested, nextText, baseSourceHash) {
      if (requested !== path) throw apiError(404, `Unknown fixture file: ${requested}`);
      if (baseSourceHash !== sourceHash) throw apiError(409, 'Conflict');
      text = nextText;
      sourceHash = fixtureHash(text);
      return { path, text, sourceHash };
    },
    async compile() {
      const broken = text.includes('// BROKEN');
      return {
        sourceHash,
        success: !broken,
        durationMs: 12,
        diagnostics: broken
          ? [
              {
                file: path,
                line: 7,
                column: 9,
                endLine: 7,
                endColumn: 21,
                severity: 'error',
                code: 'CS1002',
                message: '; expected',
              },
            ]
          : [],
      };
    },
  };
}

function markerSeverity(monaco, severity) {
  const value = String(severity || '').toLowerCase();
  if (value === 'error') return monaco.MarkerSeverity.Error;
  if (value === 'warning' || value === 'warn') return monaco.MarkerSeverity.Warning;
  return monaco.MarkerSeverity.Info;
}

function makeShell() {
  const root = document.createElement('div');
  root.className = 'studio-editor';
  root.innerHTML = `
    <div class="studio-editor__notice" role="note">
      Strategy code runs unsandboxed on this box. Only edit code you trust.
    </div>
    <div class="studio-editor__mode" data-role="mode" hidden></div>
    <div class="studio-editor__conflict" data-role="conflict" role="alert" hidden>
      <span data-role="conflict-text"></span>
      <button type="button" data-role="reload">Reload from server</button>
    </div>
    <div class="studio-editor__layout">
      <aside class="studio-editor__files" aria-label="Strategy files">
        <div class="studio-editor__heading">Files</div>
        <button type="button" data-role="new-file">New file</button>
        <ul data-role="files"></ul>
      </aside>
      <main class="studio-editor__main">
        <div class="studio-editor__toolbar">
          <button type="button" data-role="save">Save</button>
          <button type="button" data-role="compile">Compile</button>
          <label class="studio-editor__edit-toggle">
            <input type="checkbox" data-role="editing" checked> Editing enabled
          </label>
          <span data-role="status" aria-live="polite"></span>
        </div>
        <div class="studio-editor__monaco" data-role="monaco"></div>
        <section class="studio-editor__diagnostics" aria-label="Compile diagnostics">
          <div class="studio-editor__heading" data-role="diagnostics-heading">Diagnostics</div>
          <ul data-role="diagnostics"></ul>
        </section>
      </main>
    </div>`;
  return root;
}

/**
 * Mount the editor into a host element. Returns a controller with destroy().
 * Options: { apiBase, api, fixture, readOnly, hideFiles, initialPath, onDirtyChange }.
 * - hideFiles leaves file selection to the host, which passes a prefetched file to show().
 * - initialPath loads that file at mount instead of the first listed file.
 * - onDirtyChange(path, dirty) runs whenever a file's dirty state may have changed.
 * The controller also exposes open(path), show(file), getText(path), savedText(path), isDirty(path),
 * dirtyPaths(), saveActive(), saveFile(path, text), sourceHashOf(path), showDiagnostics(diagnostics),
 * revealFirstError(), moveModel(), dropModel() and protect(path) for workspace operations.
 */
export async function mountEditor(host, options = {}) {
  if (!host) throw new Error('mountEditor needs a host element.');

  const queryFixture = new URLSearchParams(globalThis.location?.search || '').get('fixture') === '1';
  const fixture = options.fixture ?? queryFixture;
  const api = options.api ?? (fixture ? createFixtureApi() : createApi(options.apiBase || '/api/editor'));

  const shell = makeShell();
  host.replaceChildren(shell);
  const part = (role) => shell.querySelector(`[data-role="${role}"]`);
  const filesList = part('files');
  const diagnosticsList = part('diagnostics');
  const status = part('status');
  const conflictBox = part('conflict');
  const conflictText = part('conflict-text');
  const editingToggle = part('editing');
  const monacoHost = part('monaco');
  const newFileButton = part('new-file');

  if (options.hideFiles === true) {
    const sidebar = shell.querySelector('.studio-editor__files');
    if (sidebar) sidebar.hidden = true;
    newFileButton.hidden = true;
  }

  const smallScreen = globalThis.matchMedia?.('(max-width: 700px)').matches ?? false;
  if (smallScreen) editingToggle.checked = false;
  if (fixture) {
    const badge = part('mode');
    badge.hidden = false;
    badge.textContent = 'Fixture mode: in-browser mock API, no server calls.';
    newFileButton.hidden = true;
  }

  const monaco = await loadMonaco();
  const editor = monaco.editor.create(monacoHost, {
    value: '',
    language: 'csharp',
    theme: 'vs-dark',
    automaticLayout: true,
    readOnly: smallScreen || options.readOnly === true,
    minimap: { enabled: false },
    scrollBeyondLastLine: false,
    renderWhitespace: 'selection',
  });

  const models = new Map();
  const modelSubscriptions = new Map();
  const baseSourceHashes = new Map();
  const savedTexts = new Map();
  const fileButtons = new Map();
  const conflictsByPath = new Map();
  const state = { files: [], activePath: null, destroyed: false };
  const markersByPath = new Map();
  let loadSequence = 0;
  let protectedPath = null;

  function applyReadOnly() {
    editor.updateOptions({
      readOnly: (protectedPath !== null && protectedPath === state.activePath)
        || options.readOnly === true || !editingToggle.checked
    });
  }

  function say(message) {
    status.textContent = message || '';
  }

  function setConflict(message) {
    conflictText.textContent = message;
    conflictBox.hidden = !message;
  }

  function isDirty(path) {
    const model = models.get(path);
    return Boolean(model && model.getValue() !== savedTexts.get(path));
  }

  function hasDirtyFiles() {
    return [...models.keys()].some(isDirty);
  }

  function updateFileButton(path) {
    const dirty = isDirty(path);
    if (typeof options.onDirtyChange === 'function') options.onDirtyChange(path, dirty);
    const button = fileButtons.get(path);
    if (!button) return;
    const file = state.files.find((item) => item.path === path);
    if (!file) return;
    button.textContent = `${file.label || file.path}${dirty ? ' *' : ''}`;
    button.dataset.dirty = dirty ? 'true' : 'false';
    button.setAttribute('aria-label', `${file.label || file.path}${dirty ? ', unsaved changes' : ''}`);
  }

  function modelUri(path) {
    return monaco.Uri.parse(`inmemory://studio/${encodeURIComponent(path)}`);
  }

  /** Drops every per-path record of one file (its model included) so a later file at the same
   *  path starts from the server text, never from this file's old text. */
  function dropPath(path) {
    const subscription = modelSubscriptions.get(path);
    if (subscription) {
      subscription.dispose();
      modelSubscriptions.delete(path);
    }
    const model = models.get(path);
    if (model) {
      models.delete(path);
      model.dispose();
    }
    savedTexts.delete(path);
    baseSourceHashes.delete(path);
    markersByPath.delete(path);
    conflictsByPath.delete(path);
    fileButtons.delete(path);
    if (state.activePath === path) {
      state.activePath = null;
      editor.setModel(null);
      setConflict('');
    }
  }

  /** Moves one file's model and records to a new path (a rename): the unsaved text follows, the
   *  saved baseline becomes the renamed file's server text, and the old path is dropped so a
   *  later file created there never shows this file's old text. Returns false when the move was
   *  refused: no model at the source, or a different file's unsaved edits sit at the target
   *  path (a file created there while the rename was in flight) — those are never overwritten. */
  function movePath(fromPath, toPath, savedText, sourceHash) {
    if (!fromPath || !toPath || fromPath === toPath) return false;
    const model = models.get(fromPath);
    if (!model) return false;
    if (models.has(toPath) && isDirty(toPath)) return false;
    const text = model.getValue();
    dropPath(fromPath);
    const moved = modelFor(toPath, text);
    if (moved.getValue() !== text) moved.setValue(text);
    savedTexts.set(toPath, savedText ?? text);
    if (sourceHash) baseSourceHashes.set(toPath, sourceHash);
    updateFileButton(toPath);
    return true;
  }

  function applyMarkers() {
    for (const model of models.values()) {
      monaco.editor.setModelMarkers(model, 'studio-compile', []);
    }
    for (const [modelPath, markers] of markersByPath) {
      const model = models.get(modelPath);
      if (model) monaco.editor.setModelMarkers(model, 'studio-compile', markers);
    }
  }

  function modelFor(path, text) {
    let model = models.get(path);
    if (!model) {
      model = monaco.editor.getModel(modelUri(path)) || monaco.editor.createModel(text, 'csharp', modelUri(path));
      models.set(path, model);
      modelSubscriptions.set(path, model.onDidChangeContent(() => updateFileButton(path)));
    }
    return model;
  }

  async function loadFile(path, forceReload = false) {
    const sequence = ++loadSequence;
    say('Loading…');
    const file = await api.getFile(path);
    if (sequence !== loadSequence || state.destroyed) return false;
    showFile(file, forceReload, path);
    return true;
  }

  function showFile(file, forceReload = false, requestedPath = '') {
    const loadedPath = file.path || requestedPath;
    const text = file.text || '';
    const existingModel = models.get(loadedPath);
    const model = modelFor(loadedPath, text);
    if (!existingModel || forceReload || !isDirty(loadedPath)) {
      baseSourceHashes.set(loadedPath, file.sourceHash);
      savedTexts.set(loadedPath, text);
      if (model.getValue() !== text) model.setValue(text);
      conflictsByPath.delete(loadedPath);
    }
    editor.setModel(model);
    state.activePath = loadedPath;
    setConflict(conflictsByPath.get(loadedPath) || '');
    updateFileButton(loadedPath);
    applyMarkers();
    for (const node of filesList.querySelectorAll('button')) {
      node.classList.toggle('is-active', node.dataset.path === loadedPath);
    }
    applyReadOnly();
    say(`Loaded ${loadedPath}`);
  }

  async function refreshFiles() {
    state.files = await api.listFiles();
    filesList.replaceChildren();
    fileButtons.clear();
    for (const file of state.files) {
      const button = document.createElement('button');
      button.type = 'button';
      button.dataset.path = file.path;
      button.addEventListener('click', () => {
        loadFile(file.path).catch((error) => say(`Could not open file: ${error.message}`));
      });
      fileButtons.set(file.path, button);
      const item = document.createElement('li');
      item.appendChild(button);
      filesList.appendChild(item);
      updateFileButton(file.path);
    }
    return state.files;
  }

  function jumpTo(diagnostic) {
    const target = diagnostic.file;
    if (!target) return;
    const line = Math.max(1, Number(diagnostic.line) || 1);
    const column = Math.max(1, Number(diagnostic.column) || 1);
    const go = () => {
      editor.setPosition({ lineNumber: line, column });
      editor.revealLineInCenter(line);
      editor.focus();
    };
    if (target === state.activePath) {
      go();
      return;
    }
    // Only jump when the load really applied: a load dropped as stale leaves another file
    // active, and moving the cursor there would land on the wrong file.
    loadFile(target).then((applied) => {
      if (applied) go();
    }).catch((error) => say(`Could not open diagnostic file: ${error.message}`));
  }

  function renderDiagnostics(diagnostics) {
    diagnosticsList.replaceChildren();
    const heading = part('diagnostics-heading');
    heading.textContent = `Diagnostics (${diagnostics.length})`;
    for (const diagnostic of diagnostics) {
      const button = document.createElement('button');
      button.type = 'button';
      button.className = `studio-editor__diagnostic studio-editor__diagnostic--${String(
        diagnostic.severity || 'info',
      ).toLowerCase()}`;
      button.textContent = `${diagnostic.severity || 'info'} ${diagnostic.code || ''} ${diagnostic.file || ''}:${diagnostic.line ?? '?'}:${diagnostic.column ?? '?'} — ${diagnostic.message || ''}`;
      button.addEventListener('click', () => jumpTo(diagnostic));
      const item = document.createElement('li');
      item.appendChild(button);
      diagnosticsList.appendChild(item);
    }
  }

  /**
   * Saves one file (the active one by default). Resolves with { ok: true, sourceHash } on
   * success, { ok: false, conflict: true } on a save conflict (the local edits are kept and
   * the conflict banner shows), or { ok: false, conflict: false, message } on any other failure.
   * `text` is the exact text to send (a host that captured the code at a click passes it); when
   * omitted the model's current text is sent. The sent text becomes the saved baseline, so text
   * typed while the PUT is in flight stays in the model, marked dirty.
   */
  async function save(path = state.activePath, text = null) {
    const savePath = path;
    if (!savePath) { say('Open a file first.'); return { ok: false, conflict: false, message: 'Open a file first.' }; }
    const model = models.get(savePath);
    if (!model) { say('Open a file first.'); return { ok: false, conflict: false, message: 'Open a file first.' }; }
    const submittedText = text ?? model.getValue();
    try {
      say('Saving…');
      const result = await api.putFile(savePath, submittedText, baseSourceHashes.get(savePath));
      baseSourceHashes.set(savePath, result.sourceHash);
      savedTexts.set(savePath, result.text ?? submittedText);
      conflictsByPath.delete(savePath);
      updateFileButton(savePath);
      if (state.activePath === savePath) {
        setConflict('');
        say('Saved.');
      }
      return { ok: true, sourceHash: result.sourceHash };
    } catch (error) {
      if (error.status === 409) {
        const server = error.currentSourceHash
          ? ` Server revision ${String(error.currentSourceHash).slice(0, 12)}.`
          : '';
        const message = `This file changed on the server.${server} Your local edits are kept; reload before saving again.`;
        conflictsByPath.set(savePath, message);
        if (state.activePath === savePath) {
          setConflict(message);
          say('Save blocked: conflict.');
        }
        return { ok: false, conflict: true, message };
      }
      if (state.activePath === savePath) {
        say(`Save failed: ${error.message}`);
      }
      return { ok: false, conflict: false, message: error.message };
    }
  }

  /** Sets the compile markers and the diagnostics list from a diagnostics array. */
  function applyDiagnostics(diagnostics) {
    markersByPath.clear();
    for (const diagnostic of diagnostics) {
      const path = diagnostic.file;
      if (!path) continue;
      const line = Math.max(1, Number(diagnostic.line) || 1);
      const column = Math.max(1, Number(diagnostic.column) || 1);
      const endLine = Math.max(line, Number(diagnostic.endLine) || line);
      const endColumn = Math.max(column, Number(diagnostic.endColumn) || column + 1);
      const marker = {
        severity: markerSeverity(monaco, diagnostic.severity),
        message: `${diagnostic.code || ''} ${diagnostic.message || ''}`.trim(),
        startLineNumber: line,
        startColumn: column,
        endLineNumber: endLine,
        endColumn,
      };
      if (!markersByPath.has(path)) markersByPath.set(path, []);
      markersByPath.get(path).push(marker);
    }
    applyMarkers();
    renderDiagnostics(diagnostics);
  }

  async function compile() {
    if (hasDirtyFiles()) {
      say('Save or discard unsaved edits before compiling.');
      return;
    }
    try {
      say('Compiling…');
      const result = await api.compile();
      const diagnostics = Array.isArray(result.diagnostics) ? result.diagnostics : [];
      applyDiagnostics(diagnostics);
      say(
        result.success
          ? `Compile OK in ${Number(result.durationMs) || 0} ms (source ${result.sourceHash || 'unknown'}).`
          : `Compile failed in ${Number(result.durationMs) || 0} ms (source ${result.sourceHash || 'unknown'}).`,
      );
    } catch (error) {
      say(`Compile failed: ${error.message}`);
    }
  }

  async function createFile() {
    const requestedPath = globalThis.prompt?.('New C# file path, relative to the workspace:', 'NewStrategy.cs');
    if (requestedPath == null) return;
    const path = String(requestedPath).trim();
    if (!path) {
      say('Enter a relative .cs path.');
      return;
    }
    try {
      await api.putFile(path, '', '');
      await refreshFiles();
      await loadFile(path);
      say(`Created ${path}`);
    } catch (error) {
      say(`Could not create file: ${error.message}`);
    }
  }

  part('save').addEventListener('click', () => {
    save().catch((error) => say(`Save failed: ${error.message}`));
  });
  part('compile').addEventListener('click', () => {
    compile().catch((error) => say(`Compile failed: ${error.message}`));
  });
  newFileButton.addEventListener('click', () => {
    createFile().catch((error) => say(`Could not create file: ${error.message}`));
  });
  part('reload').addEventListener('click', () => {
    if (state.activePath) {
      loadFile(state.activePath, true).catch((error) => say(`Could not reload file: ${error.message}`));
    }
  });
  editingToggle.addEventListener('change', () => {
    applyReadOnly();
  });

  const files = await refreshFiles();
  const initialPath = typeof options.initialPath === 'string' && options.initialPath !== ''
    ? options.initialPath
    : (!options.hideFiles && files.length ? files[0].path : null);
  if (initialPath) await loadFile(initialPath);

  return {
    editor,
    api,
    /** Opens a file by path, retaining any unsaved text in its model. */
    open: (path) => loadFile(path),
    // The workspace already fetched this file alongside its settings. A second asynchronous GET
    // here could select an old file after the host switched to a different strategy. The host's
    // file object must carry its path.
    show(file) {
      ++loadSequence;
      applyDiagnostics([]);
      showFile(file);
    },
    /** The current editor text of a file, or undefined when it has no model. */
    getText: (path) => models.get(path)?.getValue(),
    /** The text the file was last loaded or saved with. */
    savedText: (path) => savedTexts.get(path),
    isDirty: (path) => isDirty(path),
    dirtyPaths: () => [...models.keys()].filter((path) => isDirty(path)),
    /** Saves the active file; resolves with the save result (see save()). */
    saveActive: () => save(),
    /** Saves one file by path without switching the active file; same result shape. */
    saveFile: (path, text) => save(path, text),
    /** Shows a diagnostics array (markers plus the clickable list) without compiling. */
    showDiagnostics: (diagnostics) => applyDiagnostics(Array.isArray(diagnostics) ? diagnostics : []),
    /** Opens the file of the first error diagnostic and jumps to its line. The first compile
     *  error is the first marker with severity error, in the open file when it has one. */
    revealFirstError: () => {
      const all = [...markersByPath.entries()]
        .flatMap(([path, markers]) => markers.map((marker) => ({ file: path, ...marker })));
      const errors = all.filter((marker) => marker.severity === monaco.MarkerSeverity.Error);
      const inOpenFile = errors.filter((marker) => marker.file === state.activePath);
      const byPlace = (a, b) => (a.file < b.file ? -1 : a.file > b.file ? 1 : 0)
        || a.startLineNumber - b.startLineNumber || a.startColumn - b.startColumn;
      const first = (inOpenFile.length > 0 ? inOpenFile : errors).sort(byPlace)[0]
        ?? all.sort(byPlace)[0];
      if (first) {
        jumpTo({ file: first.file, line: first.startLineNumber, column: first.startColumn });
      }
      return Boolean(first);
    },
    refresh: async () => {
      await refreshFiles();
      if (state.activePath) await loadFile(state.activePath);
    },
    destroy: () => {
      state.destroyed = true;
      editor.dispose();
      for (const subscription of modelSubscriptions.values()) subscription.dispose();
      for (const model of models.values()) model.dispose();
      host.replaceChildren();
    },
    getSourceHash: () => baseSourceHashes.get(state.activePath) || null,
    /** The base source hash of one file, or null when it was never loaded. */
    sourceHashOf: (path) => baseSourceHashes.get(path) || null,
    /** Moves one file's model and records to a new path (a rename); see movePath(). Resolves with
     *  false when the move was refused (no source model, or unsaved edits at the target). */
    moveModel: (fromPath, toPath, savedText, sourceHash) => movePath(fromPath, toPath, savedText, sourceHash),
    /** Drops one file's model and records so a later file at the same path starts clean. */
    dropModel: (path) => dropPath(path),
    protect(path) {
      protectedPath = path;
      applyReadOnly();
    },
  };
}

export default mountEditor;
