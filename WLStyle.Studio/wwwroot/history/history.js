// Minimal ES module for /history/. Shares the main UI's CSS and frozen auth/CSRF interface.
// All deletion confirmations travel in X-Confirm-Token; never in a URL. Nothing here mutates
// on load, from the URL, or without a user's click plus two confirmations.

const $ = (id) => document.getElementById(id);
const state = { offset: 0, limit: 100, total: 0, compareOffset: 0, compareLimit: 1000, compareTotal: 0, busy: false };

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
    method, credentials: 'same-origin', headers,
    body: body === null ? undefined : JSON.stringify(body)
  });
  const text = await response.text();
  let payload = null;
  try { payload = text ? JSON.parse(text) : null; } catch { payload = text; }
  if (!response.ok) throw new ApiError(response.status, payload);
  return { data: payload, headers: response.headers };
}

function showError(error) {
  const box = $('error');
  if (error instanceof ApiError && error.status === 401) {
    $('login-overlay').hidden = false;
    box.hidden = true;
    return;
  }
  box.hidden = false;
  if (!(error instanceof ApiError)) {
    box.textContent = String(error);
    return;
  }
  const code = error.body?.error || 'see server log';
  const reason = error.body?.reason;
  box.textContent = reason && reason !== code
    ? `Request failed (${error.status}): ${code} — ${reason}`
    : `Request failed (${error.status}): ${code}`;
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
  return el('td', className ? { class: className } : {},
    value === null || value === undefined || value === '' ? '—' : String(value));
}

function row(values, className = '') {
  const tr = el('tr', className ? { class: className } : {});
  for (const value of values) tr.appendChild(value instanceof HTMLElement ? value : textCell(value));
  return tr;
}

function table(headers, rows) {
  const wrap = el('div', { class: 'table-scroll' });
  const t = el('table');
  const headRow = el('tr');
  headers.forEach((name) => headRow.appendChild(el('th', {}, name)));
  const thead = el('thead');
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
  warnings.forEach((warning) => section.appendChild(el('p', { class: 'warning' }, warning)));
  return section;
}

function selectedIds() {
  const picked = { a: null, b: null };
  document.querySelectorAll('input[name="run-a"]:checked').forEach((node) => { picked.a = node.value; });
  document.querySelectorAll('input[name="run-b"]:checked').forEach((node) => { picked.b = node.value; });
  $('compare').disabled = !picked.a || !picked.b || picked.a === picked.b;
  if ($('compare').disabled) { $('compare-previous').disabled = true; $('compare-next').disabled = true; }
  $('compare-selection').textContent = picked.a && picked.b
    ? `A=${picked.a} · B=${picked.b}` : 'Select two different runs to compare.';
  return picked;
}

function filterQuery() {
  const query = new URLSearchParams();
  const fields = {
    strategy: 'filter-strategy', from: 'filter-from', to: 'filter-to',
    status: 'filter-status', parameter: 'filter-parameter',
    sourceHash: 'filter-source-hash', sort: 'filter-sort'
  };
  for (const [key, id] of Object.entries(fields)) {
    const value = $(id)?.value?.trim();
    if (value) query.set(key, value);
  }
  query.set('offset', String(state.offset));
  query.set('limit', String(state.limit));
  return query;
}

