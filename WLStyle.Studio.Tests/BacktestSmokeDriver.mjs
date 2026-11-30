// P5-B browser smoke driver. Drives the shipped backtest page through the Chrome DevTools
// Protocol with real mouse clicks (Input.dispatchMouseEvent); the page has no test hooks.
// Usage: node BacktestSmokeDriver.mjs <devtools-port> <studio-base-url> <results-root>
// Node >= 22 (built-in WebSocket and fetch); no packages.
import { existsSync, writeFileSync } from 'node:fs';
import { join } from 'node:path';

const [port, base, results] = process.argv.slice(2);
if (!port || !base || !results) {
  console.error('usage: node BacktestSmokeDriver.mjs <devtools-port> <base-url> <results-root>');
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
const posts = [];
socket.onmessage = (message) => {
  const data = JSON.parse(message.data);
  if (data.id && pending.has(data.id)) {
    const { resolve, reject } = pending.get(data.id);
    pending.delete(data.id);
    if (data.error) reject(new Error(JSON.stringify(data.error))); else resolve(data.result);
  } else if (data.method === 'Fetch.requestPaused') {
    onPaused(data.params);
  } else if (data.method === 'Network.requestWillBeSent' && data.params.request.method !== 'GET') {
    posts.push(new URL(data.params.request.url).pathname);
  }
};
// Replaces one event-stream response with a large replay: a gap frame, then more events than
// the page's 50-entry list holds. Only the first stream request is intercepted.
let intercepted = 0;
function replayBody() {
  let body = 'event: gap\ndata: {"from":1,"to":40}\n\n';
  for (let sequence = 41; sequence <= 100; sequence++) {
    const event = { sequence, atUtc: new Date().toISOString(), phase: 'running', level: 'info',
      code: 'output-progress', counters: { lines: sequence } };
    body += `id: ${sequence}\nevent: phase\ndata: ${JSON.stringify(event)}\n\n`;
  }
  return Buffer.from(body).toString('base64');
}
function onPaused(params) {
  if (params.request.url.includes('/events') && intercepted++ === 0) {
    send('Fetch.fulfillRequest', { requestId: params.requestId, responseCode: 200,
      responseHeaders: [{ name: 'Content-Type', value: 'text/event-stream' }], body: replayBody() })
      .then(() => send('Fetch.disable'));
  } else {
    send('Fetch.continueRequest', { requestId: params.requestId });
  }
}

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

async function waitFor(description, expression, seconds = 30) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    try {
      const value = await evaluate(expression);
      if (value) return value;
    } catch { /* page navigating */ }
    await new Promise((resolve) => setTimeout(resolve, 100));
  }
  fail(`timed out waiting for ${description}`);
}

async function navigate(url) {
  await send('Page.navigate', { url });
  await waitFor(`load of ${url}`, 'document.readyState === "complete"');
}

/** A real click: the mouse is pressed and released at the element's on-screen centre. */
async function click(selector) {
  const box = await evaluate(`(() => {
    const element = document.querySelector(${JSON.stringify(selector)});
    if (!element) return null;
    element.scrollIntoView({ block: 'center' });
    const rect = element.getBoundingClientRect();
    return { x: rect.left + rect.width / 2, y: rect.top + rect.height / 2,
             disabled: !!element.disabled, hidden: element.classList.contains('hidden') };
  })()`);
  if (!box) fail(`no element ${selector}`);
  if (box.disabled || box.hidden) fail(`${selector} is not clickable`);
  for (const type of ['mouseMoved', 'mousePressed', 'mouseReleased']) {
    await send('Input.dispatchMouseEvent', { type, x: box.x, y: box.y, button: 'left', clickCount: 1 });
  }
}

/** Chooses a strategy with real key presses on the focused <select> (no value assignment). */
async function chooseStrategy(typeName) {
  const count = await evaluate('document.getElementById("strategy").options.length');
  await evaluate('document.getElementById("strategy").focus()');
  for (const key of ['Home']) {
    await send('Input.dispatchKeyEvent', { type: 'keyDown', key, code: key, windowsVirtualKeyCode: 36 });
    await send('Input.dispatchKeyEvent', { type: 'keyUp', key, code: key, windowsVirtualKeyCode: 36 });
  }
  for (let index = 0; index <= count; index++) {
    if (await evaluate(`document.getElementById("strategy").value === ${JSON.stringify(typeName)}`)) return;
    await send('Input.dispatchKeyEvent', { type: 'keyDown', key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40 });
    await send('Input.dispatchKeyEvent', { type: 'keyUp', key: 'ArrowDown', code: 'ArrowDown', windowsVirtualKeyCode: 40 });
  }
  fail(`could not choose ${typeName} with the keyboard`);
}

const strategy = 'QuantConnect.Algorithm.CSharp.WLStyle.WLPhase4ScoreCardRegressionAlgorithm';
const text = (selector) => evaluate(`document.querySelector(${JSON.stringify(selector)})?.textContent ?? ''`);
const runLine = () => text('#run-id');
const runIdOf = (line) => (line.match(/Run (run-[0-9A-Za-z-]+)/) || [])[1];

