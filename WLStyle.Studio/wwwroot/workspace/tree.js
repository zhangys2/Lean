// The strategy tree of the workspace page: workspace strategies grouped by folder (shared/
// marked), the read-only built-ins group, the name filter, and the trash list with restore.
// All text reaches the DOM as textContent, never as HTML.

import { workspaceApi } from './api.js';

/** Builds one tree item button: one line, ellipsized, with the full path as the tooltip. */
function itemButton(label, { current, badge, dirty, title, onClick }) {
  const button = document.createElement('button');
  button.type = 'button';
  button.className = 'workspace-tree-item';
  const text = document.createElement('span');
  text.className = 'workspace-tree-label';
  text.textContent = label;
  button.append(text);
  if (title) button.title = title;
  if (current) button.setAttribute('aria-current', 'true');
  if (badge) {
    const span = document.createElement('span');
    span.className = 'workspace-tree-badge';
    span.textContent = badge;
    button.append(span);
  }
  if (dirty) {
    const mark = document.createElement('span');
    mark.className = 'workspace-tree-dirty';
    mark.textContent = '•';
    mark.title = 'unsaved changes';
    mark.setAttribute('aria-label', 'unsaved changes');
    button.append(mark);
  }
  button.addEventListener('click', onClick);
  return button;
}

function group(title, items) {
  const section = document.createElement('section');
  section.className = 'workspace-tree-group';
  const heading = document.createElement('h3');
  heading.textContent = title;
  const list = document.createElement('ul');
  for (const item of items) {
    const li = document.createElement('li');
    li.append(item);
    list.append(li);
  }
  section.append(heading, list);
  return section;
}

/**
 * Renders the tree into the host element.
 *
 * @param {HTMLElement} host the #tree-groups element
 * @param {object} listing the GET /api/workspace/strategies response
 * @param {object} state { openPath, openBuiltIn, filter, isDirty(path), onOpenWorkspace(path),
 *   onOpenBuiltIn(typeName) }
 */
export function renderTree(host, listing, state) {
  host.replaceChildren();
  const filter = String(state.filter ?? '').trim().toLowerCase();
  const matches = (name) => filter === '' || String(name).toLowerCase().includes(filter);

  // Workspace strategies, grouped by folder; shared/** marked.
  const workspace = Array.isArray(listing?.workspace) ? listing.workspace : [];
  const byFolder = new Map();
  for (const file of workspace) {
    if (!matches(file.name ?? file.path)) continue;
    const folder = file.folder ?? '';
    if (!byFolder.has(folder)) byFolder.set(folder, []);
    byFolder.get(folder).push(file);
  }
  const folders = [...byFolder.keys()].sort((a, b) => (a < b ? -1 : a > b ? 1 : 0));
  if (folders.length === 0) {
    const empty = document.createElement('p');
    empty.className = 'workspace-tree-empty';
    empty.textContent = workspace.length === 0
      ? 'No workspace strategies yet. Use New to create one from the template.'
      : 'No strategy matches the name filter.';
    host.append(empty);
  }
  for (const folder of folders) {
    const items = byFolder.get(folder)
      .sort((a, b) => (a.path < b.path ? -1 : a.path > b.path ? 1 : 0))
      .map((file) => itemButton(file.name ?? file.path, {
        current: state.openPath === file.path,
        badge: file.shared ? 'shared' : null,
        dirty: typeof state.isDirty === 'function' && state.isDirty(file.path),
        title: file.path,
        onClick: () => state.onOpenWorkspace(file.path)
      }));
    host.append(group(folder === '' ? 'Workspace' : folder, items));
  }

  // Built-ins: a read-only group the reader can collapse; the heading already says built-in, so
  // the rows carry no per-row badge. Opening one shows it read-only with Clone to edit.
  const builtIns = (Array.isArray(listing?.builtIns) ? listing.builtIns : [])
    .filter((builtIn) => matches(builtIn.displayName ?? builtIn.typeName));
  if (builtIns.length > 0) {
    const items = builtIns.map((builtIn) => itemButton(builtIn.displayName ?? builtIn.typeName, {
      current: state.openBuiltIn === builtIn.typeName,
      title: builtIn.cloneable
        ? `${builtIn.typeName} — read-only; clone to edit`
        : `${builtIn.typeName} — read-only${builtIn.reason ? `: ${builtIn.reason}` : ''}`,
      onClick: () => state.onOpenBuiltIn(builtIn.typeName)
    }));
    const details = document.createElement('details');
    details.className = 'workspace-tree-group workspace-tree-builtins';
    const summary = document.createElement('summary');
    summary.textContent = 'Built-in strategies (read-only)';
    const list = document.createElement('ul');
    for (const item of items) {
      const li = document.createElement('li');
      li.append(item);
      list.append(li);
    }
    details.append(summary, list);
    host.append(details);
  }
}

/** Renders the trash list with a Restore button per entry. */
export function renderTrash(listHost, entries, onRestore) {
  listHost.replaceChildren();
  const list = Array.isArray(entries) ? entries : [];
  if (list.length === 0) {
    const item = document.createElement('li');
    item.className = 'workspace-tree-empty';
    item.textContent = 'The trash is empty.';
    listHost.append(item);
    return;
  }
  for (const entry of list) {
    const li = document.createElement('li');
    const label = document.createElement('span');
    label.textContent = entry.path ?? entry.id;
    label.title = `${entry.id}${entry.hasSettings ? ' (with settings)' : ''}`;
    const restore = document.createElement('button');
    restore.type = 'button';
    restore.textContent = 'Restore';
    restore.addEventListener('click', () => onRestore(entry));
    li.append(label, restore);
    listHost.append(li);
  }
}

/** Loads the strategies listing and the trash, and renders both. */
export async function loadTree(host, trashHost, state, statusEl) {
  const [listing, trash] = await Promise.all([
    workspaceApi.listStrategies(),
    workspaceApi.listTrash()
  ]);
  renderTree(host, listing, state);
  renderTrash(trashHost, trash?.entries, state.onRestoreTrash);
  if (statusEl) statusEl.textContent = '';
  return { listing, trash };
}
