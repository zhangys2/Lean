import assert from 'node:assert/strict';
import { pathToFileURL } from 'node:url';

const [shellModule, editorModule, apiModule] = process.argv.slice(2);
if (!shellModule || !editorModule || !apiModule) throw new Error('Expected shell, editor, and API module paths.');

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
const location = { href: 'http://127.0.0.1/?view=editor&fixture=1', search: '?view=editor&fixture=1', hostname: '127.0.0.1' };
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
  ['view-tab-results', new Element('button')],
  ['view-tab-editor', new Element('button')],
  ['view-results', new Element('section')],
  ['view-editor', new Element('section')],
  ['editor-view-status', new Element('span')],
  ['editor-root', new Element('div')],
]);
globalThis.document = {
  cookie: '',
  createElement: (tag) => new Element(tag),
  getElementById: (id) => elements.get(id),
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

window.addEventListener('studio:auth-required', async () => {
  const { login } = await import(pathToFileURL(apiModule).href);
  await login('test credential');
});
await import(pathToFileURL(shellModule).href);
for (let attempt = 0; attempt < 100; attempt += 1) {
  if (listCalls === 2 && elements.get('editor-root').children.length) break;
  await new Promise((resolve) => setTimeout(resolve, 0));
}
assert.equal(listCalls, 2, 'the editor should retry its API load after successful authentication');
assert.match(elements.get('editor-view-status').textContent, /^$/);
console.log('Editor retried after real login API success and ignored the fixture query flag.');
