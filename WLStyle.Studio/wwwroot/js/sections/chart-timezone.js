// Exchange-clock labels for the chart's own time axis and crosshair.
//
// A bar's chart time is a UTCTimestamp, and Lightweight Charts formats those labels in UTC: an
// artifact captured from a New York minute run would print 14:33 over a bar the artifact and the
// readout both call 10:33. The artifact carries the exchange zone, so the labels format through that
// zone instead. Intl resolves the zone per instant, so they stay right across a DST change.
//
// Pure: no DOM and no chart library, so the node unit test imports it directly.

/** Axis ticks keep a locale-independent shape: month names and 24-hour clock, nothing else. */
const TickLocale = 'en-US';

/** The locale whose numeric date order is year-month-day; the comma it inserts is dropped. */
const StampLocale = 'en-CA';

/** Stands in when a time value is not a date this module can show. */
const Dash = '—';

const Year = { year: 'numeric' };
const Month = { month: 'short' };
const DayOfMonth = { month: 'short', day: 'numeric' };
const Time = { hour: '2-digit', minute: '2-digit', hourCycle: 'h23' };
const TimeWithSeconds = { hour: '2-digit', minute: '2-digit', second: '2-digit', hourCycle: 'h23' };
const CalendarDay = { year: 'numeric', month: '2-digit', day: '2-digit' };
const Stamp = { ...CalendarDay, ...Time };

const cached = new Map();

/** Cached Intl formatter; null for a zone or option set the runtime rejects. */
function formatter(locale, timeZone, options) {
  const key = `${locale}|${timeZone}|${JSON.stringify(options)}`;
  if (cached.has(key)) return cached.get(key);
  let made = null;
  try {
    made = new Intl.DateTimeFormat(locale, { ...options, timeZone });
  } catch {
    made = null;
  }
  cached.set(key, made);
  return made;
}

/**
 * The instant to format and the zone to format it in. A UTCTimestamp is an instant, so it formats in
 * the exchange zone. A BusinessDay carries a calendar date and no instant, so it formats as UTC
 * midnight of that day: converting it would shift a daily bar onto the previous evening.
 */
function resolve(time, timeZone) {
  if (time && typeof time === 'object') {
    if (Number.isFinite(time.year) && Number.isFinite(time.month) && Number.isFinite(time.day)) {
      return { date: new Date(Date.UTC(time.year, time.month - 1, time.day)), zone: 'UTC', calendar: true };
    }
    return null;
  }
  let millis = NaN;
  if (typeof time === 'number' && Number.isFinite(time)) millis = Math.round(time * 1000);
  else if (typeof time === 'string') millis = Date.parse(time);
  if (!Number.isFinite(millis)) return null;
  return { date: new Date(millis), zone: timeZone, calendar: false };
}

/** True when `timeZone` is an IANA zone this runtime accepts. */
export function isKnownTimeZone(timeZone) {
  if (!timeZone || typeof timeZone !== 'string') return false;
  return formatter(TickLocale, timeZone, { hour: '2-digit' }) !== null;
}

/** TickMarkType as the library numbers it: year, month, day of month, time, time with seconds. */
function tickOptions(tickMarkType) {
  switch (tickMarkType) {
    case 0: return Year;
    case 1: return Month;
    case 2: return DayOfMonth;
    case 3: return Time;
    case 4: return TimeWithSeconds;
    default: return DayOfMonth;
  }
}

/**
 * A time-axis tick label in the exchange zone.
 *
 * @param {number|{year: number, month: number, day: number}} time chart time of the tick
 * @param {number} tickMarkType TickMarkType the library chose for this tick
 * @param {string} timeZone IANA zone from the artifact (`artifact.range.timeZone`)
 * @returns {string|null} the label, or null when the library should format it
 */
export function exchangeTickMark(time, tickMarkType, timeZone) {
  const when = resolve(time, timeZone);
  if (!when) return null;
  const format = formatter(TickLocale, when.zone, tickOptions(tickMarkType));
  if (!format) return null;
  return format.format(when.date).replace(',', '');
}

/**
 * The full label the chart shows over the time axis while the crosshair points at a bar.
 *
 * @param {number|{year: number, month: number, day: number}} time chart time under the crosshair
 * @param {string} timeZone IANA zone from the artifact
 * @returns {string|null} `2013-10-07 10:33` (or `2013-10-07` for a daily bar), null for the default
 */
export function exchangeTimeLabel(time, timeZone) {
  const when = resolve(time, timeZone);
  if (!when) return null;
  const options = when.calendar ? CalendarDay : Stamp;
  const format = formatter(StampLocale, when.zone, options);
  if (!format) return null;
  return format.format(when.date).replace(',', '');
}

/**
 * The chart options that put both time labels on the exchange clock. An absent or unknown zone
 * returns nothing: there is no zone to convert from, so the library defaults stand.
 *
 * @param {string} [timeZone] IANA zone from the artifact
 * @returns {{localization?: object, timeScale?: object}} options to merge into `createChart`
 */
export function exchangeTimeOptions(timeZone) {
  if (!isKnownTimeZone(timeZone)) return {};
  return {
    localization: { timeFormatter: (time) => exchangeTimeLabel(time, timeZone) ?? Dash },
    timeScale: { tickMarkFormatter: (time, tickMarkType) => exchangeTickMark(time, tickMarkType, timeZone) }
  };
}
