// PR4 migration of the editor auth smoke: the old shell (js/shell.js) that retried the editor
// mount after login is removed, so this drives the retained shared module directly — the same
// mountEditor call a host page makes. It proves: a 401 announces studio:auth-required, a fresh
// mount after a successful login renders the file list, and an explicit fixture:false option
// overrides a ?fixture=1 query flag (the real API is used, not the in-browser mock).
import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';

const [editorModule, apiModule] = process.argv.slice(2);
if (!editorModule || !apiModule) throw new Error('Expected editor and API module paths.');

class Element {
  constructor(tag = 'div') {
    this.tagName = tag.toUpperCase();
    this.children = [];
    this.listeners = new Map();
    this.dataset = {};
    this.classList = { toggle() {} };
    this.hidden = false;
    this.checked = false;
    this.textContent = '';
    this._html = '';
  }
  set innerHTML(html) {
    this._html = html;
    this.roles = new Map();
    for (const match of html.matchAll(/<([a-z]+)[^>]*data-role="([^"]+)"[^>]*>/g)) {
      const element = new Element(match[1]);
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
    const result = [];
    const visit = (element) => {
      if (element.tagName === 'BUTTON') result.push(element);
      for (const child of element.children) visit(child);
    };
    visit(this);
    return result;
  }
  appendChild(child) { this.children.push(child); return child; }
  replaceChildren(...children) { this.children = children; }
  addEventListener(name, callback) {
    if (!this.listeners.has(name)) this.listeners.set(name, []);
    this.listeners.get(name).push(callback);
  }
  setAttribute(name, value) { this[name] = value; }
}

const listeners = new Map();
const location = { href: 'http://127.0.0.1/workspace/?fixture=1', search: '?fixture=1', hostname: '127.0.0.1' };
const window = {
  location,
  history: { replaceState() {} },
  addEventListener(name, callback) {
    if (!listeners.has(name)) listeners.set(name, []);
    listeners.get(name).push(callback);
  },
  dispatchEvent(event) {
    for (const callback of listeners.get(event.type) || []) callback(event);
    return true;
  },
};
globalThis.window = window;
globalThis.location = location;
const elements = new Map([
  ['editor-root', new Element('div')],
]);
globalThis.document = {
  cookie: '',
  createElement: (tag) => new Element(tag),
  getElementById: (id) => elements.get(id),
  head: new Element('head'),
};
globalThis.require = { config() {} };
globalThis.matchMedia = () => ({ matches: false });
let activeModel = null;
const models = new Map();
globalThis.monaco = {
  Uri: { parse: (value) => ({ toString: () => value }) },
  MarkerSeverity: { Error: 8, Warning: 4, Info: 2 },
  editor: {
    create: () => ({
      setModel(model) { activeModel = model; },
      getModel: () => activeModel,
      getValue: () => activeModel?.getValue() || '',
      updateOptions() {}, setPosition() {}, revealLineInCenter() {}, focus() {}, dispose() {},
    }),
    getModel: (uri) => models.get(uri.toString()),
    createModel(value, _language, uri) {
      let text = value;
      const model = {
        uri,
        getValue: () => text,
        setValue: (next) => { text = next; },
        onDidChangeContent: () => ({ dispose() {} }),
        dispose() {},
      };
      models.set(uri.toString(), model);
      return model;
    },
    setModelMarkers() {},
  },
};

let listCalls = 0;
const authRequired = [];
globalThis.fetch = async (input, init = {}) => {
  const url = new URL(input, location.href);
  if (url.pathname === '/api/editor/files') {
    listCalls += 1;
    if (listCalls === 1) return new Response(JSON.stringify({ error: 'sign in' }), {
      status: 401, headers: { 'content-type': 'application/json' },
    });
    return new Response(JSON.stringify({ files: ['Alpha.cs'] }), {
      status: 200, headers: { 'content-type': 'application/json' },
    });
  }
  if (url.pathname === '/api/editor/files/Alpha.cs') {
    return new Response(JSON.stringify({ path: 'Alpha.cs', text: 'class Alpha {}\n', sourceHash: 'hash-1' }), {
      status: 200, headers: { 'content-type': 'application/json' },
    });
  }
  if (url.pathname === '/api/auth/login') {
    return new Response(JSON.stringify({ success: true }), {
      status: 200, headers: { 'content-type': 'application/json' },
    });
  }
  throw new Error(`Unexpected request: ${init.method || 'GET'} ${url.pathname}`);
};

const { mountEditor } = await import(pathToFileURL(editorModule).href);
const { login } = await import(pathToFileURL(apiModule).href);

window.addEventListener('studio:auth-required', async (event) => {
  authRequired.push(event.detail?.url ?? '');
  await login('test credential');
});

// First mount: the files list answers 401, the module announces it and the mount fails.
let firstError = null;
try {
  await mountEditor(elements.get('editor-root'), { fixture: false });
} catch (error) {
  firstError = error;
}
assert.equal(firstError?.status, 401, 'the first mount must fail with the 401');
assert.equal(authRequired.length, 1, 'the 401 must announce studio:auth-required');
assert.match(authRequired[0], /\/api\/editor\/files$/, 'the announcement names the refused url');

// After the login the same mount call succeeds and renders the list from the real API.
const controller = await mountEditor(elements.get('editor-root'), { fixture: false });
assert.equal(listCalls, 2, 'the real API was used despite the ?fixture=1 query flag');
// The stub's innerHTML setter parks data-role elements in the shell's roles map, so read the
// rendered list and status through the mounted shell (editor-root's first child).
const shell = elements.get('editor-root').children[0];
const buttons = shell.querySelector('[data-role="files"]').querySelectorAll('button');
assert.ok(buttons.some((button) => button.dataset.path === 'Alpha.cs'),
  'the file list renders after login');
assert.match(shell.querySelector('[data-role="status"]').textContent, /Loaded Alpha\.cs/);
controller.destroy();
console.log('Editor announced the 401, mounted after real login and ignored the fixture query flag.');
