// Presentation-only formatting. Contract values and units are never rescaled here.

const CURRENCY_CODES = /^[A-Z]{3}$/;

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

export function metric(value, unit) {
  if (value === null || value === undefined) return '—';
  const n = typeof value === 'number' ? value : Number(value);
  if (!Number.isFinite(n)) return '—';
  const label = typeof unit === 'string' ? unit : '';
  if (label === 'percent') return `${number(n, 4)}%`;
  if (CURRENCY_CODES.test(label)) {
    try {
      return new Intl.NumberFormat(undefined, { style: 'currency', currency: label }).format(n);
    } catch {
      return `${number(n, 4)} ${label}`;
    }
  }
  return number(n, label === 'ratio' ? 6 : 4);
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
  const cell = document.createElement(tagName);
  cell.textContent = value;
  if (className) cell.className = className;
  return cell;
}
