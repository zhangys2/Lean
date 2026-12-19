import { dateTime, metric, number, pick } from '../format.js';
import { artifactFor, artifactInfo } from '../api.js';
import { clear, rawSpan, section, sourceSpan, table, unavailable } from '../ui.js';

// Display rounding for long raw numbers, only where a caller opts in (the workspace page): the
// value is rounded for display and the full source text stays in the tooltip, so a wide table
// never needs sideways scrolling to show the value. Exported for the node test.
const RawDisplayMaxLength = 12;
const RawDisplaySignificantDigits = 6;

export function rawDisplay(raw) {
  const text = String(raw ?? '');
  if (text === '' || text.length <= RawDisplayMaxLength) return rawSpan(raw);
  const numeric = Number(text);
  if (!Number.isFinite(numeric)) return rawSpan(raw);
  const rounded = String(Number(numeric.toPrecision(RawDisplaySignificantDigits)));
  return rounded === text ? rawSpan(raw) : rawSpan(rounded, text);
}

const WL_UNITS = {
  WL_NetProfit: 'USD', WL_MaxDrawdown: 'USD', WL_GrossProfit: 'USD', WL_GrossLoss: 'USD',
  WL_NetProfitPct: 'percent', WL_APR: 'percent', WL_MaxDrawdownPct: 'percent',
  WL_MaxDrawdownMagnitudePct: 'percent', WL_WinRatePct: 'percent',
  WL_AvgProfitPct: 'percent', WL_ExposurePct: 'percent',
  WL_RecoveryFactor: 'ratio', WL_ProfitFactor: 'ratio', WL_SharpeRatio: 'ratio',
  WL_SortinoRatio: 'ratio', WL_TradeCount: 'count', WL_WinningTradeCount: 'count',
  WL_LosingTradeCount: 'count', WL_BreakEvenTradeCount: 'count', WL_NsfCount: 'count',
  WL_AvgBarsHeld: 'bars'
};

const SCALARS = [
  ['startingEquity', 'StartingEquity', 'currency'], ['endingEquity', 'EndingEquity', 'currency'],
  ['netProfit', 'NetProfit', 'currency'], ['netProfitPercent', 'NetProfitPercent', 'percent'],
  ['aprPercent', 'AprPercent', 'percent'], ['maximumDrawdown', 'MaximumDrawdown', 'currency'],
  ['maximumDrawdownPercent', 'MaximumDrawdownPercent', 'percent'],
  ['maximumDrawdownMagnitude', 'MaximumDrawdownMagnitude', 'percent'],
  ['recoveryFactor', 'RecoveryFactor', 'ratio'], ['profitFactor', 'ProfitFactor', 'ratio'],
  ['grossProfit', 'GrossProfit', 'currency'], ['grossLoss', 'GrossLoss', 'currency'],
  ['sharpeRatio', 'SharpeRatio', 'ratio'], ['sortinoRatio', 'SortinoRatio', 'ratio'],
  ['winRatePercent', 'WinRatePercent', 'percent'], ['averageProfitPercent', 'AverageProfitPercent', 'percent'],
  ['averageBarsHeld', 'AverageBarsHeld', 'bars'], ['exposurePercent', 'ExposurePercent', 'percent'],
  ['tradeCount', 'TradeCount', 'count'], ['winningTradeCount', 'WinningTradeCount', 'count'],
  ['losingTradeCount', 'LosingTradeCount', 'count'], ['breakEvenTradeCount', 'BreakEvenTradeCount', 'count'],
  ['nsfCount', 'NsfCount', 'count']
];

function leanTable(values, options = {}) {
  const rows = Object.entries(values || {}).map(([name, entry]) => ({
    name,
    raw: pick(entry, 'rawValue', 'RawValue') ?? '',
    parsed: pick(entry, 'parsedValue', 'ParsedValue') ?? null,
    unit: pick(entry, 'unit', 'Unit') ?? ''
  }));
  if (!rows.length) return null;
  // The table calls render(row); the rounding helper takes the raw value, so wrap it.
  const rawCell = options.roundValues
    ? (row) => rawDisplay(row.raw)
    : (row) => rawSpan(row.raw, row.parsed === null ? '' : `Parsed value: ${row.parsed}`);
  const columns = [
    { label: 'Statistic', key: 'name', sortValue: (row) => row.name },
    { label: 'Raw value', key: 'raw', sortValue: (row) => row.raw, render: rawCell }
  ];
  // The Parsed column repeats what the raw cell's tooltip already carries; a caller that needs
  // the width (the workspace page) hides it.
  if (!options.hideParsed) {
    columns.push({ label: 'Parsed', key: 'parsed', numeric: true, sortValue: (row) => row.parsed,
      render: (row) => (row.parsed === null ? sourceSpan({ value: null, reason: 'not parsed by importer' }) : number(row.parsed)) });
  }
  columns.push({ label: 'Unit', key: 'unit', sortValue: (row) => row.unit });
  return table(rows, columns, { pageSize: 50 });
}

function wlTable(values, currency, options = {}) {
  const rows = Object.entries(values || {}).map(([name, raw]) => ({
    name,
    raw: raw ?? '',
    unit: WL_UNITS[name] || 'undocumented'
  }));
  if (!rows.length) return null;
  const rawCell = options.roundValues ? (row) => rawDisplay(row.raw) : (row) => rawSpan(row.raw);
  return table(rows, [
    { label: 'Statistic', key: 'name', sortValue: (row) => row.name },
    { label: 'Source value', key: 'raw', sortValue: (row) => row.raw, render: rawCell },
    { label: 'Unit', key: 'unit', sortValue: (row) => row.unit,
      render: (row) => (row.unit === 'currency' ? currency : row.unit) }
  ], { pageSize: 50 });
}

