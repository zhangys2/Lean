// The symbol label of a table row: the ticker on screen, the full symbol id in the tooltip, and
// the id shown only when two symbols in the same view share a ticker (so the rows stay told
// apart). Pure: no DOM, no fetch — the node test drives every rule here directly.
//
// A Lean symbol id is the ticker plus a space and the id ("SPY R735QTJ8XC9X"); the ticker is the
// first whitespace-separated token. Two symbols that share a ticker but differ in the id would
// look identical under the ticker alone, so those rows show the full symbol instead.

/** The ticker of one symbol id: the first whitespace-separated token, uppercased for grouping. */
export function tickerOf(symbol) {
  const text = String(symbol ?? '').trim();
  if (text === '') return '';
  return text.split(/\s+/)[0];
}

/**
 * The display label and tooltip of every symbol in one view.
 *
 * @param {string[]} symbols the full symbol ids shown in the same table
 * @returns {Map<string, {label: string, title: string}>} keyed by the exact symbol id; `label` is
 *   the ticker, or the full symbol when another symbol in the list shares its ticker (compared
 *   case-insensitively); `title` is always the full symbol id
 */
export function symbolLabels(symbols) {
  const list = Array.isArray(symbols) ? symbols : [];
  const byTicker = new Map();
  for (const symbol of list) {
    const text = String(symbol ?? '');
    if (text.trim() === '') continue;
    const ticker = tickerOf(text).toLowerCase();
    if (!byTicker.has(ticker)) byTicker.set(ticker, new Set());
    byTicker.get(ticker).add(text);
  }
  const labels = new Map();
  for (const symbol of list) {
    const text = String(symbol ?? '');
    if (text.trim() === '') continue;
    const shared = (byTicker.get(tickerOf(text).toLowerCase())?.size ?? 0) > 1;
    labels.set(text, {
      label: shared ? text : tickerOf(text),
      title: text
    });
  }
  return labels;
}
