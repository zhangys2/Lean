import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';

const [editorModule, scenario] = process.argv.slice(2);
if (!editorModule || !scenario) throw new Error('Expected editor module path and scenario.');

class Element {
  constructor(tag = 'div') {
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
  }
  set innerHTML(html) {
    this.roles = new Map();
    for (const match of html.matchAll(/<([a-z]+)[^>]*data-role="([^"]+)"[^>]*>/g)) {
      const element = new Element(match[1]);
      element.checked = /\bchecked\b/.test(match[0]);
      this.roles.set(match[2], element);
    }
  }
  querySelector(selector) {
    const match = selector.match(/^\[data-role="([^"]+)"\]$/);
    return match ? this.roles?.get(match[1]) || null : null;
  }
  querySelectorAll(selector) {
    if (selector !== 'button') return [];
    const buttons = [];
    const visit = (element) => {
      if (element.tagName === 'BUTTON') buttons.push(element);
      for (const child of element.children) visit(child);
    };
    visit(this);
    return buttons;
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

globalThis.document = { createElement: (tag) => new Element(tag) };
globalThis.require = { config() {} };
globalThis.matchMedia = () => ({ matches: false });
const modelByUri = new Map();
let activeModel = null;
const makeModel = (value, _language, uri) => {
  let text = value;
  const listeners = new Set();
  const model = {
    uri,
    getValue: () => text,
    setValue: (next) => { text = next; for (const listener of listeners) listener(); },
    onDidChangeContent: (listener) => {
      listeners.add(listener);
      return { dispose: () => listeners.delete(listener) };
    },
    dispose() {},
  };
  modelByUri.set(uri.toString(), model);
  return model;
};
globalThis.monaco = {
  Uri: { parse: (value) => ({ toString: () => value }) },
  MarkerSeverity: { Error: 8, Warning: 4, Info: 2 },
  editor: {
    create: () => ({
      setModel: (model) => { activeModel = model; },
      getModel: () => activeModel,
      getValue: () => activeModel?.getValue() || '',
      updateOptions() {}, setPosition() {}, revealLineInCenter() {}, focus() {}, dispose() {},
    }),
    getModel: (uri) => modelByUri.get(uri.toString()),
    createModel: makeModel,
    setModelMarkers() {},
  },
};

const alpha = { path: 'Alpha.cs', text: 'alpha original\n', sourceHash: 'alpha-hash-1' };
const beta = { path: 'Beta.cs', text: 'beta original\n', sourceHash: 'beta-hash-1' };
const serverFiles = new Map([[alpha.path, alpha], [beta.path, beta]]);
const saves = [];
const api = {
  async listFiles() {
    return [...serverFiles.values()].map((file) => ({ path: file.path, label: file.path }));
  },
  async getFile(path) { return { ...serverFiles.get(path) }; },
  async putFile(path, text, baseSourceHash) {
    const server = serverFiles.get(path);
    if (baseSourceHash !== server.sourceHash) {
      const error = new Error('Source changed on server.');
      error.status = 409;
      error.currentSourceHash = server.sourceHash;
      throw error;
    }
    saves.push({ path, text, baseSourceHash });
    server.text = text;
    server.sourceHash = path === 'Alpha.cs' ? 'alpha-hash-3' : 'beta-hash-3';
    return { ...server };
  },
  async compile() { return { success: true, diagnostics: [] }; },
};

const { mountEditor } = await import(pathToFileURL(editorModule).href);
const host = new Element('div');
const controller = await mountEditor(host, { api });
const shell = host.children[0];
const part = (role) => shell.querySelector(`[data-role="${role}"]`);
const alphaButton = () => part('files').querySelectorAll('button')[0];
const betaButton = () => part('files').querySelectorAll('button')[1];
const waitFor = async (predicate) => {
  for (let attempt = 0; attempt < 100; attempt += 1) {
    if (predicate()) return;
    await new Promise((resolve) => setTimeout(resolve, 0));
  }
  throw new Error('Timed out waiting for editor UI state.');
};

if (scenario === 'reload-conflict') {
  controller.editor.getModel().setValue('local unsaved draft\n');
  alpha.text = 'external server revision\n';
  alpha.sourceHash = 'alpha-hash-2';
  part('save').click();
  await waitFor(() => !part('conflict').hidden);
  assert.match(alphaButton().textContent, /\*/);

  part('reload').click();
  await waitFor(() => controller.editor.getValue() === 'external server revision\n');
  assert.equal(controller.getSourceHash(), 'alpha-hash-2');
  assert.doesNotMatch(alphaButton().textContent, /\*/);
  assert.equal(part('conflict').hidden, true);

  controller.editor.getModel().setValue('edit after reload\n');
  part('save').click();
  await waitFor(() => saves.length === 1);
  assert.deepEqual(saves[0], {
    path: 'Alpha.cs', text: 'edit after reload\n', baseSourceHash: 'alpha-hash-2',
  });
} else if (scenario === 'reselect-conflict') {
  controller.editor.getModel().setValue('local unsaved draft\n');
  alpha.text = 'external server revision\n';
  alpha.sourceHash = 'alpha-hash-2';
  part('save').click();
  await waitFor(() => !part('conflict').hidden);
  assert.equal(controller.getSourceHash(), 'alpha-hash-1');

  betaButton().click();
  await waitFor(() => controller.editor.getValue() === 'beta original\n');
  assert.equal(part('conflict').hidden, true);

  alphaButton().click();
  await waitFor(() => controller.editor.getValue() === 'local unsaved draft\n');
  assert.equal(part('conflict').hidden, false);
  assert.equal(controller.getSourceHash(), 'alpha-hash-1');
  assert.match(alphaButton().textContent, /\*/);
} else {
  throw new Error(`Unknown editor conflict scenario: ${scenario}`);
}

await controller.destroy();
console.log(`Editor conflict ${scenario} DOM scenario passed.`);
