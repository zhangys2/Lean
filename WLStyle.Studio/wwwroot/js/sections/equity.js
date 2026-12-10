import { loadAllCurve, artifactInfo } from '../api.js';
import { dateTime, isAvailable, pick, sourceReason } from '../format.js';
import { clear, section, unavailable } from '../ui.js';
import { chartAvailable, drawdownPoints, equityPoints, lineChart } from '../charts.js';
import { spanBounds } from './chart-link.js';
import { createSpanShade } from './span-shade.js';
import { selection } from '../selection.js';
import { loadTrades } from '../trade-data.js';
import { isCurrentResult, resultGeneration } from '../result-generation.js';

/**
 * Equity and drawdown, linked to the selected trade.
 *
 * A click on either curve selects the trade that was open at that moment (or the nearest one), and
 * the selected trade's span is shaded on both curves. The shading follows the shared selection, so
 * it also appears when the trade was chosen on the Trades or Charts tab.
 *
 * The tab owns two charts, two resize observers, two shade primitives and one subscription to the
 * selection store, so it hands back a controller: `destroy()` takes all of that down, and clears the
 * panel only while the panel still holds this render's card. The caller calls it when the tab is left
 * and before a result change replaces the panel, and it may call it on a controller that answered
 * after a newer result mounted into the same panel: that is a no-op on the panel, not its teardown.
 *
 * @returns {Promise<{destroy: () => void}>}
 */
