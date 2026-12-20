const [port, baseUrl, expectedOptimizerId = ''] = process.argv.slice(2);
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
socket.addEventListener('message', (event) => {
  const message = JSON.parse(event.data.toString());
  if (!message.id) return;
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

try {
  await send('Page.enable');
  await send('Runtime.enable');
  await send('Page.navigate', { url: baseUrl });
  await waitFor('the dedicated Optimizer page',
    `location.pathname === '/optimizer/' && document.getElementById('nav-optimizer')?.getAttribute('aria-current') === 'page'`);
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

  if (expectedOptimizerId) {
    await waitFor('populated Optimizer attempts', `Boolean(
      document.querySelector('#optimizer-root select')?.value === ${JSON.stringify(expectedOptimizerId)}
      && document.querySelector('#optimizer-root tbody tr')
    )`);
  } else {
    await waitFor('empty Optimizer reason',
      `document.querySelector('#optimizer-root .opt-body')?.textContent.includes('No optimizer output beneath the configured results root.')`);
  }
  const state = await evaluate(`({
    path: location.pathname,
    selected: document.getElementById('nav-optimizer')?.getAttribute('aria-current'),
    optimizerRun: document.querySelector('#optimizer-root select')?.value || '',
    optimizerRows: document.querySelectorAll('#optimizer-root tbody tr').length,
    content: document.getElementById('optimizer-root')?.textContent || ''
  })`);
  if (state.path !== '/optimizer/' || state.selected !== 'page') {
    throw new Error(`The dedicated Optimizer page was not preserved after sign-in: ${JSON.stringify(state)}`);
  }
  if (expectedOptimizerId) {
    if (state.optimizerRun !== expectedOptimizerId) throw new Error(`Unexpected Optimizer run: ${state.optimizerRun}`);
    if (state.optimizerRows < 1) throw new Error('The populated Optimizer table has no rows.');
  } else if (!state.content.includes('No optimizer output beneath the configured results root.')) {
    throw new Error('The empty Optimizer view did not render after sign-in.');
  }
  console.log(`remote optimizer scenario passed: login (${expectedOptimizerId || 'empty'})`);
} finally {
  socket.close();
}
