import { getTrades, artifactFor, isFixtureMode } from '../api.js';
import { dateTime, metric, number } from '../format.js';
import { clear, section, table, unavailable } from '../ui.js';

export async function renderTrades(panel, doc, id) {
  clear(panel);
  const card = section('Closed trades');
  panel.append(card);

  if (doc.scoreCard?.availability !== 'available') {
    card.append(unavailable('Closed trades', artifactFor(doc, 'scorecard-closed-trades')));
    return;
  }

  let trades;
  try {
    trades = await getTrades(id);
  } catch {
    card.append(unavailable('Closed trades', isFixtureMode()
      ? artifactFor(doc, 'scorecard-closed-trades')
      : `/api/results/${id}/trades`));
    return;
  }
  if (!Array.isArray(trades)) {
    card.append(unavailable('Closed trades', artifactFor(doc, 'scorecard-closed-trades')));
    return;
  }

  const currency = doc.configuration?.accountCurrency || 'USD';
  card.append(table(trades, [
    { label: 'Symbol', key: 'symbol', sortValue: (row) => row.symbol },
    { label: 'Entry (UTC)', key: 'entryTimeUtc', sortValue: (row) => row.entryTimeUtc,
      render: (row) => dateTime(row.entryTimeUtc) },
    { label: 'Exit (UTC)', key: 'exitTimeUtc', sortValue: (row) => row.exitTimeUtc,
      render: (row) => dateTime(row.exitTimeUtc) },
    { label: 'Side', key: 'direction', sortValue: (row) => row.direction },
    { label: 'Qty', key: 'quantity', numeric: true, sortValue: (row) => Number(row.quantity),
      render: (row) => number(row.quantity) },
    { label: 'Entry price', key: 'entryPrice', numeric: true, sortValue: (row) => Number(row.entryPrice),
      render: (row) => number(row.entryPrice) },
    { label: 'Exit price', key: 'exitPrice', numeric: true, sortValue: (row) => Number(row.exitPrice),
      render: (row) => number(row.exitPrice) },
    { label: 'Fees', key: 'fees', numeric: true, sortValue: (row) => Number(row.fees),
      render: (row) => metric(row.fees, currency) },
    { label: 'Basis', key: 'entryBasis', numeric: true, sortValue: (row) => Number(row.entryBasis),
      render: (row) => metric(row.entryBasis, currency) },
    { label: 'Net', key: 'netProfit', numeric: true, sortValue: (row) => Number(row.netProfit),
      render: (row) => metric(row.netProfit, currency) },
    { label: 'Return %', key: 'returnPercent', numeric: true, sortValue: (row) => row.returnPercent,
      render: (row) => metric(row.returnPercent, 'percent') },
    { label: 'Bars', key: 'barsHeld', numeric: true, sortValue: (row) => Number(row.barsHeld),
      render: (row) => number(row.barsHeld) }
  ], { pageSize: 25 }));
}