async function renderList() {
  clearError();
  const { data, headers } = await request('/api/history?' + filterQuery().toString());
  state.total = Number(headers.get('X-Total-Count') || data.length);
  const body = $('run-table').querySelector('tbody');
  body.replaceChildren();
  for (const run of data) {
    const tr = el('tr');
    const a = el('input', { type: 'radio', name: 'run-a', value: run.id });
    const b = el('input', { type: 'radio', name: 'run-b', value: run.id });
    a.addEventListener('change', selectedIds);
    b.addEventListener('change', selectedIds);
    tr.appendChild(el('td', {}, '')).appendChild(a);
    tr.appendChild(el('td', {}, '')).appendChild(b);
    tr.appendChild(textCell(run.id));
    tr.appendChild(textCell(run.strategy));
    tr.appendChild(textCell(run.status));
    tr.appendChild(textCell(run.startedUtc || run.completedUtc));
    tr.appendChild(textCell(Object.keys(run.parameters || {}).length));
    tr.appendChild(textCell(run.resultHash ? run.resultHash.slice(0, 12) + '…' : null));
    tr.appendChild(textCell(run.sourceHash ? run.sourceHash.slice(0, 12) + '…'
      : `unavailable (${run.sourceHashReason || 'not recorded'})`, 'muted'));
    if (!run.deletable) {
      tr.appendChild(textCell(`not deletable: ${run.deleteUnavailableReason || 'not a completed run'}`, 'muted'));
      body.appendChild(tr);
      continue;
    }
    const del = el('button', { type: 'button', class: 'delete-run', 'data-run': run.id }, 'Delete');
    del.addEventListener('click', async () => {
      if (state.busy) return;
      state.busy = true;
      del.disabled = true;
      try {
        clearError();
        if (!confirm(`Delete run ${run.id}? Delete moves the run to .studio-trash and never purges; the confirmation detects changes made before the move; a process that still holds a writable handle can write to the trashed copy afterwards. The server may still refuse (symlink, hard link, over budget, activity).`)) return;
        const issued = await request(`/api/history/${encodeURIComponent(run.id)}/delete-token`, 'POST', {});
        if (!confirm(`Confirm deletion of ${run.id}? Studio may still refuse after this step.`)) return;
        // Token travels only in the header. It is never placed in the URL or a dialog.
        await requestWithToken(`/api/history/${encodeURIComponent(run.id)}`, issued.data.token);
        await renderList();
      } catch (error) { showError(error); }
      finally { state.busy = false; del.disabled = false; }
    });
    tr.appendChild(el('td', {}, '')).appendChild(del);
    body.appendChild(tr);
  }
  $('list-status').textContent = `${state.total} imported run(s); showing ${data.length} at offset ${state.offset}. ` +
    'List, compare and refused deletes never write source files.';
  $('page-previous').disabled = state.offset === 0;
  $('page-next').disabled = state.offset + data.length >= state.total;
  selectedIds();
}

async function requestWithToken(url, token) {
  const response = await fetch(url, {
    method: 'DELETE', credentials: 'same-origin',
    headers: { 'X-CSRF-Token': csrfToken(), 'X-Confirm-Token': token }
  });
  const text = await response.text();
  let payload = null;
  try { payload = text ? JSON.parse(text) : null; } catch { payload = text; }
  if (!response.ok) throw new ApiError(response.status, payload);
  return { data: payload, headers: response.headers };
}

