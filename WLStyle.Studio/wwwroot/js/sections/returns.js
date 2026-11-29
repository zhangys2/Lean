import { clear, section, table, unavailable } from '../ui.js';
import { field, metric, pick } from '../format.js';

function renderSeries(card, sectionData, label) {
  const values = pick(sectionData || {}, 'values', 'Values');
  if (pick(sectionData || {}, 'availability', 'Availability') !== 'available' || !Array.isArray(values)) {
    card.append(unavailable(label, 'monthly/annual return series (not exposed by the ScoreCard report)'));
    return;
  }
  const unit = pick(sectionData, 'unit', 'Unit') || 'percent';
  card.append(table(values, [
    { label: 'Period start', key: 'periodStart', sortValue: (row) => field(row, 'periodStart', 'PeriodStart') },
    { label: 'Return', key: 'return', numeric: true, sortValue: (row) => Number(field(row, 'return', 'Return')),
      render: (row) => metric(field(row, 'return', 'Return'), unit) }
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
