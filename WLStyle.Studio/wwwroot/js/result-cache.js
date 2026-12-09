// One cache shape for the reads a result owns: its closed trades, its curve, its chart list and its
// chart artifacts. Each entry is the promise of one read, so concurrent views share one request, and
// the whole cache belongs to the result on screen rather than to the page session.
//
// Two bounds keep a long session flat: `retain` drops every result the reader has left behind, and
// the cache never holds more than `MaxCachedResults` results even if nobody calls `retain`.

/**
 * How many results the cache may hold before it evicts the oldest one it has not been asked to keep.
 * A session shows one result at a time; the slack covers a switch that is still in flight.
 */
export const MaxCachedResults = 4;

/**
 * @param {{maxResults?: number}} [options]
 * @returns {{
 *   get: (id: string, key: string, load: () => Promise<any>) => Promise<any>,
 *   retain: (id: string) => void,
 *   forget: (id: string) => void,
 *   clear: () => void,
 *   holds: (id: string) => boolean,
 *   count: (id: string) => number,
 *   results: () => number
 * }}
 */
export function createResultCache({ maxResults = MaxCachedResults } = {}) {
  // Insertion order is recency: a result that is read again moves to the end, so the bound evicts
  // the result that has been out of sight the longest.
  const entries = new Map();

  function touch(id) {
    const held = entries.get(id);
    if (!held) return null;
    entries.delete(id);
    entries.set(id, held);
    return held;
  }

  function enforceBound() {
    while (entries.size > Math.max(1, maxResults)) {
      const oldest = entries.keys().next().value;
      entries.delete(oldest);
    }
  }

  return {
    get(id, key, load) {
      const held = touch(id);
      if (held && held.has(key)) return held.get(key);
      const pending = Promise.resolve()
        .then(load)
        .catch((error) => {
          // A failed read is not an answer: drop it so the next view can try again.
          const current = entries.get(id);
          if (current && current.get(key) === pending) current.delete(key);
          throw error;
        });
      const target = held || new Map();
      if (!held) entries.set(id, target);
      target.set(key, pending);
      enforceBound();
      return pending;
    },

    /** Keeps `id` and drops every other result, which is what changing the result means. */
    retain(id) {
      for (const held of [...entries.keys()]) {
        if (held !== id) entries.delete(held);
      }
    },

    forget(id) {
      entries.delete(id);
    },

    clear() {
      entries.clear();
    },

    holds(id) {
      return entries.has(id);
    },

    count(id) {
      const held = entries.get(id);
      return held ? held.size : 0;
    },

    results() {
      return entries.size;
    }
  };
}
