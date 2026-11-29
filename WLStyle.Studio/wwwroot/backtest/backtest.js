// Studio backtest module. Plain ES module: no build step, no framework.
// All state comes from the versioned API; the browser never reads local files.

const $ = (id) => document.getElementById(id);
const terminal = new Set(['completed', 'failed', 'cancelled', 'interrupted']);
let currentId = null;
let source = null;
let strategies = [];

function csrf() {
  const match = document.cookie.split('; ').find((row) => row.startsWith('studio-csrf='));
  return match ? decodeURIComponent(match.split('=').slice(1).join('=')) : '';
}

async function api(path, options = {}) {
  const headers = { ...(options.headers || {}) };
  if (options.method && options.method !== 'GET') {
    headers['X-CSRF-Token'] = csrf();
    headers['Origin'] = location.origin;
    headers['Content-Type'] = 'application/json';
  }
  const response = await fetch(path, { ...options, headers, credentials: 'same-origin' });
  let body = null;
  const text = await response.text();
  try { body = text ? JSON.parse(text) : null; } catch { body = { error: text }; }
  if (!response.ok) {
    const detail = body?.errors?.map((error) => `${error.field}: ${error.message}`).join('; ')
      || body?.error || `${response.status} ${response.statusText}`;
    throw new Error(detail);
  }
  return body;
}

async function loadStrategies() {
  const select = $('strategy');
  try {
    strategies = await api('/api/strategies');
  } catch (error) {
    $('form-error').textContent = `Strategy catalog unavailable: ${error.message}`;
    return;
  }
  select.replaceChildren();
  for (const strategy of strategies) {
    const option = document.createElement('option');
    option.value = strategy.typeName;
    option.textContent = `${strategy.displayName} — ${strategy.typeName}`;
    select.append(option);
  }
  renderParameters();
}

function renderParameters() {
  const holder = $('parameters');
  holder.querySelectorAll('.parameter').forEach((node) => node.remove());
  const strategy = strategies.find((item) => item.typeName === $('strategy').value);
  const note = $('parameter-note');
  if (!strategy || strategy.parameters.length === 0) {
    note.textContent = 'This strategy declares no AddParameter values.';
    note.className = 'muted';
    return;
  }
  note.textContent = strategy.metadataAvailability === 'available'
    ? 'Ranges from the validated P4 export metadata.'
    : `Declared defaults only — ${strategy.metadataAvailability}${strategy.metadataReason ? ': ' + strategy.metadataReason : ''}.`;
  note.className = strategy.metadataAvailability === 'available' ? 'muted' : '';
  for (const parameter of strategy.parameters) {
    const row = document.createElement('label');
    row.className = 'parameter';
    row.append(document.createTextNode(parameter.name));
    const input = document.createElement('input');
    input.dataset.parameter = parameter.name;
    input.type = 'number';
    input.value = parameter.defaultValue ?? '';
    input.step = parameter.step ?? 'any';
    if (parameter.min != null) input.min = parameter.min;
    if (parameter.max != null) input.max = parameter.max;
    row.append(input);
    if (parameter.availability !== 'available') {
      const hint = document.createElement('small');
      hint.textContent = `metadata unavailable: ${parameter.reason || 'declared default only'}`;
      row.append(hint);
    }
    holder.append(row);
  }
}

function payload() {
  const parameters = {};
  document.querySelectorAll('[data-parameter]').forEach((input) => {
    if (input.value !== '') parameters[input.dataset.parameter] = input.value;
  });
  return {
    strategy: $('strategy').value,
    dataset: 'local-lean',
    symbols: $('symbols').value.split(',').map((value) => value.trim()).filter(Boolean),
    resolution: $('resolution').value,
    startDate: $('startDate').value,
    endDate: $('endDate').value,
    startingCapital: Number($('startingCapital').value),
    marginFactor: Number($('marginFactor').value),
    sizer: $('sizer').value,
    commissionPerShare: Number($('commissionPerShare').value),
    slippagePercent: Number($('slippagePercent').value),
    parameters
  };
}

function resetPanel() {
  if (source) { source.close(); source = null; }
  $('events').replaceChildren();
  $('run-summary').replaceChildren();
  $('excerpt').textContent = '(none)';
  $('result-link').classList.add('hidden');
  $('cancel').disabled = true;
}

function appendEvent(event) {
  const list = $('events');
  const item = document.createElement('li');
  item.dataset.level = event.level || 'info';
  const time = document.createElement('time');
  time.textContent = new Date(event.atUtc).toISOString().slice(11, 19);
  item.append(time, document.createTextNode(`${event.phase}: ${event.message}`));
  list.append(item);
  list.scrollTop = list.scrollHeight;
  if (event.level === 'log') {
    const lines = $('excerpt').textContent === '(none)' ? [] : $('excerpt').textContent.split('\n');
    lines.push(event.message);
    $('excerpt').textContent = lines.slice(-40).join('\n');
  }
}

function renderManifest(manifest) {
  $('run-id').textContent = `Run ${manifest.id} — ${manifest.status} (${manifest.phase})`;
  const summary = $('run-summary');
  summary.replaceChildren();
  for (const [key, value] of Object.entries({
    strategy: manifest.strategy,
    symbols: (manifest.symbols || []).join(', '),
    resolution: manifest.resolution,
    dates: `${manifest.startDate} → ${manifest.endDate}`,
    capital: manifest.startingCapital,
    margin: manifest.marginFactor,
    sizer: manifest.sizer,
    'source revision': manifest.sourceRevision,
    'source hash': manifest.sourceHash,
    'failure reason': manifest.failureReason || '—'
  })) {
    const dt = document.createElement('dt');
    dt.textContent = key;
    const dd = document.createElement('dd');
    dd.textContent = String(value ?? '');
    summary.append(dt, dd);
  }
  $('cancel').disabled = terminal.has(manifest.status);
  if (manifest.status === 'completed') {
    const link = $('result-link');
    link.href = manifest.resultUrl || `/?result=${manifest.id}`;
    link.textContent = 'Open result in viewer';
    link.classList.remove('hidden');
  }
}

async function poll(id) {
  try {
    const manifest = await api(`/api/runs/${id}`);
    renderManifest(manifest);
    if (!terminal.has(manifest.status)) {
      setTimeout(() => poll(id), 600);
    } else if (source) {
      source.close();
      source = null;
    }
  } catch (error) {
    $('form-error').textContent = error.message;
  }
}

function watch(id) {
  if (source) source.close();
  source = new EventSource(`/api/runs/${id}/events`);
  source.onmessage = (message) => {
    try { appendEvent(JSON.parse(message.data)); } catch { /* ignore malformed frame */ }
  };
  poll(id);
}

$('run-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  $('form-error').textContent = '';
  resetPanel();
  $('start').disabled = true;
  try {
    const result = await api('/api/backtests', { method: 'POST', body: JSON.stringify(payload()) });
    currentId = result.id;
    $('run-id').textContent = `Run ${result.id} — ${result.status}`;
    watch(result.id);
  } catch (error) {
    $('form-error').textContent = error.message;
  } finally {
    $('start').disabled = false;
  }
});

$('cancel').addEventListener('click', async () => {
  if (!currentId) return;
  try {
    await api(`/api/runs/${currentId}/cancel`, { method: 'POST', body: '{}' });
    await poll(currentId);
  } catch (error) {
    $('form-error').textContent = error.message;
  }
});

$('strategy').addEventListener('change', renderParameters);
loadStrategies();
const initialRun = new URLSearchParams(location.search).get('run');
if (initialRun) {
  currentId = initialRun;
  watch(initialRun);
}
