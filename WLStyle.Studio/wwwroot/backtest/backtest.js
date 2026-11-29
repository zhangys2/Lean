// Studio backtest module. Plain ES module: no build step, no framework.
// The browser sees only allowlisted structured event codes, never raw child output.

const $ = (id) => document.getElementById(id);
const terminal = new Set(['completed', 'failed', 'cancelled', 'interrupted']);
const maxEvents = 50;
let strategies = [];
let generation = 0;
let currentId = null;
let controller = null;
let source = null;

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
  const response = await fetch(path, { ...options, headers, credentials: 'same-origin', signal: controller?.signal });
  const text = await response.text();
  let body = null;
  try { body = text ? JSON.parse(text) : null; } catch { body = { error: 'invalid-response' }; }
  if (!response.ok) {
    const detail = body?.errors?.map((error) => `${error.field}: ${error.message}`).join('; ')
      || body?.error || 'request-' + response.status;
    throw new Error(detail);
  }
  return body;
}

async function loadStrategies() {
  try {
    strategies = await api('/api/strategies');
  } catch (error) {
    $('form-error').textContent = 'catalog-unavailable: ' + error.message;
    return;
  }
  const select = $('strategy');
  select.replaceChildren();
  for (const strategy of strategies) {
    const option = document.createElement('option');
    option.value = strategy.typeName;
    option.textContent = `${strategy.displayName} — ${strategy.typeName}`;
    select.append(option);
  }
  renderSettings();
}

