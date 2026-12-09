// Studio backtest module. Plain ES module: no build step, no framework.
// The browser sees only allowlisted structured event codes, never raw child output.
// Every mutation (start, cancel) happens only from an explicit click on a visible control.

const $ = (id) => document.getElementById(id);
// persistence-fault is a settled quarantine: Cancel stays disabled until the host restarts.
const terminal = new Set(['completed', 'failed', 'cancelled', 'interrupted', 'persistence-fault']);
const maxEvents = 50;
const fields = {
  'wl-symbols': 'symbols', 'wl-resolution': 'resolution', 'wl-start': 'startDate',
  'wl-end': 'endDate', 'wl-cash': 'startingCapital', 'wl-margin-factor': 'marginFactor',
  'wl-sizer': 'sizer', 'wl-sizer-amount': 'sizerAmount',
  'wl-commission': 'commissionPerShare', 'wl-slippage': 'slippagePercent'
};
let strategies = [];
// The watcher (SSE + polling) of the run shown in the panel. A start request has its own
// controller, so a rejected start never disturbs the run that is being watched.
let generation = 0;
let currentId = null;
let controller = null;
let source = null;
let pollTimer = null;
// Bounded list of recent SSE gap ranges (pinned note must not grow without a cap).
const maxGapNotes = 3;
let recentGaps = [];

function csrf() {
  const match = document.cookie.split('; ').find((row) => row.startsWith('studio-csrf='));
  return match ? decodeURIComponent(match.split('=').slice(1).join('=')) : '';
}

