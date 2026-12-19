import { artifactInfo } from '../api.js';
import {
  dateTime, excursionText, field, isAvailable, metric, number, pick, sourceReason, sourceText, text
} from '../format.js';
import { clear, section, table, unavailable } from '../ui.js';
import { selection } from '../selection.js';
import { loadTrades, tradesLimit } from '../trade-data.js';
import { isCurrentResult, resultGeneration } from '../result-generation.js';
import { filterBySymbol } from '../symbolfilter.js';
import { symbolLabels } from '../symbollabel.js';

// MAE/MFE cells carry both the percentage of the entry price and the account-currency amount of the
// same move, or the source's own reason when the run recorded neither. The row is the normalized
// trade the selection store holds (the API's SourceValues are already unwrapped there), and the cell
// text comes from the same formatter the trade inspector uses, so the two views cannot disagree.
function excursionCell(trade, percentKey, amountKey, currency) {
  const text = excursionText(trade[percentKey], trade[amountKey], currency);
  const span = document.createElement('span');
  span.textContent = text === null ? 'not recorded' : text;
  span.title = text === null
    ? (trade.excursionReason || 'not recorded in this result')
    : text;
  return span;
}

/** Column layout of the closed-trade table, shared by the first render and every repaint. */
function columns(currency, labels = new Map()) {
  const symbolCell = (row) => {
    const symbol = field(row, 'symbol', 'Symbol');
    const entry = labels.get(symbol);
    if (!entry) return text(symbol);
    const span = document.createElement('span');
    span.textContent = entry.label;
    span.title = entry.title;
    return span;
  };
  return [
    { label: 'Symbol', key: 'symbol', render: symbolCell },
    { label: 'Entry (UTC)', key: 'entryTimeUtc', render: (row) => dateTime(field(row, 'entryTimeUtc', 'EntryTimeUtc')) },
    { label: 'Exit (UTC)', key: 'exitTimeUtc', render: (row) => dateTime(field(row, 'exitTimeUtc', 'ExitTimeUtc')) },
    { label: 'Qty', key: 'quantity', numeric: true, render: (row) => number(field(row, 'quantity', 'Quantity')) },
    { label: 'Entry price', key: 'entryPrice', numeric: true, render: (row) => number(field(row, 'entryPrice', 'EntryPrice')) },
    { label: 'Exit price', key: 'exitPrice', numeric: true, render: (row) => number(field(row, 'exitPrice', 'ExitPrice')) },
    { label: 'Fees', key: 'fees', numeric: true, render: (row) => metric(field(row, 'fees', 'Fees'), currency) },
    { label: 'Basis', key: 'entryBasis', numeric: true, render: (row) => metric(field(row, 'entryBasis', 'EntryBasis'), currency) },
    { label: 'Net', key: 'netProfit', numeric: true, render: (row) => metric(field(row, 'netProfit', 'NetProfit'), currency) },
    { label: 'Return %', key: 'returnPercent', numeric: true, render: (row) => metric(field(row, 'returnPercent', 'ReturnPercent'), 'percent') },
    { label: 'MAE', key: 'mae', numeric: true, render: (row) => excursionCell(row, 'maePercent', 'mae', currency) },
    { label: 'MFE', key: 'mfe', numeric: true, render: (row) => excursionCell(row, 'mfePercent', 'mfe', currency) },
    { label: 'Bars', key: 'barsHeld', numeric: true, render: (row) => number(field(row, 'barsHeld', 'BarsHeld')) },
    // The strategy call recorded for each order, as text: the cell names a place, it is not a link.
    { label: 'Entry source', key: 'entrySource', render: (row) => text(sourceText(row.entrySource)) },
    { label: 'Exit source', key: 'exitSource', render: (row) => text(sourceText(row.exitSource)) }
  ];
}

/**
 * The Trades tab. A row is a link into the rest of the page: choosing one selects that trade in the
 * shared store and the caller reveals the Charts tab, which frames and highlights it.
 *
 * @param {HTMLElement} panel the tab panel
 * @param {object} doc the imported result document
 * @param {string} id result id
 * @param {{onOpen?: (trade: object) => void, symbolFilter?: boolean|object, tickerLabels?: boolean}} [options]
 *   `onOpen` runs after the trade is selected; `symbolFilter` adds the ticker filter box
 *   (case-insensitive, "n of N") — the filter narrows only this table, the shared selection keeps
 *   every trade of the run so the chart's "n of N" and its buttons still cover all trades;
 *   `tickerLabels` shows the ticker with the full symbol id in the tooltip (only the workspace
 *   page turns it on — without it the cell shows the full symbol id, as the old pages always did).
 *   Without these options the tab behaves exactly as before.
 */
