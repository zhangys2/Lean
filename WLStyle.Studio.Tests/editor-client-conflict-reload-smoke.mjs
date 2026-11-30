import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';

const [editorModule] = process.argv.slice(2);
if (!editorModule) throw new Error('Expected editor module path.');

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

const server = { path: 'Alpha.cs', text: 'alpha original\n', sourceHash: 'alpha-hash-1' };
const saves = [];
const api = {
  async listFiles() { return [{ path: server.path, label: server.path }]; },
  async getFile() { return { ...server }; },
  async putFile(path, text, baseSourceHash) {
    if (baseSourceHash !== server.sourceHash) {
      const error = new Error('Source changed on server.');
      error.status = 409;
      error.currentSourceHash = server.sourceHash;
      throw error;
    }
    saves.push({ path, text, baseSourceHash });
    server.text = text;
    server.sourceHash = 'alpha-hash-3';
    return { path, text, sourceHash: server.sourceHash };
  },
  async compile() { return { success: true, diagnostics: [] }; },
};

const { mountEditor } = await import(pathToFileURL(editorModule).href);
const host = new Element('div');
const controller = await mountEditor(host, { api });
const shell = host.children[0];
const part = (role) => shell.querySelector(`[data-role="${role}"]`);
const alphaButton = () => part('files').querySelectorAll('button')[0];
const waitFor = async (predicate) => {
  for (let attempt = 0; attempt < 100; attempt += 1) {
    if (predicate()) return;
    await new Promise((resolve) => setTimeout(resolve, 0));
  }
  throw new Error('Timed out waiting for editor UI state.');
};

controller.editor.getModel().setValue('local unsaved draft\n');
server.text = 'external server revision\n';
server.sourceHash = 'alpha-hash-2';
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
await controller.destroy();
console.log('Editor conflict reload DOM scenario passed.');
