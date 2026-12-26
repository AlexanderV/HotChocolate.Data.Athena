// Turns a GraphQL `data` object into tables. Pure (no DOM).
//
// Table: { name, path, kind: 'list'|'object', columns: [{ key, label, numeric, date }], rows: [ {key: value} ],
//          total, meta: { totalCount, pageInfo, ... } | null }
// Cell values are raw JSON values; nested arrays stay arrays (rendered as compact JSON by the view).

import { isNumericLike, isDateLike } from './format.js';

export const MAX_TABLE_ROWS = 20000; // rows we are willing to flatten per table
export const MAX_TABLES = 24;
const CONNECTION_KEYS = ['edges', 'nodes', 'items'];

const isPlainObject = (v) => v !== null && typeof v === 'object' && !Array.isArray(v);

/** Flatten nested objects into dotted keys. Arrays and nulls are kept as cell values. */
export function flattenRow(obj, prefix = '', out = {}, depth = 0) {
  for (const [k, v] of Object.entries(obj)) {
    const key = prefix ? `${prefix}.${k}` : k;
    if (isPlainObject(v) && depth < 6 && Object.keys(v).length > 0) flattenRow(v, key, out, depth + 1);
    else out[key] = v;
  }
  return out;
}

function listOfObjects(arr) {
  if (!arr.length) return true;
  return arr.every((x) => isPlainObject(x));
}

function buildListTable(name, path, items, meta) {
  const total = items.length;
  const take = items.length > MAX_TABLE_ROWS ? items.slice(0, MAX_TABLE_ROWS) : items;
  const rows = [];
  const order = [];
  const seen = new Set();
  const scalarMode = take.length > 0 && take.every((x) => !isPlainObject(x));
  for (const item of take) {
    let flat;
    if (scalarMode) flat = { value: item };
    else if (isPlainObject(item)) flat = flattenRow(item);
    else flat = { value: item };
    for (const k of Object.keys(flat)) if (!seen.has(k)) { seen.add(k); order.push(k); }
    rows.push(flat);
  }
  const columns = order.map((key) => describeColumn(key, rows));
  return { name, path, kind: 'list', columns, rows, total, meta: meta && Object.keys(meta).length ? meta : null };
}

function describeColumn(key, rows) {
  let numeric = true;
  let date = true;
  let seenValue = false;
  const limit = Math.min(rows.length, 500);
  for (let i = 0; i < limit; i++) {
    const v = rows[i][key];
    if (v === null || v === undefined) continue;
    seenValue = true;
    if (!isNumericLike(v) || (typeof v === 'string' && /^0\d/.test(v))) numeric = false;
    if (!isDateLike(v)) date = false;
    if (!numeric && !date) break;
  }
  return { key, label: key, numeric: seenValue && numeric, date: seenValue && date };
}

function buildObjectTable(name, path, obj) {
  const flat = flattenRow(obj);
  const rows = Object.entries(flat).map(([k, v]) => ({ field: k, value: v }));
  return {
    name, path, kind: 'object', total: rows.length,
    columns: [{ key: 'field', label: 'Поле', numeric: false, date: false }, { key: 'value', label: 'Значення', numeric: false, date: false }],
    rows, meta: null,
  };
}

/** Extract connection-like metadata (everything that is not the list itself and not a nested list of objects). */
function connectionMeta(obj, listKey) {
  const meta = {};
  for (const [k, v] of Object.entries(obj)) {
    if (k === listKey || k === '__typename') continue;
    if (Array.isArray(v)) continue;
    meta[k] = v;
  }
  return meta;
}

function unwrapConnection(obj) {
  for (const key of CONNECTION_KEYS) {
    if (Array.isArray(obj[key]) && listOfObjects(obj[key])) {
      let items = obj[key];
      if (key === 'edges') items = items.map((e) => (isPlainObject(e) && isPlainObject(e.node) ? { ...(e.node), ...(e.cursor !== undefined && Object.keys(e).length > 2 ? { '@cursor': e.cursor } : {}) } : e));
      return { key, items, meta: connectionMeta(obj, key) };
    }
  }
  return null;
}

