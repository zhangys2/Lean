// Node unit test for the paged-list walk. Run with:
//   node --test WLStyle.Studio.Tests/TestData/paging.test.mjs
// The API clamps its page size, so the walk has to believe the page it got, not the one it asked for.

import test from 'node:test';
import assert from 'node:assert/strict';
import { collectPages } from '../../WLStyle.Studio/wwwroot/js/paging.js';

/** A server that clamps `limit` to `cap` rows per request, like the Studio API does. */
function clampedServer(total, cap) {
  const rows = Array.from({ length: total }, (_, index) => ({ index }));
  const calls = [];
  return {
    calls,
    fetchPage: async (offset) => {
      calls.push(offset);
      const page = rows.slice(offset, offset + cap);
      return { rows: page, total };
    }
  };
}

test('a clamped page size still yields every row', async () => {
  const server = clampedServer(390, 200);
  const rows = await collectPages(server.fetchPage);
  assert.equal(rows.length, 390, 'the whole curve, not just its first page');
  assert.equal(rows[389].index, 389);
  assert.deepEqual(server.calls, [0, 200], 'the next offset follows the rows already read');
});

test('an exact page boundary does not ask again for nothing', async () => {
  const server = clampedServer(400, 200);
  const rows = await collectPages(server.fetchPage);
  assert.equal(rows.length, 400);
  assert.deepEqual(server.calls, [0, 200], 'the total ends the walk, not an empty page');
});

test('a short list is one request', async () => {
  const server = clampedServer(3, 200);
  assert.equal((await collectPages(server.fetchPage)).length, 3);
  assert.deepEqual(server.calls, [0]);
});

test('an empty list and a missing total both terminate', async () => {
  const empty = await collectPages(async () => ({ rows: [], total: 0 }));
  assert.deepEqual(empty, []);
  const noTotal = await collectPages(async (offset) => ({
    rows: offset === 0 ? [{ index: 0 }] : [],
    total: NaN
  }));
  assert.equal(noTotal.length, 1);
});

test('the page cap stops a list whose total never arrives', async () => {
  let served = 0;
  const rows = await collectPages(async (offset) => {
    served += 1;
    return { rows: [{ index: offset }], total: Number.MAX_SAFE_INTEGER };
  }, { maxPages: 3 });
  assert.equal(rows.length, 3);
  assert.equal(served, 3);
});

test('a finite total past the page cap reports how much was kept', async () => {
  const server = clampedServer(1000, 200);
  const limits = [];
  const rows = await collectPages(server.fetchPage, { maxPages: 2, onLimit: (info) => limits.push(info) });
  assert.equal(rows.length, 400, 'the cap still bounds the walk');
  assert.deepEqual(limits, [{ kept: 400, total: 1000 }],
    'the caller hears that the list is a prefix, not the whole list');
});

test('a complete walk reports no limit', async () => {
  const server = clampedServer(390, 200);
  const limits = [];
  const rows = await collectPages(server.fetchPage, { maxPages: 50, onLimit: (info) => limits.push(info) });
  assert.equal(rows.length, 390);
  assert.deepEqual(limits, [], 'nothing was cut, so nothing is reported');
});
