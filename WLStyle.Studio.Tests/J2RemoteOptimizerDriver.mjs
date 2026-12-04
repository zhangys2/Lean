const [port, baseUrl, expectedOptimizerId = '', scenario = 'login'] = process.argv.slice(2);
const credential = process.env.J2_STUDIO_CREDENTIAL;
if (!port || !baseUrl || !credential) throw new Error('DevTools port, base URL, and test credential are required.');

const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const page = targets.find((target) => target.type === 'page');
if (!page) throw new Error('No Chromium page target.');
const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((resolve, reject) => {
  socket.addEventListener('open', resolve, { once: true });
  socket.addEventListener('error', reject, { once: true });
});

let nextId = 0;
const pending = new Map();
const heldResults = [];
const networkFinished = new Set();
let fetchMode = '';
let heldAuthResponse = false;
socket.addEventListener('message', (event) => {
  const message = JSON.parse(event.data.toString());
  if (!message.id) {
    if (message.method === 'Network.loadingFinished') {
      networkFinished.add(message.params.requestId);
    } else if (message.method === 'Fetch.requestPaused') {
      const request = message.params;
      const isResults = new URL(request.request.url).pathname === '/api/results';
      const holdLateAuth = fetchMode === 'late-auth' && !heldAuthResponse
        && isResults && request.responseStatusCode === 401;
      const holdRefresh = (fetchMode === 'tab-refresh' || fetchMode === 'overlap-refresh')
        && isResults;
      if (holdLateAuth || holdRefresh) {
        heldResults.push(request);
        if (holdLateAuth) heldAuthResponse = true;
      } else {
        void send('Fetch.continueRequest', { requestId: request.requestId }).catch((error) => {
          console.error(`Could not continue intercepted request: ${error.message}`);
        });
      }
    }
    return;
  }
  const request = pending.get(message.id);
  if (!request) return;
  pending.delete(message.id);
  if (message.error) request.reject(new Error(message.error.message));
  else request.resolve(message.result);
});

const send = (method, params = {}) => new Promise((resolve, reject) => {
  const id = ++nextId;
  pending.set(id, { resolve, reject });
  socket.send(JSON.stringify({ id, method, params }));
});
const evaluate = async (expression) => {
  const response = await send('Runtime.evaluate', {
    expression,
    returnByValue: true,
    awaitPromise: true
  });
  if (response.exceptionDetails) {
    throw new Error(response.exceptionDetails.exception?.description || 'Page evaluation failed.');
  }
  return response.result?.value;
};
async function waitFor(description, expression, seconds = 20) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    if (await evaluate(expression)) return;
    await new Promise((resolve) => setTimeout(resolve, 50));
  }
  throw new Error(`Timed out waiting for ${description}.`);
}
async function waitForHeld(count, seconds = 20) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    if (heldResults.length >= count) return heldResults.slice(0, count);
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
  throw new Error(`Timed out waiting for ${count} intercepted result response(s); got ${heldResults.length}.`);
}
async function waitForNetwork(ids, seconds = 10) {
  const deadline = Date.now() + seconds * 1000;
  while (Date.now() < deadline) {
    if (ids.every((id) => id && networkFinished.has(id))) return;
    await new Promise((resolve) => setTimeout(resolve, 10));
  }
  throw new Error(`Timed out waiting for network completion: ${ids.join(', ')}`);
}
async function enableResultInterception(mode) {
  fetchMode = mode;
  await send('Fetch.enable', {
    patterns: [{ urlPattern: '*api/results*', requestStage: 'Response' }]
  });
}
async function continueHeld(request) {
  await send('Fetch.continueRequest', { requestId: request.requestId });
}
async function fulfillHeld(request, rows) {
  await send('Fetch.fulfillRequest', {
    requestId: request.requestId,
    responseCode: 200,
    responseHeaders: [{ name: 'Content-Type', value: 'application/json' }],
    body: Buffer.from(JSON.stringify(rows)).toString('base64')
  });
}
async function signIn() {
  await waitFor('remote authentication prompt',
    `Boolean(document.getElementById('login-overlay') && !document.getElementById('login-overlay').hidden)`);
  await evaluate(`(() => {
    const input = document.getElementById('login-credential');
    const form = document.getElementById('login-form');
    if (!input || !form) throw new Error('Login form is absent.');
    input.value = ${JSON.stringify(credential)};
    form.requestSubmit();
    return true;
  })()`);
  await waitFor('successful sign-in', `Boolean(document.getElementById('login-overlay')?.hidden)`);
  await waitFor('post-login result loader',
    `document.getElementById('result-status')?.textContent === 'No result selected'`);
}

