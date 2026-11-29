// Minimal ES module for /history/. It shares the main UI's CSS and frozen auth/CSRF interface,
// but owns no files outside wwwroot/history/.

const $ = (id) => document.getElementById(id);

function csrfToken() {
  const found = document.cookie.split('; ')
    .map((part) => part.split('='))
    .find((pair) => pair[0] === 'studio-csrf');
  return found ? decodeURIComponent(found.slice(1).join('=')) : '';
}

class ApiError extends Error {
  constructor(status, body) {
    super(`HTTP ${status}`);
    this.status = status;
    this.body = body;
  }
}

async function request(url, method = 'GET', body = null) {
  const headers = {};
  if (body !== null) headers['Content-Type'] = 'application/json';
  if (method !== 'GET' && method !== 'HEAD') headers['X-CSRF-Token'] = csrfToken();
  const response = await fetch(url, {
    method,
    credentials: 'same-origin',
    headers,
    body: body === null ? undefined : JSON.stringify(body)
  });
  const text = await response.text();
  let payload = null;
  try { payload = text ? JSON.parse(text) : null; } catch { payload = text; }
  if (!response.ok) throw new ApiError(response.status, payload);
  return payload;
}

function showError(error) {
  const box = $('error');
  if (error instanceof ApiError && error.status === 401) {
    $('login-overlay').hidden = false;
    box.hidden = true;
    return;
  }
  box.hidden = false;
  box.textContent = error instanceof ApiError
    ? `Request failed (${error.status}): ${error.body?.error || error.body?.reason || 'see server log'}`
    : String(error);
}

function clearError() { $('error').hidden = true; }

function el(tag, attrs = {}, text = null) {
  const node = document.createElement(tag);
  for (const [key, value] of Object.entries(attrs)) {
    if (key === 'class') node.className = value;
    else if (key.startsWith('on')) node.addEventListener(key.slice(2), value);
    else node.setAttribute(key, value);
  }
  if (text !== null) node.textContent = String(text);
  return node;
}

function textCell(value, className = '') {
  return el('td', className ? { class: className } : {}, value === null || value === undefined ? '—' : String(value));
}

function row(values, className = '') {
  const tr = el('tr', className ? { class: className } : {});
  for (const value of values) tr.appendChild(value instanceof HTMLElement ? value : textCell(value));
  return tr;
}

function table(headers, rows) {
  const wrap = el('div', { class: 'table-scroll' });
  const t = el('table');
  const thead = el('thead');
  const headRow = el('tr');
  headers.forEach((name) => headRow.appendChild(el('th', {}, name)));
  thead.appendChild(headRow);
  t.appendChild(thead);
  const tbody = el('tbody');
  rows.forEach((r) => tbody.appendChild(r));
  t.appendChild(tbody);
  wrap.appendChild(t);
  return wrap;
}

function warningsBlock(title, warnings) {
  const section = el('section');
  section.appendChild(el('h3', {}, `${title} (${warnings.length})`));
  if (!warnings.length) section.appendChild(el('p', { class: 'ok' }, 'No warnings.'));
  for (const warning of warnings) section.appendChild(el('p', { class: 'warning' }, warning));
  return section;
}

function selectedIds() {
  const picked = { a: null, b: null };
  document.querySelectorAll('input[name="run-a"]:checked').forEach((node) => { picked.a = node.value; });
  document.querySelectorAll('input[name="run-b"]:checked').forEach((node) => { picked.b = node.value; });
  $('compare').disabled = !picked.a || !picked.b || picked.a === picked.b;
  $('compare-selection').textContent = picked.a && picked.b
    ? `A=${picked.a} · B=${picked.b}` : 'Select two different runs to compare.';
  return picked;
}

async function renderList() {
  clearError();
  const query = new URLSearchParams();
  const strategy = $('filter-strategy').value.trim();
  const from = $('filter-from').value;
  const to = $('filter-to').value;
  const status = $('filter-status').value.trim();
  if (strategy) query.set('strategy', strategy);
  if (from) query.set('from', from);
  if (to) query.set('to', to);
  if (status) query.set('status', status);
  query.set('sort', $('filter-sort').value);

  const runs = await request('/api/history?' + query.toString());
  const body = $('run-table').querySelector('tbody');
  body.replaceChildren();
  for (const run of runs) {
    const id = run.id;
    const tr = el('tr');
    const a = el('input', { type: 'radio', name: 'run-a', value: id });
    const b = el('input', { type: 'radio', name: 'run-b', value: id });
    a.addEventListener('change', selectedIds);
    b.addEventListener('change', selectedIds);
    tr.appendChild(el('td', {}, '')).appendChild(a);
    tr.appendChild(el('td', {}, '')).appendChild(b);
    tr.appendChild(textCell(id));
    tr.appendChild(textCell(run.strategy));
    tr.appendChild(textCell(run.status));
    tr.appendChild(textCell(run.startedUtc || run.completedUtc));
    tr.appendChild(textCell(Object.keys(run.parameters || {}).length));
    tr.appendChild(textCell(run.resultHash ? run.resultHash.slice(0, 12) + '…' : null));
    tr.appendChild(textCell(run.sourceHash ? run.sourceHash.slice(0, 12) + '…' : `unavailable (${run.sourceHashReason || 'not recorded'})`, 'muted'));
    const del = el('button', { type: 'button', title: 'Two-step delete with confirmation token' }, 'Delete');
    del.addEventListener('click', async () => {
      try {
        clearError();
        if (!confirm(`Delete run ${id}? This removes its folder from the results root.`)) return;
        const issued = await request(`/api/history/${encodeURIComponent(id)}/delete-token`, 'POST', {});
        const ok = confirm(`Confirm deletion of ${id} with token ${issued.token.slice(0, 16)}…?`);
        if (!ok) return;
        await request(`/api/history/${encodeURIComponent(id)}?token=${encodeURIComponent(issued.token)}`, 'DELETE');
        await renderList();
      } catch (error) { showError(error); }
    });
    tr.appendChild(el('td', {}, '')).appendChild(del);
    body.appendChild(tr);
  }
  $('list-status').textContent = `${runs.length} imported run(s). Immutability check: sources are never written by list, compare or a refused delete.`;
  selectedIds();
}

