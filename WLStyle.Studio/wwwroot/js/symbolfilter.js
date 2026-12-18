// The symbol filter of the Positions view: narrows the closed trades to one ticker, case-
// insensitively. Pure: no DOM, no fetch — the node test drives every rule here directly.
//
// The filter matches a case-insensitive substring of the trade's symbol, so "spy" finds SPY
// and "S" finds every symbol containing an s. An empty (or whitespace) query matches everything.
// The result carries the matched and total counts so the view can show "n of N", and the
// filtered list keeps the source order, so selection keys and paging stay correct: a trade
// keeps its identity whichever filter is active.

/**
 * @param {object[]} trades normalized closed trades (selection.js shape)
 * @param {string} [query] the ticker text typed into the filter box
 * @returns {{trades: object[], matched: number, total: number}}
 */
export function filterBySymbol(trades, query) {
  const list = Array.isArray(trades) ? trades : [];
  const needle = String(query ?? '').trim().toLowerCase();
  if (needle === '') {
    return { trades: list.slice(), matched: list.length, total: list.length };
  }
  const matched = list.filter((trade) =>
    String(trade && typeof trade === 'object' ? trade.symbol ?? '' : '').toLowerCase().includes(needle));
  return { trades: matched, matched: matched.length, total: list.length };
}
