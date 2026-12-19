// The Results tab of the workspace page: sub-tabs Metrics, Equity & Drawdown, Positions (with
// the symbol filter), Monthly/Annual, By Symbol and Distributions. The first four reuse the
// shared section modules; By Symbol and Distributions render the pure modules' numbers as a
// sortable table and as an SVG histogram plus the same numbers as a table. All text reaches
// the DOM as textContent.

import { getResult } from '../js/api.js';
import { edgeNumber as formatEdge, metric, number, pick, text } from '../js/format.js';
import { clear, section, table, unavailable } from '../js/ui.js';
import { selection } from '../js/selection.js';
import { loadTrades, tradesLimit } from '../js/trade-data.js';
import { renderMetrics } from '../js/sections/metrics.js';
import { renderEquity } from '../js/sections/equity.js';
import { renderTrades } from '../js/sections/trades.js';
import { renderReturns } from '../js/sections/returns.js';
import { bySymbol } from '../js/bysymbol.js';
import { distribution, DistributionMetrics } from '../js/distributions.js';
import { symbolLabels } from '../js/symbollabel.js';
import { isCurrentResult, resultGeneration } from '../js/result-generation.js';

const SubTabs = ['metrics', 'equity', 'positions', 'returns', 'bysymbol', 'distributions'];

/**
 * Creates the Results tab controller for one shown run.
 *
 * @param {object} elements { panel, subtabButtons: Map, subpanels: Map }
 * @param {object} options { onOpenChart: () => void, onFilterPositions: (symbol) => void,
 *   isCurrent: () => boolean }
 */
