import { clear, section, table, unavailable } from '../ui.js';
import { metric } from '../format.js';

function renderSeries(card, sectionData, label) {
  if (sectionData?.availability !== 'available' || !Array.isArray(sectionData.values)) {
    card.append(unavailable(label, 'monthly/annual return series (not exposed by the ScoreCard report)'));
    return;
  }
  card.append(table(sectionData.values, [
    { label: 'Period start', key: 'periodStart', sortValue: (row) => row.periodStart },
    { label: 'Return', key: 'return', numeric: true, sortValue: (row) => Number(row.return),
      render: (row) => metric(row.return, sectionData.unit || 'percent') }
  ], { pageSize: 50 }));
}

export function renderReturns(panel, doc) {
  clear(panel);
  const grid = document.createElement('div');
  grid.className = 'panel-grid';

  const monthly = section('Monthly returns');
  renderSeries(monthly, doc.monthlyReturns, 'Monthly returns');
  grid.append(monthly);

  const annual = section('Annual returns');
  renderSeries(annual, doc.annualReturns, 'Annual returns');
  grid.append(annual);

  panel.append(grid);
}
