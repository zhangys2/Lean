import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';

const [editorModule, scenario] = process.argv.slice(2);
if (!editorModule || !scenario) throw new Error('Expected editor module path and behavior scenario.');

class Element {
  constructor(tag = 'div', role = null) {
    this.tagName = tag.toUpperCase();
    this.dataset = {};
    this.children = [];
    this.listeners = new Map();
    this.classNames = new Set();
    this.classList = {
      toggle: (name, enabled) => enabled ? this.classNames.add(name) : this.classNames.delete(name),
      add: (name) => this.classNames.add(name),
      contains: (name) => this.classNames.has(name),
    };
    this.hidden = false;
    this.checked = false;
    this.textContent = '';
    this.role = role;
    this._html = '';
  }

  set innerHTML(html) {
    this._html = html;
    this.roles = new Map();
    for (const match of html.matchAll(/<([a-z]+)[^>]*data-role="([^"]+)"[^>]*>/g)) {
      const element = new Element(match[1], match[2]);
      element.checked = /\bchecked\b/.test(match[0]);
      this.roles.set(match[2], element);
    }
  }

  get innerHTML() { return this._html; }
  querySelector(selector) {
    const match = selector.match(/^\[data-role="([^"]+)"\]$/);
    return match ? this.roles?.get(match[1]) || null : null;
  }
  querySelectorAll(selector) {
    if (selector !== 'button') return [];
    const found = [];
    const visit = (element) => {
      if (element.tagName === 'BUTTON') found.push(element);
      for (const child of element.children) visit(child);
    };
    visit(this);
    return found;
  }
  appendChild(child) { this.children.push(child); return child; }
  replaceChildren(...children) { this.children = children; }
  addEventListener(name, callback) {
    if (!this.listeners.has(name)) this.listeners.set(name, []);
    this.listeners.get(name).push(callback);
  }
  setAttribute(name, value) { this[name] = value; }
  click() { for (const callback of this.listeners.get('click') || []) callback(); }
}

const document = { createElement: (tag) => new Element(tag) };
globalThis.document = document;
globalThis.require = { config() {} };
globalThis.matchMedia = () => ({ matches: false });
const modelByUri = new Map();
const markersByModel = new Map();
const makeModel = (value, _language, uri) => {
  let text = value;
  const listeners = new Set();
  const model = {
    uri,
    getValue: () => text,
    setValue: (next) => {
      text = next;
      for (const listener of listeners) listener();
    },
    onDidChangeContent: (listener) => {
      listeners.add(listener);
      return { dispose: () => listeners.delete(listener) };
    },
    dispose() {},
  };
  modelByUri.set(uri.toString(), model);
  return model;
};
let activeModel = null;
globalThis.monaco = {
  Uri: { parse: (value) => ({ toString: () => value }) },
  MarkerSeverity: { Error: 8, Warning: 4, Info: 2 },
  editor: {
    create: () => ({
      setModel: (model) => { activeModel = model; },
      getModel: () => activeModel,
      getValue: () => activeModel?.getValue() || '',
      updateOptions() {},
      setPosition() {},
      revealLineInCenter() {},
      focus() {},
      dispose() {},
    }),
    getModel: (uri) => modelByUri.get(uri.toString()),
    createModel: makeModel,
    setModelMarkers: (model, _owner, markers) => markersByModel.set(model.uri.toString(), markers),
  },
};

