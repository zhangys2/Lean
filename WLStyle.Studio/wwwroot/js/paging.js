// One page walk for every paged read-only list in the Studio page.
//
// The API clamps `limit` to its own maximum and says how many rows exist in `X-Total-Count`, so the
// walk has to read the page it actually got and keep asking while rows are missing. Stopping on
// "fewer rows than we asked for" silently truncated any list longer than the server's own cap.

/**
 * Collects every row of one paged list.
 *
 * @param {(offset: number) => Promise<{rows: object[], total: number}>} fetchPage
 *   called with the next offset; resolves to that page's rows and the list's total
 * @param {{maxPages?: number}} [options] guard against a server that never reaches its total
 * @returns {Promise<object[]>} the rows in source order
 */
export async function collectPages(fetchPage, { maxPages = 50 } = {}) {
  const rows = [];
  for (let page = 0; page < maxPages; page += 1) {
    const result = await fetchPage(rows.length);
    const added = result && Array.isArray(result.rows) ? result.rows : [];
    rows.push(...added);
    const total = result && Number.isFinite(result.total) ? result.total : rows.length;
    if (added.length === 0 || rows.length >= total) break;
  }
  return rows;
}
