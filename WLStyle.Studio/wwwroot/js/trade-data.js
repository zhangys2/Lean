// One read of a result's closed trades, normalized once, shared by every view that links to the
// selection. The API page is capped server-side (200 rows), so the walk uses the page it actually
// got back as its own stride instead of assuming a page size.
//
// The cache belongs to the result on screen: `retainTrades` drops the result the reader has left,
// so a session that visits many runs keeps one run's rows.

import { getTradesPage } from './api.js';
import { collectPages } from './paging.js';
import { createResultCache } from './result-cache.js';
import { normalizeTrades } from './selection.js';

/** Rows requested per call; the server clamps it, so read `rows.length` and never assume it. */
const PageSize = 200;
const MaxPages = 500;

/** One entry per result: the whole closed-trade list. */
const RowsKey = 'rows';
const cache = createResultCache();

async function fetchAll(id) {
  let limit = null;
  const rows = await collectPages(
    (offset) => getTradesPage(id, { offset, limit: PageSize }),
    { maxPages: MaxPages, onLimit: (info) => { limit = info; } });
  return { trades: normalizeTrades(rows), limit };
}

/**
 * Every closed trade of one result, in source order, as the normalized shape the selection store
 * and the linked views use. Concurrent callers share one fetch.
 *
 * @param {string} id result id
 * @returns {Promise<object[]>} normalized trades (empty when the result has none)
 */
export function loadTrades(id) {
  if (!id) return Promise.resolve([]);
  return cache.get(id, RowsKey, () => fetchAll(id)).then((loaded) => loaded.trades);
}

/**
 * The page limit that cut this result's closed-trade list, or null when the whole list was read.
 * Call it after `loadTrades(id)`: it shares that read instead of asking again.
 *
 * @param {string} id result id
 * @returns {Promise<{kept: number, total: number}|null>} kept and reported rows, null when complete
 */
export function tradesLimit(id) {
  if (!id) return Promise.resolve(null);
  return cache.get(id, RowsKey, () => fetchAll(id)).then((loaded) => loaded.limit);
}

/** Drops the cached rows for one result, so a refresh re-reads an artifact that changed on disk. */
export function forgetTrades(id) {
  if (id) cache.forget(id);
  else cache.clear();
}

/** Keeps the rows of the result on screen and drops those of the result it replaced. */
export function retainTrades(id) {
  cache.retain(id || '');
}
