// All result data comes from the read-only API. Fixture mode is a local dev
// convenience that reads the committed v1 sample through fetch(), never files.

import { pick, sectionValue, sourceReason } from './format.js';

const params = new URLSearchParams(window.location.search);
const fixtureMode = params.get('fixture') === '1';
const FIXTURE_URL = 'fixtures/sample-result-v1.json';
let fixturePromise = null;

export function isFixtureMode() { return fixtureMode; }

export function selectedResultId() { return params.get('result') || ''; }

function fixture() {
  if (!fixturePromise) {
    fixturePromise = fetch(FIXTURE_URL, { cache: 'no-store' })
      .then((response) => {
        if (!response.ok) throw new Error(`Fixture request failed (${response.status})`);
        return response.json();
      });
  }
  return fixturePromise;
}

async function getJson(url) {
  const response = await fetch(url, { headers: { Accept: 'application/json' } });
  if (!response.ok) throw new Error(`Request failed (${response.status}) for ${url}`);
  return response.json();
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
      throw new Error(`Fixture is ${actual}; requested ${id}.`);
    }
    return doc;
  }
  if (!id) throw new Error('No result selected.');
  return getJson(`/api/results/${encodeURIComponent(id)}`);
}

function artifactSection(doc, camel, pascal) {
  return pick(doc.scoreCard || {}, camel, pascal) || null;
}

export async function getCurve(id) {
  if (fixtureMode) {
    const doc = await fixture();
    return sectionValue(artifactSection(doc, 'equityAndDrawdownCurve', 'EquityAndDrawdownCurve'));
  }
  return getJson(`/api/results/${encodeURIComponent(id)}/curve`);
}

export async function getTrades(id) {
  if (fixtureMode) {
    const doc = await fixture();
    return sectionValue(artifactSection(doc, 'closedTrades', 'ClosedTrades'));
  }
  return getJson(`/api/results/${encodeURIComponent(id)}/trades`);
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
