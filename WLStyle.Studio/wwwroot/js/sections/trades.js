import { getTrades, isFixtureMode, artifactInfo } from '../api.js';
import { dateTime, field, isAvailable, metric, number, pick, sourceReason } from '../format.js';
import { clear, section, table, unavailable } from '../ui.js';

export async function renderTrades(panel, doc, id) {
  clear(panel);
  const card = section('Closed trades');
  panel.append(card);

  const scoreCard = doc.scoreCard || {};
  if (!isAvailable(scoreCard)) {
    const info = artifactInfo(doc, 'scorecard-closed-trades');
    card.append(unavailable('Closed trades', info.path, sourceReason(scoreCard)));
    return;
  }
  const sectionData = pick(scoreCard, 'closedTrades', 'ClosedTrades');
  const reason = sourceReason(sectionData);
  if (!isAvailable(sectionData)) {
    const info = artifactInfo(doc, 'scorecard-closed-trades');
    card.append(unavailable('Closed trades', info.path, reason || info.reason));
    return;
  }

  let trades;
  try {
    trades = await getTrades(id);
  } catch {
    card.append(unavailable('Closed trades', isFixtureMode()
      ? artifactInfo(doc, 'scorecard-closed-trades').path
      : `/api/results/${id}/trades`));
    return;
  }
  if (!Array.isArray(trades)) {
    card.append(unavailable('Closed trades', artifactInfo(doc, 'scorecard-closed-trades').path));
    return;
  }

  const currency = pick(doc.configuration || {}, 'accountCurrency', 'AccountCurrency') || 'USD';
  card.append(table(trades, [
    { label: 'Symbol', key: 'symbol', sortValue: (row) => field(row, 'symbol', 'Symbol') },
    { label: 'Entry (UTC)', key: 'entryTimeUtc', sortValue: (row) => field(row, 'entryTimeUtc', 'EntryTimeUtc'),
      render: (row) => dateTime(field(row, 'entryTimeUtc', 'EntryTimeUtc')) },
    { label: 'Exit (UTC)', key: 'exitTimeUtc', sortValue: (row) => field(row, 'exitTimeUtc', 'ExitTimeUtc'),
      render: (row) => dateTime(field(row, 'exitTimeUtc', 'ExitTimeUtc')) },
    { label: 'Qty', key: 'quantity', numeric: true, sortValue: (row) => Number(field(row, 'quantity', 'Quantity')),
      render: (row) => number(field(row, 'quantity', 'Quantity')) },
    { label: 'Entry price', key: 'entryPrice', numeric: true, sortValue: (row) => Number(field(row, 'entryPrice', 'EntryPrice')),
      render: (row) => number(field(row, 'entryPrice', 'EntryPrice')) },
    { label: 'Exit price', key: 'exitPrice', numeric: true, sortValue: (row) => Number(field(row, 'exitPrice', 'ExitPrice')),
      render: (row) => number(field(row, 'exitPrice', 'ExitPrice')) },
    { label: 'Fees', key: 'fees', numeric: true, sortValue: (row) => Number(field(row, 'fees', 'Fees')),
      render: (row) => metric(field(row, 'fees', 'Fees'), currency) },
    { label: 'Basis', key: 'entryBasis', numeric: true, sortValue: (row) => Number(field(row, 'entryBasis', 'EntryBasis')),
      render: (row) => metric(field(row, 'entryBasis', 'EntryBasis'), currency) },
    { label: 'Net', key: 'netProfit', numeric: true, sortValue: (row) => Number(field(row, 'netProfit', 'NetProfit')),
      render: (row) => metric(field(row, 'netProfit', 'NetProfit'), currency) },
    { label: 'Return %', key: 'returnPercent', numeric: true, sortValue: (row) => field(row, 'returnPercent', 'ReturnPercent'),
      render: (row) => metric(field(row, 'returnPercent', 'ReturnPercent'), 'percent') },
    { label: 'Bars', key: 'barsHeld', numeric: true, sortValue: (row) => Number(field(row, 'barsHeld', 'BarsHeld')),
      render: (row) => number(field(row, 'barsHeld', 'BarsHeld')) }
  ], { pageSize: 25 }));
}