export async function renderTrades(panel, doc, id, { onOpen, symbolFilter = false, tickerLabels = false } = {}) {
  // The read below belongs to this result: an answer that lands after the reader moved on describes
  // another run's trades and must not enter the shared store or paint into a replaced panel.
  const atRender = resultGeneration();
  clear(panel);
  const card = section('Closed trades');
  panel.append(card);

  const scoreCard = doc.scoreCard || {};
  const info = artifactInfo(doc, 'scorecard-closed-trades');
  if (!isAvailable(scoreCard)) {
    card.append(unavailable('Closed trades', info.path, sourceReason(scoreCard)));
    return;
  }
  const sectionData = pick(scoreCard, 'closedTrades', 'ClosedTrades');
  const reason = sourceReason(sectionData);
  if (!isAvailable(sectionData)) {
    card.append(unavailable('Closed trades', info.path, reason || info.reason));
    return;
  }

  const currency = pick(doc.configuration || {}, 'accountCurrency', 'AccountCurrency') || 'USD';
  const endpoint = `/api/results/${id}/trades`;

  let trades;
  try {
    trades = await loadTrades(id);
  } catch (error) {
    if (!isCurrentResult(atRender, id)) return;
    const detail = error.status === 404
      ? `${endpoint} returned 404; no trade artifact is available for this result.`
      : error.message;
    card.append(unavailable('Closed trades', info.path, detail));
    return;
  }
  if (!isCurrentResult(atRender, id)) return;
  const limit = await tradesLimit(id);
  if (!isCurrentResult(atRender, id)) return;
  // The Charts tab, the equity link and the inspector read the same list, so it enters the store
  // from whichever view loads it first.
  selection.setTrades(trades);
  if (trades.length === 0) {
    card.append(unavailable('Closed trades', info.path, 'the artifact holds no closed trades'));
    return;
  }

  if (limit) {
    const truncated = document.createElement('p');
    truncated.className = 'chart-label';
    truncated.textContent = `Showing the first ${limit.kept} of ${limit.total} closed trades; `
      + 'the rest are not loaded, so they cannot be selected or linked from here.';
    card.append(truncated);
  }
  const hint = document.createElement('p');
  hint.className = 'chart-label';
  hint.textContent = 'Select a trade to open it on the chart.';
  const host = document.createElement('div');
  // The ticker on screen with the full symbol id in the tooltip is an option only the workspace
  // page turns on; without it the cell shows the full symbol id, as the old pages always did.
  const labels = tickerLabels ? symbolLabels(trades.map((trade) => trade.symbol)) : new Map();

  /** (Re)builds the table for the given rows; the paint subscription below reads the live DOM. */
  function mountTable(rows) {
    host.replaceChildren(table(rows, columns(currency, labels), {
      pageSize: 25,
      rowSelect: {
        keyOf: (trade) => trade.key,
        isSelected: (trade) => {
          const current = selection.get();
          return Boolean(current) && current.trade.key === trade.key;
        },
        onSelect: (trade) => {
          selection.selectKey(trade.key);
          if (typeof onOpen === 'function') onOpen(selection.get()?.trade || trade);
        }
      }
    }));
    paint(selection.get());
  }

  if (symbolFilter) {
    // The ticker filter: case-insensitive substring while typing, "n of N", and the filter
    // narrows only this table — the shared selection keeps every trade of the run, so the
    // chart's "n of N" and its buttons still cover all trades (B5). A filter set by a By Symbol
    // row is exact (the whole symbol) until the reader edits the text, which turns it back into
    // a substring search.
    const filterRow = document.createElement('div');
    filterRow.className = 'symbol-filter';
    const label = document.createElement('label');
    label.textContent = 'Symbol filter ';
    const input = document.createElement('input');
    input.type = 'search';
    input.setAttribute('aria-label', 'Symbol filter');
    input.placeholder = 'ticker';
    const count = document.createElement('span');
    count.className = 'symbol-filter-count';
    label.append(input);
    filterRow.append(label, count);
    card.append(hint, filterRow, host);
    const exactQuery = typeof symbolFilter === 'object' && symbolFilter.exact === true
      ? String(symbolFilter.query ?? '')
      : null;
    const applyFilter = () => {
      const useExact = exactQuery !== null && input.value === exactQuery;
      const result = filterBySymbol(trades, input.value, { exact: useExact });
      count.textContent = `${result.matched} of ${result.total}`;
      mountTable(result.trades);
    };
    input.addEventListener('input', applyFilter);
    if (typeof symbolFilter === 'object' && typeof symbolFilter.query === 'string') {
      input.value = symbolFilter.query;
    }
    applyFilter();
  } else {
    card.append(hint, host);
    mountTable(trades);
  }

  // A selection can also arrive from the equity chart or the trade inspector. The pager replaces the
  // tbody's rows, so the paint re-reads the live rows instead of the ones captured at first paint, and
  // turns to the selected row's page when it is not the one on screen.
  function paint(snapshot) {
    const key = snapshot && snapshot.trade ? snapshot.trade.key : '';
    const table = host.querySelector('.table-scroll');
    if (key && table && typeof table.showRow === 'function') table.showRow(key);
    for (const row of host.querySelectorAll('tr.row-selectable')) {
      const chosen = Boolean(key) && row.dataset.rowKey === key;
      row.classList.toggle('selected', chosen);
      if (chosen) row.setAttribute('aria-current', 'true');
      else row.removeAttribute('aria-current');
    }
  }
  paint(selection.get());
  const unsubscribe = selection.subscribe((snapshot) => {
    if (!host.isConnected) {
      unsubscribe();
      return;
    }
    paint(snapshot);
  });
}
