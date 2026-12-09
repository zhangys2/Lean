import { loadAllCurve, artifactInfo } from '../api.js';
import { dateTime, isAvailable, pick, sourceReason } from '../format.js';
import { clear, section, unavailable } from '../ui.js';
import { chartAvailable, drawdownPoints, equityPoints, lineChart } from '../charts.js';
import { spanBounds } from './chart-link.js';
import { createSpanShade } from './span-shade.js';
import { selection } from '../selection.js';
import { loadTrades } from '../trade-data.js';

/**
 * Equity and drawdown, linked to the selected trade.
 *
 * A click on either curve selects the trade that was open at that moment (or the nearest one), and
 * the selected trade's span is shaded on both curves. The shading follows the shared selection, so
 * it also appears when the trade was chosen on the Trades or Charts tab.
 */
export async function renderEquity(panel, doc, id) {
  clear(panel);
  const card = section('Equity and drawdown');
  panel.append(card);

  const scoreCard = doc.scoreCard || {};
  if (!isAvailable(scoreCard)) {
    const info = artifactInfo(doc, 'scorecard-equity-drawdown');
    card.append(unavailable('Equity and drawdown curve', info.path, sourceReason(scoreCard)));
    return;
  }
  const curveSection = pick(scoreCard, 'equityAndDrawdownCurve', 'EquityAndDrawdownCurve');
  const curveReason = sourceReason(curveSection);
  if (!isAvailable(curveSection)) {
    const info = artifactInfo(doc, 'scorecard-equity-drawdown');
    card.append(unavailable('Equity and drawdown curve', info.path, curveReason || info.reason));
    return;
  }

  let curve;
  try {
    curve = await loadAllCurve(id);
  } catch (error) {
    const endpoint = `/api/results/${id}/curve`;
    const detail = error.status === 404
      ? `${endpoint} returned 404; no curve artifact is available for this result.`
      : error.message;
    card.append(unavailable('Equity and drawdown curve', artifactInfo(doc, 'scorecard-equity-drawdown').path, detail));
    return;
  }
  if (!Array.isArray(curve) || curve.length === 0) {
    card.append(unavailable('Equity and drawdown curve has no rows', artifactInfo(doc, 'scorecard-equity-drawdown').path));
    return;
  }
  if (!chartAvailable()) {
    card.append(unavailable('Chart library (vendored Lightweight Charts file)', 'vendor/lightweight-charts'));
    return;
  }

  // The trades are what a click on a curve resolves to, so the tab asks for them itself: the reader
  // may never have opened the Trades tab.
  const tradesReady = loadTrades(id).then((trades) => {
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

  // One click handler for both curves: the trade open at that time is the same answer from either.
  const pickTime = (seconds) => selection.selectNearest(seconds);
  const equityChart = lineChart(equity, equityPoints_, { color: '#64b5f6', title: 'Equity', onPick: pickTime });
  const drawdownChart = lineChart(drawdown, drawdownPoints_, { color: '#ef8a8a', title: 'Drawdown %', onPick: pickTime });

  const shades = [createSpanShade(), createSpanShade()];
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
      hint.textContent = 'Click a point to select the trade open at that time.';
      return;
    }
    const trade = snapshot.trade;
    shades[0].setSpan(spanBounds(equityTimes, trade.entrySeconds, trade.exitSeconds));
    shades[1].setSpan(spanBounds(drawdownTimes, trade.entrySeconds, trade.exitSeconds));
    hint.textContent = `Selected trade ${snapshot.index + 1} of ${snapshot.count}: ${trade.symbol}, `
      + `${dateTime(trade.entryTimeUtc)} → ${dateTime(trade.exitTimeUtc)} (shaded on both curves).`;
  }

  paint(selection.get());
  const unsubscribe = selection.subscribe((snapshot) => {
    // A tab that has been replaced (new result, or a re-render) must stop listening to the store.
    if (!hint.isConnected) {
      unsubscribe();
      return;
    }
    paint(snapshot);
  });
  await tradesReady;
}
