import { cell, metric, number } from '../format.js';
import { artifactFor } from '../api.js';
import { clear, section, table, unavailable } from '../ui.js';

const SCALARS = [
  ['startingEquity', 'currency'], ['endingEquity', 'currency'],
  ['netProfit', 'currency'], ['netProfitPercent', 'percent'],
  ['aprPercent', 'percent'], ['maximumDrawdown', 'currency'],
  ['maximumDrawdownPercent', 'percent'], ['maximumDrawdownMagnitude', 'percent'],
  ['recoveryFactor', 'ratio'], ['profitFactor', 'ratio'],
  ['grossProfit', 'currency'], ['grossLoss', 'currency'],
  ['sharpeRatio', 'ratio'], ['sortinoRatio', 'ratio'],
  ['winRatePercent', 'percent'], ['averageProfitPercent', 'percent'],
  ['averageBarsHeld', 'bars'], ['exposurePercent', 'percent'],
  ['tradeCount', 'count'], ['winningTradeCount', 'count'],
  ['losingTradeCount', 'count'], ['breakEvenTradeCount', 'count'],
  ['nsfCount', 'count']
];

function metricTable(values, currency) {
  const rows = Object.entries(values || {}).map(([name, entry]) => ({
    name,
    unit: entry?.unit || '',
    value: entry?.value ?? null
  }));
  if (!rows.length) return null;
  return table(rows, [
    { label: 'Statistic', key: 'name', sortValue: (row) => row.name },
    { label: 'Value', key: 'value', numeric: true, sortValue: (row) => row.value,
      render: (row) => metric(row.value, row.unit) },
    { label: 'Unit', key: 'unit', sortValue: (row) => row.unit }
  ], { pageSize: 50 });
}

export function renderMetrics(panel, doc) {
  clear(panel);
  const grid = document.createElement('div');
  grid.className = 'panel-grid';
  const currency = doc.configuration?.accountCurrency || 'USD';

  const lean = section('Lean statistics');
  if (doc.leanStatistics?.availability === 'available' && doc.leanStatistics.values) {
    const content = metricTable(doc.leanStatistics.values, currency);
    if (content) lean.append(content);
    else lean.append(unavailable('Lean statistics are empty', 'Lean summary statistics'));
  } else {
    lean.append(unavailable('Lean statistics unavailable', 'Lean summary statistics'));
  }
  grid.append(lean);

  const wl = section('WL_* statistics');
  if (doc.wlStatistics?.availability === 'available' && doc.wlStatistics.values) {
    const content = metricTable(doc.wlStatistics.values, currency);
    if (content) wl.append(content);
    else wl.append(unavailable('WL statistics are empty', artifactFor(doc, 'scorecard-statistics')));
  } else {
    wl.append(unavailable('WL statistics unavailable', artifactFor(doc, 'scorecard-statistics')));
  }
  grid.append(wl);

  const scalars = section('ScoreCard scalars');
  if (doc.scoreCard?.availability === 'available') {
    const rows = SCALARS
      .filter(([name]) => doc.scoreCard[name] !== undefined && doc.scoreCard[name] !== null)
      .map(([name, kind]) => ({
        name,
        kind,
        value: doc.scoreCard[name],
        unit: kind === 'currency' ? currency : kind
      }));
    scalars.append(table(rows, [
      { label: 'Field', key: 'name', sortValue: (row) => row.name },
      { label: 'Value', key: 'value', numeric: true, sortValue: (row) => row.value,
        render: (row) => metric(row.value, row.unit) },
      { label: 'Unit', key: 'unit' }
    ], { pageSize: 50 }));
  } else {
    scalars.append(unavailable('ScoreCard scalars unavailable', artifactFor(doc, 'scorecard-equity-drawdown')));
  }
  grid.append(scalars);

  const run = section('Run and configuration');
  const dl = document.createElement('dl');
  const facts = [
    ['Run id', doc.run?.id],
    ['Status', doc.run?.status],
    ['Started (UTC)', doc.run?.startedUtc],
    ['Completed (UTC)', doc.run?.completedUtc],
    ['Strategy type', doc.strategy?.typeName],
    ['Source revision', doc.strategy?.sourceRevision],
    ['Dataset', doc.configuration?.dataset],
    ['Symbols', (doc.configuration?.symbols || []).join(', ')],
    ['Resolution', doc.configuration?.resolution],
    ['Date interval', `${doc.configuration?.startDate || '—'} → ${doc.configuration?.endDate || '—'}`],
    ['Starting capital', doc.configuration?.startingCapital !== undefined
      ? metric(doc.configuration.startingCapital, currency) : '—'],
    ['Margin factor', number(doc.configuration?.marginFactor)]
  ];
  for (const [label, value] of facts) {
    const dt = document.createElement('dt');
    dt.textContent = label;
    const dd = document.createElement('dd');
    dd.textContent = value === undefined || value === null || value === '' ? '—' : String(value);
    dl.append(dt, dd);
  }
  const params = Object.entries(doc.strategy?.parameters || {});
  if (params.length) {
    const h = document.createElement('h3');
    h.textContent = 'Selected parameters';
    dl.append(h);
    for (const [name, value] of params) {
      const dt = document.createElement('dt');
      dt.textContent = name;
      const dd = document.createElement('dd');
      dd.textContent = String(value);
      dl.append(dt, dd);
    }
  }
  run.append(dl);
  grid.append(run);
  panel.append(grid);
}
