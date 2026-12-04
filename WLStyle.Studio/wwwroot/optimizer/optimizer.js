// Read-only optimizer results viewer. Uses only the three GET endpoints in P5-C1.
// Mount from the shell with:
//   import { mountOptimizer } from '/optimizer/optimizer.js';
//   const controller = await mountOptimizer(document.getElementById('optimizer-root'));
// No optimization is ever launched from this module, and the table is rendered one page at a time.

import { announceAuthRequired, assertSessionCurrent, fetchInSession } from '../js/auth-session.js';

const DEFAULT_API = '/api/optimizations';
const PAGE_SIZE = 100;
const MAX_HEAT_VALUES = 24;
const MAX_HEAT_CELLS = 400;

function text(value, fallback = '—') {
  return value === null || value === undefined || value === '' ? fallback : String(value);
}

function num(value, digits = 4) {
  if (value === null || value === undefined) return '—';
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? new Intl.NumberFormat(undefined, { maximumFractionDigits: digits }).format(parsed) : '—';
}

async function failure(response, url, requestGeneration) {
  let detail = '';
  try {
    const body = await response.json();
    const reason = body.reason || body.error;
    const parts = [body.section, reason].filter(Boolean);
    detail = parts.length ? ` (${parts.join(": ")})` : '';
  } catch {
    // A non-JSON error still deserves a plain message.
  }
  if (response.status === 401) announceAuthRequired(url, requestGeneration);
  assertSessionCurrent(requestGeneration);
  return new Error(`Request failed (${response.status})${detail}`);
}

async function getJson(url) {
  const { response, requestGeneration } = await fetchInSession(url, {
    credentials: 'same-origin',
    headers: { Accept: 'application/json' }
  });
  if (!response.ok) throw await failure(response, url, requestGeneration);
  const payload = await response.json();
  assertSessionCurrent(requestGeneration);
  return payload;
}

