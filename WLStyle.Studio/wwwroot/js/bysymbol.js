// Per-symbol statistics of the closed trades of one run, computed from the trades already
// loaded (the normalized shape selection.js produces). Pure: no DOM, no fetch, no state — the
// node test drives every rule here directly.
//
// Win, loss and flat are defined by net profit: a trade with a recorded net profit above zero
// is a win, below zero a loss, exactly zero is flat. A trade with no recorded net profit is
// counted in the trade count but in none of the three, and the row says so (unclassified).
// Averages are taken over the trades that record the value; a side with no recorded value is
// null, never a guessed zero.

function finite(value) {
  if (value === null || value === undefined || value === '') return null;
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? parsed : null;
}

function mean(values) {
  if (values.length === 0) return null;
  return values.reduce((sum, value) => sum + value, 0) / values.length;
}

function sum(values) {
  if (values.length === 0) return null;
  return values.reduce((total, value) => total + value, 0);
}

/** One row of statistics for the trades of a single symbol. */
function rowFor(symbol, trades) {
  const netProfits = [];
  const returns = [];
  const fees = [];
  const bars = [];
  let wins = 0;
  let losses = 0;
  let flat = 0;
  let unclassified = 0;
  for (const trade of trades) {
    const netProfit = finite(trade.netProfit);
    if (netProfit === null) {
      unclassified += 1;
    } else {
      netProfits.push(netProfit);
      if (netProfit > 0) wins += 1;
      else if (netProfit < 0) losses += 1;
      else flat += 1;
    }
    const returnPercent = finite(trade.returnPercent);
    if (returnPercent !== null) returns.push(returnPercent);
    const fee = finite(trade.fees);
    if (fee !== null) fees.push(fee);
    const barsHeld = finite(trade.barsHeld);
    if (barsHeld !== null) bars.push(barsHeld);
  }
  const classified = wins + losses + flat;
  return {
    symbol,
    trades: trades.length,
    wins,
    losses,
    flat,
    unclassified,
    // Win rate over the classified trades; null when no trade records a net profit.
    winRate: classified === 0 ? null : wins / classified,
    netProfit: sum(netProfits),
    avgReturnPercent: mean(returns),
    fees: sum(fees),
    avgBarsHeld: mean(bars)
  };
}

/**
 * Per-symbol rows plus totals. Rows are sorted by symbol (ordinal) so the answer does not
 * depend on the order the trades arrive in; the view re-sorts for its sortable table.
 * The totals are computed over the whole trade list, so they equal the closed trades: the
 * sum of the rows' trade counts is the total trade count, and the totals' net profit, fees
 * and averages are those of all closed trades.
 *
 * @param {object[]} trades normalized closed trades (selection.js shape)
 * @returns {{rows: object[], totals: object}}
 */
export function bySymbol(trades) {
  const list = Array.isArray(trades) ? trades : [];
  const bySymbolMap = new Map();
  for (const trade of list) {
    if (!trade || typeof trade !== 'object') continue;
    const symbol = String(trade.symbol ?? '');
    if (!bySymbolMap.has(symbol)) bySymbolMap.set(symbol, []);
    bySymbolMap.get(symbol).push(trade);
  }
  const rows = [...bySymbolMap.entries()]
    .sort(([left], [right]) => (left < right ? -1 : left > right ? 1 : 0))
    .map(([symbol, symbolTrades]) => rowFor(symbol, symbolTrades));
  const totals = rowFor('', list);
  delete totals.symbol;
  return { rows, totals };
}
