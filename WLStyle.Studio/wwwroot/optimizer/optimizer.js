// Read-only optimizer results viewer. Uses only the three GET endpoints in P5-C1.
// Mount from the shell with:
//   import { mountOptimizer } from '/optimizer/optimizer.js';
//   const controller = await mountOptimizer(document.getElementById('optimizer-root'));
// No optimization is ever launched from this module.

const DEFAULT_API = '/api/optimizations';

function text(value, fallback = '—') {
  return value === null || value === undefined || value === '' ? fallback : String(value);
}

function num(value, digits = 4) {
  if (value === null || value === undefined) return '—';
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? new Intl.NumberFormat(undefined, { maximumFractionDigits: digits }).format(parsed) : '—';
}

async function getJson(url) {
  const response = await fetch(url, { credentials: 'same-origin', headers: { Accept: 'application/json' } });
  if (!response.ok) {
    let detail = '';
    try {
      const body = await response.json();
      detail = body.section ? ` (${body.section})` : '';
    } catch {
      // A non-JSON error still deserves a plain message.
    }
    throw new Error(`Request failed (${response.status})${detail}`);
  }
  return response.json();
}

function element(tag, className, content) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (content !== undefined) node.textContent = content;
  return node;
}

function unavailable(title, reason) {
  const box = element('div', 'unavailable');
  box.append(element('strong', '', `Not available for this result — ${title}`));
  box.append(element('div', 'unavailable-reason', text(reason, 'optimizer artifact not present')));
  return box;
}

function isFlagged(row) { return row.isFlagged ?? row.IsFlagged ?? false; }
function isOutOfSample(row) { return row.isOutOfSample ?? row.IsOutOfSample ?? false; }

function parameterText(params) {
  const entries = Object.entries(params || {}).sort(([a], [b]) => a.localeCompare(b));
  return entries.length ? entries.map(([key, value]) => `${key}=${value}`).join(', ') : '—';
}

export function createOptimizerApi(baseUrl = DEFAULT_API) {
  const root = baseUrl.replace(/\/$/, '');
  return {
    list: () => getJson(root),
    get: (id) => getJson(`${root}/${encodeURIComponent(id)}`),
    table: (id, offset = 0, limit = 1000) =>
      getJson(`${root}/${encodeURIComponent(id)}/table?offset=${offset}&limit=${limit}`),
  };
}

