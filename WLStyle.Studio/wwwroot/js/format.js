// Presentation-only formatting. Contract values and units are never rescaled here.

const CURRENCY_CODES = /^[A-Z]{3}$/;

// Lean result JSON casing varies; fixture/API payloads may use either form.
export function pick(object, camel, pascal) {
  if (!object || typeof object !== 'object') return undefined;
  if (object[camel] !== undefined) return object[camel];
  return object[pascal];
}

export function field(row, camel, pascal = camel.charAt(0).toUpperCase() + camel.slice(1)) {
  return pick(row, camel, pascal);
}

export function unwrap(source) {
  return {
    value: pick(source, 'value', 'Value') ?? null,
    reason: pick(source, 'reason', 'Reason') ?? null
  };
}

export function sectionValue(section) {
  if (!section) return null;
  return pick(section, 'value', 'Value') ?? null;
}

export function sourceReason(section) {
  return pick(section, 'reason', 'Reason') || '';
}

export function isAvailable(section) {
  const value = pick(section, 'availability', 'Availability');
  return typeof value === 'string' && value.toLowerCase() === 'available';
}

export function text(value) {
  if (value === null || value === undefined || value === '') return '—';
  return String(value);
}

export function number(value, maximumFractionDigits = 6) {
  if (value === null || value === undefined) return '—';
  const n = typeof value === 'number' ? value : Number(value);
  if (!Number.isFinite(n)) return '—';
  return new Intl.NumberFormat(undefined, { maximumFractionDigits }).format(n);
}

export function edgeNumber(value) {
  if (value === 0) return number(0, 4);
  if (Math.abs(value) < 0.00005) {
    return new Intl.NumberFormat(undefined, { maximumSignificantDigits: 6 }).format(value);
  }
  return number(value, 4);
}

export function metric(value, unit) {
  if (value === null || value === undefined) return '—';
  const n = typeof value === 'number' ? value : Number(value);
  if (!Number.isFinite(n)) return '—';
  const label = typeof unit === 'string' ? unit : '';
  if (label === 'percent' || label === 'percentage points' || label.endsWith('Pct')) return `${number(n, 4)}%`;
  if (CURRENCY_CODES.test(label)) {
    try {
      return new Intl.NumberFormat(undefined, { style: 'currency', currency: label }).format(n);
    } catch {
      return `${number(n, 4)} ${label}`;
    }
  }
  return number(n, label === 'ratio' ? 6 : 4);
}

// One excursion: the percentage of the entry price and the account-currency amount of the same move.
// Null means the source did not record it, which is not the same as a recorded zero. The trades table
// and the trade inspector both print through this function, from the same normalized trade, so one
// excursion cannot read two ways.
export function excursionText(percent, amount, currency) {
  if (percent === null && amount === null) return null;
  const parts = [];
  if (percent !== null) parts.push(metric(percent, 'percent'));
  if (amount !== null) parts.push(metric(amount, currency));
  return parts.join(' · ');
}

// Characters that read as a path separator without being one. The importer rejects them too; the
// view repeats the rule so a document that never went through the importer cannot show a directory.
const SourceSeparatorLookalikes = new Set(['\u2215', '\u2044', '\u29f8', '\u2571', '\u2216', '\uff0f', '\uff3c']);
const MaxSourceFileNameLength = 255;
// The importer's two rejections, spelled the way it spells them: its control test is Unicode category
// Cc (U+0000–U+001F and U+007F–U+009F), and the rest are the categories a view cannot render as text.
// `for…of` yields scalars, like the importer's Rune decode: a well-formed pair is one character and
// only an unpaired surrogate matches `Cs`.
const ControlCategory = /\p{Cc}/u;
const NonTextCategories = /\p{Cf}|\p{Cs}|\p{Co}|\p{Cn}/u;
// The importer reads the line with `TryGetInt32`, so a value it accepted never exceeded this.
const MaxSourceLine = 2147483647;

// One path component and nothing else: no separator or lookalike, no control character, bounded.
function plainFileName(name) {
  if (typeof name !== 'string' || name === '' || name.length > MaxSourceFileNameLength) return false;
  if (name === '.' || name === '..') return false;
  if (name[0] === ' ' || name[name.length - 1] === ' ') return false;
  for (const character of name) {
    if (character === '/' || character === '\\' || SourceSeparatorLookalikes.has(character)) return false;
    if (ControlCategory.test(character)) return false;
    if (NonTextCategories.test(character)) return false;
  }
  return true;
}

// One strategy source location, printed the way a compiler names a place: File.cs:123. The producer
// publishes only the file name and a line, so this is all a view may show; nothing here navigates.
export function sourceText(source) {
  if (!source || typeof source !== 'object') return null;
  const file = plainFileName(source.file) ? source.file : null;
  const line = Number.isInteger(source.line) && source.line <= MaxSourceLine ? source.line : null;
  if (!file || line === null || line <= 0) return null;
  return `${file}:${line}`;
}

export function date(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? String(iso) : d.toISOString().slice(0, 10);
}

export function dateTime(iso) {
  if (!iso) return '—';
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? String(iso) : d.toISOString().replace('T', ' ').slice(0, 19) + 'Z';
}

export function utcSeconds(iso) {
  const d = new Date(iso);
  return Number.isNaN(d.getTime()) ? null : Math.floor(d.getTime() / 1000);
}

export function cell(tagName, value, className = '') {
  const element = document.createElement(tagName);
  if (value instanceof Node) element.append(value);
  else element.textContent = value;
  if (className) element.className = className;
  return element;
}
