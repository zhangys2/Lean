import { clear, section, table, unavailable } from '../ui.js';
import { field, metric, pick } from '../format.js';

const UNAVAILABLE_SOURCE = 'Optimizer table and walk-forward summary (PR #9 not merged)';

function parameterText(params) {
  return Object.entries(params || {}).map(([name, value]) => `${name}=${value}`).join(', ');
}

export function renderOptimizer(panel, doc) {
  clear(panel);
  const opt = doc.optimizer || {};
  const unavailableReason = pick(opt, 'contractStatus', 'ContractStatus') === 'provisional-pr-9'
    ? 'Optimizer table output is provisional (PR #9); candidates and walk-forward rows are not a stable import contract.'
    : '';
  const stable = pick(opt, 'availability', 'Availability') === 'available' && !unavailableReason;
  const grid = document.createElement('div');
  grid.className = 'panel-grid';

  const objective = pick(opt, 'objectiveName', 'ObjectiveName');
  const objectiveUnit = pick(opt, 'objectiveUnit', 'ObjectiveUnit') || '';
  const candidates = section('Optimizer candidates');
  if (!stable) {
    candidates.append(unavailable('Optimizer candidates', UNAVAILABLE_SOURCE,
      [unavailableReason, objective ? `Objective: ${objective}${objectiveUnit ? ` (${objectiveUnit})` : ''}` : '']
        .filter(Boolean).join(' ')));
  } else {
    candidates.append(table(pick(opt, 'candidates', 'Candidates') || [], [
      { label: 'Rank', key: 'rank', numeric: true, sortValue: (row) => Number(field(row, 'rank', 'Rank')) },
      { label: 'Status', key: 'status', sortValue: (row) => field(row, 'status', 'Status') },
      { label: 'Parameters', key: 'parameters', render: (row) => parameterText(field(row, 'parameters', 'Parameters')) },
      { label: 'Objective', key: 'objectiveValue', numeric: true,
        sortValue: (row) => field(row, 'objectiveValue', 'ObjectiveValue'),
        render: (row) => metric(field(row, 'objectiveValue', 'ObjectiveValue'), objectiveUnit) },
      { label: 'Ranked as', key: 'objective', render: () => objective || '—' }
    ], { pageSize: 25 }));
  }
  grid.append(candidates);

  const windows = section('Walk-forward windows (reported separately from candidates)');
  if (!stable) {
    windows.append(unavailable('Walk-forward windows', UNAVAILABLE_SOURCE, unavailableReason));
  } else {
    windows.append(table(pick(opt, 'walkForwardWindows', 'WalkForwardWindows') || [], [
      { label: 'Window', key: 'index', numeric: true, sortValue: (row) => Number(field(row, 'index', 'Index')) },
      { label: 'IS start', key: 'inSampleStart', sortValue: (row) => field(row, 'inSampleStart', 'InSampleStart') },
      { label: 'IS end (exclusive)', key: 'inSampleEndExclusive', sortValue: (row) => field(row, 'inSampleEndExclusive', 'InSampleEndExclusive') },
      { label: 'IS Lean end', key: 'inSampleLeanEnd', sortValue: (row) => field(row, 'inSampleLeanEnd', 'InSampleLeanEnd') },
      { label: 'OOS start', key: 'outOfSampleStart', sortValue: (row) => field(row, 'outOfSampleStart', 'OutOfSampleStart') },
      { label: 'OOS end (exclusive)', key: 'outOfSampleEndExclusive', sortValue: (row) => field(row, 'outOfSampleEndExclusive', 'OutOfSampleEndExclusive') },
      { label: 'OOS Lean end', key: 'outOfSampleLeanEnd', sortValue: (row) => field(row, 'outOfSampleLeanEnd', 'OutOfSampleLeanEnd') },
      { label: 'Selected parameters', key: 'selectedParameters', render: (row) => parameterText(field(row, 'selectedParameters', 'SelectedParameters')) },
      { label: 'IS annual', key: 'inSampleAnnualReturn', numeric: true, render: (row) => metric(field(row, 'inSampleAnnualReturn', 'InSampleAnnualReturn'), 'percent') },
      { label: 'OOS annual', key: 'outOfSampleAnnualReturn', numeric: true, render: (row) => metric(field(row, 'outOfSampleAnnualReturn', 'OutOfSampleAnnualReturn'), 'percent') }
    ], { pageSize: 25, sortable: false }));
  }
  grid.append(windows);
  panel.append(grid);
}