export async function mountOptimizer(host, options = {}) {
  if (!host) throw new Error('mountOptimizer needs a host element.');
  const api = options.api || createOptimizerApi(options.apiBase || DEFAULT_API);
  host.replaceChildren();
  const toolbar = element('div', 'opt-toolbar');
  const select = element('select');
  select.setAttribute('aria-label', 'Optimizer run');
  const status = element('span', 'opt-status');
  status.setAttribute('role', 'status');
  toolbar.append(select, status);
  const body = element('div', 'opt-body');
  host.append(toolbar, body);

  let documentData = null;
  let sortKey = 'displayOrder';
  let ascending = true;

  function say(message) {
    status.textContent = message || '';
  }

  function orderedRows() {
    const rows = [...(documentData?.attempts || [])];
    // Flagged rows always stay below usable candidates, regardless of the chosen column.
    const usable = rows.filter((row) => !isFlagged(row));
    const flagged = rows.filter((row) => isFlagged(row));
    const compare = (a, b) => {
      let left = a[sortKey];
      let right = b[sortKey];
      if (sortKey === 'objectiveValue') {
        left = left === null || left === undefined ? Number.POSITIVE_INFINITY : Number(left);
        right = right === null || right === undefined ? Number.POSITIVE_INFINITY : Number(right);
      } else if (sortKey === 'rank' || sortKey === 'displayOrder') {
        left = Number(left);
        right = Number(right);
      } else {
        left = text(left).toLowerCase();
        right = text(right).toLowerCase();
      }
      if (left < right) return ascending ? -1 : 1;
      if (left > right) return ascending ? 1 : -1;
      return Number(a.displayOrder) - Number(b.displayOrder);
    };
    return [...usable.sort(compare), ...flagged.sort(compare)];
  }

  function renderTable() {
    const card = element('section', 'card');
    card.append(element('h2', '', `All attempts (${documentData.attempts.length})`));
    const columns = [
      ['rank', 'Producer rank'],
      ['status', 'Status'],
      ['parametersText', 'Parameters'],
      ['objectiveValue', `Objective${documentData.objectiveUnit ? ` (${documentData.objectiveUnit})` : ''}`],
      ['metricsText', 'Metrics'],
    ];
    const wrap = element('div', 'table-scroll');
    const table = element('table');
    const headRow = element('tr');
    for (const [key, label] of columns) {
      const head = element('th', key === 'rank' || key === 'objectiveValue' ? '' : 'sortable', label);
      head.addEventListener('click', () => {
        if (sortKey === key) ascending = !ascending;
        else {
          sortKey = key;
          ascending = true;
        }
        renderTable();
      });
      headRow.append(head);
    }
    table.append(headRow);
    const tbody = element('tbody');
    for (const row of orderedRows()) {
      const tr = element('tr', isOutOfSample(row) ? 'opt-oos' : isFlagged(row) ? 'opt-flagged' : '');
      tr.append(element('td', '', text(row.rank)));
      const statusCell = element('td', '', text(row.status));
      if (isFlagged(row)) statusCell.prepend(element('span', 'opt-flag', isOutOfSample(row) ? 'OOS' : 'FLAGGED'));
      tr.append(statusCell);
      tr.append(element('td', 'opt-mono', row.parametersText));
      tr.append(element('td', 'opt-mono', num(row.objectiveValue)));
      tr.append(element('td', 'opt-mono', row.metricsText || '—'));
      tbody.append(tr);
    }
    table.append(tbody);
    wrap.append(table);
    card.append(wrap);
    body.replaceChildren(card, buildOtherCards());
  }

  function renderHeatMap(axes) {
    const card = element('section', 'card');
    card.append(element('h2', '', '2-D grid'));
    if (axes.length < 2) {
      card.append(unavailable('2-D heat map', 'Two numeric axes are required; missing grid values are not plotted as zero.'));
      return card;
    }
    const first = element('select');
    const second = element('select');
    for (const selectBox of [first, second]) {
      for (const axis of axes) {
        const option = element('option', '', axis);
        option.value = axis;
        selectBox.append(option);
      }
    }
    second.selectedIndex = Math.min(1, axes.length - 1);
    const controls = element('div', 'opt-controls');
    controls.append(element('span', '', 'X:'), first, element('span', '', 'Y:'), second);
    card.append(controls);
    const output = element('div');
    card.append(output);

    const draw = () => {
      output.replaceChildren();
      const x = first.value;
      const y = second.value;
      if (!x || !y || x === y) {
        output.append(element('p', 'opt-muted', 'Choose two different numeric axes.'));
        return;
      }
      const usable = (documentData.attempts || []).filter((row) => !isFlagged(row));
      const xs = [...new Set(usable.map((row) => row.parameters[x]).filter(Boolean))].sort();
      const ys = [...new Set(usable.map((row) => row.parameters[y]).filter(Boolean))].sort();
      const table = element('table', 'opt-heat');
      const head = element('tr');
      head.append(element('th', '', `${y} / ${x}`));
      for (const value of xs) head.append(element('th', '', value));
      table.append(head);
      for (const rowValue of ys) {
        const tr = element('tr');
        tr.append(element('th', '', rowValue));
        for (const columnValue of xs) {
          const matches = usable.filter((candidate) =>
            candidate.parameters[x] === columnValue && candidate.parameters[y] === rowValue);
          const cell = element('td', 'opt-mono');
          if (!matches.length) {
            cell.textContent = 'missing';
            cell.title = 'No successful attempt for this grid cell; not zero.';
          } else {
            cell.textContent = matches.map((match) => num(match.objectiveValue)).join(', ');
          }
          tr.append(cell);
        }
        table.append(tr);
      }
      output.append(table);
    };
    first.addEventListener('change', draw);
    second.addEventListener('change', draw);
    draw();
    return card;
  }

  function buildOtherCards() {
    const objective = element('section', 'card');
    objective.append(element('h2', '', 'Objective'));
    objective.append(element('p', '', text(documentData.objectiveName, 'not recorded')));
    objective.append(element('p', 'opt-muted', `Unit: ${text(documentData.objectiveUnit, 'not recorded')}`));
    objective.append(element('p', 'opt-muted', `Contract: ${text(documentData.contractStatus, 'not recorded')}`));
    if (documentData.nativeSelectionWarning) {
      const warning = element('p', 'opt-warning', documentData.nativeSelectionWarning);
      objective.append(warning);
    }

    const heat = renderHeatMap(documentData.numericAxes || []);

    const windows = element('section', 'card');
    windows.append(element('h2', '', 'Walk-forward windows (in-sample / out-of-sample)'));
    if (!(documentData.walkForwardWindows || []).length) {
      windows.append(unavailable('Walk-forward windows', 'No walk-forward summary artifact for this output.'));
    } else {
      const wrap = element('div', 'table-scroll');
      const table = element('table');
      const head = element('tr');
      for (const label of ['Window', 'IS start', 'IS end excl.', 'IS Lean end', 'OOS start',
        'OOS end excl.', 'OOS Lean end', 'Selected parameters', 'IS annual', 'OOS annual']) {
        head.append(element('th', '', label));
      }
      table.append(head);
      for (const window of documentData.walkForwardWindows) {
        const row = element('tr', 'opt-oos-row');
        for (const value of [window.index, window.inSampleStart, window.inSampleEndExclusive,
          window.inSampleLeanEnd, window.outOfSampleStart, window.outOfSampleEndExclusive,
          window.outOfSampleLeanEnd, parameterText(window.selectedParameters),
          num(window.inSampleAnnualReturn), num(window.outOfSampleAnnualReturn)]) {
          row.append(element('td', 'opt-mono', text(value)));
        }
        table.append(row);
      }
      wrap.append(table);
      windows.append(wrap);
    }
    return [objective, heat, windows];
  }

  async function choose(id) {
    say('Loading…');
    try {
      documentData = await api.get(id);
      body.replaceChildren();
      renderTable();
      say(`Loaded ${id}`);
    } catch (error) {
      body.replaceChildren(unavailable('Optimizer table', error.message));
      say('Load failed');
    }
  }

  const runs = await api.list();
  for (const run of runs) {
    const option = element('option', '', run.label || run.id);
    option.value = run.id;
    select.append(option);
  }
  select.addEventListener('change', () => choose(select.value));
  if (runs.length) {
    const firstAvailable = runs.find((run) => run.availability === 'available') || runs[0];
    select.value = firstAvailable.id;
    await choose(firstAvailable.id);
  } else {
    body.append(unavailable('Optimizer runs', 'No optimizer output beneath the configured results root.'));
  }

  return {
    choose,
    api,
    get document() { return documentData; },
    destroy: () => host.replaceChildren(),
  };
}

export default mountOptimizer;
