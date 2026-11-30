// P5-E browser smoke driver. Drives the shipped /history/ page through Chrome DevTools
// Protocol with real mouse clicks (Input.dispatchMouseEvent). The page has no smoke hooks.
// Usage: node HistorySmokeDriver.mjs <devtools-port> <studio-base-url> <results-root> [mode]
// Modes: default | fail-late
// Node >= 22 (built-in WebSocket and fetch); no packages.
import { existsSync, readdirSync } from 'node:fs';
import { join } from 'node:path';

const [port, base, results, mode = 'default'] = process.argv.slice(2);
if (!port || !base || !results) {
  console.error('usage: node HistorySmokeDriver.mjs <devtools-port> <base-url> <results-root> [mode]');
  process.exit(2);
}

const step = (text) => console.log(`smoke: ${text}`);
const fail = (text) => { console.error(`smoke FAILED: ${text}`); process.exit(1); };

const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const page = targets.find((target) => target.type === 'page');
if (!page) fail('no page target');
const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });

let nextId = 0;
const pending = new Map();
const mutations = [];
const dialogs = [];
const dialogAcceptQueue = [];
let currentPhase = 'boot';

socket.onmessage = (message) => {
  const data = JSON.parse(message.data);
  if (data.id && pending.has(data.id)) {
    const { resolve, reject } = pending.get(data.id);
    pending.delete(data.id);
    if (data.error) reject(new Error(JSON.stringify(data.error))); else resolve(data.result);
  } else if (data.method === 'Network.requestWillBeSent') {
    const request = data.params.request;
    if (request.method !== 'GET' && request.method !== 'HEAD') {
      const url = new URL(request.url);
      mutations.push({
        method: request.method,
        path: url.pathname,
        search: url.search,
        phase: currentPhase
      });
    }
  } else if (data.method === 'Page.javascriptDialogOpening') {
    dialogs.push({ type: data.params.type, message: data.params.message, phase: currentPhase });
    const accept = dialogAcceptQueue.length ? dialogAcceptQueue.shift() : false;
    send('Page.handleJavaScriptDialog', { accept }).catch((error) => fail(String(error)));
  }
};

const send = (method, params = {}) => new Promise((resolve, reject) => {
  const id = ++nextId;
  pending.set(id, { resolve, reject });
  socket.send(JSON.stringify({ id, method, params }));
});

const evaluate = async (expression) => {
  const result = await send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (result.exceptionDetails) throw new Error(result.exceptionDetails.text);
  return result.result.value;
};

async function waitFor(description, predicate, seconds = 30) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    try {
      if (await predicate()) return;
    } catch { /* page navigating */ }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  fail(`timeout waiting for ${description}`);
}

async function waitForExpr(description, expression, seconds = 30) {
  await waitFor(description, async () => !!(await evaluate(expression)), seconds);
}

async function navigate(url) {
  await send('Page.navigate', { url });
  await waitForExpr('document ready', "document.readyState === 'complete'");
}

async function click(selector) {
  const box = await evaluate(`(() => {
    const node = document.querySelector(${JSON.stringify(selector)});
    if (!node) return null;
    const rect = node.getBoundingClientRect();
    return {
      x: rect.left + rect.width / 2,
      y: rect.top + rect.height / 2,
      disabled: !!node.disabled,
      hidden: node.hidden || rect.width === 0 || rect.height === 0
    };
  })()`);
  if (!box) fail(`${selector} missing`);
  if (box.disabled || box.hidden) fail(`${selector} is not clickable`);
  for (const type of ['mouseMoved', 'mousePressed', 'mouseReleased']) {
    await send('Input.dispatchMouseEvent', { type, x: box.x, y: box.y, button: 'left', clickCount: 1 });
  }
}

const phaseMutations = (phase) => mutations.filter((item) => item.phase === phase);
const sleep = (ms) => new Promise((resolve) => setTimeout(resolve, ms));

await send('Page.enable');
await send('Runtime.enable');
await send('Network.enable');

// 1. Navigation / filter / compare alone must not mutate anything.
currentPhase = 'read-only';
await navigate(`${base}/history/index.html`);
await waitForExpr('run rows', 'document.querySelectorAll("#run-table tbody tr").length >= 2');
await waitForExpr('delete buttons', 'document.querySelectorAll(".delete-run").length >= 2');
await sleep(400);
if (phaseMutations('read-only').length) {
  fail(`navigation issued mutations: ${JSON.stringify(phaseMutations('read-only'))}`);
}
step('page loaded with no mutation');

currentPhase = 'filter';
await evaluate('document.getElementById("filter-sort").value = "id-asc"');
await click('#filters button[type="submit"]');
await waitForExpr('filtered list', 'document.getElementById("list-status").textContent.includes("imported run")');
await sleep(200);
if (phaseMutations('filter').length) {
  fail(`filter issued mutations: ${JSON.stringify(phaseMutations('filter'))}`);
}
step('filter refresh was read-only');

