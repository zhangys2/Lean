// Node test for the per-result caches behind the linked views. Run with:
//   node --test WLStyle.Studio.Tests/TestData/result-cache.test.mjs
//
// A session that visits many runs must not keep every run's trades and chart artifacts alive, and a
// refresh must re-read what changed on disk. Both modules are driven through a stubbed fetch, so the
// requests they make and keep are visible.

import test from 'node:test';
import assert from 'node:assert/strict';

globalThis.window = globalThis;
globalThis.location = { search: '', hostname: '127.0.0.1' };
globalThis.document = { cookie: '' };

const requested = [];
const payloads = new Map();
function payloadFor(url) {
  if (payloads.has(url)) return payloads.get(url);
  if (/\/trades\?/.test(url)) {
    const id = /results\/([^/]+)\/trades/.exec(url)[1];
    return [{ Symbol: 'SPY', EntryTimeUtc: '2013-10-07T13:32:00Z', ExitTimeUtc: '2013-10-07T13:33:00Z', Quantity: 1, EntryPrice: 100, ExitPrice: 101, Fees: 1, EntryBasis: 100, NetProfit: 1, BarsHeld: 1, id }];
  }
  if (/\/curve\?/.test(url)) {
    const parsed = new URL(url, 'http://studio');
    const offset = Number(parsed.searchParams.get('offset') || 0);
    const limit = Number(parsed.searchParams.get('limit') || 0);
    return Array.from({ length: 450 }, (_, index) => ({ timeUtc: '2013-10-07T13:32:00Z', equity: index }))
      .slice(offset, offset + limit);
  }
  if (/\/charts$/.test(url)) return { availability: 'available', symbols: [] };
  if (/\/charts\/.+/.test(url)) return { key: 'SPY', bars: [], markers: [] };
  return {};
}
globalThis.fetch = async (url) => {
  requested.push(url);
  const body = payloadFor(url);
  return {
    ok: true,
    status: 200,
    headers: { get: (name) => (name.toLowerCase() === 'x-total-count'
      ? String(/\/curve\?/.test(url) ? 450 : (Array.isArray(body) ? body.length : 0))
      : null) },
    json: async () => body
  };
};

const { createResultCache, MaxCachedResults } = await import('../../WLStyle.Studio/wwwroot/js/result-cache.js');
const { loadTrades, forgetTrades, retainTrades } = await import('../../WLStyle.Studio/wwwroot/js/trade-data.js');
const { loadChartArtifact, loadChartList, forgetCharts, retainCharts } =
  await import('../../WLStyle.Studio/wwwroot/js/chart-data.js');
const { loadAllCurve } = await import('../../WLStyle.Studio/wwwroot/js/api.js');

test('one promise per (result, key): concurrent callers share one read', async () => {
  const cache = createResultCache();
  let loads = 0;
  const load = async () => { loads += 1; return { rows: [1] }; };
  const [first, second] = await Promise.all([cache.get('run-a', 'rows', load), cache.get('run-a', 'rows', load)]);
  assert.equal(loads, 1, 'the second caller joins the first read');
  assert.equal(first, second);
  assert.equal(cache.holds('run-a'), true);
  assert.equal(cache.count('run-a'), 1);
  assert.equal(cache.results(), 1);
});

test('retain drops every cached result except the one on screen', async () => {
  const cache = createResultCache();
  await cache.get('run-a', 'rows', async () => [1]);
  await cache.get('run-b', 'rows', async () => [2]);
  await cache.get('run-b', 'SPY', async () => ({ key: 'SPY' }));
  assert.equal(cache.results(), 2);

  cache.retain('run-b');
  assert.equal(cache.holds('run-a'), false, 'the previous result is evicted on a result change');
  assert.equal(cache.holds('run-b'), true);
  assert.equal(cache.count('run-b'), 2, 'both of the current result’s entries stay');

  cache.retain('run-c');
  assert.equal(cache.results(), 0, 'nothing is kept for a result that holds nothing');
  assert.equal(cache.holds('run-b'), false);
});