export async function renderEquity(panel, doc, id) {
  const generation = resultGeneration();
  clear(panel);

  const card = section('Equity and drawdown');
  panel.append(card);

  // What this render created, filled in as it goes. A render that answered late may find the panel
  // already holding a newer result's view, so teardown works from here and never from the panel.
  const containers = [];
  const built = [];
  const shades = [];
  let unsubscribe = null;
  let destroyed = false;

  /**
   * Takes down everything this render owns — its charts with their resize observers and listeners, the
   * shade primitives attached to their series, and its subscription — and clears the panel only while
   * the panel still holds this render's card. A newer mount may have replaced that card already, so
   * the panel is not ours to empty: only what this render created is.
   */
  function teardown() {
    if (destroyed) return;
    destroyed = true;
    if (unsubscribe) {
      unsubscribe();
      unsubscribe = null;
    }
    for (let index = 0; index < built.length; index += 1) {
      const container = containers[index];
      if (container && container._wlResizeObserver) {
        container._wlResizeObserver.disconnect();
        container._wlResizeObserver = null;
      }
      const drawing = built[index];
      if (!drawing) continue;
      if (typeof drawing.series.detachPrimitive === 'function') {
        drawing.series.detachPrimitive(shades[index]);
      } else if (shades[index]) {
        shades[index].detached();
      }
      if (typeof drawing.chart.remove === 'function') drawing.chart.remove();
    }
    if (typeof panel.contains === 'function' && panel.contains(card)) clear(panel);
  }

  /** A tab that showed nothing still has to be disposable, so every early return shares this. */
  function placeholder() {
    return { destroy: teardown };
  }

  const scoreCard = doc.scoreCard || {};
  if (!isAvailable(scoreCard)) {
    const info = artifactInfo(doc, 'scorecard-equity-drawdown');
    card.append(unavailable('Equity and drawdown curve', info.path, sourceReason(scoreCard)));
    return placeholder();
  }
  const curveSection = pick(scoreCard, 'equityAndDrawdownCurve', 'EquityAndDrawdownCurve');
  const curveReason = sourceReason(curveSection);
  if (!isAvailable(curveSection)) {
    const info = artifactInfo(doc, 'scorecard-equity-drawdown');
    card.append(unavailable('Equity and drawdown curve', info.path, curveReason || info.reason));
    return placeholder();
  }

  let curve;
  let curveLimit = null;
  try {
    curve = await loadAllCurve(id, { onLimit: (info) => { curveLimit = info; } });
  } catch (error) {
    const endpoint = `/api/results/${id}/curve`;
    const detail = error.status === 404
      ? `${endpoint} returned 404; no curve artifact is available for this result.`
      : error.message;
    card.append(unavailable('Equity and drawdown curve', artifactInfo(doc, 'scorecard-equity-drawdown').path, detail));
    return placeholder();
  }
  if (!isCurrentResult(generation, id)) return placeholder();
  if (!Array.isArray(curve) || curve.length === 0) {
    card.append(unavailable('Equity and drawdown curve has no rows', artifactInfo(doc, 'scorecard-equity-drawdown').path));
    return placeholder();
  }
  if (!chartAvailable()) {
    card.append(unavailable('Chart library (vendored Lightweight Charts file)', 'vendor/lightweight-charts'));
    return placeholder();
  }

  // The trades are what a click on a curve resolves to, so the tab asks for them itself: the reader
  // may never have opened the Trades tab. A read that answers after the result changed describes
  // another run's trades and must not enter the shared store.
  const tradesReady = loadTrades(id).then((trades) => {
    if (!isCurrentResult(generation, id)) return [];
    selection.setTrades(trades);
    return trades;
  }).catch(() => []);

  const hint = document.createElement('p');
  hint.className = 'chart-label chart-link-hint';
  const equityLabel = document.createElement('p');
  equityLabel.className = 'chart-label';
  equityLabel.textContent = 'Equity (account currency)';
  const equity = document.createElement('div');
  equity.className = 'chart';
  const drawdownLabel = document.createElement('p');
  drawdownLabel.className = 'chart-label';
  drawdownLabel.textContent = 'Drawdown (percentage points)';
  const drawdown = document.createElement('div');
  drawdown.className = 'chart';
  card.append(hint, equityLabel, equity, drawdownLabel, drawdown);

  const equityPoints_ = equityPoints(curve);
  const drawdownPoints_ = drawdownPoints(curve);
  const equityTimes = equityPoints_.map((point) => point.time);
  const drawdownTimes = drawdownPoints_.map((point) => point.time);
  const loadedThrough = equityTimes.length > 0 ? equityTimes[equityTimes.length - 1] : null;
  const truncatedNote = curveLimit
    ? ` The API returned the first ${curveLimit.kept} of ${curveLimit.total} points.`
    : '';

  // One click handler for both curves: the trade open at that time is the same answer from either.
  const pickTime = (seconds) => selection.selectNearest(seconds);
  const equityChart = lineChart(equity, equityPoints_, { color: '#64b5f6', title: 'Equity', onPick: pickTime });
  const drawdownChart = lineChart(drawdown, drawdownPoints_, { color: '#ef8a8a', title: 'Drawdown %', onPick: pickTime });

  shades.push(createSpanShade(), createSpanShade());
  built.push(equityChart, drawdownChart);
  containers.push(equity, drawdown);
  if (equityChart && typeof equityChart.series.attachPrimitive === 'function') {
    equityChart.series.attachPrimitive(shades[0]);
  }
  if (drawdownChart && typeof drawdownChart.series.attachPrimitive === 'function') {
    drawdownChart.series.attachPrimitive(shades[1]);
  }

  /** Paints the band and the caption for one selection. */
  function paint(snapshot) {
    if (!snapshot || !snapshot.trade) {
      shades[0].setSpan(null);
      shades[1].setSpan(null);
      hint.textContent = 'Click a point to select the trade open at that time.'
        + truncatedNote;
      return;
    }
    const trade = snapshot.trade;
    // A curve cut at the page cap has no point for a trade past its last one. Shading it would snap
    // the band onto that last point and put it on the wrong dates, so it is stated instead.
    const beyondLoaded = loadedThrough !== null && trade.entrySeconds > loadedThrough;
    shades[0].setSpan(beyondLoaded ? null : spanBounds(equityTimes, trade.entrySeconds, trade.exitSeconds));
    shades[1].setSpan(beyondLoaded ? null : spanBounds(drawdownTimes, trade.entrySeconds, trade.exitSeconds));
    hint.textContent = `Selected trade ${snapshot.index + 1} of ${snapshot.count}: ${trade.symbol}, `
      + `${dateTime(trade.entryTimeUtc)} → ${dateTime(trade.exitTimeUtc)} `
      + (beyondLoaded ? '(past the loaded curve, so not shaded).' : '(shaded on both curves).')
      + truncatedNote;
  }

  paint(selection.get());
  unsubscribe = selection.subscribe((snapshot) => {
    // A tab that has been replaced (a result change, or a re-render) must stop listening.
    if (destroyed || !hint.isConnected) {
      unsubscribe();
      return;
    }
    paint(snapshot);
  });
  await tradesReady;
  // The render answered after the tab or the result had already moved on: it hands back the same
  // teardown, which takes its own charts and subscription down without touching a panel that a newer
  // mount may already be using.
  if (destroyed) return placeholder();

  return { destroy: teardown };
}
