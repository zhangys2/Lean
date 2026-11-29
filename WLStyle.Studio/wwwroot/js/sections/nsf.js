import { artifactFor } from '../api.js';
import { dateTime, number } from '../format.js';
import { clear, section, table, unavailable } from '../ui.js';

export function renderNsf(panel, doc) {
  clear(panel);
  const card = section('Not sufficient funds positions');
  panel.append(card);

  if (doc.scoreCard?.availability !== 'available' || !Array.isArray(doc.scoreCard.nsfPositions)) {
    card.append(unavailable('NSF positions', artifactFor(doc, 'scorecard-nsf-positions')));
    return;
  }

  card.append(table(doc.scoreCard.nsfPositions, [
    { label: 'Symbol', key: 'symbol', sortValue: (row) => row.symbol },
    { label: 'Signal (UTC)', key: 'signalTimeUtc', sortValue: (row) => row.signalTimeUtc,
      render: (row) => dateTime(row.signalTimeUtc) },
    { label: 'Reason', key: 'reason', sortValue: (row) => row.reason },
    { label: 'Qty', key: 'quantity', numeric: true, sortValue: (row) => Number(row.quantity),
      render: (row) => number(row.quantity) }
  ], { pageSize: 25 }));
}