async function getPage(url) {
  const { response, requestGeneration } = await fetchInSession(url, {
    credentials: 'same-origin',
    headers: { Accept: 'application/json' }
  });
  if (!response.ok) throw await failure(response, url, requestGeneration);
  const rows = await response.json();
  assertSessionCurrent(requestGeneration);
  const header = response.headers.get('X-Total-Count') ?? response.headers.get('x-total-count');
  const total = header !== null && Number.isFinite(Number(header)) ? Number(header) : rows.length;
  return { rows, total };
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

function paramsOf(row) { return row.parameters ?? row.Parameters ?? {}; }
function metricsOf(row) { return row.metrics ?? row.Metrics ?? {}; }

function parameterText(row) {
  const entries = Object.entries(paramsOf(row)).sort(([a], [b]) => a.localeCompare(b));
  return entries.length ? entries.map(([key, value]) => `${key}=${value}`).join(', ') : '—';
}

function metricsText(row) {
  const entries = Object.entries(metricsOf(row)).sort(([a], [b]) => a.localeCompare(b));
  return entries.length ? entries.map(([key, value]) => `${key}=${value}`).join(', ') : '—';
}

function objectiveText(row) {
  return row.objectiveSortValue === null || row.objectiveSortValue === undefined
    ? num(row.objectiveValue)
    : String(row.objectiveSortValue);
}

export function createOptimizerApi(baseUrl = DEFAULT_API) {
  const root = baseUrl.replace(/\/$/, '');
  return {
    list: () => getJson(root),
    get: (id) => getJson(`${root}/${encodeURIComponent(id)}`),
    table: (id, offset = 0, limit = PAGE_SIZE) =>
      getPage(`${root}/${encodeURIComponent(id)}/table?offset=${offset}&limit=${limit}`),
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
  // A generation counter discards stale responses when the user switches runs.
  let generation = 0;
  let pagerBusy = false, pageError = null;
  let pageRequest = 0;
  let pageRows = [];
  let totalRows = 0;
  let offset = 0;
  let retryOffset = null;
  let activeId = '';
  let sortKey = 'displayOrder';
  let ascending = true;
  let heatMapAxes = { x: null, y: null };

  function say(message) {
    status.textContent = message || '';
  }

  function usableRows() {
    return pageRows.filter((row) => !isFlagged(row));
  }

  function orderedRows() {
      const usable = usableRows();
      const flagged = pageRows.filter((row) => isFlagged(row));
      const compareDisplayOrder = (a, b) => Number(a.displayOrder) - Number(b.displayOrder);
      const compare = (a, b) => {
        if (sortKey === 'objectiveValue') {
          if (ascending === null) return compareDisplayOrder(a, b);
          const leftMissing = a.objectiveSortValue === null || a.objectiveSortValue === undefined;
          const rightMissing = b.objectiveSortValue === null || b.objectiveSortValue === undefined;
          if (leftMissing && rightMissing) return compareDisplayOrder(a, b);
          if (leftMissing) return 1;
          if (rightMissing) return -1;
          const order = compareDecimalStrings(String(a.objectiveSortValue), String(b.objectiveSortValue));
          if (order !== 0) return ascending ? order : -order;
          return compareDisplayOrder(a, b);
        }
        let left;
        let right;
        if (sortKey === 'rank' || sortKey === 'displayOrder' || sortKey === 'windowIndex') {
          left = Number(a[sortKey]);
          right = Number(b[sortKey]);
        } else if (sortKey === 'metricsText') {
          left = metricsText(a).toLowerCase();
          right = metricsText(b).toLowerCase();
        } else {
          left = text(a[sortKey]).toLowerCase();
          right = text(b[sortKey]).toLowerCase();
        }
        if (left < right) return ascending ? -1 : 1;
        if (left > right) return ascending ? 1 : -1;
        return compareDisplayOrder(a, b);
      };
      return [...usable.sort(compare), ...flagged.sort(compare)];
    }

  function renderTable() {
      const card = element('section', 'card');
      card.append(element('h2', '', `Attempts (this page only) ${totalRows ? `${offset + 1}–${Math.min(offset + pageRows.length, totalRows)} of ${totalRows}` : '(none)' }`));
      const showWindow = pageRows.some((row) => row.windowIndex !== null && row.windowIndex !== undefined);
      const showRunId = pageRows.some((row) => row.runId !== null && row.runId !== undefined && row.runId !== '');
      const objectiveDirection = documentData?.maximize === true
        ? 'maximize'
        : documentData?.maximize === false ? 'minimize' : 'direction unknown';
      const columns = [];
      if (showWindow) columns.push(['windowIndex', 'Window']);
      if (showRunId) columns.push(['runId', 'Run ID']);
      columns.push(
        ['rank', 'Producer rank'],
        ['status', 'Status'],
        ['parametersText', 'Parameters'],
        ['objectiveValue', `Objective (${objectiveDirection})${documentData?.objectiveUnit ? ` (${documentData.objectiveUnit})` : ''}`],
        ['metricsText', 'Metrics'],
      );
      const wrap = element('div', 'table-scroll');
      const table = element('table');
      const headRow = element('tr');
      for (const [key, label] of columns) {
        const head = element('th', 'sortable', label);
        head.addEventListener('click', () => {
          if (sortKey === key) {
            ascending = ascending === null ? true : !ascending;
          } else {
            sortKey = key;
            if (key === 'objectiveValue') {
              const maximize = documentData?.maximize;
              ascending = maximize === true ? false : maximize === false ? true : null;
            } else {
              ascending = true;
            }
          }
          render();
        });
        headRow.append(head);
      }
      table.append(headRow);
      const tbody = element('tbody');
      for (const row of orderedRows()) {
        const tr = element('tr', isOutOfSample(row) ? 'opt-oos' : isFlagged(row) ? 'opt-flagged' : '');
        if (showWindow) tr.append(element('td', 'opt-mono', text(row.windowIndex)));
        if (showRunId) tr.append(element('td', 'opt-mono', text(row.runId)));
        tr.append(element('td', '', text(row.rank)));
        const statusCell = element('td', '', text(row.status));
        if (isFlagged(row)) {
          statusCell.prepend(element('span', 'opt-flag', isOutOfSample(row) ? 'OOS' : row.isFailed ? 'FAILED' : row.isInfeasible ? 'INFEASIBLE' : row.isNonRanking ? 'NO RANK' : 'FLAGGED'));
        }
        if (row.nonRankingReason) {
          statusCell.append(element('span', 'opt-reason', row.nonRankingReason));
        }
        tr.append(statusCell);
        tr.append(element('td', 'opt-mono', parameterText(row)));
        tr.append(element('td', 'opt-mono', objectiveText(row)));
        tr.append(element('td', 'opt-mono', metricsText(row)));
        tbody.append(tr);
      }
      table.append(tbody);
      wrap.append(table);
      card.append(wrap);
  
      const pager = element('div', 'pager');
      const previous = element('button', '', 'Previous');
      previous.type = 'button';
      previous.disabled = offset === 0;
      previous.addEventListener('click', () => loadPage(activeId, offset - PAGE_SIZE, generation, true));
      const next = element('button', '', 'Next');
      next.type = 'button';
      next.disabled = offset + pageRows.length >= totalRows;
      next.addEventListener('click', () => loadPage(activeId, offset + PAGE_SIZE, generation, true));
      pager.append(previous, element('span', '', `page size ${PAGE_SIZE}`), next);
      if (pageError) {
        const retry = element('button', '', 'Retry');
        retry.type = 'button';
        retry.addEventListener('click', () => loadPage(activeId, retryOffset ?? offset, generation, true));
        pager.append(retry);
      }
      card.append(pager);
      card.append(element('p', 'opt-muted', 'Sort applies to this page only; global server-side sorting is not available in this bounded preview.'));
      return card;
    }

  function canonicalSortValue(axisName, raw) {
    const byValue = documentData?.axisSortValues?.[axisName];
    if (!byValue || !Object.prototype.hasOwnProperty.call(byValue, raw)) return null;
    return String(byValue[raw]);
  }

  // Compares canonical invariant decimal strings without converting to Number,
  // so high-precision decimal values cannot collapse to the same float.
  function compareDecimalStrings(left, right) {
    const parse = (value) => {
      const negative = value.startsWith('-');
      const body = negative ? value.slice(1) : value;
      const [integer, fraction = ''] = body.split('.');
      return {
        negative,
        integer: integer.replace(/^0+(?=\d)/, ''),
        fraction: fraction.replace(/0+$/, '')
      };
    };
    const a = parse(left);
    const b = parse(right);
    if (a.negative !== b.negative) return a.negative ? -1 : 1;
    const integerOrder = a.integer.length === b.integer.length
      ? (a.integer < b.integer ? -1 : a.integer > b.integer ? 1 : 0)
      : (a.integer.length < b.integer.length ? -1 : 1);
    if (integerOrder !== 0) return a.negative ? -integerOrder : integerOrder;
    const width = Math.max(a.fraction.length, b.fraction.length);
    const leftFraction = a.fraction.padEnd(width, '0');
    const rightFraction = b.fraction.padEnd(width, '0');
    const fractionOrder = leftFraction < rightFraction ? -1 : leftFraction > rightFraction ? 1 : 0;
    return a.negative ? -fractionOrder : fractionOrder;
  }

  function sortedAxisValues(values, axisName) {
    const numeric = (documentData?.numericAxes || []).includes(axisName);
    return [...values].sort((a, b) => {
      if (numeric) {
        const left = canonicalSortValue(axisName, a);
        const right = canonicalSortValue(axisName, b);
        if (left !== null && right !== null) {
          const order = compareDecimalStrings(left, right);
          if (order !== 0) return order;
        }
      }
      return String(a).localeCompare(String(b));
    });
  }

  function renderHeatMap(axes, gridReason) {
    const card = element('section', 'card');
    card.append(element('h2', '', '2-D grid (this page only)'));
    if (gridReason && axes.length >= 2) card.append(unavailable('Grid metadata', gridReason));
    if (axes.length < 2) {
      card.append(unavailable('2-D heat map', gridReason || 'Two numeric axes are required; missing grid values are not plotted as zero.'));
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
    first.value = axes.includes(heatMapAxes.x) ? heatMapAxes.x : axes[0];
    second.value = axes.includes(heatMapAxes.y) && heatMapAxes.y !== first.value
      ? heatMapAxes.y
      : axes.find((axis) => axis !== first.value) || '';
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
      // One indexed pass over the current page; no row x cell re-scanning.
      const cellMap = new Map();
      for (const row of usableRows()) {
        const columnValue = paramsOf(row)[x];
        const rowValue = paramsOf(row)[y];
        if (columnValue === undefined || rowValue === undefined) continue;
        const key = `${columnValue}\u0000${rowValue}`;
        if (!cellMap.has(key)) cellMap.set(key, []);
        cellMap.get(key).push(row);
      }
      const xs = sortedAxisValues([...new Set(usableRows().map((row) => paramsOf(row)[x]).filter((value) => value !== undefined))], x);
      const ys = sortedAxisValues([...new Set(usableRows().map((row) => paramsOf(row)[y]).filter((value) => value !== undefined))], y);
      if (xs.length > MAX_HEAT_VALUES || ys.length > MAX_HEAT_VALUES || xs.length * ys.length > MAX_HEAT_CELLS) {
        output.append(element('p', 'opt-warning',
          `Heat map too large: ${xs.length} by ${ys.length} cells exceeds the ${MAX_HEAT_CELLS} cell cap. Narrow the grid or page the table.`));
        return;
      }
      const table = element('table', 'opt-heat');
      const head = element('tr');
      head.append(element('th', '', `${y} / ${x}`));
      for (const value of xs) head.append(element('th', '', value));
      table.append(head);
      for (const rowValue of ys) {
        const tr = element('tr');
        tr.append(element('th', '', rowValue));
        for (const columnValue of xs) {
          const cell = element('td', 'opt-mono');
          const matches = cellMap.get(`${columnValue}\u0000${rowValue}`);
          if (!matches || !matches.length) {
            cell.textContent = 'not on this page';
            cell.title = 'No successful attempt on this page for this grid cell; not zero.';
          } else {
            cell.textContent = matches.map(objectiveText).join(', ');
          }
          tr.append(cell);
        }
        table.append(tr);
      }
      output.append(table);
      output.append(element('p', 'opt-muted', 'Grid built from the currently loaded table page.'));
    };
    const updateAxes = () => { heatMapAxes = { x: first.value, y: second.value }; draw(); };
    first.addEventListener('change', updateAxes);
    second.addEventListener('change', updateAxes);
    draw();
    return card;
  }

  function otherCards() {
    const objective = element('section', 'card');
    objective.append(element('h2', '', 'Objective'));
    objective.append(element('p', '', text(documentData?.objectiveName, 'not recorded')));
    objective.append(element('p', 'opt-muted', `Unit: ${text(documentData?.objectiveUnit, 'not recorded')}`));
    objective.append(element('p', 'opt-muted', `Contract: ${text(documentData?.contractStatus, 'not recorded')}`));
    if (documentData?.nativeSelectionWarning) {
      objective.append(element('p', 'opt-warning', documentData.nativeSelectionWarning));
    }

    const windows = element('section', 'card');
    windows.append(element('h2', '', 'Walk-forward windows (in-sample / out-of-sample)'));
    const rows = documentData?.walkForwardWindows || [];
    if (!rows.length) {
      windows.append(unavailable('Walk-forward windows', documentData?.walkForwardReason || 'No walk-forward summary artifact for this output.'));
    } else {
      const wrap = element('div', 'table-scroll');
      const table = element('table');
      const head = element('tr');
      for (const label of ['Window', 'IS start', 'IS end excl.', 'IS Lean end', 'OOS start',
        'OOS end excl.', 'OOS Lean end', 'Selected parameters', 'IS annual', 'OOS annual',
        'Efficiency ratio', 'Native selection warning']) {
        head.append(element('th', '', label));
      }
      table.append(head);
      for (const window of rows) {
        const row = element('tr');
        const values = [window.index, window.inSampleStart, window.inSampleEndExclusive,
          window.inSampleLeanEnd, window.outOfSampleStart, window.outOfSampleEndExclusive,
          window.outOfSampleLeanEnd, parameterText({ parameters: window.selectedParameters }),
          num(window.inSampleAnnualReturn), num(window.outOfSampleAnnualReturn),
          num(window.efficiencyRatio), window.nativeSelectionWarning];
        for (const [index, value] of values.entries()) {
          const isOutOfSample = index === 4 || index === 5 || index === 6 || index === 9;
          row.append(element('td', isOutOfSample ? 'opt-oos-cell opt-mono' : 'opt-mono', text(value)));
        }
        table.append(row);
      }
      wrap.append(table);
      windows.append(wrap);
    }
    return [renderHeatMap(documentData?.numericAxes || [], documentData?.gridReason), windows, objective];
  }

  function render() {
    body.replaceChildren(renderTable(), ...otherCards());
  }

  async function loadPage(runId, nextOffset, mine = generation, fromPager = false) {
      // Only pager clicks are dropped while busy; a run switch must always start its load.
      if (fromPager && pagerBusy) return;
      const ticket = ++pageRequest;
      { pagerBusy = true; pageError = null; }
      for (const button of body.querySelectorAll(".pager button")) button.disabled = true;
      try {
        let page;
        try {
          page = await api.table(runId, Math.max(0, nextOffset), PAGE_SIZE);
        } catch (error) {
          if (ticket === pageRequest && mine === generation) { retryOffset = Math.max(0, nextOffset); pageError = error?.message || String(error); render(); body.prepend(unavailable("Optimizer table", pageError)); say("Page load failed"); }
          return;
        }
        if (ticket !== pageRequest || mine !== generation) return;
        pageRows = page.rows;
        totalRows = page.total;
        offset = Math.max(0, nextOffset);
        retryOffset = null;
        render();
        say(`Showing ${pageRows.length} of ${totalRows} attempts`);
      } finally {
        if (ticket === pageRequest) pagerBusy = false;
      }
    }

  async function choose(id) {
      const selectedId = id || "";
      { pagerBusy = true; pageError = null; }
      for (const button of body.querySelectorAll(".pager button")) button.disabled = true;
      if (selectedId && !Array.from(select.options).some((option) => option.value === selectedId)) {
        const option = element("option", "", selectedId);
        option.value = selectedId;
        select.append(option);
      }
      select.value = selectedId;
      pageRows = [];
      totalRows = 0;
      offset = 0;
      retryOffset = null;
      documentData = null;
      sortKey = 'displayOrder';
      ascending = true;
      body.replaceChildren();
      const mine = ++generation;
      say("Loading…");
      try {
        activeId = selectedId;
        const metadata = await api.get(selectedId);
        if (mine !== generation) return;
        documentData = metadata;
        offset = 0;
        await loadPage(selectedId, 0, mine, false);
      } catch (error) {
        if (mine !== generation) return;
        ++pageRequest;
        pagerBusy = false;
        body.replaceChildren(unavailable("Optimizer table", error.message));
        say("Load failed");
      }
    }

  const runs = await api.list();
  for (const run of runs) {
    const option = element('option', '', run.label || run.id);
    option.value = run.id;
    select.append(option);
  }
  select.addEventListener('change', () => choose(select.value));
  if (options.id) {
      await choose(options.id);
    } else if (runs.length) {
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
    get page() { return { rows: pageRows, total: totalRows, offset }; },
    destroy: () => host.replaceChildren(),
  };
}

export default mountOptimizer;
