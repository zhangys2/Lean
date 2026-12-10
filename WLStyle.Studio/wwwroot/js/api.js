// All result data comes from the read-only API. Fixture mode is a local dev
// convenience that reads the committed v1 sample through fetch(), never files.

import { pick, sectionValue, sourceReason } from './format.js';
import { announceAuthRequired, assertSessionCurrent, fetchInSession, markAuthenticated } from './auth-session.js';
import { collectPages } from './paging.js';
import { createResultCache } from './result-cache.js';

async function failureReason(response, url) {
  const fallback = `Request failed (${response.status}) for ${url}`;
  try {
    const body = await response.json();
    if (body && typeof body.reason === 'string' && body.reason) return body.reason;
    if (body && typeof body.error === 'string' && body.error) return body.error;
  } catch {
    // Non-JSON error body: keep the status line.
  }
  return fallback;
}

const params = new URLSearchParams(window.location.search);
const fixtureMode = params.get('fixture') === '1';
const FIXTURE_URL = 'fixtures/sample-result-v1.json';
const LOCAL_HOSTS = new Set(['127.0.0.1', 'localhost']);
let fixturePromise = null;

export function isFixtureMode() { return fixtureMode; }
export function isLocalMode() { return LOCAL_HOSTS.has(window.location.hostname); }
export function selectedResultId() { return params.get('result') || ''; }

export class ApiError extends Error {
  constructor(message, status) {
    super(message);
    this.status = status;
  }
}

function readCookie(name) {
  const prefix = `${name}=`;
  const entry = document.cookie.split(';').map((part) => part.trim()).find((part) => part.startsWith(prefix));
  return entry ? decodeURIComponent(entry.slice(prefix.length)) : '';
}

export function csrfToken() {
  return readCookie('studio-csrf');
}

function fixture() {
  if (!fixturePromise) {
    fixturePromise = fetch(FIXTURE_URL, { cache: 'no-store', credentials: 'same-origin' })
      .then((response) => {
        if (!response.ok) throw new ApiError(`Fixture request failed (${response.status})`, response.status);
        return response.json();
      });
  }
  return fixturePromise;
}

async function request(url, options = {}) {
  const headers = { Accept: 'application/json', ...(options.headers || {}) };
  const { response, requestGeneration } = await fetchInSession(url, { ...options, headers, credentials: 'same-origin' });
  if (response.status === 401) {
    announceAuthRequired(url, requestGeneration);
    throw new ApiError('Authentication required (401); sign in to continue.', 401);
  }
  if (!response.ok) {
    const reason = await failureReason(response, url);
    assertSessionCurrent(requestGeneration);
    throw new ApiError(reason, response.status);
  }
  assertSessionCurrent(requestGeneration);
  return { response, requestGeneration };
}

async function getJson(url) {
  const { response, requestGeneration } = await request(url);
  const payload = await response.json();
  assertSessionCurrent(requestGeneration);
  return payload;
}

async function getPaged(url, { offset = 0, limit = 1000 } = {}) {
  const separator = url.includes('?') ? '&' : '?';
  const { response, requestGeneration } = await request(
    `${url}${separator}offset=${offset}&limit=${limit}`
  );
  const header = response.headers.get('X-Total-Count') ?? response.headers.get('x-total-count');
  const payload = await response.json();
  assertSessionCurrent(requestGeneration);
  const rows = Array.isArray(payload)
    ? payload
    : (payload && Array.isArray(payload.rows) ? payload.rows : []);
  const total = header !== null && Number.isFinite(Number(header)) ? Number(header) : rows.length;
  return { rows, total };
}

function pageOf(rows, { offset, limit }) {
  return { rows: rows.slice(offset, offset + limit), total: rows.length };
}

function asList(payload) {
  if (Array.isArray(payload)) return payload;
  if (payload && Array.isArray(payload.results)) return payload.results;
  if (payload && Array.isArray(payload.items)) return payload.items;
  return [];
}

export async function listResults() {
  if (fixtureMode) {
    const doc = await fixture();
    const run = doc.run || {};
    const strategy = doc.strategy || {};
    const id = pick(run, 'id', 'Id') || 'sample-result';
    return [{
      id,
      label: `${id} · ${pick(strategy, 'name', 'Name') || ''} — ${pick(run, 'status', 'Status') || ''}`,
      status: pick(run, 'status', 'Status') || ''
    }];
  }
  return asList(await getJson('/api/results')).map((item) => ({
    id: item.id,
    label: item.label || item.id,
    status: item.status || ''
  })).filter((item) => item.id);
}

