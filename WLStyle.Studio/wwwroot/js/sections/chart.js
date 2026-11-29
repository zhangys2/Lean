import { clear, section, unavailable } from '../ui.js';
import { candlestickChart, chartAvailable, priceBars } from '../charts.js';

export function renderChart(panel, doc) {
  clear(panel);
  const card = section('Price chart');
  panel.append(card);

  const chart = doc.priceChart || {};
  if (chart.availability !== 'available' || !Array.isArray(chart.bars) || chart.bars.length === 0) {
    card.append(unavailable('Per-symbol price bars', chart.reason || 'per-symbol bar artifact'));
    return;
  }
  if (!chartAvailable()) {
    card.append(unavailable('Chart library (vendored Lightweight Charts file)', 'vendor/lightweight-charts'));
    return;
  }

  const symbols = [...new Set(chart.bars.map((bar) => bar.symbol))];
  for (const symbol of symbols) {
    const label = document.createElement('p');
    label.className = 'chart-label';
    label.textContent = symbol;
    const canvas = document.createElement('div');
    canvas.className = 'chart';
    card.append(label, canvas);
    candlestickChart(canvas, priceBars(chart.bars, symbol));
  }
}
