const [port, appPort, scenario = 'desktop'] = process.argv.slice(2);
if (!port || !appPort || !['desktop', 'phone'].includes(scenario)) {
  throw new Error('usage: browser_driver.mjs <cdp-port> <streamlit-port> <desktop|phone>');
}
const width = scenario === 'phone' ? 400 : 1600;
const height = scenario === 'phone' ? 1200 : 1600;
const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const page = targets.find((target) => target.type === 'page');
if (!page) throw new Error('Chromium has no page target');
const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((resolve, reject) => { socket.onopen = resolve; socket.onerror = reject; });
let id = 0;
const pending = new Map();
const errors = [];
socket.onmessage = ({ data }) => {
  const message = JSON.parse(data);
  if (message.id && pending.has(message.id)) {
    const { resolve, reject } = pending.get(message.id);
    pending.delete(message.id);
    if (message.error) reject(new Error(JSON.stringify(message.error))); else resolve(message.result);
  } else if (message.method === 'Runtime.exceptionThrown') {
    errors.push(JSON.stringify(message.params.exceptionDetails).slice(0, 500));
  } else if (message.method === 'Runtime.consoleAPICalled' && message.params.type === 'error') {
    errors.push(message.params.args.map((arg) => arg.value ?? arg.description ?? '').join(' ').slice(0, 500));
  } else if (message.method === 'Log.entryAdded' && message.params.entry.level === 'error' && message.params.entry.source !== 'network') {
    errors.push(message.params.entry.text.slice(0, 500));
  }
};
const send = (method, params = {}) => new Promise((resolve, reject) => {
  const requestId = ++id;
  pending.set(requestId, { resolve, reject });
  socket.send(JSON.stringify({ id: requestId, method, params }));
});
const evaluate = async (expression) => {
  const result = await send('Runtime.evaluate', { expression, returnByValue: true, awaitPromise: true });
  if (result.exceptionDetails) throw new Error(JSON.stringify(result.exceptionDetails));
  return result.result.value;
};
const pause = (ms) => new Promise((resolve) => setTimeout(resolve, ms));
const waitFor = async (expression, label) => {
  const until = Date.now() + 30000;
  while (Date.now() < until) {
    try { if (await evaluate(expression)) return; } catch { /* navigation in progress */ }
    await pause(100);
  }
  throw new Error(`timed out waiting for ${label}`);
};
try {
  await send('Page.enable');
  await send('Runtime.enable');
  await send('Log.enable');
  await send('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: scenario === 'phone' });
  await waitFor('document.body?.innerText.includes("Monthly returns") && document.body.innerText.includes("Annual returns")', 'returns sections');
  await waitFor('document.body.innerText.includes("America/New_York") && document.body.innerText.includes("ScoreCard")', 'period metadata');
  await waitFor('document.querySelectorAll("[data-testid=\\"stSkeleton\\"]").length === 0', 'dataframe widgets');
  const state = await evaluate(`(() => ({ width: innerWidth, scroll: document.documentElement.scrollWidth,
    metadata: document.body.innerText.includes('America/New_York') && document.body.innerText.includes('Annual returns'),
    grids: [...document.querySelectorAll('canvas[tabindex="0"]')].map(el => { const r=el.getBoundingClientRect(); return {x:r.x,y:r.y,right:r.right,bottom:r.bottom,width:r.width,height:r.height,painted:el.toDataURL().length}; }) }))()`);
  if (state.width !== width || state.scroll > width || !state.metadata || state.grids.length < 2) {
    throw new Error(`viewport content missing or overflowing: ${JSON.stringify(state)}`);
  }
  if (state.grids.some(grid => grid.x < 0 || grid.right > width || grid.width > width || grid.painted < 1000)) {
    throw new Error(`return dataframe escapes viewport: ${JSON.stringify(state.grids)}`);
  }
  if (scenario === 'desktop') {
    if (state.grids.some(grid => grid.y < 0 || grid.bottom > height)) throw new Error('desktop return rows are not visible');
    const first = state.grids[0];
    const before = await send('Page.captureScreenshot', { format: 'png' });
    for (let index = 0; index < 2; index++) {
      await send('Input.dispatchMouseEvent', { type: 'mouseMoved', x: first.x + 60, y: first.y + 16 });
      await send('Input.dispatchMouseEvent', { type: 'mousePressed', x: first.x + 60, y: first.y + 16, button: 'left', clickCount: 1 });
      await send('Input.dispatchMouseEvent', { type: 'mouseReleased', x: first.x + 60, y: first.y + 16, button: 'left', clickCount: 1 });
      await pause(400);
    }
    const after = await send('Page.captureScreenshot', { format: 'png' });
    if (before.data === after.data) throw new Error('sortable grid did not respond to a header click');
  }
  if (errors.length) throw new Error(`browser errors: ${errors.join(' | ')}`);
  console.log(`Chromium verified rendered sortable return grids and containment at ${width}px; no page/console errors.`);
} finally {
  socket.close();
}