/**
 * Build the tables for a `data` payload.
 * Each root field becomes one table (list) or an object table; objects that are not connections contribute
 * additional tables for their nested lists of objects.
 */
export function buildTables(data) {
  const tables = [];
  if (!isPlainObject(data)) return tables;
  const visit = (name, path, value, depth) => {
    if (tables.length >= MAX_TABLES) return;
    if (value === null || value === undefined) return;
    if (Array.isArray(value)) {
      if (listOfObjects(value) || value.every((x) => !Array.isArray(x))) tables.push(buildListTable(name, path, value, null));
      else tables.push(buildListTable(name, path, value.map((x) => ({ value: x })), null));
      return;
    }
    if (isPlainObject(value)) {
      const conn = unwrapConnection(value);
      if (conn) {
        const t = buildListTable(name, path, conn.items, conn.meta);
        tables.push(t);
        // nested lists inside connection items are kept as cells (compact JSON)
        return;
      }
      // generic object: scalars/nested objects -> key/value table; nested lists of objects -> own tables
      const scalars = {};
      const lists = [];
      for (const [k, v] of Object.entries(value)) {
        if (Array.isArray(v) && v.length && listOfObjects(v) && depth < 3) lists.push([k, v]);
        else scalars[k] = v;
      }
      const hasScalars = Object.keys(scalars).length > 0;
      if (hasScalars && (lists.length === 0 || Object.keys(scalars).some((k) => k !== '__typename'))) {
        tables.push(buildObjectTable(name, path, scalars));
      }
      for (const [k, v] of lists) visit(`${name}.${k}`, `${path}.${k}`, v, depth + 1);
      return;
    }
    // scalar root value
    tables.push(buildObjectTable(name, path, { value }));
  };
  for (const [k, v] of Object.entries(data)) visit(k, k, v, 0);
  return tables;
}

/** Sort rows by a column. dir: 1 asc, -1 desc. Numbers compare numerically (strings of digits as BigInt-safe via Number fallback). */
export function sortRows(rows, column, dir) {
  const key = column.key;
  const cmp = (a, b) => {
    const x = a[key];
    const y = b[key];
    const xn = x === null || x === undefined;
    const yn = y === null || y === undefined;
    if (xn || yn) return xn === yn ? 0 : xn ? 1 : -1; // nulls last, whatever the direction
    if (column.numeric) {
      const nx = Number(x);
      const ny = Number(y);
      return (nx - ny) * dir;
    }
    if (typeof x === 'object' || typeof y === 'object') return (JSON.stringify(x) < JSON.stringify(y) ? -1 : 1) * dir;
    return String(x).localeCompare(String(y), 'uk', { numeric: true }) * dir;
  };
  return rows.slice().sort(cmp);
}

/** Convert a table to CSV text. */
export function tableToCsv(table) {
  const esc = (v) => {
    if (v === null || v === undefined) return '';
    const s = typeof v === 'object' ? JSON.stringify(v) : String(v);
    return /[",\n\r;]/.test(s) ? '"' + s.replace(/"/g, '""') + '"' : s;
  };
  const lines = [table.columns.map((c) => esc(c.label)).join(',')];
  for (const r of table.rows) lines.push(table.columns.map((c) => esc(r[c.key])).join(','));
  return lines.join('\n');
}

/** Pick the table that a chart should use. */
export function pickChartTable(tables, source) {
  if (!tables.length) return null;
  if (source) {
    const exact = tables.find((t) => t.name === source || t.path === source);
    if (exact) return exact;
    const prefix = tables.find((t) => t.name.startsWith(source + '.') || t.name.startsWith(source));
    if (prefix) return prefix;
  }
  const lists = tables.filter((t) => t.kind === 'list' && t.rows.length > 0);
  const withNumbers = lists.find((t) => t.columns.some((c) => c.numeric) && t.rows.length > 1);
  return withNumbers || lists[0] || tables[0];
}
