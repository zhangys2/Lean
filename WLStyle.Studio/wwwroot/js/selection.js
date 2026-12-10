// The one client-side selection: which closed trade the user is looking at, in the ordered list of
// trades it belongs to. The Trades, Equity & Drawdown and Charts tabs and the trade inspector all
// read and write this store, and that shared state is what makes their views follow each other.
//
// State and lookups only: no DOM, no fetch. The node test drives every rule here directly.

import { field, sourceText, utcSeconds } from './format.js';

/**
 * Field names a trade document may carry its excursions under: the amount in account currency and
 * the same move in percent of the entry price. The trades API serves each as a SourceValue
 * (`{value, reason}`) while a raw export carries the bare number, and the report is still being
 * extended, so an unknown spelling is simply "not recorded" rather than a zero the user could read
 * as data.
 */
const MaeFields = ['mae', 'Mae', 'maxAdverseExcursion', 'MaxAdverseExcursion'];
const MaePercentFields = [
  'maePercent', 'MaePercent', 'maxAdverseExcursionPercent', 'MaxAdverseExcursionPercent'
];
const MfeFields = [
  'mfe', 'Mfe', 'maxFavorableExcursion', 'MaxFavorableExcursion',
  'maxFavourableExcursion', 'MaxFavourableExcursion'
];
const MfePercentFields = [
  'mfePercent', 'MfePercent', 'maxFavorableExcursionPercent', 'MaxFavorableExcursionPercent',
  'maxFavourableExcursionPercent', 'MaxFavourableExcursionPercent'
];

function finite(value) {
  if (value === null || value === undefined || value === '') return null;
  const parsed = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(parsed) ? parsed : null;
}

/** One value that may be a SourceValue from the API or the bare value of a raw export. */
function sourceValue(raw) {
  if (raw && typeof raw === 'object') {
    return {
      value: finite(field(raw, 'value', 'Value')),
      reason: label(field(raw, 'reason', 'Reason'))
    };
  }
  return { value: finite(raw), reason: null };
}

/**
 * The first recorded number under `names`, else the reason the document gave for having none. A
 * reason is therefore only ever set on a side that carries no number.
 *
 * @returns {{value: number|null, reason: string|null}}
 */
function firstExcursion(source, names) {
  let reason = null;
  for (const name of names) {
    if (source[name] === undefined || source[name] === null) continue;
    const read = sourceValue(source[name]);
    if (read.value !== null) return read;
    if (reason === null && read.reason) reason = read.reason;
  }
  return { value: null, reason };
}

function label(value) {
  if (value === null || value === undefined) return null;
  const text = String(value).trim();
  return text === '' ? null : text;
}

/**
 * Identity of one closed trade across tabs and reloads of the same result. A row that a producer has
 * stamped with its own id is keyed by that id; otherwise the key is the symbol and the two fill
 * stamps, with `occurrence` telling apart the nth trade that shares them (pyramiding, or a round trip
 * that opens and closes on one bar). The ordinal is the row's place among its duplicates in source
 * order, so a re-read of the same rows yields the same keys rather than keys that shift with them.
 */
export function tradeKey(symbol, entryTimeUtc, exitTimeUtc, occurrence = 1) {
  const base = `${symbol}|${entryTimeUtc}|${exitTimeUtc}`;
  return occurrence > 1 ? `${base}|#${occurrence}` : base;
}

/** Producer-side identity, when the trade document carries one. */
function producerIdOf(row) {
  for (const name of ['tradeId', 'TradeId']) {
    const value = label(row[name]);
    if (value !== null) return value;
  }
  return null;
}

/** The key a row would have if it were the only trade with its fields. */
function baseKeyOf(row) {
  const id = producerIdOf(row);
  if (id !== null) return `tradeId:${id}`;
  return tradeKey(
    label(field(row, 'symbol', 'Symbol')),
    label(field(row, 'entryTimeUtc', 'EntryTimeUtc')),
    label(field(row, 'exitTimeUtc', 'ExitTimeUtc')));
}

/**
 * Hands out one key per base key, numbering the repeats. Everything that turns rows or trades into a
 * list the store holds goes through this, so two trades can never share an identity.
 */
