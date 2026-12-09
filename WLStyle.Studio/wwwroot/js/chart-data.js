// One read of a result's chart artifacts, shared by the Charts tab and the trade inspector.
// A capture artifact is the largest file the page fetches, and both views need the same one: the
// tab draws it, the inspector reads the marker tag and the indicator values around a fill.

import { getChart, listCharts } from './api.js';

const lists = new Map();
const artifacts = new Map();

function artifactKey(id, symbolKey) {
  return `${id}|${symbolKey}`;
}

/**
 * The captured chart list of one result, as `/charts` returns it.
 * @param {string} id result id
 */
export function loadChartList(id) {
  if (!lists.has(id)) {
    const pending = listCharts(id).catch((error) => {
      lists.delete(id);
      throw error;
    });
    lists.set(id, pending);
  }
  return lists.get(id);
}

/**
 * One symbol's captured chart artifact.
 * @param {string} id result id
 * @param {string} symbolKey chart list key, never a file path
 */
export function loadChartArtifact(id, symbolKey) {
  const key = artifactKey(id, symbolKey);
  if (!artifacts.has(key)) {
    const pending = getChart(id, symbolKey).catch((error) => {
      artifacts.delete(key);
      throw error;
    });
    artifacts.set(key, pending);
  }
  return artifacts.get(key);
}

/** Drops what was read for one result, so a refresh re-reads artifacts that changed on disk. */
export function forgetCharts(id) {
  if (id) {
    lists.delete(id);
    for (const key of [...artifacts.keys()]) {
      if (key.startsWith(`${id}|`)) artifacts.delete(key);
    }
    return;
  }
  lists.clear();
  artifacts.clear();
}
