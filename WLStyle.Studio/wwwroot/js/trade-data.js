// One read of a result's closed trades, normalized once, shared by every view that links to the
// selection. The API page is capped server-side (200 rows), so the walk uses the page it actually
// got back as its own stride instead of assuming a page size.

import { getTradesPage } from './api.js';
import { collectPages } from './paging.js';
import { normalizeTrades } from './selection.js';

/** Rows requested per call; the server clamps it, so read `rows.length` and never assume it. */
const PageSize = 200;
const MaxPages = 500;

const cache = new Map();

async function fetchAll(id) {
  const rows = await collectPages(
    (offset) => getTradesPage(id, { offset, limit: PageSize }),
    { maxPages: MaxPages });
  return normalizeTrades(rows);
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
  if (!cache.has(id)) {
    const pending = fetchAll(id).catch((error) => {
      cache.delete(id);
      throw error;
    });
    cache.set(id, pending);
  }
  return cache.get(id);
}

/** Drops the cached rows for one result, so a refresh re-reads an artifact that changed on disk. */
export function forgetTrades(id) {
  if (id) cache.delete(id);
  else cache.clear();
}