async function api(path, options = {}, signal = controller?.signal) {
  const headers = { ...(options.headers || {}) };
  if (options.method && options.method !== 'GET') {
    headers['X-CSRF-Token'] = csrf();
    headers['Content-Type'] = 'application/json';
  }
  const response = await fetch(path, { ...options, headers, credentials: 'same-origin', signal });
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
    strategies = await api('/api/strategies', {}, undefined);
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

function optionalNumber(id) {
  const text = $(id).value;
  if (text === '') return null;
  return Number(text);
}

function renderSettings() {
  const strategy = strategies.find((item) => item.typeName === $('strategy').value);
  const note = $('parameter-note');
  if (!strategy) return;
  for (const capability of strategy.capabilities || []) {
    const element = $(fields[capability.key]);
    if (!element) continue;
    // Unpublished: blank + "strategy default (not published)". Unknown: blank + unknown note.
    // Presence is explicit: never carry the previous strategy's value into an unpublished field.
    element.value = capability.fixedValue ?? '';
    if (capability.fixedValue == null) {
      element.placeholder = capability.applicable
        ? 'strategy default (not published)'
        : 'unknown (not published)';
    } else {
      element.placeholder = '';
    }
    element.readOnly = !capability.applicable;
    if (element.tagName === 'SELECT') element.disabled = !capability.applicable;
    // Required only for a non-applicable key whose published value the request must echo.
    // Applicable blanks are the omit path (engine default), so they stay optional.
    element.required = !capability.applicable && capability.fixedValue != null;
  }
  $('start').disabled = !strategy.runnable;
  const publishedUniverse = strategy.capabilities?.find((item) => item.key === 'wl-symbols')?.fixedValue;
  const requestedUniverse = $('symbols')?.value;
  const chartSymbols = $('chartSymbols');
  if (chartSymbols) {
    // Never invent a symbol: chart what the strategy published, else what the run was typed for,
    // else nothing. An empty field keeps its placeholder and the submit check names the field.
    const universe = (publishedUniverse || requestedUniverse || '').trim();
    chartSymbols.value = universe.toUpperCase();
    chartSymbols.placeholder = universe ? '' : 'Enter at least one chart symbol';
  }
  $('runnable-note').textContent = strategy.runnable ? '' : (strategy.runnableReason || 'Not runnable.');

  const holder = $('parameters');
  holder.querySelectorAll('.parameter').forEach((node) => node.remove());
  const anyApplicable = (strategy.parameters || []).some((parameter) => parameter.applicable);
  note.textContent = anyApplicable
    ? 'Ranges from validated P4 export metadata; other declarations show their declared default.'
    : 'Declared defaults only — parameter ranges unavailable until P4 export metadata is valid.';
  note.className = anyApplicable ? 'muted' : '';
  for (const parameter of strategy.parameters || []) {
    const row = document.createElement('label');
    row.className = 'parameter';
    row.append(document.createTextNode(parameter.applicable
      ? parameter.name
      : `${parameter.name} (${parameter.availability})`));
    const input = document.createElement('input');
    input.type = 'text';
    input.value = parameter.defaultValue ?? '';
    if (parameter.applicable) {
      input.dataset.parameter = parameter.name;
      if (parameter.min != null) input.min = parameter.min;
      if (parameter.max != null) input.max = parameter.max;
    } else {
      input.readOnly = true;
    }
    row.append(input);
    holder.append(row);
  }
}

function payload() {
  const parameters = {};
  document.querySelectorAll('[data-parameter]').forEach((input) => {
    if (input.value !== '') parameters[input.dataset.parameter] = input.value;
  });
  // Blank fields are omitted (null / empty): the engine default of that strategy applies.
  const symbols = $('symbols').value.split(',').map((value) => value.trim()).filter(Boolean);
  const body = {
    strategy: $('strategy').value,
    dataset: 'local-lean',
    symbols,
    resolution: $('resolution').value || null,
    startDate: $('startDate').value || null,
    endDate: $('endDate').value || null,
    startingCapital: optionalNumber('startingCapital'),
    marginFactor: optionalNumber('marginFactor'),
    sizer: $('sizer').value || null,
    sizerAmount: optionalNumber('sizerAmount'),
    commissionPerShare: optionalNumber('commissionPerShare'),
    slippagePercent: optionalNumber('slippagePercent'),
    parameters
  };
  if ($('captureCharts')?.checked) {
    body.captureCharts = {
      enabled: true,
      symbols: ($('chartSymbols')?.value || '').split(',').map((value) => value.trim().toUpperCase()).filter(Boolean),
      indicators: [...document.querySelectorAll('#chartIndicators input:checked')].map((input) => input.value)
    };
  }
  return body;
}

function clientErrors(body) {
  const errors = [];
  const start = body.startDate;
  const end = body.endDate;
  if (start && end && start > end) errors.push('dateRange: startDate must not be after endDate');
  if (body.startingCapital != null && !(body.startingCapital > 0)) {
    errors.push('startingCapital: Starting capital must be greater than 0');
  }
  if (body.marginFactor != null && (body.marginFactor < 1 || body.marginFactor > 50)) {
    errors.push('marginFactor: Margin factor must be between 1 and 50');
  }
  if (body.commissionPerShare != null && body.commissionPerShare < 0) {
    errors.push('commissionPerShare: Commission per order must be between 0 and 100');
  }
  if (body.slippagePercent != null && (body.slippagePercent < 0 || body.slippagePercent > 10)) {
    errors.push('slippagePercent: Slippage percent must be between 0 and 10');
  }
  if (body.captureCharts && body.captureCharts.symbols.length === 0) {
    errors.push('captureCharts.symbols: Enter at least one chart symbol to capture.');
  }
  return errors;
}

function resetPanel() {
  $('events').replaceChildren();
  recentGaps = [];
  $('gap-note').textContent = '';
  $('gap-note').classList.add('hidden');
  $('run-summary').replaceChildren();
  $('result-link').classList.add('hidden');
  $('cancel').disabled = true;
}

function appendLine(text, level) {
  const list = $('events');
  const item = document.createElement('li');
  item.dataset.level = level;
  item.textContent = text;
  list.append(item);
  while (list.children.length > maxEvents) list.firstElementChild.remove();
  list.scrollTop = list.scrollHeight;
}

function appendEvent(event) {
  const list = $('events');
  const item = document.createElement('li');
  item.dataset.level = event.level || 'info';
  const time = document.createElement('time');
  time.textContent = new Date(event.atUtc).toISOString().slice(11, 19);
  const counters = Object.entries(event.counters || {}).map(([key, value]) => `${key}=${value}`).join(' ');
  item.append(time, document.createTextNode(`${event.phase}: ${event.code}${counters ? ' (' + counters + ')' : ''}`));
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
    'traded symbols (from result events/trades, not the universe)': manifest.effective?.tradedSymbols,
    'requested dates': `${manifest.requested?.start} → ${manifest.requested?.end}`,
    'effective dates': `${manifest.effective?.start} → ${manifest.effective?.end}`,
    'chart capture': manifest.requested?.chartCapture?.enabled
      ? `enabled · ${manifest.requested.chartCapture.symbols.join(', ')} · ${manifest.requested.chartCapture.indicators.join(', ') || 'no indicators'}`
      : 'disabled',
    'passed wl-* parameters': Object.entries(manifest.passedParameters || {}).filter(([key]) => !key.startsWith('wl-charts')) .map(([key, value]) => `${key}=${value}`).join(', ') || 'none',
    'requested capital': manifest.requested?.cash,
    'effective capital': manifest.effective?.cash,
    'failure code': manifest.failureCode || 'none'
  };
  if (manifest.failureDetail) rows['engine message'] = manifest.failureDetail;
  rows['build digest'] = manifest.buildDigest;
  for (const [key, value] of Object.entries(rows)) {
    const dt = document.createElement('dt');
    dt.textContent = key;
    const dd = document.createElement('dd');
    dd.textContent = String(value ?? 'unknown');
    summary.append(dt, dd);
  }
  $('cancel').disabled = terminal.has(manifest.status);
  const link = $('result-link');
  if (manifest.status === 'completed' && manifest.resultUrl) {
    link.href = manifest.resultUrl;
    link.textContent = 'Open result in viewer';
    link.classList.remove('hidden');
  } else {
    link.classList.add('hidden');
  }
}

