// PRD-007 CDP extraction driver. Usage: node prd007-extract.mjs <cdp-port> <base-url> <run-id> <workspace|streamlit> [strategy-label]
// Workspace mode: opens the strategy from the tree, selects the run, opens the returns tab, prints rows.
// Streamlit mode: reads the Streamlit srcdoc iframe tables. Prints ROW:<period>\t<return>\t<reason> per row.
const [port, base, runId, mode, strategyLabel] = process.argv.slice(2);
const targets = await (await fetch(`http://127.0.0.1:${port}/json/list`)).json();
const page = targets.find(t => t.type === 'page');
const socket = new WebSocket(page.webSocketDebuggerUrl);
await new Promise((res, rej) => { socket.onopen = res; socket.onerror = rej; });
let id = 0; const pending = new Map(); const errors = [];
socket.onmessage = ({ data }) => {
  const m = JSON.parse(data);
  if (m.id && pending.has(m.id)) { const { res, rej } = pending.get(m.id); pending.delete(m.id);
    m.error ? rej(new Error(JSON.stringify(m.error))) : res(m.result); }
  else if (m.method === 'Runtime.exceptionThrown') errors.push('exception');
  else if (m.method === 'Runtime.consoleAPICalled' && m.params.type === 'error') errors.push('console');
};
const send = (method, params = {}) => new Promise((res, rej) => {
  const rid = ++id; pending.set(rid, { res, rej });
  socket.send(JSON.stringify({ id: rid, method, params }));
});
const evaluate = async (expr) => {
  const r = await send('Runtime.evaluate', { expression: expr, returnByValue: true, awaitPromise: true });
  if (r.exceptionDetails) throw new Error(JSON.stringify(r.exceptionDetails).slice(0, 400));
  return r.result.value;
};
const waitFor = async (expr, label, seconds = 90) => {
  const until = Date.now() + seconds * 1000;
  while (Date.now() < until) {
    try { if (await evaluate(expr)) return; } catch {}
    await new Promise(r => setTimeout(r, 200));
  }
  throw new Error(`timeout: ${label}`);
};
await send('Page.enable'); await send('Runtime.enable');
if (mode === 'workspace') {
  for (const width of [1600, 400]) {
    await send('Emulation.setDeviceMetricsOverride', { width, height: 900, deviceScaleFactor: 1, mobile: false });
    await send('Page.navigate', { url: `${base}/workspace/` });
    await waitFor('document.readyState === "complete"', 'load');
    await waitFor(`!!document.querySelector('#tree-groups button')`, 'tree');
    // Open the strategy from the tree so its runs load into the dropdown.
    await evaluate(`(() => {
      const btn = [...document.querySelectorAll('#tree-groups button')]
        .find(b => b.firstChild && b.firstChild.textContent === ${JSON.stringify(strategyLabel || 'Prd007Sma')});
      if (!btn) return false;
      btn.click();
      return true;
    })()`);
    await waitFor(`document.getElementById('strategy-name').textContent.includes(${JSON.stringify(strategyLabel || 'Prd007Sma')})`, 'strategy open');
    await waitFor(`(() => { const s = document.getElementById('run-select');
      return s && [...s.options].some(o => o.value === ${JSON.stringify(runId)}); })()`, 'run option', 60);
    await evaluate(`(() => { const s = document.getElementById('run-select');
      s.value = ${JSON.stringify(runId)}; s.dispatchEvent(new Event('change', { bubbles: true })); })()`);
    await waitFor(`document.getElementById('bottom-status').textContent.includes('completed')`, 'completed', 120);
    await waitFor(`!document.getElementById('bottom-profit').textContent.includes('not available')`, 'loaded', 120);
    await evaluate(`document.getElementById('tab-results').click()`);
    await evaluate(`document.getElementById('subtab-returns').click()`);
    await waitFor(`document.querySelectorAll('#subpanel-returns table').length >= 2`, 'tables', 60);
    const rows = await evaluate(`(() => {
      const out = [];
      for (const table of document.querySelectorAll('#subpanel-returns table'))
        for (const tr of table.tBodies[0].rows) {
          const c = [...tr.cells].map(td => td.innerText.trim());
          out.push([c[0], c[2], c[3] === '—' ? '' : c[3]].join('\\t'));
        }
      return out;
    })()`);
    for (const row of rows) console.log(`ROW:${row}`);
  }
} else {
  for (const width of [1600, 400]) {
    await send('Emulation.setDeviceMetricsOverride', { width, height: 1200, deviceScaleFactor: 1, mobile: width === 400 });
    await send('Page.navigate', { url: base });
    await waitFor(`document.body && document.body.innerText.includes('Monthly returns')`, 'load', 120);
    await waitFor(`[...document.querySelectorAll('iframe')].some(f => {
      try { return f.contentDocument && f.contentDocument.querySelector('table[aria-label="Monthly returns"]'); }
      catch { return false; } })`, 'tables', 120);
    const rows = await evaluate(`(() => {
      const out = [];
      for (const label of ['Monthly returns', 'Annual returns']) {
        const frame = [...document.querySelectorAll('iframe')].find(f => {
          try { return f.contentDocument && f.contentDocument.querySelector('table[aria-label="' + label + '"]'); }
          catch { return false; } });
        if (!frame) continue;
        const table = frame.contentDocument.querySelector('table[aria-label="' + label + '"]');
        for (const tr of table.tBodies[0].rows) {
          const c = [...tr.cells].map(td => td.innerText.trim());
          // Streamlit renders null reason as "N/A"; normalize to empty like Workspace's "—".
          out.push([c[0], c[1], c[2] === 'N/A' ? '' : (c[2] || '')].join('\\t'));
        }
      }
      return out;
    })()`);
    for (const row of rows) console.log(`ROW:${row}`);
  }
}
if (errors.length) throw new Error('browser errors: ' + errors.join(','));
socket.close();