await send('Page.enable');
await send('Runtime.enable');
await send('Network.enable');

// 1. Navigation alone must not mutate anything.
await navigate(`${base}/backtest/index.html`);
await waitFor('strategy catalog', 'document.querySelectorAll("#strategy option").length > 0');
await chooseStrategy(strategy);
await waitFor('runnable strategy', '!document.getElementById("start").disabled');
await new Promise((resolve) => setTimeout(resolve, 1000));
if (posts.length) fail(`navigation issued mutations: ${posts.join(', ')}`);
if (!(await text('#settings')).includes('fixed by strategy')) fail('fixed-by-strategy labels missing');
step('page loaded with no mutation');

// 2. Start by clicking; watch the run reach running.
await click('#start');
const firstLine = await waitFor('first run running', `(() => {
  const line = document.getElementById('run-id').textContent;
  return /— running/.test(line) ? line : '';
})()`);
const first = runIdOf(firstLine);
if (!first) fail('no run id after Start');
step(`started ${first} by click`);

// 3. A rejected second Start must not stop monitoring the active run.
await click('#start');
await waitFor('409 for the second start', 'document.getElementById("form-error").textContent.includes("another-run-active")');
if (runIdOf(await runLine()) !== first) fail('panel switched away from the active run');
writeFileSync(join(results, first, 'release'), '1');
await waitFor('first run completed after the rejected resubmit',
  `document.getElementById('run-id').textContent.includes(${JSON.stringify(first + ' — completed')})`);
const events = await text('#events');
for (const code of ['process-started', 'run-completed']) {
  if (!events.includes(code)) fail(`event ${code} not shown`);
}
step('rejected resubmit kept monitoring; run completed');

// 4. Open the result in the viewer by clicking the link.
await waitFor('result link', '!document.getElementById("result-link").classList.contains("hidden")');
await click('#result-link');
await waitFor('viewer loaded the run', `(document.getElementById('result-status')?.textContent || '')
  .includes(${JSON.stringify('Loaded ' + first)})`);
if (!new URL(await evaluate('location.href')).search.includes(`result=${first}`)) fail('viewer URL lacks the run');
step('viewer opened the completed run');

// 5. Start another run by clicking, then cancel it by clicking.
posts.length = 0;
await navigate(`${base}/backtest/index.html`);
await waitFor('strategy catalog', 'document.querySelectorAll("#strategy option").length > 0');
await chooseStrategy(strategy);
await waitFor('runnable strategy', '!document.getElementById("start").disabled');
if (posts.length) fail(`navigation issued mutations: ${posts.join(', ')}`);
await click('#start');
const secondLine = await waitFor('second run running', `(() => {
  const line = document.getElementById('run-id').textContent;
  return /— running/.test(line) ? line : '';
})()`);
const second = runIdOf(secondLine);
if (!second || second === first) fail('second run id missing');
await waitFor('cancel enabled', '!document.getElementById("cancel").disabled');
await click('#cancel');
await waitFor('cancelled', `document.getElementById('run-id').textContent.includes(${JSON.stringify(second + ' — cancelled')})`);
if (!(await evaluate('document.getElementById("result-link").classList.contains("hidden")'))) {
  fail('a cancelled run offers a result link');
}
if (existsSync(join(results, second, 'result.json'))) fail('cancelled run has a result');
if (!posts.some((path) => path.endsWith(`/api/runs/${second}/cancel`))) fail('cancel was not issued by the click');
step('cancel by click; not completed');

// 6. A long replay must not scroll the gap notice away: it is pinned outside the list.
await navigate(`${base}/backtest/index.html`);
await waitFor('strategy catalog', 'document.querySelectorAll("#strategy option").length > 0');
await chooseStrategy(strategy);
await waitFor('runnable strategy', '!document.getElementById("start").disabled');
await send('Fetch.enable', { patterns: [{ urlPattern: '*/events*', requestStage: 'Request' }] });
await click('#start');
await waitFor('replayed events fill the list', 'document.querySelectorAll("#events li").length >= 50');
const gap = await waitFor('pinned gap note', `(() => {
  const note = document.getElementById('gap-note');
  return note && !note.classList.contains('hidden') ? note.textContent : '';
})()`);
if (!gap.includes('1–40')) fail(`gap note does not name the missing range: ${gap}`);
if (await evaluate('[...document.querySelectorAll("#events li")].some((item) => item.textContent.includes("1–40"))')) {
  fail('the in-list gap line should have scrolled out of the 50-entry list in this replay');
}
const third = runIdOf(await waitFor('third run id', 'document.getElementById("run-id").textContent.includes("run-") ? document.getElementById("run-id").textContent : ""'));
writeFileSync(join(results, third, 'release'), '1');
await waitFor('third run completed', `document.getElementById('run-id').textContent.includes(${JSON.stringify(third + ' — completed')})`);
if (!(await text('#gap-note')).includes('1–40')) fail('the gap notice disappeared');
step('long replay keeps the pinned gap notice visible');

socket.close();
console.log('smoke driver passed');
process.exit(0);
