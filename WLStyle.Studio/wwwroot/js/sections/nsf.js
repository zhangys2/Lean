import { artifactInfo } from '../api.js';
import { dateTime, field, isAvailable, number, pick, sourceReason } from '../format.js';
import { clear, pagedTable, section, unavailable } from '../ui.js';

export async function renderNsf(panel, doc) {
  clear(panel);
  const card = section('Not sufficient funds positions');
  panel.append(card);

  const scoreCard = doc.scoreCard || {};
  const info = artifactInfo(doc, 'scorecard-nsf-positions');
  if (!isAvailable(scoreCard)) {
    card.append(unavailable('NSF positions', info.path, sourceReason(scoreCard)));
    return;
  }
  const sectionData = pick(scoreCard, 'nsfPositions', 'NsfPositions');
  const reason = sourceReason(sectionData);
  if (!isAvailable(sectionData)) {
    card.append(unavailable('NSF positions', info.path, reason || info.reason));
    return;
  }
  const rows = sectionData.value ?? sectionData.Value;
  if (!Array.isArray(rows)) {
    card.append(unavailable('NSF positions', info.path, reason || 'NSF rows are not present in this result.'));
    return;
  }

  card.append(await pagedTable(
    (offset, limit) => Promise.resolve({ rows: rows.slice(offset, offset + limit), total: rows.length }),
    [
      { label: 'Symbol', key: 'symbol', render: (row) => field(row, 'symbol', 'Symbol') },
      { label: 'Signal (UTC)', key: 'signalTimeUtc', render: (row) => dateTime(field(row, 'signalTimeUtc', 'SignalTimeUtc')) },
      { label: 'Reason', key: 'reason', render: (row) => field(row, 'reason', 'Reason') },
      { label: 'Qty', key: 'quantity', numeric: true, render: (row) => number(field(row, 'quantity', 'Quantity')) }
    ],
    { pageSize: 25 }));
}