function renderSettings() {
  const strategy = strategies.find((item) => item.typeName === $('strategy').value);
  const note = $('parameter-note');
  if (!strategy) return;
  const fields = {
    'wl-symbols': 'symbols', 'wl-resolution': 'resolution', 'wl-start': 'startDate',
    'wl-end': 'endDate', 'wl-cash': 'startingCapital', 'wl-margin-factor': 'marginFactor',
    'wl-sizer': 'sizer', 'wl-commission': 'commissionPerShare', 'wl-slippage': 'slippagePercent'
  };
  for (const capability of strategy.capabilities || []) {
    const element = $(fields[capability.key]);
    if (!element) continue;
    if (capability.fixedValue != null) element.value = capability.fixedValue;
    element.readOnly = true;
    if (element.tagName === 'SELECT') element.disabled = true;
  }

  const holder = $('parameters');
  holder.querySelectorAll('.parameter').forEach((node) => node.remove());
  if (!strategy.parametersApplicable) {
    note.textContent = 'Declared defaults only — parameter ranges unavailable until P4 export metadata is valid.';
    note.className = '';
    for (const parameter of strategy.parameters || []) {
      const row = document.createElement('label');
      row.className = 'parameter';
      row.append(document.createTextNode(parameter.name));
      const value = document.createElement('input');
      value.type = 'text';
      value.value = parameter.defaultValue ?? '';
      value.readOnly = true;
      row.append(value);
      holder.append(row);
    }
    return;
  }
  note.textContent = 'Ranges from validated P4 export metadata.';
  note.className = 'muted';
  for (const parameter of strategy.parameters || []) {
    const row = document.createElement('label');
    row.className = 'parameter';
    row.append(document.createTextNode(parameter.name));
    const input = document.createElement('input');
    input.dataset.parameter = parameter.name;
    input.type = 'text';
    input.value = parameter.defaultValue ?? '';
    input.step = parameter.step ?? 'any';
    if (parameter.min != null) input.min = parameter.min;
    if (parameter.max != null) input.max = parameter.max;
    row.append(input);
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
  item.append(time, document.createTextNode(`${event.phase}: ${event.code}`));
  list.append(item);
  while (list.children.length > maxEvents) list.firstElementChild.remove();
  list.scrollTop = list.scrollHeight;
}

function renderManifest(manifest) {
  $('run-id').textContent = `Run ${manifest.id} — ${manifest.status} (${manifest.phase})`;
  const summary = $('run-summary');
  summary.replaceChildren();
  const rows = {
    strategy: manifest.strategy,
    'requested symbols': (manifest.requested?.symbols || []).join(', '),
    'effective symbols': manifest.effective?.symbols,
    'requested dates': `${manifest.requested?.start} → ${manifest.requested?.end}`,
    'effective dates': `${manifest.effective?.start} → ${manifest.effective?.end}`,
    'requested capital': manifest.requested?.cash,
    'effective capital': manifest.effective?.cash,
    'failure code': manifest.failureCode || 'none',
    'source hash': manifest.buildDigest
  };
  for (const [key, value] of Object.entries(rows)) {
    const dt = document.createElement('dt');
    dt.textContent = key;
    const dd = document.createElement('dd');
    dd.textContent = String(value ?? 'unknown');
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

async function poll(id, mine) {
  let manifest;
  try {
    manifest = await api(`/api/runs/${id}`);
  } catch (error) {
    if (mine === generation) $('form-error').textContent = error.message;
    return;
  }
  if (mine !== generation) return; // stale poll from a previous run
  renderManifest(manifest);
  if (!terminal.has(manifest.status) && mine === generation) {
    setTimeout(() => poll(id, mine), 600);
  } else if (source) {
    source.close();
    source = null;
  }
}

function watch(id) {
  const mine = ++generation;
  if (controller) controller.abort();
  controller = new AbortController();
  if (source) source.close();
  resetPanel();
  currentId = id;
  source = new EventSource(`/api/runs/${id}/events`);
  const onEvent = (message) => {
    if (mine !== generation) return;
    try { appendEvent(JSON.parse(message.data)); } catch { /* ignore malformed frame */ }
  };
  source.onmessage = onEvent;
  source.addEventListener('phase', onEvent);
  source.addEventListener('terminal', (message) => {
    if (mine !== generation) return;
    try { appendEvent(JSON.parse(message.data)); } catch { /* ignore malformed frame */ }
    if (source) { source.close(); source = null; }
  });
  poll(id, mine);
}

$('run-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  $('form-error').textContent = '';
  if (controller) controller.abort();
  controller = new AbortController();
  const mine = ++generation;
  $('start').disabled = true;
  try {
    const result = await api('/api/backtests', { method: 'POST', body: JSON.stringify(payload()) });
    if (mine !== generation) return;
    watchFromResult(result.id, mine);
  } catch (error) {
    if (mine === generation) $('form-error').textContent = error.message;
  } finally {
    $('start').disabled = false;
  }
});

function watchFromResult(id, mine) {
  if (source) source.close();
  resetPanel();
  currentId = id;
  source = new EventSource(`/api/runs/${id}/events`);
  const onEvent = (message) => {
    if (mine !== generation) return;
    try { appendEvent(JSON.parse(message.data)); } catch { /* ignore malformed frame */ }
  };
  source.onmessage = onEvent;
  source.addEventListener('phase', onEvent);
  source.addEventListener('terminal', (message) => {
    if (mine !== generation) return;
    try { appendEvent(JSON.parse(message.data)); } catch { /* ignore malformed frame */ }
    if (source) { source.close(); source = null; }
  });
  poll(id, mine);
}

$('cancel').addEventListener('click', async () => {
  const mine = generation;
  if (!currentId) return;
  try {
    await api(`/api/runs/${currentId}/cancel`, { method: 'POST', body: '{}' });
    if (mine === generation) await poll(currentId, mine);
  } catch (error) {
    if (mine === generation) $('form-error').textContent = error.message;
  }
});

$('strategy').addEventListener('change', renderSettings);
const ready = loadStrategies();
const query = new URLSearchParams(location.search);
const initialRun = query.get('run');
if (initialRun) {
  currentId = initialRun;
  watch(initialRun);
}
// Local headless smoke hooks: drive the real form/cancel handlers without a browser automation dep.
if (query.get('smoke') === 'start') {
  await ready;
  const wanted = query.get('strategy');
  if (wanted && [...$('strategy').options].some(option => option.value === wanted)) {
    $('strategy').value = wanted;
    renderSettings();
  }
  $('run-form').dispatchEvent(new Event('submit', { cancelable: true, bubbles: true }));
}
if (query.get('smoke') === 'cancel') {
  const button = $('cancel');
  button.disabled = false;
  button.click();
}
