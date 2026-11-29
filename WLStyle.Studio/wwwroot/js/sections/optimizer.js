import { clear, section, table, unavailable } from '../ui.js';
import { metric, number } from '../format.js';

const UNAVAILABLE_SOURCE = 'Optimizer table and walk-forward summary (PR #9 not merged)';

function parameterText(params) {
  return Object.entries(params || {})
    .map(([name, value]) => `${name}=${number(value)}`)
    .join(', ');
}

export function renderOptimizer(panel, doc) {
  clear(panel);
  const opt = doc.optimizer || {};
  const grid = document.createElement('div');
  grid.className = 'panel-grid';

  const candidates = section('Optimizer candidates');
  if (opt.availability !== 'available' || opt.contractStatus === 'provisional-pr-9') {
    candidates.append(unavailable('Optimizer candidates', UNAVAILABLE_SOURCE));
  } else {
    candidates.append(table(opt.candidates || [], [
      { label: 'Rank', key: 'rank', numeric: true, sortValue: (row) => Number(row.rank) },
      { label: 'Status', key: 'status', sortValue: (row) => row.status },
      { label: 'Parameters', key: 'parameters', sortValue: (row) => parameterText(row.parameters),
        render: (row) => parameterText(row.parameters) },
      { label: 'Objective', key: 'objectiveValue', numeric: true,
        sortValue: (row) => row.objectiveValue,
        render: (row) => metric(row.objectiveValue, row.objectiveUnit) },
      { label: 'Ranked as', key: 'objective', render: (row) => opt.objective || '—' }
    ], { pageSize: 25 }));
  }
  grid.append(candidates);

  const windows = section('Walk-forward windows (reported separately from candidates)');
  if (opt.availability !== 'available' || opt.contractStatus === 'provisional-pr-9') {
    windows.append(unavailable('Walk-forward windows', UNAVAILABLE_SOURCE));
  } else {
    windows.append(table(opt.walkForwardWindows || [], [
      { label: 'Window', key: 'index', numeric: true, sortValue: (row) => Number(row.index) },
      { label: 'IS start', key: 'inSampleStart', sortValue: (row) => row.inSampleStart },
      { label: 'IS end', key: 'inSampleEnd', sortValue: (row) => row.inSampleEnd },
      { label: 'OOS start', key: 'outOfSampleStart', sortValue: (row) => row.outOfSampleStart },
      { label: 'OOS end', key: 'outOfSampleEnd', sortValue: (row) => row.outOfSampleEnd },
      { label: 'Selected parameters', key: 'selectedParameters',
        render: (row) => parameterText(row.selectedParameters) }
    ], { pageSize: 25, sortable: false }));
  }
  grid.append(windows);
  panel.append(grid);
}