function uniqueKeys() {
  const seen = new Map();
  return (base) => {
    const nth = (seen.get(base) || 0) + 1;
    seen.set(base, nth);
    return nth === 1 ? base : `${base}|#${nth}`;
  };
}

/** `Direction` arrives as a bare string from some representations and as a SourceValue from others. */
function directionOf(row) {
  const raw = field(row, 'direction', 'Direction');
  if (raw && typeof raw === 'object') return label(field(raw, 'value', 'Value'));
  return label(raw);
}

/**
 * One optional order source, `{file, line}`, as the artifact carries it. The importer rejected anything
 * that is not a plain file name and a positive line, and the formatter holds the same rule, so a value
 * that could not be printed is dropped here instead of reaching a view.
 */
function sourceOf(value) {
  if (!value || typeof value !== 'object') return null;
  const source = { file: field(value, 'file', 'File'), line: field(value, 'line', 'Line') };
  return sourceText(source) === null ? null : source;
}

/**
 * One closed-trade row, read once into the shape every linked view uses, so no tab has to know the
 * result JSON's casing, numeric-string rules or optional fields.
 *
 * @param {object} row a row from the trades API or the closed-trades fixture
 * @param {{key?: string, occurrence?: number}} [identity] the key this row was given in its list;
 *   `normalizeTrades` supplies it so duplicates are told apart, a lone row needs neither
 * @returns {object|null} null when the row cannot be placed on a timeline (no symbol or no times)
 */
export function normalizeTrade(row, { key: givenKey = null, occurrence = 1 } = {}) {
  if (!row || typeof row !== 'object') return null;
  const symbol = label(field(row, 'symbol', 'Symbol'));
  const entryTimeUtc = label(field(row, 'entryTimeUtc', 'EntryTimeUtc'));
  const exitTimeUtc = label(field(row, 'exitTimeUtc', 'ExitTimeUtc'));
  // utcSeconds(null) would read as 1970; a missing timestamp has to stay missing.
  const entrySeconds = entryTimeUtc === null ? null : utcSeconds(entryTimeUtc);
  const exitSeconds = exitTimeUtc === null ? null : utcSeconds(exitTimeUtc);
  if (!symbol || entrySeconds === null || exitSeconds === null) return null;
  const mae = firstExcursion(row, MaeFields);
  const maePercent = firstExcursion(row, MaePercentFields);
  const mfe = firstExcursion(row, MfeFields);
  const mfePercent = firstExcursion(row, MfePercentFields);
  const base = baseKeyOf(row);
  return {
    key: givenKey || (occurrence > 1 ? `${base}|#${occurrence}` : base),
    symbol,
    entryTimeUtc,
    exitTimeUtc,
    entrySeconds,
    // A source row whose exit precedes its entry still has one span to shade and frame.
    exitSeconds: Math.max(entrySeconds, exitSeconds),
    quantity: finite(field(row, 'quantity', 'Quantity')),
    entryPrice: finite(field(row, 'entryPrice', 'EntryPrice')),
    exitPrice: finite(field(row, 'exitPrice', 'ExitPrice')),
    fees: finite(field(row, 'fees', 'Fees')),
    entryBasis: finite(field(row, 'entryBasis', 'EntryBasis')),
    netProfit: finite(field(row, 'netProfit', 'NetProfit')),
    returnPercent: finite(field(row, 'returnPercent', 'ReturnPercent')),
    barsHeld: finite(field(row, 'barsHeld', 'BarsHeld')),
    direction: directionOf(row),
    entrySource: sourceOf(field(row, 'entrySource', 'EntrySource')),
    exitSource: sourceOf(field(row, 'exitSource', 'ExitSource')),
    // Excursions arrive already unwrapped, so no view has to know they can be SourceValues, and the
    // reason survives for the case where the document has the fields but holds no number.
    mae: mae.value,
    maePercent: maePercent.value,
    mfe: mfe.value,
    mfePercent: mfePercent.value,
    excursionReason: mae.reason || mfe.reason || maePercent.reason || mfePercent.reason || null
  };
}