test('forget drops one result, clear drops everything, a failed read is not cached', async () => {
  const cache = createResultCache();
  await cache.get('run-a', 'rows', async () => [1]);
  await cache.get('run-b', 'rows', async () => [2]);
  cache.forget('run-a');
  assert.equal(cache.holds('run-a'), false);
  assert.equal(cache.holds('run-b'), true);
  cache.clear();
  assert.equal(cache.results(), 0);

  let attempts = 0;
  const failing = async () => { attempts += 1; throw new Error('boom'); };
  await assert.rejects(() => cache.get('run-a', 'rows', failing), /boom/);
  await assert.rejects(() => cache.get('run-a', 'rows', failing), /boom/);
  assert.equal(attempts, 2, 'a failed read is retried instead of being cached');
});

test('the cache is bounded even when nothing calls retain', async () => {
  const cache = createResultCache();
  for (let index = 0; index < MaxCachedResults + 3; index += 1) {
    await cache.get(`run-${index}`, 'rows', async () => [index]);
  }
  assert.equal(cache.results(), MaxCachedResults, 'the oldest result is evicted at the bound');
  assert.equal(cache.holds('run-0'), false);
  assert.equal(cache.holds(`run-${MaxCachedResults + 2}`), true);
});

test('the trades module keeps the current result and drops the one it replaced', async () => {
  const before = requested.length;
  const a = await loadTrades('run-a');
  assert.equal(a.length, 1);
  const readsAfterA = requested.filter((url) => url.includes('/results/run-a/trades')).length;
  await loadTrades('run-a');
  assert.equal(requested.filter((url) => url.includes('/results/run-a/trades')).length, readsAfterA,
    'the second load reads nothing, it uses the cache');

  await loadTrades('run-b');
  retainTrades('run-b');
  const afterSwitch = requested.length;
  await loadTrades('run-b');
  assert.equal(requested.length, afterSwitch, 'retain keeps the current result cached across a switch');
  await loadTrades('run-a');
  assert.ok(requested.filter((url) => url.includes('/results/run-a/trades')).length > readsAfterA,
    'once evicted, a revisit re-reads the trades');

  forgetTrades();
  const afterForget = requested.length;
  await loadTrades('run-b');
  assert.ok(requested.length > afterForget, 'a refresh drops the rows it is about to re-read');
  assert.ok(requested.length > before);
});

test('the chart module keeps only the current result’s artifacts', async () => {
  await loadChartList('run-a');
  await loadChartArtifact('run-a', 'SPY');
  const forA = requested.length;
  await loadChartArtifact('run-a', 'SPY');
  assert.equal(requested.length, forA, 'one artifact read per symbol');

  retainCharts('run-b');
  await loadChartArtifact('run-a', 'SPY');
  assert.ok(requested.length > forA, 'an evicted result’s artifact is read again when revisited');

  const beforeForget = requested.length;
  await loadChartArtifact('run-b', 'SPY');
  forgetCharts('run-b');
  await loadChartArtifact('run-b', 'SPY');
  assert.ok(requested.length > beforeForget + 1, 'a refresh itself drops the result it re-reads');
});

test('the curve walk asks for the server page and is cached per result', async () => {
  const rows = await loadAllCurve('run-curve');
  assert.equal(rows.length, 450);
  const urls = requested.filter((url) => url.includes('/results/run-curve/curve'));
  assert.equal(urls.length, 3, 'three pages of 200 for 450 rows');
  assert.ok(urls.every((url) => url.includes('limit=200')), 'the walk asks for the server cap');

  await loadAllCurve('run-curve');
  assert.equal(requested.filter((url) => url.includes('/results/run-curve/curve')).length, urls.length,
    'a second Equity mount reuses the one walk');
});
