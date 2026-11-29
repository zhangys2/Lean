import { loadAllCurve, artifactInfo } from '../api.js';
import { isAvailable, pick, sourceReason } from '../format.js';
import { clear, section, unavailable } from '../ui.js';
import { chartAvailable, drawdownPoints, equityPoints, lineChart } from '../charts.js';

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
  card.append(equityLabel, equity, drawdownLabel, drawdown);

  lineChart(equity, equityPoints(curve), { color: '#64b5f6', title: 'Equity' });
  lineChart(drawdown, drawdownPoints(curve), { color: '#ef8a8a', title: 'Drawdown %' });
}
