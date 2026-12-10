// One read of a result's chart artifacts, shared by the Charts tab and the trade inspector.
// A capture artifact is the largest file the page fetches, and both views need the same one: the
// tab draws it, the inspector reads the marker tag and the indicator values around a fill.
//
// Both caches belong to the result on screen: `retainCharts` drops every other run's list and
// artifacts, so visiting many results does not grow the page's memory with them.

import { getChart, listCharts } from './api.js';
import { createResultCache } from './result-cache.js';

/** The `/charts` list of one result. */
const ListKey = 'list';
const lists = createResultCache();
const artifacts = createResultCache();

/**
 * The captured chart list of one result, as `/charts` returns it.
 * @param {string} id result id
 */
export function loadChartList(id) {
  return lists.get(id, ListKey, () => listCharts(id));
}

/**
 * One symbol's captured chart artifact.
 * @param {string} id result id
 * @param {string} symbolKey chart list key, never a file path
 */
export function loadChartArtifact(id, symbolKey) {
  return artifacts.get(id, symbolKey, () => getChart(id, symbolKey));
}

/** Drops what was read for one result, so a refresh re-reads artifacts that changed on disk. */
export function forgetCharts(id) {
  if (id) {
    lists.forget(id);
    artifacts.forget(id);
    return;
  }
  lists.clear();
  artifacts.clear();
}

/** Keeps the artifacts of the result on screen and drops those of the result it replaced. */
export function retainCharts(id) {
  lists.retain(id || '');
  artifacts.retain(id || '');
}