/** Normalized rows in source order, with rows that carry no timeline dropped. */
export function normalizeTrades(rows) {
  if (!Array.isArray(rows)) return [];
  const trades = [];
  const nextKey = uniqueKeys();
  for (const row of rows) {
    if (!row || typeof row !== 'object') continue;
    const trade = normalizeTrade(row, { key: nextKey(baseKeyOf(row)) });
    if (trade) trades.push(trade);
  }
  return trades;
}

/** Trades whose keys repeat get the repeats numbered, so the store can tell their rows apart. */
function withUniqueTradeKeys(list) {
  const keys = list.map((trade) => trade.key);
  if (new Set(keys).size === keys.length) return list;
  const nextKey = uniqueKeys();
  return list.map((trade) => ({ ...trade, key: nextKey(trade.key) }));
}

/**
 * How far `seconds` sits from the trade's own span: 0 while the trade is open, otherwise the gap to
 * the nearer end. Ties therefore go to the trade that is open, which is what "the trade at this
 * time" means on an equity point.
 */
export function spanDistance(trade, seconds) {
  if (seconds < trade.entrySeconds) return trade.entrySeconds - seconds;
  if (seconds > trade.exitSeconds) return seconds - trade.exitSeconds;
  return 0;
}

/**
 * Index of the trade open at `seconds`, or of the nearest one when no trade is open then. The first
 * trade wins a tie, so the answer does not depend on the direction the list is walked.
 *
 * `accept` narrows the candidates, which is how a click on one symbol's chart stays on that symbol:
 * the answer is the nearest trade among those the filter allows, never one from another chart.
 *
 * @param {(trade: object) => boolean} [accept]
 * @returns {number} index into `trades`, or -1 when there is nothing to choose
 */
export function nearestTradeIndex(trades, seconds, accept = null) {
  if (!Array.isArray(trades) || trades.length === 0 || !Number.isFinite(seconds)) return -1;
  const allowed = typeof accept === 'function' ? accept : () => true;
  let best = -1;
  let bestDistance = Infinity;
  for (let index = 0; index < trades.length; index += 1) {
    if (!allowed(trades[index])) continue;
    const distance = spanDistance(trades[index], seconds);
    if (distance < bestDistance) {
      bestDistance = distance;
      best = index;
    }
  }
  return best;
}

/**
 * Index of the trade whose own fill is at `fill.seconds` on `fill.side`, falling back to the nearest
 * trade when no trade starts or ends exactly there.
 *
 * A click on a chart marker lands on one order's arrow, and that order is either an entry or an exit:
 * a buy marker is the entry of the trade it opened, a sell marker is the exit of the trade it closed
 * (a reversal's sell closed one trade while opening the next). Resolving by time alone is not enough,
 * because an earlier trade that is still open covers the later entry's time and ties at distance zero.
 *
 * @param {(trade: object) => boolean} [accept] narrows the candidates, e.g. to the chart's own symbol
 * @param {{seconds: number, side?: string, occurrence?: number}} fill the marker's time, the side it
 *   was drawn for, and its ordinal among same-second, same-side fills (two orders can fill together)
 * @returns {number} index into `trades`, or -1 when there is nothing to choose
 */
export function fillTradeIndex(trades, fill, accept = null) {
  if (!Array.isArray(trades) || trades.length === 0) return -1;
  const seconds = fill && Number.isFinite(fill.seconds) ? fill.seconds : NaN;
  if (!Number.isFinite(seconds)) return -1;
  const allowed = typeof accept === 'function' ? accept : () => true;
  // A partial print is not a closed-trade endpoint, even when its second and side collide with one:
  // clicking it must leave the selection alone.
  if (fill.partial) return -1;
  if (fill.side === 'buy' || fill.side === 'sell') {
    // A long opens with a buy and closes with a sell; a short is the mirror image. On a reversal one
    // fill ends a trade and opens the next; the earlier one in source order, the trade being closed, wins.
    const entrySide = (trade) => (/short/i.test(String(trade.direction || '')) ? 'sell' : 'buy');
    const isEntry = (trade) => trade.entrySeconds === seconds && entrySide(trade) === fill.side;
    const isExit = (trade) => trade.exitSeconds === seconds && entrySide(trade) !== fill.side;
    const exact = [];
    for (let index = 0; index < trades.length; index += 1) {
      if (allowed(trades[index]) && (isEntry(trades[index]) || isExit(trades[index]))) exact.push(index);
    }
    if (exact.length > 0) {
      const ordinal = Number.isInteger(fill.occurrence) && fill.occurrence > 0 ? fill.occurrence : 0;
      // A marker ordinal past the matching trades describes a fill no closed trade ends (a partial
      // order, a marker of another run): keep the current selection rather than guessing.
      return ordinal < exact.length ? exact[ordinal] : -1;
    }
  }
  // A fill that is neither this trade's entry nor its exit (a partial exit, a marker of another run)
  // still answers with the trade open at that time, which is what a click on the curve does.
  return nearestTradeIndex(trades, seconds, allowed);
}