export function renderMetrics(panel, doc, options = {}) {
  clear(panel);
  const grid = document.createElement('div');
  grid.className = 'panel-grid';
  const currency = pick(doc.configuration || {}, 'accountCurrency', 'AccountCurrency') || 'USD';
  const scoreCard = doc.scoreCard || {};

  const lean = section('Lean statistics');
  if (pick(doc.leanStatistics || {}, 'availability', 'Availability') === 'available') {
    const content = leanTable(pick(doc.leanStatistics || {}, 'values', 'Values'), options);
    if (content) lean.append(content);
    else lean.append(unavailable('Lean statistics are empty', artifactFor(doc, 'lean-summary')));
  } else {
    lean.append(unavailable('Lean statistics unavailable', artifactFor(doc, 'lean-summary')));
  }
  grid.append(lean);

  const wl = section('WL_* statistics (documented keys)');
  if (pick(doc.wlStatistics || {}, 'availability', 'Availability') === 'available') {
    const content = wlTable(pick(doc.wlStatistics || {}, 'values', 'Values'), currency, options);
    if (content) wl.append(content);
    else wl.append(unavailable('WL statistics are empty', 'WL_* summary keys'));
  } else {
    wl.append(unavailable('WL statistics unavailable', 'WL_* summary keys'));
  }
  grid.append(wl);

  const extra = section('Additional statistics (undocumented keys)');
  const additional = Object.entries(pick(doc, 'additionalStatistics', 'AdditionalStatistics') || {});
  if (additional.length) {
    const rawCell = options.roundValues ? (row) => rawDisplay(row.raw) : (row) => rawSpan(row.raw);
    extra.append(table(additional.map(([name, raw]) => ({ name, raw: raw ?? '' })), [
      { label: 'Statistic', key: 'name', sortValue: (row) => row.name },
      { label: 'Source value', key: 'raw', render: rawCell }
    ], { pageSize: 50 }));
  } else {
    extra.append(unavailable('No additional WL_* keys', 'additional statistics'));
  }
  grid.append(extra);

  const scalars = section('ScoreCard scalars');
  if (pick(scoreCard, 'availability', 'Availability') === 'available') {
    const reason = pick(scoreCard, 'reason', 'Reason') || '';
    const rows = SCALARS.map(([camel, pascal, kind]) => ({
      name: camel,
      source: { value: pick(scoreCard, camel, pascal), reason: reason || 'not recorded by source' },
      unit: kind === 'currency' ? currency : kind
    }));
    scalars.append(table(rows, [
      { label: 'Field', key: 'name', sortValue: (row) => row.name },
      { label: 'Value', key: 'value', sortValue: (row) => row.source.value,
        render: (row) => sourceSpan(row.source, (v) => metric(v, row.unit)) },
      { label: 'Unit', key: 'unit' }
    ], { pageSize: 50 }));
  } else {
    const info = artifactInfo(doc, 'scorecard-equity-drawdown');
    scalars.append(unavailable('ScoreCard scalars unavailable', info.path, pick(scoreCard, 'reason', 'Reason') || info.reason));
  }
  grid.append(scalars);

  const run = section('Run and configuration');
  const dl = document.createElement('dl');
  const runInfo = doc.run || {};
  const strategy = doc.strategy || {};
  const config = doc.configuration || {};
  const facts = [
    ['Run id', pick(runInfo, 'id', 'Id')],
    ['Status', pick(runInfo, 'status', 'Status')],
    ['Started (UTC)', dateTime(pick(runInfo, 'startedUtc', 'StartedUtc'))],
    ['Completed (UTC)', dateTime(pick(runInfo, 'completedUtc', 'CompletedUtc'))],
    ['Strategy name', pick(strategy, 'name', 'Name')],
    ['Account currency', currency],
    ['Start (UTC)', dateTime(pick(config, 'startDate', 'StartDate'))],
    ['End (UTC)', dateTime(pick(config, 'endDate', 'EndDate'))]
  ];
  for (const [label, value] of facts) {
    const dt = document.createElement('dt');
    dt.textContent = label;
    const dd = document.createElement('dd');
    dd.textContent = value === undefined || value === null || value === '' ? '—' : String(value);
    dl.append(dt, dd);
  }
  const sourceFacts = [
    ['Strategy type', pick(strategy, 'typeName', 'TypeName')],
    ['Source revision', pick(strategy, 'sourceRevision', 'SourceRevision')],
    ['Dataset', pick(config, 'dataset', 'Dataset')],
    ['Symbols', pick(config, 'symbols', 'Symbols')],
    ['Resolution', pick(config, 'resolution', 'Resolution')],
    ['Starting capital', pick(config, 'startingCapital', 'StartingCapital')],
    ['Margin factor', pick(config, 'marginFactor', 'MarginFactor')]
  ];
  for (const [label, source] of sourceFacts) {
    const dt = document.createElement('dt');
    dt.textContent = label;
    const dd = document.createElement('dd');
    dd.append(sourceSpan(source, (value) => Array.isArray(value)
      ? value.join(', ')
      : typeof value === 'object' ? JSON.stringify(value) : String(value)));
    dl.append(dt, dd);
  }
  dl.append(Object.assign(document.createElement('h3'), { textContent: 'Selected parameters (raw strings)' }));
  for (const [name, value] of Object.entries(pick(strategy, 'parameters', 'Parameters') || {})) {
    const dt = document.createElement('dt');
    dt.textContent = name;
    const dd = document.createElement('dd');
    dd.append(rawSpan(value));
    dl.append(dt, dd);
  }
  run.append(dl);
  grid.append(run);
  panel.append(grid);
}