export function createResultsTab(elements, options = {}) {
  const { panel, subtabButtons, subpanels } = elements;
  const state = {
    resultId: '',
    doc: null,
    active: 'metrics',
    rendered: new Set(),
    equityController: null,
    // { query, exact }: exact is set by a By Symbol row (the whole symbol, so SPY excludes
    // SPYG); typed text stays a substring search.
    positionsFilter: { query: '', exact: false },
    generation: 0
  };

  function activate(name) {
    if (!SubTabs.includes(name)) return;
    if (state.active === 'equity' && name !== 'equity') destroyEquity();
    state.active = name;
    for (const sub of SubTabs) {
      const selected = sub === name;
      subtabButtons.get(sub)?.setAttribute('aria-selected', String(selected));
      const subpanel = subpanels.get(sub);
      if (subpanel) subpanel.hidden = !selected;
    }
    options.onSubtabChange?.(name);
    renderActive();
  }

  function destroyEquity() {
    if (state.equityController) {
      state.equityController.destroy();
      state.equityController = null;
    }
    state.rendered.delete(`${state.resultId}:equity`);
  }

  async function renderActive() {
    const name = state.active;
    const subpanel = subpanels.get(name);
    // Hidden panels are rendered on activation, when text and SVG have a real layout. Caching a
    // hidden render would preserve zero-width measurements and overlapping distribution labels.
    if (!subpanel || subpanel.getClientRects().length === 0) return;
    if (!state.resultId) {
      // No run shown: every sub-tab says so instead of running a renderer on a null document,
      // which surfaced as a JavaScript error under the note (and By Symbol / Distributions
      // claimed "the run has no closed trades" with no run at all).
      clear(subpanel);
      const note = document.createElement('p');
      note.className = 'workspace-distribution-note';
      note.textContent = 'No run shown. Run the strategy, or pick one of its earlier runs.';
      subpanel.append(note);
      return;
    }
    const generation = resultGeneration();
    const resultId = state.resultId;
    const key = `${resultId}:${name}`;
    if (state.rendered.has(key)) return;
    try {
      if (name === 'metrics') {
        // The workspace page rounds long numbers for display (full value in the tooltip) and
        // hides the Parsed column, which repeats the raw cell's tooltip, so the value stays
        // visible without sideways scrolling at any width (D2). The old page keeps its table.
        renderMetrics(subpanel, state.doc, { roundValues: true, hideParsed: true });
      } else if (name === 'equity') {
        destroyEquity();
        const controller = await renderEquity(subpanel, state.doc, resultId);
        if (!options.isCurrent?.() || resultGeneration() !== generation || state.active !== name) {
          controller.destroy();
          return;
        }
        state.equityController = controller;
      } else if (name === 'positions') {
        await renderTrades(subpanel, state.doc, resultId, {
          symbolFilter: { query: state.positionsFilter.query, exact: state.positionsFilter.exact },
          // The workspace page shows the ticker with the full symbol id in the tooltip (A7);
          // the old Results page keeps the full symbol id (D1).
          tickerLabels: true,
          onOpen: () => options.onOpenChart?.()
        });
      } else if (name === 'returns') {
        renderReturns(subpanel, state.doc);
      } else if (name === 'bysymbol') {
        await renderBySymbol(subpanel, resultId, generation);
      } else if (name === 'distributions') {
        await renderDistributions(subpanel, resultId, generation);
      }
      if (!options.isCurrent?.() || resultGeneration() !== generation || state.active !== name) return;
      // The panel may have been hidden while a renderer was awaiting data. Do not keep that
      // layout-less paint or its cache entry; the next activation renders with real measurements.
      if (subpanel.getClientRects().length === 0) {
        if (name === 'equity') destroyEquity();
        clear(subpanel);
        return;
      }
      state.rendered.add(key);
    } catch (error) {
      // A late error belongs to the run that was shown when the render started: it appears only
      // while that run is still the one on screen, never appended under another run (B6).
      if (!options.isCurrent?.() || resultGeneration() !== generation || state.resultId !== resultId) return;
      const box = document.createElement('p');
      box.className = 'error';
      box.textContent = `Could not render ${name}: ${error.message}`;
      subpanel.append(box);
    }
  }

  /** The closed trades of the shown run, with the load-limit note the brief requires. */
  async function loadTradesWithLimit(resultId, generation, host) {
    const trades = await loadTrades(resultId);
    if (!options.isCurrent?.() || resultGeneration() !== generation) return null;
    const limit = await tradesLimit(resultId);
    if (!options.isCurrent?.() || resultGeneration() !== generation) return null;
    if (limit) {
      const note = document.createElement('p');
      note.className = 'chart-label';
      note.textContent = `Showing the first ${limit.kept} of ${limit.total} closed trades; `
        + 'the rest are not loaded, so they are not counted here.';
      host.append(note);
    }
    return trades;
  }

  function closedTradesNote(host) {
    const note = document.createElement('p');
    note.className = 'workspace-distribution-note';
    note.textContent = 'Figures are for closed trades. Win, loss and flat are defined by net profit.';
    host.append(note);
  }

  async function renderBySymbol(subpanel, resultId, generation) {
    clear(subpanel);
    const card = section('By Symbol');
    subpanel.append(card);
    const trades = await loadTradesWithLimit(resultId, generation, card);
    if (!trades) return;
    closedTradesNote(card);
    if (trades.length === 0) {
      card.append(unavailable('By Symbol', 'closed trades', 'the run has no closed trades'));
      return;
    }
    const { rows, totals } = bySymbol(trades);
    const currency = pick(state.doc?.configuration ?? {}, 'accountCurrency', 'AccountCurrency') || 'USD';
    // The ticker on screen, the full symbol id in the tooltip; the id is shown only when two
    // symbols of this run share a ticker.
    const labels = symbolLabels(rows.map((row) => row.symbol));
    const symbolCell = (row) => {
      const entry = labels.get(row.symbol);
      if (!entry) return text(row.symbol);
      const span = document.createElement('span');
      span.textContent = entry.label;
      span.title = entry.title;
      return span;
    };
    const columns = [
      { label: 'Symbol', key: 'symbol', sortValue: (row) => row.symbol, render: symbolCell },
      { label: 'Trades', key: 'trades', numeric: true, sortValue: (row) => row.trades },
      { label: 'Wins', key: 'wins', numeric: true, sortValue: (row) => row.wins },
      { label: 'Losses', key: 'losses', numeric: true, sortValue: (row) => row.losses },
      { label: 'Flat', key: 'flat', numeric: true, sortValue: (row) => row.flat },
      { label: 'Win rate', key: 'winRate', numeric: true, sortValue: (row) => row.winRate,
        render: (row) => (row.winRate === null ? 'not recorded' : metric(row.winRate * 100, 'percent')) },
      { label: 'Net profit', key: 'netProfit', numeric: true, sortValue: (row) => row.netProfit,
        render: (row) => (row.netProfit === null ? 'not recorded' : metric(row.netProfit, currency)) },
      { label: 'Avg return %', key: 'avgReturnPercent', numeric: true, sortValue: (row) => row.avgReturnPercent,
        render: (row) => (row.avgReturnPercent === null ? 'not recorded' : metric(row.avgReturnPercent, 'percent')) },
      { label: 'Fees', key: 'fees', numeric: true, sortValue: (row) => row.fees,
        render: (row) => (row.fees === null ? 'not recorded' : metric(row.fees, currency)) },
      { label: 'Avg bars held', key: 'avgBarsHeld', numeric: true, sortValue: (row) => row.avgBarsHeld,
        render: (row) => (row.avgBarsHeld === null ? 'not recorded' : number(row.avgBarsHeld, 2)) }
    ];
    const host = document.createElement('div');
    host.append(table(rows, columns, {
      pageSize: 50,
      rowSelect: {
        keyOf: (row) => row.symbol,
        onSelect: (row) => options.onFilterPositions?.(row.symbol)
      }
    }));
    // The totals row: the same columns over all closed trades.
    const totalsTable = document.createElement('table');
    const headRow = document.createElement('tr');
    for (const column of columns) {
      const th = document.createElement('th');
      th.textContent = column.label;
      headRow.append(th);
    }
    const totalsRow = document.createElement('tr');
    totalsRow.className = 'workspace-totals-row';
    for (const column of columns) {
      const td = document.createElement('td');
      if (column.numeric) td.className = 'num';
      // The symbol column names what the row totals: every closed trade of the run, not the
      // filtered or paged rows above it.
      if (column.key === 'symbol') {
        td.textContent = 'Total (all closed trades)';
      } else {
        td.textContent = column.render ? column.render(totals) : String(totals[column.key] ?? '—');
      }
      totalsRow.append(td);
    }
    totalsTable.append(headRow, totalsRow);
    const totalsWrap = document.createElement('div');
    totalsWrap.className = 'table-scroll';
    totalsWrap.append(totalsTable);
    const hint = document.createElement('p');
    hint.className = 'chart-label';
    hint.textContent = 'Select a row to filter Positions to that symbol.';
    card.append(hint, host, totalsWrap);
  }

  async function renderDistributions(subpanel, resultId, generation) {
    clear(subpanel);
    const card = section('Distributions');
    subpanel.append(card);
    const trades = await loadTradesWithLimit(resultId, generation, card);
    if (!trades) return;
    closedTradesNote(card);

    const controls = document.createElement('div');
    controls.className = 'workspace-settings-actions';
    const label = document.createElement('label');
    label.textContent = 'Metric ';
    const select = document.createElement('select');
    select.setAttribute('aria-label', 'Distribution metric');
    for (const entry of DistributionMetrics) {
      const option = document.createElement('option');
      option.value = entry.key;
      option.textContent = entry.label;
      select.append(option);
    }
    label.append(select);
    controls.append(label);
    const chartHost = document.createElement('div');
    const tableHost = document.createElement('div');
    card.append(controls, chartHost, tableHost);

    const render = () => {
      const result = distribution(trades, select.value);
      renderHistogram(chartHost, result);
      renderDistributionTable(tableHost, result);
    };
    select.addEventListener('change', render);
    render();
  }

  /** Draws the histogram as SVG: counts on the bars, loss bins hatched, gain bins solid. */
  function renderHistogram(host, result) {
    host.replaceChildren();
    const legend = document.createElement('div');
    legend.className = 'workspace-legend';
    for (const [side, text] of [['loss', 'losses (hatched)'], ['gain', 'gains (solid)'], ['flat', 'flat (zero)']]) {
      const item = document.createElement('span');
      const swatch = document.createElement('span');
      swatch.className = `workspace-swatch workspace-swatch-${side}`;
      item.append(swatch, document.createTextNode(text));
      legend.append(item);
    }
    host.append(legend);

    if (result.bins.length === 0) {
      const note = document.createElement('p');
      note.className = 'workspace-distribution-note';
      note.textContent = result.total === 0
        ? 'The run has no closed trades.'
        : `No trade records a ${result.label} value; ${result.noValue} of ${result.total} trades have none and are not binned.`;
      host.append(note);
      return;
    }

    const width = 860;
    const height = 300;
    const padding = { left: 48, right: 12, top: 24, bottom: 40 };
    const plotWidth = width - padding.left - padding.right;
    const plotHeight = height - padding.top - padding.bottom;
    const maxCount = Math.max(...result.bins.map((bin) => bin.count), 1);
    const svgNS = 'http://www.w3.org/2000/svg';
    const svg = document.createElementNS(svgNS, 'svg');
    svg.setAttribute('viewBox', `0 0 ${width} ${height}`);
    svg.setAttribute('class', 'workspace-distribution-chart');
    svg.setAttribute('role', 'img');
    svg.setAttribute('aria-label', `Histogram of closed trades by ${result.label}`);

    // Defs: the hatch pattern that tells loss bins apart without colour.
    const defs = document.createElementNS(svgNS, 'defs');
    const pattern = document.createElementNS(svgNS, 'pattern');
    pattern.setAttribute('id', 'ws-hatch-loss');
    pattern.setAttribute('width', '6');
    pattern.setAttribute('height', '6');
    pattern.setAttribute('patternUnits', 'userSpaceOnUse');
    pattern.setAttribute('patternTransform', 'rotate(45)');
    const line = document.createElementNS(svgNS, 'line');
    line.setAttribute('x1', '0'); line.setAttribute('y1', '0');
    line.setAttribute('x2', '0'); line.setAttribute('y2', '6');
    line.setAttribute('stroke', 'var(--bad)');
    line.setAttribute('stroke-width', '2');
    pattern.append(line);
    defs.append(pattern);
    svg.append(defs);

    const min = Math.min(...result.bins.map((bin) => bin.from));
    const max = Math.max(...result.bins.map((bin) => bin.to));
    const span = max - min === 0 ? 1 : max - min;
    const x = (value) => padding.left + ((value - min) / span) * plotWidth;
    const y = (count) => padding.top + plotHeight - (count / maxCount) * plotHeight;

    // Zero edge marker.
    if (min < 0 && max > 0) {
      const zeroLine = document.createElementNS(svgNS, 'line');
      zeroLine.setAttribute('x1', String(x(0)));
      zeroLine.setAttribute('x2', String(x(0)));
      zeroLine.setAttribute('y1', String(padding.top));
      zeroLine.setAttribute('y2', String(padding.top + plotHeight));
      zeroLine.setAttribute('stroke', 'var(--muted)');
      zeroLine.setAttribute('stroke-dasharray', '4 3');
      svg.append(zeroLine);
    }

    result.bins.forEach((bin, index) => {
      // Bars are placed value-linearly (not by slot), so the dashed zero line sits exactly on
      // the boundary between the last loss bin and the flat/gain bins even when the two sides
      // have different bin widths.
      const degenerate = bin.from === bin.to;
      const barX = degenerate ? x(bin.from) - 3 : x(bin.from) + 1;
      const barWidth = degenerate ? 6 : Math.max(1, x(bin.to) - x(bin.from) - 2);
      const barY = y(bin.count);
      const barHeight = Math.max(bin.count === 0 ? 0 : 1, padding.top + plotHeight - barY);
      const rect = document.createElementNS(svgNS, 'rect');
      rect.setAttribute('x', String(barX));
      rect.setAttribute('y', String(barY));
      rect.setAttribute('width', String(barWidth));
      rect.setAttribute('height', String(barHeight));
      if (bin.side === 'loss') {
        rect.setAttribute('fill', 'url(#ws-hatch-loss)');
        rect.setAttribute('stroke', 'var(--bad)');
      } else if (bin.side === 'gain') {
        rect.setAttribute('fill', 'var(--good)');
      } else {
        rect.setAttribute('fill', 'var(--muted)');
      }
      const title = document.createElementNS(svgNS, 'title');
      // Bins are [from, to); the last bin includes its end, and its text says so.
      const isLast = index === result.bins.length - 1;
      title.textContent = isLast
        ? `[${formatEdge(bin.from)}, ${formatEdge(bin.to)}] (end included) ${bin.side}: ${bin.count}`
        : `[${formatEdge(bin.from)}, ${formatEdge(bin.to)}) ${bin.side}: ${bin.count}`;
      rect.append(title);
      svg.append(rect);
      if (bin.count > 0) {
        const countText = document.createElementNS(svgNS, 'text');
        countText.setAttribute('x', String(barX + barWidth / 2));
        countText.setAttribute('y', String(barY - 4));
        countText.setAttribute('text-anchor', 'middle');
        countText.setAttribute('font-size', '11');
        countText.setAttribute('fill', 'var(--text)');
        countText.textContent = String(bin.count);
        svg.append(countText);
      }
      // The side is also written under each bar, so losses and gains are told apart without colour.
      const sideText = document.createElementNS(svgNS, 'text');
      sideText.setAttribute('x', String(barX + barWidth / 2));
      sideText.setAttribute('y', String(height - 24));
      sideText.setAttribute('text-anchor', 'middle');
      sideText.setAttribute('font-size', '9');
      sideText.setAttribute('fill', 'var(--muted)');
      sideText.textContent = bin.side;
      svg.append(sideText);
    });

    // Axis labels: the first edge, zero, and the last edge, in that priority order. Zero is
    // labelled only when it lies strictly inside the range and each value is labelled once.
    // Measure the actual SVG text: a close zero or a long edge is omitted rather than painted
    // over its neighbour. The table below still carries every exact bin edge.
    const axisLabels = [];
    const labelled = new Set();
    const addAxisLabel = (value, anchor) => {
      if (value < min || value > max || labelled.has(value)) return;
      labelled.add(value);
      axisLabels.push([value, anchor]);
    };
    addAxisLabel(min, 'start');
    if (min < 0 && max > 0) addAxisLabel(0, 'middle');
    addAxisLabel(max, 'end');
    // Measure in the live document: detached SVG text has no reliable laid-out width or font.
    host.append(svg);
    const placedLabels = [];
    for (const [value, anchor] of axisLabels) {
      const text = document.createElementNS(svgNS, 'text');
      text.setAttribute('x', String(x(value)));
      text.setAttribute('y', String(height - 8));
      text.setAttribute('text-anchor', anchor);
      text.setAttribute('font-size', '10');
      text.setAttribute('fill', 'var(--muted)');
      text.textContent = formatEdge(value);
      svg.append(text);
      const width = text.getComputedTextLength();
      const position = x(value);
      const left = anchor === 'start' ? position : anchor === 'end' ? position - width : position - width / 2;
      const right = left + width;
      if (placedLabels.some((placed) => left < placed.right + 4 && right + 4 > placed.left)) {
        text.remove();
        continue;
      }
      placedLabels.push({ left, right });
    }

    const edgeNote = document.createElement('p');
    edgeNote.className = 'workspace-distribution-note';
    edgeNote.textContent = 'Bins are [from, to); the last bin includes its end value.';
    host.append(edgeNote);

    if (result.noValue > 0) {
      const note = document.createElement('p');
      note.className = 'workspace-distribution-note';
      note.textContent = `${result.noValue} of ${result.total} closed trades have no recorded `
        + `${result.label} value and are not binned.`;
      host.append(note);
    }
  }

  /** The same numbers as a table: one row per bin plus the stated no-value count. */
  function renderDistributionTable(host, result) {
    host.replaceChildren();
    if (result.bins.length === 0) return;
    const rows = result.bins.map((bin) => ({
      from: formatEdge(bin.from),
      to: formatEdge(bin.to),
      side: bin.side,
      count: bin.count
    }));
    host.append(table(rows, [
      { label: 'From', key: 'from', sortValue: (row) => Number(row.from) },
      { label: 'To', key: 'to', sortValue: (row) => Number(row.to) },
      { label: 'Side', key: 'side', sortValue: (row) => row.side },
      { label: 'Trades', key: 'count', numeric: true, sortValue: (row) => row.count }
    ], { pageSize: 50, sortable: true }));
    if (result.noValue > 0) {
      const note = document.createElement('p');
      note.className = 'workspace-distribution-note';
      note.textContent = `Not binned (no recorded ${result.label}): ${result.noValue} of ${result.total} closed trades.`;
      host.append(note);
    }
  }

  for (const [name, button] of subtabButtons) {
    button.addEventListener('click', () => activate(name));
    button.addEventListener('keydown', (event) => {
      const index = SubTabs.indexOf(name);
      let next = index;
      if (event.key === 'ArrowRight') next = (index + 1) % SubTabs.length;
      else if (event.key === 'ArrowLeft') next = (index - 1 + SubTabs.length) % SubTabs.length;
      else return;
      event.preventDefault();
      subtabButtons.get(SubTabs[next])?.focus();
      activate(SubTabs[next]);
    });
  }

  return {
    /** Shows a run's results; resultId may be empty (no run shown). */
    show(resultId, doc) {
      const changed = state.resultId !== resultId;
      if (changed) {
        destroyEquity();
        state.rendered = new Set();
        // The Positions filter resets when the strategy or run changes (B6): a filter typed for
        // one run must never silently narrow another run's positions or the chart's "n of N".
        state.positionsFilter = { query: '', exact: false };
        for (const subpanel of subpanels.values()) clear(subpanel);
      }
      state.resultId = resultId ?? '';
      state.doc = doc ?? null;
      if (!state.resultId) {
        renderActive();
        return;
      }
      activate(state.active);
    },
    activate,
    getActive: () => state.active,
    /** Switches to Positions with the symbol filter set exactly (a By Symbol row was chosen). */
    filterPositions(symbol) {
      state.positionsFilter = { query: String(symbol ?? ''), exact: true };
      state.rendered.delete(`${state.resultId}:positions`);
      activate('positions');
      // Re-render even when Positions was already the active sub-tab.
      const subpanel = subpanels.get('positions');
      if (subpanel && state.resultId) {
        clear(subpanel);
        state.rendered.delete(`${state.resultId}:positions`);
        renderActive();
      }
    },
    destroy() {
      destroyEquity();
    }
  };
}