/**
 * The selection store shared by every linked view.
 *
 * @returns {{
 *   get: () => ({index: number, trade: object, count: number}|null),
 *   list: () => object[],
 *   setTrades: (trades: object[]) => void,
 *   select: (index: number) => void,
 *   selectKey: (key: string) => void,
 *   selectNearest: (seconds: number, accept?: (trade: object) => boolean) => void,
 *   selectFill: (fill: {seconds: number, side?: string}, accept?: (trade: object) => boolean) => void,
 *   next: () => void,
 *   previous: () => void,
 *   clear: () => void,
 *   nearestIndex: (seconds: number) => number,
 *   subscribe: (listener: (selection: object|null) => void) => () => void
 * }}
 */
export function createSelectionStore() {
  let trades = [];
  let index = -1;
  const listeners = new Set();

  function snapshot() {
    if (index < 0 || index >= trades.length) return null;
    return { index, trade: trades[index], count: trades.length };
  }

  function notify() {
    const current = snapshot();
    for (const listener of [...listeners]) listener(current);
  }

  function select(nextIndex) {
    const bounded = Number.isFinite(nextIndex) && nextIndex >= 0 && nextIndex < trades.length
      ? Math.trunc(nextIndex)
      : -1;
    if (bounded === index) return;
    index = bounded;
    notify();
  }

  return {
    get: snapshot,
    list() { return trades; },

    /**
     * Replaces the trade list. Two tabs loading the same rows is the normal case, so an identical
     * list is a no-op: it must not reset the selection or re-notify every listener.
     */
    setTrades(list) {
      const next = withUniqueTradeKeys(
        Array.isArray(list) ? list.filter((trade) => trade && trade.key) : []);
      const unchanged = next.length === trades.length
        && next.every((trade, at) => trade.key === trades[at].key);
      if (unchanged) return;
      const chosen = index >= 0 && index < trades.length ? trades[index].key : '';
      trades = next;
      index = chosen ? trades.findIndex((trade) => trade.key === chosen) : -1;
      notify();
    },

    select,
    selectKey(key) {
      select(key ? trades.findIndex((trade) => trade.key === key) : -1);
    },
    selectNearest(seconds, accept) {
      select(nearestTradeIndex(trades, seconds, accept));
    },
    /** Selects the trade a chart marker's fill belongs to; see `fillTradeIndex`. */
    selectFill(fill, accept) {
      const index = fillTradeIndex(trades, fill, accept);
      if (index >= 0) select(index);
      // An unusable click still clears; only an ordinal past the matching trades keeps the row.
      else if (!fill || !Number.isFinite(fill.seconds)) select(-1);
    },
    /** Steps one trade on and stops at the end rather than dropping the selection. */
    next() {
      select(index < 0 ? 0 : Math.min(index + 1, trades.length - 1));
    },
    previous() {
      select(index < 0 ? 0 : Math.max(index - 1, 0));
    },
    clear() {
      select(-1);
    },
    nearestIndex(seconds, accept) {
      return nearestTradeIndex(trades, seconds, accept);
    },
    subscribe(listener) {
      if (typeof listener !== 'function') return () => {};
      listeners.add(listener);
      return () => listeners.delete(listener);
    }
  };
}

/** The store the Studio page shares between its tabs; one per page load. */
export const selection = createSelectionStore();