currentPhase = 'compare';
const firstId = await evaluate(`(() => {
  const a = document.querySelector('input[name="run-a"]');
  a.checked = true;
  a.dispatchEvent(new Event('change', { bubbles: true }));
  return a.value;
})()`);
await evaluate(`(() => {
  const other = [...document.querySelectorAll('input[name="run-b"]')]
    .find((node) => node.value !== ${JSON.stringify(firstId)});
  other.checked = true;
  other.dispatchEvent(new Event('change', { bubbles: true }));
  return other.value;
})()`);
await waitForExpr('compare enabled', '!document.getElementById("compare").disabled');
await click('#compare');
await waitForExpr('coverage table', '!!document.querySelector("#comparison table")');
const coverage = await evaluate('document.getElementById("comparison").textContent');
if (!coverage.includes('Coverage') || !coverage.includes('Exact join')) {
  fail('coverage was not rendered before comparison details');
}
await sleep(200);
if (phaseMutations('compare').length) {
  fail(`compare issued mutations: ${JSON.stringify(phaseMutations('compare'))}`);
}
step('compare rendered coverage with no mutation');

// 2. Cancelled first confirmation never reaches POST /delete-token.
currentPhase = 'cancel-first';
const beforeDeleteButtons = await evaluate('document.querySelectorAll(".delete-run").length');
const dialogsBeforeCancel = dialogs.length;
dialogAcceptQueue.push(false);
await click('.delete-run');
await waitFor('first cancel dialog', async () => dialogs.length > dialogsBeforeCancel);
await sleep(300);
if (phaseMutations('cancel-first').length) {
  fail(`cancelled first confirm still mutated: ${JSON.stringify(phaseMutations('cancel-first'))}`);
}
if (await evaluate('document.querySelectorAll(".delete-run").length') !== beforeDeleteButtons) {
  fail('cancelled delete changed the list');
}
step('first cancellation issued no mutation');

// 3. Cancelled second confirmation may POST for a token, but never DELETE.
currentPhase = 'cancel-second';
const dialogsBeforeSecond = dialogs.length;
dialogAcceptQueue.push(true, false);
await click('.delete-run');
await waitFor('second cancel dialogs', async () => dialogs.length >= dialogsBeforeSecond + 2);
await sleep(400);
const cancelSecond = phaseMutations('cancel-second');
if (cancelSecond.some((item) => item.method === 'DELETE')) {
  fail(`second cancellation reached DELETE: ${JSON.stringify(cancelSecond)}`);
}
if (!cancelSecond.some((item) => item.method === 'POST' && item.path.includes('/delete-token'))) {
  fail(`second cancellation did not request a token: ${JSON.stringify(cancelSecond)}`);
}
if (cancelSecond.some((item) => /token=/i.test(item.search) || /[0-9a-f]{64}/i.test(item.search))) {
  fail(`token appeared in a URL during cancel-second: ${JSON.stringify(cancelSecond)}`);
}
if (await evaluate('document.querySelectorAll(".delete-run").length') !== beforeDeleteButtons) {
  fail('second cancellation removed a row');
}
step('second cancellation stopped before DELETE');

// 4. Two accepted confirms delete exactly one disposable run; DELETE URL stays query-free.
currentPhase = 'delete';
const beforeEntries = readdirSync(results).filter((name) => !name.startsWith('.')).sort();
const dialogsBeforeDelete = dialogs.length;
dialogAcceptQueue.push(true, true);
await click('.delete-run');
await waitFor('confirmed dialogs', async () => dialogs.length >= dialogsBeforeDelete + 2);
await waitForExpr('row removed', `document.querySelectorAll(".delete-run").length === ${beforeDeleteButtons - 1}`);
await sleep(300);
const afterEntries = readdirSync(results).filter((name) => !name.startsWith('.')).sort();
if (beforeEntries.length - afterEntries.length !== 1) {
  fail(`expected one retired run folder, before=${beforeEntries} after=${afterEntries}`);
}
const trash = join(results, '.studio-trash');
if (!existsSync(trash) || readdirSync(trash).length !== 1) {
  fail('deleted run was not retained in .studio-trash');
}
const deletes = phaseMutations('delete').filter((item) => item.method === 'DELETE');
if (deletes.length !== 1) fail(`expected exactly one DELETE, saw ${JSON.stringify(deletes)}`);
if (deletes[0].search) fail(`DELETE carried a query string: ${deletes[0].search}`);
const posts = phaseMutations('delete').filter((item) => item.method === 'POST');
if (posts.length !== 1 || !posts[0].path.includes('/delete-token')) {
  fail(`delete phase POST set unexpected: ${JSON.stringify(posts)}`);
}
if (mutations.some((item) => /token=/i.test(item.search) || /[0-9a-f]{64}/i.test(item.search))) {
  fail(`a confirmation token appeared in a logged URL: ${JSON.stringify(mutations)}`);
}
step('confirmed delete moved exactly one run into the trash');

if (mode === 'fail-late') {
  fail('injected late assertion failure');
}

socket.close();
console.log('smoke driver passed');
process.exit(0);
