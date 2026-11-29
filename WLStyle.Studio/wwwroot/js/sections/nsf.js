import { artifactInfo } from '../api.js';
import { dateTime, field, isAvailable, number, pick, sourceReason } from '../format.js';
import { clear, section, table, unavailable } from '../ui.js';

export function renderNsf(panel, doc) {
  clear(panel);
  const card = section('Not sufficient funds positions');
  panel.append(card);

  const scoreCard = doc.scoreCard || {};
  if (!isAvailable(scoreCard)) {
    const info = artifactInfo(doc, 'scorecard-nsf-positions');
    card.append(unavailable('NSF positions', info.path, sourceReason(scoreCard)));
    return;
  }
  const sectionData = pick(scoreCard, 'nsfPositions', 'NsfPositions');
  const reason = sourceReason(sectionData);
  if (!isAvailable(sectionData)) {
    const info = artifactInfo(doc, 'scorecard-nsf-positions');
    card.append(unavailable('NSF positions', info.path, reason || info.reason));
    return;
  }
  const rows = Array.isArray(sectionData.value ?? sectionData.Value)
    ? (sectionData.value ?? sectionData.Value)
    : [];
  card.append(table(rows, [
    { label: 'Symbol', key: 'symbol', sortValue: (row) => field(row, 'symbol', 'Symbol') },
    { label: 'Signal (UTC)', key: 'signalTimeUtc', sortValue: (row) => field(row, 'signalTimeUtc', 'SignalTimeUtc'),
      render: (row) => dateTime(field(row, 'signalTimeUtc', 'SignalTimeUtc')) },
    { label: 'Reason', key: 'reason', sortValue: (row) => field(row, 'reason', 'Reason') },
    { label: 'Qty', key: 'quantity', numeric: true, sortValue: (row) => Number(field(row, 'quantity', 'Quantity')),
      render: (row) => number(field(row, 'quantity', 'Quantity')) }
  ], { pageSize: 25 }));
}