async function renderCompare() {
  clearError();
  const { a, b } = selectedIds();
  if (!a || !b || a === b) return;
  const query = new URLSearchParams({
    a, b, offset: String(state.compareOffset),
    limit: $('compare-limit').value || '1000'
  });
  if ($('compare-from').value) query.set('from', $('compare-from').value);
  if ($('compare-to').value) query.set('to', $('compare-to').value);
  const { data } = await request('/api/history/compare?' + query.toString());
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
  coverage.appendChild(el('p', {}, 'Only the equityAndDrawdownCurve row\'s sample count, first, and last are windowed; other rows report full counts.'));
  coverage.appendChild(el('p', {}, `Exact join: ${data.coverage.curveCommonCount} common, ` +
    `${data.coverage.curveOnlyInA} only in A, ${data.coverage.curveOnlyInB} only in B, ` +
    `${data.coverage.curveAmbiguousTimes} ambiguous. Comparable: ${data.coverage.curvesComparable}.`));
  coverage.appendChild(warningsBlock('Coverage warnings', data.coverage.warnings));
  host.appendChild(coverage);

  const warnings = (data.warnings || []).slice();
  if (data.warningsTruncated || data.metricsTruncated) warnings.push('OUTPUT_TRUNCATED: some rows or warnings were omitted; request a narrower comparison.');
  host.appendChild(warningsBlock('Comparison warnings', warnings));

  const metrics = el('section');
  metrics.appendChild(el('h3', {}, `Metrics (${data.metrics.length}${data.metricsTruncated ? '+ truncated' : ''})`));
  metrics.appendChild(table(
    ['Key', `A (${a})`, 'Unit A', `B (${b})`, 'Unit B', 'Delta', 'Comparable', 'Reason', 'Warnings'],
    data.metrics.map((m) => row([
      m.key, m.aValue, m.aUnit || 'unspecified', m.bValue,
      m.bUnit || 'unspecified', m.delta, m.comparable ? 'yes' : 'no', m.reason,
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
  curves.appendChild(el('h3', {}, `Equity / drawdown aligned by time — ${data.curves.comparable ? 'comparable' : 'not comparable'}`));
  curves.appendChild(el('p', { class: data.curves.truncated ? 'warning' : 'muted' },
    `Showing ${data.curves.points.length} of ${data.curves.totalPoints} aligned points at offset ${data.curves.offset}${data.curves.truncated ? ' (truncated)' : ''}; ` +
    `${data.curves.gaps.length} of ${data.curves.totalGaps} gap segment(s) in this window${data.curves.gapsTruncated ? ' (truncated)' : ''}.`));
  state.compareTotal = data.curves.totalPoints;
  state.compareLimit = data.curves.limit;
  $('compare-previous').disabled = state.compareOffset === 0;
  $('compare-next').disabled = state.compareOffset + data.curves.points.length >= data.curves.totalPoints;
  curves.appendChild(table(
    ['Time (UTC)', `A equity (${a})`, `B equity (${b})`, 'A drawdown', 'B drawdown', 'Currency', 'Gap'],
    data.curves.points.map((p) => row([
      p.timeUtc, p.a ? p.a.equity : null, p.b ? p.b.equity : null,
      p.a ? p.a.drawdown : null, p.b ? p.b.drawdown : null,
      `${p.a?.currency || 'unknown'} / ${p.b?.currency || 'unknown'}`, p.gap
    ], p.gap === 'none' ? '' : 'gap'))));
  curves.appendChild(warningsBlock('Curve warnings', data.curves.warnings));
  host.appendChild(curves);

  const trades = el('section');
  trades.appendChild(el('h3', {}, 'Trade coverage (keyed sets)'));
  trades.appendChild(table(['Run', 'Availability', 'Reason', 'Rows'],
    data.trades.runs.map((t) => row([t.runId, t.availability, t.reason, t.count ?? 'unavailable']))));
  const counts = (value) => (value === null || value === undefined ? 'unknown' : value);
  if (data.trades.commonTrades !== null && data.trades.commonTrades !== undefined) {
    trades.appendChild(el('p', { class: data.trades.comparable ? '' : 'warning' },
      `Common trades ${data.trades.commonTrades}; only in A ${data.trades.onlyTradesInA}; only in B ${data.trades.onlyTradesInB}; ` +
      `keys with differing details ${counts(data.trades.differingKeys)} (${counts(data.trades.differingDetails)} trade(s)); ` +
      `ambiguous keys ${data.trades.ambiguousMatches}${data.trades.truncated ? '; truncated' : ''}.`));
  }
  if (!data.trades.comparable) {
    trades.appendChild(el('p', { class: 'warning' }, 'Trade comparison is incomplete: ' +
      ((data.trades.unavailableReasons || []).join('; ') || 'reason not reported') + '.'));
  }
  host.appendChild(trades);
}

$('filters').addEventListener('submit', async (event) => {
  event.preventDefault();
  state.offset = 0;
  try { await renderList(); } catch (error) { showError(error); }
});
$('refresh').addEventListener('click', async () => {
  try { await renderList(); } catch (error) { showError(error); }
});
$('page-previous').addEventListener('click', async () => {
  state.offset = Math.max(0, state.offset - state.limit);
  try { await renderList(); } catch (error) { showError(error); }
});
$('page-next').addEventListener('click', async () => {
  state.offset += state.limit;
  try { await renderList(); } catch (error) { showError(error); }
});
$('compare').addEventListener('click', async () => {
  state.compareOffset = 0;
  try { await renderCompare(); } catch (error) { showError(error); }
});
$('compare-previous').addEventListener('click', async () => {
  state.compareOffset = Math.max(0, state.compareOffset - (state.compareLimit || 1000));
  try { await renderCompare(); } catch (error) { showError(error); }
});
$('compare-next').addEventListener('click', async () => {
  state.compareOffset += state.compareLimit || 1000;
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