try {
  await send('Page.enable');
  await send('Runtime.enable');
  await send('Network.enable');
  if (scenario === 'late-auth') await enableResultInterception('late-auth');
  const hash = scenario === 'tab-refresh' || scenario === 'overlap-refresh' ? '#metrics' : '#optimizer';
  await send('Page.navigate', { url: `${baseUrl}${hash}` });
  if (scenario === 'late-auth') {
    await waitForHeld(1);
    if (heldResults[0].responseStatusCode !== 401) {
      throw new Error(`Expected the delayed startup result request to be 401, got ${heldResults[0].responseStatusCode}.`);
    }
  }
  await signIn();

  if (scenario === 'late-auth') {
    const delayed = heldResults[0];
    await continueHeld(delayed);
    await waitForNetwork([delayed.networkId]);
    const state = await evaluate(`({
      overlayHidden: document.getElementById('login-overlay')?.hidden,
      errorHidden: document.getElementById('error')?.hidden,
      status: document.getElementById('result-status')?.textContent,
      selected: document.querySelector('[data-tab="optimizer"]')?.getAttribute('aria-selected'),
      hash: window.location.hash
    })`);
    if (!state.overlayHidden) throw new Error('A pre-login 401 reopened the blocking sign-in overlay.');
    if (!state.errorHidden) throw new Error('A pre-login 401 published a stale error.');
    if (state.status !== 'No result selected') throw new Error(`Unexpected post-login status: ${state.status}`);
    if (state.selected !== 'true' || state.hash !== '#optimizer') throw new Error('The optimizer view was overwritten.');
  } else if (scenario === 'tab-refresh') {
    if (await evaluate(`window.location.hash !== '#metrics' || document.querySelector('[data-tab="metrics"]')?.getAttribute('aria-selected') !== 'true'`)) {
      throw new Error('Metrics was not the active tab before Refresh.');
    }
    await enableResultInterception('tab-refresh');
    await evaluate(`document.getElementById('refresh').click()`);
    const [refresh] = await waitForHeld(1);
    await evaluate(`document.querySelector('[data-tab="optimizer"]').click()`);
    await waitFor('optimizer selected while refresh is pending',
      `window.location.hash === '#optimizer' && document.querySelector('[data-tab="optimizer"]')?.getAttribute('aria-selected') === 'true'`);
    await continueHeld(refresh);
    await waitForNetwork([refresh.networkId]);
    const state = await evaluate(`({
      hash: window.location.hash,
      selected: document.querySelector('[data-tab="optimizer"]')?.getAttribute('aria-selected'),
      status: document.getElementById('result-status')?.textContent
    })`);
    if (state.hash !== '#optimizer' || state.selected !== 'true') {
      throw new Error(`Refresh restored an old tab: hash=${state.hash}, selected=${state.selected}`);
    }
    if (state.status !== 'No result selected') throw new Error(`Unexpected result status: ${state.status}`);
  } else if (scenario === 'overlap-refresh') {
    await enableResultInterception('overlap-refresh');
    await evaluate(`document.getElementById('refresh').click()`);
    await evaluate(`document.getElementById('refresh').click()`);
    const [older, newest] = await waitForHeld(2);
    await fulfillHeld(newest, [{ id: 'newest', label: 'Newest list' }]);
    await fulfillHeld(older, [{ id: 'older', label: 'Older list' }]);
    await waitForNetwork([newest.networkId, older.networkId]);
    const state = await evaluate(`({
      options: Array.from(document.querySelectorAll('#result-select option')).map((option) => option.value),
      buttons: Array.from(document.querySelectorAll('#result-list button')).map((button) => button.textContent),
      status: document.getElementById('result-status')?.textContent
    })`);
    if (JSON.stringify(state.options) !== JSON.stringify(['newest'])) {
      throw new Error(`Overlapping refreshes left stale or duplicate options: ${JSON.stringify(state.options)}`);
    }
    if (JSON.stringify(state.buttons) !== JSON.stringify(['Newest list'])) {
      throw new Error(`Overlapping refreshes left stale or duplicate rows: ${JSON.stringify(state.buttons)}`);
    }
    if (state.status !== 'No result selected') throw new Error(`Unexpected result status: ${state.status}`);
  } else if (scenario === 'login') {
    const initiallySelected = await evaluate(
      `document.querySelector('[data-tab="optimizer"]')?.getAttribute('aria-selected') === 'true'`);
    if (!initiallySelected) throw new Error('The optimizer hash was not activated before sign-in.');
    if (expectedOptimizerId) {
      await waitFor('populated optimizer attempts', `Boolean(
        document.querySelector('#optimizer-root select')?.value === ${JSON.stringify(expectedOptimizerId)}
        && document.querySelector('#optimizer-root tbody tr')
      )`);
    } else {
      await waitFor('empty optimizer reason',
        `document.getElementById('panel-optimizer')?.textContent.includes('No optimizer output beneath the configured results root.')`);
    }
    const state = await evaluate(`({
      selected: document.querySelector('[data-tab="optimizer"]')?.getAttribute('aria-selected'),
      hash: window.location.hash,
      resultId: document.getElementById('result-select')?.value || '',
      status: document.getElementById('result-status')?.textContent,
      optimizerRun: document.querySelector('#optimizer-root select')?.value || '',
      optimizerRows: document.querySelectorAll('#optimizer-root tbody tr').length,
      content: document.getElementById('panel-optimizer')?.textContent || ''
    })`);
    if (state.selected !== 'true' || state.hash !== '#optimizer') throw new Error('The optimizer deep link was not preserved after sign-in.');
    if (state.resultId !== '') throw new Error(`A result was selected: ${state.resultId}`);
    if (state.status !== 'No result selected') throw new Error(`Unexpected result status: ${state.status}`);
    if (expectedOptimizerId) {
      if (state.optimizerRun !== expectedOptimizerId) throw new Error(`Unexpected optimizer run: ${state.optimizerRun}`);
      if (state.optimizerRows < 1) throw new Error('The populated optimizer table has no rows.');
    } else if (!state.content.includes('No optimizer output beneath the configured results root.')) {
      throw new Error('The no-result optimizer view did not render after sign-in.');
    }
  } else {
    throw new Error(`Unknown browser scenario: ${scenario}`);
  }
  console.log(`remote optimizer scenario passed: ${scenario} (${expectedOptimizerId || 'empty'})`);
} finally {
  if (fetchMode) await send('Fetch.disable').catch(() => {});
  socket.close();
}
