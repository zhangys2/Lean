import { cell, unwrap } from './format.js';

export function clear(element) {
  for (const node of element.querySelectorAll('.chart')) {
    node._wlResizeObserver?.disconnect();
  }
  element.replaceChildren();
  return element;
}

export function unavailable(title, source, reason = '') {
  const box = document.createElement('div');
  box.className = 'unavailable';
  const heading = document.createElement('strong');
  heading.textContent = `Not available for this result — ${title}`;
  box.append(heading);
  const body = document.createElement('div');
  body.append('Missing source artifact: ');
  const code = document.createElement('code');
  code.textContent = source || 'unspecified source';
  if (reason) code.title = reason;
  body.append(code, '.');
  if (reason) {
    const detail = document.createElement('div');
    detail.className = 'unavailable-reason';
    detail.textContent = reason;
    body.append(detail);
  }
  box.append(body);
  return box;
}

export function sourceSpan(source, formatter = (value) => String(value)) {
  const { value, reason } = unwrap(source);
  const span = document.createElement('span');
  const present = value !== null && value !== undefined && value !== '';
  span.textContent = present ? formatter(value) : 'not recorded';
  span.title = present
    ? (reason || String(value))
    : (reason || 'not recorded in this result');
  return span;
}

export function rawSpan(raw, reason) {
  const span = document.createElement('span');
  const present = raw !== null && raw !== undefined && raw !== '';
  span.textContent = present ? String(raw) : 'not recorded';
  span.title = present
    ? (reason || String(raw))
    : (reason || 'empty value in source; not zero');
  return span;
}

export function section(title) {
  const card = document.createElement('section');
  card.className = 'card';
  const heading = document.createElement('h2');
  heading.textContent = title;
  card.append(heading);
  return card;
}

/**
 * A client-side table. Pass `rowSelect = { onSelect(row), isSelected(row), keyOf(row) }` to make its
 * rows clickable and to mark the chosen one; `keyOf` stamps a stable key on the row so a later
 * repaint can find it again without rebuilding the table. Rows stay keyboard reachable, so the table
 * is usable without a pointer.
 */
export function table(rows, columns, {
  pageSize = 25, sortable = true, rowSelect = null, label = '', nullsLast = true
} = {}) {
  const wrap = document.createElement('div');
  wrap.className = 'table-scroll';
  const el = document.createElement('table');
  if (label) el.setAttribute('aria-label', label);
  const head = document.createElement('thead');
  const headRow = document.createElement('tr');
  const controls = document.createElement('div');
  controls.className = 'pager';

  let sortIndex = -1;
  let ascending = true;
  let page = 0;

  columns.forEach((column, index) => {
    const th = document.createElement('th');
    th.textContent = column.label;
    if (sortable && column.sortValue) {
      th.classList.add('sortable');
      th.tabIndex = 0;
      const toggle = () => {
        if (sortIndex === index) ascending = !ascending;
        else {
          if (sortIndex >= 0) headRow.children[sortIndex].removeAttribute('aria-sort');
          sortIndex = index;
          ascending = true;
        }
        th.setAttribute('aria-sort', ascending ? 'ascending' : 'descending');
        page = 0;
        render();
      };
      th.addEventListener('click', toggle);
      th.addEventListener('keydown', (event) => {
        if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); toggle(); }
      });
    }
    headRow.append(th);
  });
  head.append(headRow);
  el.append(head);
  const body = document.createElement('tbody');
  el.append(body);
  wrap.append(el);

  const info = document.createElement('span');
  const previous = document.createElement('button');
  previous.type = 'button';
  previous.textContent = 'Previous';
  const next = document.createElement('button');
  next.type = 'button';
  next.textContent = 'Next';
  previous.addEventListener('click', () => { if (page > 0) { page--; render(); } });
  next.addEventListener('click', () => { page++; render(); });
  controls.append(previous, info, next);

  function ordered() {
    if (sortIndex < 0) return rows;
    const column = columns[sortIndex];
    const value = column.sortValue || ((row) => row[column.key]);
    const key = n => typeof n === 'number' && !Number.isFinite(n) ? null : n;
    return [...rows].sort((a, b) => {
      const left = key(value(a));
      const right = key(value(b));
      if (left == null && right == null) return 0;
      if (left == null) return nullsLast ? 1 : -1;
      if (right == null) return nullsLast ? -1 : 1;
      const compared = typeof left === 'number' && typeof right === 'number'
        ? left - right
        : String(left).localeCompare(String(right));
      return ascending ? compared : -compared;
    });
  }

  function render() {
    body.replaceChildren();
    const sorted = ordered();
    const totalPages = Math.max(1, Math.ceil(sorted.length / pageSize));
    page = Math.min(page, totalPages - 1);
    const slice = sorted.slice(page * pageSize, (page + 1) * pageSize);
    for (const row of slice) {
      const tr = document.createElement('tr');
      if (rowSelect) {
        const chosen = Boolean(rowSelect.isSelected && rowSelect.isSelected(row));
        tr.className = chosen ? 'row-selectable selected' : 'row-selectable';
        if (chosen) tr.setAttribute('aria-current', 'true');
        if (rowSelect.keyOf) tr.dataset.rowKey = String(rowSelect.keyOf(row));
        tr.tabIndex = 0;
        const pick = () => { if (rowSelect.onSelect) rowSelect.onSelect(row); };
        tr.addEventListener('click', pick);
        tr.addEventListener('keydown', (event) => {
          if (event.key === 'Enter' || event.key === ' ') { event.preventDefault(); pick(); }
        });
      }
      for (const column of columns) {
        const value = column.render ? column.render(row) : (row[column.key] ?? '—');
        tr.append(cell('td', value, column.numeric ? 'num' : ''));
      }
      body.append(tr);
    }
    info.textContent = `${sorted.length} row${sorted.length === 1 ? '' : 's'} · page ${page + 1}/${totalPages}`;
    previous.disabled = page === 0;
    next.disabled = page + 1 >= totalPages;
  }

  render();
  // A linked view can point the table at a row the reader cannot see, e.g. a selection made from the
  // chart while page 1 is showing. The row is found in the table's own order and its page is shown.
  if (rowSelect && rowSelect.keyOf) {
    wrap.showRow = (key) => {
      const index = ordered().findIndex((row) => String(rowSelect.keyOf(row)) === String(key));
      if (index < 0) return false;
      const target = Math.floor(index / pageSize);
      if (target !== page) {
        page = target;
        render();
      }
      return true;
    };
  }
  const root = document.createDocumentFragment();
  root.append(wrap, controls);
  return root;
}