const serverFiles = new Map([
  ['Alpha.cs', { path: 'Alpha.cs', text: 'alpha original\n', sourceHash: 'alpha-hash-1' }],
  ['Beta.cs', { path: 'Beta.cs', text: 'beta original\n', sourceHash: 'beta-hash-1' }],
]);
const saves = [];
let compileCount = 0;
const api = {
  async listFiles() { return [...serverFiles.values()].map(({ path }) => ({ path, label: path })); },
  async getFile(path) { return { ...serverFiles.get(path) }; },
  async putFile(path, text, baseSourceHash) {
    const current = serverFiles.get(path);
    assert.equal(baseSourceHash, current?.sourceHash || '', 'save must use the path’s server base hash');
    saves.push({ path, text, baseSourceHash });
    const sourceHash = `${path}-hash-2`;
    serverFiles.set(path, { path, text, sourceHash });
    return { path, text, sourceHash };
  },
  async compile() {
    compileCount += 1;
    if (compileCount === 1) {
      return { success: false, diagnostics: [{ file: 'Alpha.cs', line: 1, column: 1, severity: 'error', code: 'CS1002', message: 'expected ;' }] };
    }
    if (compileCount === 2) return { success: true, diagnostics: [] };
    return { success: false, diagnostics: [{ file: '', line: 0, column: 0, severity: 'error', code: 'STUDIO001', message: 'stale compile' }] };
  },
};

const { mountEditor } = await import(pathToFileURL(editorModule).href);
const host = new Element('div');
const controller = await mountEditor(host, { api });
const shell = host.children[0];
const part = (role) => shell.querySelector(`[data-role="${role}"]`);
const fileButton = (path) => part('files').querySelectorAll('button').find((button) => button.dataset.path === path);
const waitFor = async (predicate) => {
  for (let attempt = 0; attempt < 100; attempt += 1) {
    if (predicate()) return;
    await new Promise((resolve) => setTimeout(resolve, 0));
  }
  throw new Error('Timed out waiting for editor UI state.');
};
const clickAndWait = async (button, predicate) => {
  button.click();
  await waitFor(predicate);
};

if (scenario === 'dirty') {
  controller.editor.getModel().setValue('alpha unsaved draft\n');
  assert.match(fileButton('Alpha.cs').textContent, /\*/, 'dirty files need a visible marker');
  await clickAndWait(fileButton('Beta.cs'), () => controller.editor.getValue() === 'beta original\n');
  await clickAndWait(fileButton('Alpha.cs'), () => controller.editor.getValue() === 'alpha unsaved draft\n');
  await controller.refresh();
  assert.equal(controller.editor.getValue(), 'alpha unsaved draft\n');
  part('compile').click();
  assert.equal(compileCount, 0, 'compile must wait until all dirty buffers are saved');
  part('save').click();
  await waitFor(() => saves.length === 1);
  assert.deepEqual(saves[0], { path: 'Alpha.cs', text: 'alpha unsaved draft\n', baseSourceHash: 'alpha-hash-1' });
  assert.doesNotMatch(fileButton('Alpha.cs').textContent, /\*/);
  assert.equal(controller.getSourceHash(), 'Alpha.cs-hash-2');
} else if (scenario === 'compile-dirty') {
  controller.editor.getModel().setValue('unsaved\n');
  part('compile').click();
  assert.equal(compileCount, 0, 'the editor must not compile disk while a buffer is dirty');
} else if (scenario === 'markers') {
  part('compile').click();
  await waitFor(() => compileCount === 1);
  const alphaUri = 'inmemory://studio/Alpha.cs';
  assert.equal(markersByModel.get(alphaUri)?.length, 1);
  part('compile').click();
  await waitFor(() => compileCount === 2);
  assert.deepEqual(markersByModel.get(alphaUri), [], 'clean compiles must clear previous model markers');
  part('compile').click();
  await waitFor(() => compileCount === 3);
  assert.deepEqual(markersByModel.get(alphaUri), [], 'service diagnostics with no file must not paint the active model');
} else if (scenario === 'new-file') {
  globalThis.prompt = () => 'New.cs';
  part('new-file').click();
  await waitFor(() => fileButton('New.cs'));
  await waitFor(() => controller.editor.getValue() === '');
  assert.ok(serverFiles.has('New.cs'), 'the new empty file should be created by the API');
} else {
  throw new Error(`Unknown scenario: ${scenario}`);
}

await controller.destroy();
console.log(`Editor behavior scenario passed: ${scenario}`);