async function renderCompare() {
  clearError();
  const { a, b } = selectedIds();
  if (!a || !b || a === b) return;
  const data = await request(`/api/history/compare?a=${encodeURIComponent(a)}&b=${encodeURIComponent(b)}`);
  const host = $('comparison');
  host.replaceChildren();

  // Coverage first: differences are visible before any curve or metric is drawn.
  const coverage = el('section', { class: 'card' });
  coverage.appendChild(el('h3', {}, `Coverage — ${a} vs ${b}`));
  coverage.appendChild(table(
    ['Run', 'Section', 'Availability', 'Reason', 'Samples', 'First (UTC)', 'Last (UTC)'],
    data.coverage.runs.map((entry) => row([
      entry.runId, entry.section, entry.availability, entry.reason,
      entry.sampleCount, entry.firstUtc, entry.lastUtc
    ]))));
  coverage.appendChild(warningsBlock('Coverage warnings', data.coverage.warnings));
  host.appendChild(coverage);

  host.appendChild(warningsBlock('Comparison warnings', data.warnings || []));

  const metrics = el('section');
  metrics.appendChild(el('h3', {}, `Metrics (${data.metrics.length})`));
  metrics.appendChild(table(
    ['Key', `A (${a})`, 'Unit A', `B (${b})`, 'Unit B', 'Delta', 'Comparable', 'Warnings'],
    data.metrics.map((m) => row([
      `${m.source}:${m.key}`, m.aValue, m.aUnit || 'unspecified', m.bValue,
      m.bUnit || 'unspecified', m.delta, m.comparable ? 'yes' : 'no',
      m.warnings.join('; ')
    ], m.comparable ? '' : 'warning'))));
  host.appendChild(metrics);

  const params = el('section');
  params.appendChild(el('h3', {}, `Parameters (${data.parameters.length})`));
  params.appendChild(table(['Parameter', `A (${a})`, `B (${b})`, 'Status'],
    data.parameters.map((p) => row([p.key, p.a, p.b, p.status], p.status === 'changed' ? 'warning' : ''))));
  host.appendChild(params);

  const config = el('section');
  config.appendChild(el('h3', {}, 'Configuration differences'));
  config.appendChild(table(['Field', `A (${a})`, `B (${b})`, 'Status', 'Reason'],
    data.configuration.map((c) => row([c.field, c.a, c.b, c.status, c.reason],
      c.status === 'changed' ? 'warning' : 'muted'))));
  host.appendChild(config);

  const curves = el('section');
  curves.appendChild(el('h3', {}, `Equity / drawdown aligned by time — ${data.curves.comparable ? 'comparable' : 'coverage differs'}`));
  curves.appendChild(table(['Time (UTC)', `A equity (${a})`, `B equity (${b})`, `A drawdown`, `B drawdown`, 'Gap'],
    data.curves.points.map((p) => row([
      p.timeUtc, p.a ? p.a.equity : null, p.b ? p.b.equity : null,
      p.a ? p.a.drawdown : null, p.b ? p.b.drawdown : null, p.gap
    ], p.gap === 'none' ? '' : 'gap'))));
  curves.appendChild(warningsBlock('Curve warnings', data.curves.warnings));
  host.appendChild(curves);

  const trades = el('section');
  trades.appendChild(el('h3', {}, 'Trade coverage'));
  trades.appendChild(table(['Run', 'Availability', 'Reason', 'Rows'],
    data.trades.runs.map((t) => row([t.runId, t.availability, t.reason, t.count]))));
  trades.appendChild(el('p', {}, `Common keys: ${data.trades.commonKeys}; only in A: ${data.trades.onlyInA}; only in B: ${data.trades.onlyInB}.`));
  host.appendChild(trades);
}

$('filters').addEventListener('submit', async (event) => {
  event.preventDefault();
  try { await renderList(); } catch (error) { showError(error); }
});
$('refresh').addEventListener('click', async () => {
  try { await renderList(); } catch (error) { showError(error); }
});
$('compare').addEventListener('click', async () => {
  try { await renderCompare(); } catch (error) { showError(error); }
});
$('login-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  try {
    await request('/api/auth/login', 'POST', { credential: $('login-credential').value });
    $('login-overlay').hidden = true;
    $('login-message').textContent = '';
    await renderList();
  } catch (error) {
    $('login-message').textContent = error.body?.error || 'Sign-in failed';
  }
});

renderList().catch(showError);
