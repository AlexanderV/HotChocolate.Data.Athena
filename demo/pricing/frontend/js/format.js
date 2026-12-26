// Pure formatting helpers (no DOM). Safe to import from node.

const NBSP = '\u00A0';

export function escapeHtml(s) {
  return String(s).replace(/[&<>"']/g, (c) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}

const NUM_RE = /^-?(?:0|[1-9]\d*)(?:\.\d+)?(?:[eE][+-]?\d+)?$/;

/** True for JS numbers and for strings that look like a plain number (Long/Decimal come as strings). */
export function isNumericLike(v) {
  if (typeof v === 'number') return Number.isFinite(v);
  if (typeof v === 'string') return v.length > 0 && v.length < 40 && NUM_RE.test(v);
  return false;
}

/** ISO date or date-time string. */
export function isDateLike(v) {
  return typeof v === 'string' && /^\d{4}-\d{2}-\d{2}(?:[T ]\d{2}:\d{2}(?::\d{2}(?:\.\d+)?)?(?:Z|[+-]\d{2}:?\d{2})?)?$/.test(v);
}

/** Group digits of an integer string with NBSP, without going through Number (no precision loss). */
export function groupDigits(intStr) {
  const neg = intStr.startsWith('-');
  const digits = neg ? intStr.slice(1) : intStr;
  let out = '';
  for (let i = 0; i < digits.length; i++) {
    if (i > 0 && (digits.length - i) % 3 === 0) out += NBSP;
    out += digits[i];
  }
  return (neg ? '-' : '') + out;
}

/** Column names that hold identifiers/codes/calendar parts: never group their digits. */
export function isIdentifierName(name) {
  const last = String(name).split('.').pop();
  return /^(id|.*Id|.*_id|.*Key|.*_key|year|month|day|quarter|week|hour|code|zip|index)$/i.test(last);
}

/** Human number: thousands separated by NBSP, at most `maxFrac` fraction digits for non-integers. */
export function formatNumberLike(v, { maxFrac = 2, group = true } = {}) {
  let s = typeof v === 'number' ? numberToPlain(v) : String(v);
  if (/[eE]/.test(s)) {
    const n = Number(s);
    if (Number.isFinite(n)) s = numberToPlain(n);
  }
  const neg = s.startsWith('-');
  let [int, frac] = (neg ? s.slice(1) : s).split('.');
  if (frac && frac.length > maxFrac) {
    // Round the fraction only when the number is exactly representable enough to avoid lying about Long/Decimal strings.
    if (int.length <= 15) {
      const n = Number((neg ? '-' : '') + int + '.' + frac);
      const fixed = n.toFixed(maxFrac);
      [int, frac] = fixed.replace('-', '').split('.');
    } else {
      frac = frac.slice(0, maxFrac);
    }
    if (frac) frac = frac.replace(/0+$/, '');
  }
  const body = (group ? groupDigits(int) : int) + (frac ? '.' + frac : '');
  return (neg ? '-' : '') + body;
}

function numberToPlain(n) {
  if (Number.isInteger(n) && Math.abs(n) < 1e21) return n.toLocaleString('en-US', { useGrouping: false, maximumFractionDigits: 0 });
  const s = String(n);
  if (!/e/i.test(s)) return s;
  return n.toLocaleString('en-US', { useGrouping: false, maximumFractionDigits: 12 });
}

export function formatBytes(n) {
  n = Number(n);
  if (!Number.isFinite(n)) return String(n);
  const units = ['Б', 'КБ', 'МБ', 'ГБ', 'ТБ', 'ПБ'];
  let i = 0;
  let x = Math.abs(n);
  while (x >= 1024 && i < units.length - 1) { x /= 1024; i++; }
  const digits = i === 0 || x >= 100 ? 0 : x >= 10 ? 1 : 2;
  return (n < 0 ? '-' : '') + x.toFixed(digits).replace(/(\.\d*?)0+$/, '$1').replace(/\.$/, '') + NBSP + units[i];
}

export function formatMs(ms) {
  ms = Number(ms);
  if (!Number.isFinite(ms)) return String(ms);
  if (ms < 1000) return Math.round(ms) + NBSP + 'мс';
  if (ms < 60000) return (ms / 1000).toFixed(ms < 10000 ? 2 : 1).replace(/\.?0+$/, '') + NBSP + 'с';
  const m = Math.floor(ms / 60000);
  const s = Math.round((ms % 60000) / 1000);
  return m + NBSP + 'хв' + NBSP + s + NBSP + 'с';
}

export function formatMoney(v, currency = 'USD') {
  const n = Number(v);
  if (!Number.isFinite(n)) return String(v);
  const abs = Math.abs(n);
  const digits = abs === 0 ? 2 : abs < 0.01 ? 6 : abs < 1 ? 4 : 2;
  const sym = currency === 'USD' ? '$' : currency + NBSP;
  return sym + n.toFixed(digits).replace(/(\.\d*?[1-9])0+$/, '$1').replace(/\.0+$/, '');
}

/** Compact axis label: 1 200 000 -> 1.2 млн. */
export function formatCompact(n) {
  n = Number(n);
  if (!Number.isFinite(n)) return String(n);
  const abs = Math.abs(n);
  const trim = (x) => String(+x.toFixed(2));
  if (abs >= 1e12) return trim(n / 1e12) + NBSP + 'трлн';
  if (abs >= 1e9) return trim(n / 1e9) + NBSP + 'млрд';
  if (abs >= 1e6) return trim(n / 1e6) + NBSP + 'млн';
  if (abs >= 1e4) return trim(n / 1e3) + NBSP + 'тис';
  if (abs >= 1) return trim(n);
  if (abs === 0) return '0';
  return String(+n.toPrecision(3));
}

export function formatSize(bytes) {
  return formatBytes(bytes);
}

export function truncate(s, max) {
  s = String(s);
  return s.length > max ? s.slice(0, Math.max(0, max - 1)) + '…' : s;
}

export function pluralUk(n, one, few, many) {
  const a = Math.abs(n) % 100;
  const b = a % 10;
  if (a > 10 && a < 20) return many;
  if (b > 1 && b < 5) return few;
  if (b === 1) return one;
  return many;
}

/** UTF-8 safe base64url (no compression). */
export function toBase64Url(str) {
  const bytes = new TextEncoder().encode(str);
  let bin = '';
  for (let i = 0; i < bytes.length; i++) bin += String.fromCharCode(bytes[i]);
  return btoa(bin).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}

export function fromBase64Url(b64) {
  const s = b64.replace(/-/g, '+').replace(/_/g, '/');
  const bin = atob(s + '='.repeat((4 - (s.length % 4)) % 4));
  const bytes = new Uint8Array(bin.length);
  for (let i = 0; i < bin.length; i++) bytes[i] = bin.charCodeAt(i);
  return new TextDecoder().decode(bytes);
}
