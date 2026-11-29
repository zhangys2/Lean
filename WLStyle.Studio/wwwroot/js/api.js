// All result data comes from the read-only API. Fixture mode is a local dev
// convenience that reads the committed v1 sample through fetch(), never files.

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
    return [{
      id: doc.run?.id || 'sample-result',
      label: `${doc.run?.id || 'sample-result'} · ${doc.strategy?.typeName || ''}`.trim(),
      status: doc.run?.status || ''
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
    if (id && doc.run?.id && id !== doc.run.id) {
      throw new Error(`Fixture is ${doc.run.id}; requested ${id}.`);
    }
    return doc;
  }
  if (!id) throw new Error('No result selected.');
  return getJson(`/api/results/${encodeURIComponent(id)}`);
}

export async function getCurve(id) {
  if (fixtureMode) {
    const doc = await fixture();
    return doc.scoreCard?.equityAndDrawdownCurve ?? null;
  }
  return getJson(`/api/results/${encodeURIComponent(id)}/curve`);
}

export async function getTrades(id) {
  if (fixtureMode) {
    const doc = await fixture();
    return doc.scoreCard?.closedTrades ?? null;
  }
  return getJson(`/api/results/${encodeURIComponent(id)}/trades`);
}

export function artifactFor(doc, kind) {
  const artifact = (doc.artifacts || []).find((entry) => entry.kind === kind);
  return artifact?.relativePath || kind;
}
