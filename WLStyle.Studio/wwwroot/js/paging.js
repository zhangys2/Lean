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
 * @param {{maxPages?: number, onLimit?: (info: {kept: number, total: number}) => void}} [options]
 *   `maxPages` guards against a server that never reaches its total; when it alone ends the walk,
 *   `onLimit` hears how many rows were kept out of how many the server reported, so a caller can
 *   say the list is incomplete instead of presenting the prefix as the whole list.
 * @returns {Promise<object[]>} the rows in source order
 */
export async function collectPages(fetchPage, { maxPages = 50, onLimit = null } = {}) {
  const rows = [];
  let total = 0;
  let complete = false;
  for (let page = 0; page < maxPages; page += 1) {
    const result = await fetchPage(rows.length);
    const added = result && Array.isArray(result.rows) ? result.rows : [];
    rows.push(...added);
    total = result && Number.isFinite(result.total) ? result.total : rows.length;
    if (added.length === 0 || rows.length >= total) {
      complete = true;
      break;
    }
  }
  if (!complete && typeof onLimit === 'function' && rows.length < total) {
    onLimit({ kept: rows.length, total });
  }
  return rows;
}