export async function getResult(id) {
  if (fixtureMode) {
    const doc = await fixture();
    const actual = pick(doc.run || {}, 'id', 'Id');
    if (id && actual && id !== actual) {
      throw new ApiError(`Fixture is ${actual}; requested ${id}.`, 400);
    }
    return doc;
  }
  if (!id) throw new ApiError('No result selected.', 400);
  return getJson(`/api/results/${encodeURIComponent(id)}`);
}

function artifactSection(doc, camel, pascal) {
  return pick(doc.scoreCard || {}, camel, pascal) || null;
}

export async function getCurvePage(id, paging) {
  if (fixtureMode) {
    const doc = await fixture();
    return pageOf(sectionValue(artifactSection(doc, 'equityAndDrawdownCurve', 'EquityAndDrawdownCurve')) || [], paging);
  }
  return getPaged(`/api/results/${encodeURIComponent(id)}/curve`, paging);
}

export async function getTradesPage(id, paging) {
  if (fixtureMode) {
    const doc = await fixture();
    return pageOf(sectionValue(artifactSection(doc, 'closedTrades', 'ClosedTrades')) || [], paging);
  }
  return getPaged(`/api/results/${encodeURIComponent(id)}/trades`, paging);
}

/** What the server actually returns per page, so the walk does not ask for 1000 and receive 200. */
const CurvePageSize = 200;
const MaxCurvePages = 50;

/**
 * One walk per result, shared by every Equity mount. The API re-imports the artifact for every page,
 * so a second mount must not repeat the walk; the cache entry holds the rows and the page-limit
 * signal together.
 */
const curveCache = createResultCache();

async function fetchCurve(id) {
  let limit = null;
  const rows = await collectPages(
    (offset) => getCurvePage(id, { offset, limit: CurvePageSize }),
    { maxPages: MaxCurvePages, onLimit: (info) => { limit = info; } });
  return { rows, limit };
}

/**
 * Every equity/drawdown point of one result, from a walk cached per result.
 *
 * @param {string} id result id
 * @param {{onLimit?: (info: {kept: number, total: number}) => void}} [options]
 *   hears the truncation signal when the page cap, not the total, ended the walk
 * @returns {Promise<object[]>} the rows in source order
 */
export async function loadAllCurve(id, { onLimit = null } = {}) {
  if (!id) throw new ApiError('No result selected.', 400);
  const loaded = await curveCache.get(id, 'curve', () => fetchCurve(id));
  if (loaded.limit && typeof onLimit === 'function') onLimit(loaded.limit);
  return loaded.rows;
}

/** Drops the cached curve for one result (a refresh), or for every result. */
export function forgetCurve(id) {
  if (id) curveCache.forget(id);
  else curveCache.clear();
}

/** Keeps the curve of the result on screen and drops those of the result it replaced. */
export function retainCurve(id) {
  curveCache.retain(id || '');
}

export async function listCharts(id) {
  if (!id) throw new ApiError('No result selected.', 400);
  return getJson(`/api/results/${encodeURIComponent(id)}/charts`);
}

export async function getChart(id, symbolKey) {
  if (!id) throw new ApiError('No result selected.', 400);
  if (!symbolKey) throw new ApiError('No chart symbol selected.', 400);
  const { response, requestGeneration } = await request(
    `/api/results/${encodeURIComponent(id)}/charts/${encodeURIComponent(symbolKey)}`
  );
  const chart = await response.json();
  assertSessionCurrent(requestGeneration);
  return chart;
}

export function artifactFor(doc, kind) {
  const artifacts = Array.isArray(doc.artifacts) ? doc.artifacts : [];
  const match = artifacts.find((entry) => pick(entry, 'kind', 'Kind') === kind);
  return match ? pick(match, 'path', 'Path') || kind : kind;
}

export function artifactInfo(doc, kind) {
  const artifacts = Array.isArray(doc.artifacts) ? doc.artifacts : [];
  const match = artifacts.find((entry) => pick(entry, 'kind', 'Kind') === kind);
  return {
    path: match ? pick(match, 'path', 'Path') || kind : kind,
    reason: match ? sourceReason(match) : '',
    availability: match ? pick(match, 'availability', 'Availability') || '' : ''
  };
}

export async function login(credential) {
  const response = await fetch('/api/auth/login', {
    method: 'POST',
    credentials: 'same-origin',
    headers: {
      'Content-Type': 'application/json',
      'X-CSRF-Token': csrfToken()
    },
    body: JSON.stringify({ credential })
  });
  let body = null;
  try { body = await response.json(); } catch { /* non-JSON error body */ }
  if (!response.ok) {
    throw new Error(body && body.error ? String(body.error) : `Login failed (${response.status}).`);
  }
  markAuthenticated();
  return true;
}
