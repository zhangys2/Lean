// The workspace page's API client. Every request goes through fetchInSession so a late answer
// from a previous session is dropped, 401 announces the login overlay, and mutations carry the
// CSRF token from the studio-csrf cookie. Errors carry the server's error text and status.

import { announceAuthRequired, assertSessionCurrent, fetchInSession } from '../js/auth-session.js';
import { csrfToken } from '../js/api.js';

export class WorkspaceApiError extends Error {
  constructor(message, status, body) {
    super(message);
    this.name = 'WorkspaceApiError';
    this.status = status;
    this.body = body ?? null;
  }
}

async function request(url, options = {}) {
  const headers = { Accept: 'application/json', ...(options.headers || {}) };
  const method = String(options.method || 'GET').toUpperCase();
  if (method !== 'GET' && method !== 'HEAD') {
    headers['X-CSRF-Token'] = csrfToken();
  }
  const { response, requestGeneration } = await fetchInSession(url, {
    ...options, headers, credentials: 'same-origin'
  });
  if (response.status === 401) {
    announceAuthRequired(url, requestGeneration);
    throw new WorkspaceApiError('Authentication required (401); sign in to continue.', 401);
  }
  let body = null;
  const contentType = response.headers.get('content-type') || '';
  if (contentType.includes('json')) {
    try { body = await response.json(); } catch { body = null; }
  }
  assertSessionCurrent(requestGeneration);
  if (!response.ok) {
    const message = (body && typeof body.error === 'string' && body.error)
      || `Request failed (${response.status}) for ${url}`;
    throw new WorkspaceApiError(message, response.status, body);
  }
  return body;
}

function query(params) {
  const search = new URLSearchParams();
  for (const [key, value] of Object.entries(params)) {
    if (value !== undefined && value !== null && value !== '') search.set(key, value);
  }
  const text = search.toString();
  return text === '' ? '' : `?${text}`;
}

const fileUrl = (path) => `/api/editor/files/${String(path).split('/').map(encodeURIComponent).join('/')}`;

export const workspaceApi = {
  // Strategy tree and file lifecycle.
  listStrategies: () => request('/api/workspace/strategies'),
  createStrategy: (path) => request('/api/workspace/strategies/create', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ path })
  }),
  cloneStrategy: (body) => request('/api/workspace/strategies/clone', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  }),
  renameStrategy: (body) => request('/api/workspace/strategies/rename', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  }),
  deleteStrategy: (body) => request('/api/workspace/strategies/delete', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  }),
  listTrash: () => request('/api/workspace/trash'),
  restoreTrash: (body) => request('/api/workspace/trash/restore', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  }),
  restoreRun: (body) => request('/api/workspace/strategies/restore-run', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  }),

  // The open strategy's source, settings, parameters and runs.
  getFile: (path) => request(fileUrl(path)),
  putFile: (path, text, baseSourceHash) => request(fileUrl(path), {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ text, baseSourceHash })
  }),
  getSettings: (path) => request(`/api/workspace/settings${query({ path })}`),
  putSettings: (path, baseRevision, settings) => request(`/api/workspace/settings${query({ path })}`, {
    method: 'PUT',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ baseRevision, settings })
  }),
  getParameters: (path) => request(`/api/workspace/parameters${query({ path })}`),
  listRuns: (strategyId) => request(`/api/workspace/runs${query({ strategyId })}`),
  // Fallback when the settings file is corrupt (no readable id): runs found by recorded path.
  listRunsByPath: (path) => request(`/api/workspace/runs${query({ path })}`),
  getSourceState: (path) => request(`/api/workspace/source-state${query({ path })}`),
  getRunSource: (runId) => request(`/api/runs/${encodeURIComponent(runId)}/source`),
  startRun: (body) => request('/api/workspace/runs', {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify(body)
  }),
  getRun: (runId) => request(`/api/runs/${encodeURIComponent(runId)}`),
  cancelRun: (runId) => request(`/api/runs/${encodeURIComponent(runId)}/cancel`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: '{}'
  }),
  listAllRuns: () => request('/api/runs'),

  // Result documents and artifacts of the shown run (shared with the Results page).
  getResult: (id) => request(`/api/results/${encodeURIComponent(id)}`)
};
