import { getCurve, artifactFor, isFixtureMode } from '../api.js';
import { clear, section, unavailable } from '../ui.js';
import { chartAvailable, drawdownPoints, equityPoints, lineChart } from '../charts.js';

export async function renderEquity(panel, doc, id) {
  clear(panel);
  const card = section('Equity and drawdown');
  panel.append(card);

  if (doc.scoreCard?.availability !== 'available') {
    card.append(unavailable('Equity and drawdown curve', artifactFor(doc, 'scorecard-equity-drawdown')));
    return;
  }

  let curve;
  try {
    curve = await getCurve(id);
  } catch {
    card.append(unavailable('Equity and drawdown curve', isFixtureMode()
      ? artifactFor(doc, 'scorecard-equity-drawdown')
      : `/api/results/${id}/curve`));
    return;
  }
  if (!Array.isArray(curve) || curve.length === 0) {
    card.append(unavailable('Equity and drawdown curve has no rows', artifactFor(doc, 'scorecard-equity-drawdown')));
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
