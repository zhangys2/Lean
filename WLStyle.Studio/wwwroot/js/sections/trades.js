import { getTradesPage, artifactInfo } from '../api.js';
import { dateTime, field, isAvailable, metric, number, pick, sourceReason } from '../format.js';
import { clear, pagedTable, section, unavailable } from '../ui.js';

export async function renderTrades(panel, doc, id) {
  clear(panel);
  const card = section('Closed trades');
  panel.append(card);

  const scoreCard = doc.scoreCard || {};
  const info = artifactInfo(doc, 'scorecard-closed-trades');
  if (!isAvailable(scoreCard)) {
    card.append(unavailable('Closed trades', info.path, sourceReason(scoreCard)));
    return;
  }
  const sectionData = pick(scoreCard, 'closedTrades', 'ClosedTrades');
  const reason = sourceReason(sectionData);
  if (!isAvailable(sectionData)) {
    card.append(unavailable('Closed trades', info.path, reason || info.reason));
    return;
  }

  const currency = pick(doc.configuration || {}, 'accountCurrency', 'AccountCurrency') || 'USD';
  const endpoint = `/api/results/${id}/trades`;
  const columns = [
    { label: 'Symbol', key: 'symbol', render: (row) => field(row, 'symbol', 'Symbol') },
    { label: 'Entry (UTC)', key: 'entryTimeUtc', render: (row) => dateTime(field(row, 'entryTimeUtc', 'EntryTimeUtc')) },
    { label: 'Exit (UTC)', key: 'exitTimeUtc', render: (row) => dateTime(field(row, 'exitTimeUtc', 'ExitTimeUtc')) },
    { label: 'Qty', key: 'quantity', numeric: true, render: (row) => number(field(row, 'quantity', 'Quantity')) },
    { label: 'Entry price', key: 'entryPrice', numeric: true, render: (row) => number(field(row, 'entryPrice', 'EntryPrice')) },
    { label: 'Exit price', key: 'exitPrice', numeric: true, render: (row) => number(field(row, 'exitPrice', 'ExitPrice')) },
    { label: 'Fees', key: 'fees', numeric: true, render: (row) => metric(field(row, 'fees', 'Fees'), currency) },
    { label: 'Basis', key: 'entryBasis', numeric: true, render: (row) => metric(field(row, 'entryBasis', 'EntryBasis'), currency) },
    { label: 'Net', key: 'netProfit', numeric: true, render: (row) => metric(field(row, 'netProfit', 'NetProfit'), currency) },
    { label: 'Return %', key: 'returnPercent', numeric: true, render: (row) => metric(field(row, 'returnPercent', 'ReturnPercent'), 'percent') },
    { label: 'Bars', key: 'barsHeld', numeric: true, render: (row) => number(field(row, 'barsHeld', 'BarsHeld')) }
  ];

  try {
    card.append(await pagedTable(
      (offset, limit) => getTradesPage(id, { offset, limit }),
      columns,
      { pageSize: 25 }));
  } catch (error) {
    const detail = error.status === 404
      ? `${endpoint} returned 404; no trade artifact is available for this result.`
      : error.message;
    card.append(unavailable('Closed trades', info.path, detail));
  }
}