// Server paging: fetchPage(offset, limit) -> Promise<{ rows, total }>.
// The total comes from the X-Total-Count header (handled in api.js).
export async function pagedTable(fetchPage, columns, { pageSize = 25 } = {}) {
  const wrap = document.createElement('div');
  wrap.className = 'table-scroll';
  const el = document.createElement('table');
  const head = document.createElement('thead');
  const headRow = document.createElement('tr');
  for (const column of columns) {
    const th = document.createElement('th');
    th.textContent = column.label;
    headRow.append(th);
  }
  head.append(headRow);
  el.append(head);
  const body = document.createElement('tbody');
  el.append(body);
  wrap.append(el);

  const controls = document.createElement('div');
  controls.className = 'pager';
  const previous = document.createElement('button');
  previous.type = 'button';
  previous.textContent = 'Previous';
  const info = document.createElement('span');
  const next = document.createElement('button');
  next.type = 'button';
  next.textContent = 'Next';
  controls.append(previous, info, next);

  let offset = 0;
  let total = 0;
  let rows = [];

  function render() {
    body.replaceChildren();
    for (const row of rows) {
      const tr = document.createElement('tr');
      for (const column of columns) {
        const value = column.render ? column.render(row) : (row[column.key] ?? '—');
        tr.append(cell('td', value, column.numeric ? 'num' : ''));
      }
      body.append(tr);
    }
    info.textContent = `${total} row${total === 1 ? '' : 's'} · ${offset + 1}–${offset + rows.length}`;
    previous.disabled = offset === 0;
    next.disabled = offset + rows.length >= total;
  }

  async function load() {
    const page = await fetchPage(offset, pageSize);
    rows = page.rows || [];
    total = Number.isFinite(page.total) ? page.total : rows.length;
    render();
  }

  previous.addEventListener('click', () => {
    offset = Math.max(0, offset - pageSize);
    load().catch(() => { info.textContent = 'Could not load the previous page.'; });
  });
  next.addEventListener('click', () => {
    offset += rows.length || pageSize;
    load().catch(() => { info.textContent = 'Could not load the next page.'; });
  });

  await load();
  const root = document.createDocumentFragment();
  root.append(wrap, controls);
  return root;
}
