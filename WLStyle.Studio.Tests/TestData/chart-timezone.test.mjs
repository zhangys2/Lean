// Node unit test for the chart's exchange-clock labels. Run with:
//   node --test WLStyle.Studio.Tests/TestData/chart-timezone.test.mjs
// The module is pure, so the test fixes instants in UTC and asserts the labels the user reads on the
// time axis and over the crosshair: they must be the exchange clock of the artifact, not UTC, and
// they must follow the zone across a DST change.

import test from 'node:test';
import assert from 'node:assert/strict';
import {
  exchangeTickMark,
  exchangeTimeLabel,
  exchangeTimeOptions,
  isKnownTimeZone
} from '../../WLStyle.Studio/wwwroot/js/sections/chart-timezone.js';

/** Chart time (UTCTimestamp in seconds) for an ISO instant. */
const at = (iso) => Math.floor(Date.parse(iso) / 1000);

/** 09:31 on the New York exchange, in summer (EDT, UTC-4) and in winter (EST, UTC-5). */
const summerOpen = at('2013-10-07T13:31:00Z');
const winterOpen = at('2013-12-09T14:31:00Z');

/** TickMarkType values as the library numbers them. */
const Year = 0;
const Month = 1;
const DayOfMonth = 2;
const TimeOfDay = 3;
const TimeWithSeconds = 4;
const NY = 'America/New_York';

test('the crosshair label is the exchange clock, summer and winter', () => {
  assert.equal(exchangeTimeLabel(summerOpen, NY), '2013-10-07 09:31',
    '13:31 UTC is 09:31 EDT');
  assert.equal(exchangeTimeLabel(winterOpen, NY), '2013-12-09 09:31',
    '14:31 UTC is 09:31 EST: the zone offset follows the season');
  assert.equal(exchangeTimeLabel(summerOpen, 'Europe/Berlin'), '2013-10-07 15:31',
    'another exchange zone shifts the same instant');
  assert.equal(exchangeTimeLabel(summerOpen, 'UTC'), '2013-10-07 13:31');
});

test('time-axis ticks read the exchange clock, not UTC', () => {
  assert.equal(exchangeTickMark(summerOpen, TimeOfDay, NY), '09:31',
    'the minute tick prints the exchange minute, not 13:31');
  assert.equal(exchangeTickMark(summerOpen, TimeWithSeconds, NY), '09:31:00');
  assert.equal(exchangeTickMark(summerOpen, DayOfMonth, NY), 'Oct 7',
    'a day tick names the exchange trading day');
  assert.equal(exchangeTickMark(summerOpen, Month, NY), 'Oct');
  assert.equal(exchangeTickMark(summerOpen, Year, NY), '2013');
  assert.equal(exchangeTickMark(winterOpen, TimeOfDay, NY), '09:31');
});

test('a tick near midnight does not slide onto the wrong day', () => {
  // 02:00 UTC on 8 October is 22:00 EDT on 7 October: the exchange is still on the previous day.
  const lateBar = at('2013-10-08T02:00:00Z');
  assert.equal(exchangeTimeLabel(lateBar, NY), '2013-10-07 22:00');
  assert.equal(exchangeTickMark(lateBar, DayOfMonth, NY), 'Oct 7');
  // 00:30 UTC is 20:30 of the previous exchange day, never 24:30.
  assert.equal(exchangeTickMark(at('2013-10-08T00:30:00Z'), TimeOfDay, NY), '20:30');
  assert.equal(exchangeTickMark(at('2013-10-08T04:00:00Z'), TimeOfDay, NY), '00:00',
    'midnight prints 00:00');
});

test('a daily bar keeps its own calendar date', () => {
  const day = { year: 2024, month: 1, day: 5 };
  assert.equal(exchangeTimeLabel(day, NY), '2024-01-05',
    'a business day is a date, not an instant: it must not shift to the previous evening');
  assert.equal(exchangeTickMark(day, DayOfMonth, NY), 'Jan 5');
});

test('an absent or unknown zone leaves the library defaults alone', () => {
  assert.equal(isKnownTimeZone(NY), true);
  assert.equal(isKnownTimeZone('Not/AZone'), false);
  assert.equal(isKnownTimeZone(''), false);
  assert.equal(isKnownTimeZone(null), false);

  assert.deepEqual(exchangeTimeOptions(''), {}, 'no zone: no overrides');
  assert.deepEqual(exchangeTimeOptions('Not/AZone'), {},
    'an unusable zone must not replace the defaults with an exception');
  assert.equal(exchangeTimeLabel(summerOpen, 'Not/AZone'), null,
    'null asks the library to format the label itself');
  assert.equal(exchangeTickMark(summerOpen, TimeOfDay, ''), null);
  assert.equal(exchangeTimeLabel(NaN, NY), null, 'an unplottable time has no label');

  const options = exchangeTimeOptions(NY);
  assert.equal(options.localization.timeFormatter(summerOpen), '2013-10-07 09:31');
  assert.equal(options.timeScale.tickMarkFormatter(summerOpen, TimeOfDay, 'en-US'), '09:31');
  assert.equal(options.localization.timeFormatter('2013-10-07T13:31:00Z'), '2013-10-07 09:31',
    'an ISO string is accepted too');
});
