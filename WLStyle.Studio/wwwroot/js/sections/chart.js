import { clear, section, unavailable } from '../ui.js';
import { candlestickChart, chartAvailable, priceBars } from '../charts.js';
import { pick, sourceReason } from '../format.js';

export function renderChart(panel, doc) {
  clear(panel);
  const card = section('Price chart');
  panel.append(card);

  const chart = doc.priceChart || {};
  const bars = pick(chart, 'bars', 'Bars') || [];
  if (pick(chart, 'availability', 'Availability') !== 'available' || !Array.isArray(bars) || bars.length === 0) {
    card.append(unavailable('Per-symbol price bars', 'per-symbol bar artifact', sourceReason(chart)));
    return;
  }
  if (!chartAvailable()) {
    card.append(unavailable('Chart library (vendored Lightweight Charts file)', 'vendor/lightweight-charts'));
    return;
  }

  const symbols = [...new Set(bars.map((bar) => pick(bar, 'symbol', 'Symbol')))];
  for (const symbol of symbols) {
    const label = document.createElement('p');
    label.className = 'chart-label';
    label.textContent = symbol;
    const canvas = document.createElement('div');
    canvas.className = 'chart';
    card.append(label, canvas);
    candlestickChart(canvas, priceBars(bars, symbol));
  }
}