async function poll(id, mine) {
  let manifest;
  try {
    manifest = await api(`/api/runs/${encodeURIComponent(id)}`);
  } catch (error) {
    if (mine === generation && error.name !== 'AbortError') $('form-error').textContent = error.message;
    return;
  }
  if (mine !== generation) return; // stale poll from a previous run
  renderManifest(manifest);
  // Polling never closes the event stream: only the stream's own terminal frame does.
  if (!terminal.has(manifest.status)) {
    // One timer per page: concurrent polls (cancel, terminal frame) collapse into one loop.
    clearTimeout(pollTimer);
    pollTimer = setTimeout(() => { if (mine === generation) poll(id, mine); }, 600);
  }
}

function watch(id) {
  const mine = ++generation;
  if (controller) controller.abort();
  controller = new AbortController();
  if (source) { source.close(); source = null; }
  resetPanel();
  currentId = id;
  const stream = new EventSource(`/api/runs/${encodeURIComponent(id)}/events`);
  source = stream;
  const onEvent = (message) => {
    if (mine !== generation) return;
    try { appendEvent(JSON.parse(message.data)); } catch { /* ignore malformed frame */ }
  };
  stream.onmessage = onEvent;
  stream.addEventListener('phase', onEvent);
  stream.addEventListener('gap', (message) => {
    if (mine !== generation) return;
    try {
      const gap = JSON.parse(message.data);
      const text = `events ${gap.from}–${gap.to} are no longer retained`;
      // Pinned outside the bounded list, so a long replay cannot scroll the loss notice away.
      // Cap retained notices: a high-output run that repeatedly rolls the ring must not grow forever.
      recentGaps.push(text);
      if (recentGaps.length > maxGapNotes) recentGaps = recentGaps.slice(-maxGapNotes);
      const note = $('gap-note');
      note.textContent = recentGaps.length === 1
        ? `Gap: ${recentGaps[0]}`
        : `Gaps (latest ${recentGaps.length}): ${recentGaps.join('; ')}`;
      note.classList.remove('hidden');
      appendLine(text, 'warning');
    } catch { /* ignore malformed frame */ }
  });
  stream.addEventListener('terminal', (message) => {
    if (mine !== generation) return;
    try { appendEvent(JSON.parse(message.data)); } catch { /* ignore malformed frame */ }
    stream.close();
    if (source === stream) source = null;
    poll(id, mine);
  });
  poll(id, mine);
}

$('run-form').addEventListener('submit', async (event) => {
  event.preventDefault();
  $('form-error').textContent = '';
  const start = $('start');
  start.disabled = true;
  const body = payload();
  const local = clientErrors(body);
  if (local.length) {
    $('form-error').textContent = local.join('; ');
    const strategy = strategies.find((item) => item.typeName === $('strategy').value);
    start.disabled = !(strategy?.runnable);
    return;
  }
  const request = new AbortController();
  try {
    const result = await api('/api/backtests', { method: 'POST', body: JSON.stringify(body) }, request.signal);
    // Only an accepted start replaces the watched run.
    watch(result.id);
  } catch (error) {
    // Rejected: the run already shown keeps its stream and polling untouched.
    $('form-error').textContent = error.message;
  } finally {
    const strategy = strategies.find((item) => item.typeName === $('strategy').value);
    start.disabled = !(strategy?.runnable);
  }
});

$('cancel').addEventListener('click', async () => {
  const mine = generation;
  const id = currentId;
  if (!id) return;
  try {
    await api(`/api/runs/${encodeURIComponent(id)}/cancel`, { method: 'POST', body: '{}' }, undefined);
  } catch (error) {
    if (mine === generation) $('form-error').textContent = error.message;
  }
  if (mine === generation) poll(id, mine);
});

$('strategy').addEventListener('change', renderSettings);
$('captureCharts')?.addEventListener('change', () => {
  const enabled = $('captureCharts').checked;
  if ($('chartSymbols')) $('chartSymbols').disabled = !enabled;
  document.querySelectorAll('#chartIndicators input').forEach((input) => { input.disabled = !enabled; });
});
loadStrategies();
