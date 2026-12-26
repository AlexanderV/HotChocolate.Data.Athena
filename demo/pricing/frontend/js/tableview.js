// Result tables: one section per table from tablemodel.js (sortable, sticky header, row cap, CSV copy).

import { h, icon, button, copyText } from './dom.js';
import { buildTables, sortRows, tableToCsv } from './tablemodel.js';
import { formatNumberLike, isIdentifierName, isNumericLike, pluralUk, truncate } from './format.js';

const PAGE = 500;
const MAX_ROWS_SHOWN = 5000;

function jsonChip(v) {
  let text;
  try { text = JSON.stringify(v); } catch { text = String(v); }
  return h('code', { class: 'json-chip', title: text.length > 80 ? text.slice(0, 2000) : null, text: truncate(text, 80) });
}

export function renderCell(value, column) {
  if (value === null || value === undefined) return h('span', { class: 'null', text: 'null' });
  if (typeof value === 'boolean') return h('span', { class: `bool ${value}`, text: String(value) });
  if (Array.isArray(value)) {
    if (value.length === 0) return h('span', { class: 'null', text: '[]' });
    if (value.every((x) => x === null || ['string', 'number', 'boolean'].includes(typeof x)) && value.length <= 6) {
      return h('span', { class: 'chips-inline' }, value.map((x) => h('span', { class: 'mini-chip', text: String(x) })));
    }
    return h('span', { class: 'chips-inline' }, h('span', { class: 'mini-chip count', text: `${value.length}` }), jsonChip(value));
  }
  if (typeof value === 'object') return jsonChip(value);
  if (column && column.numeric && isNumericLike(value)) {
    const group = !isIdentifierName(column.key);
    const text = formatNumberLike(value, { group });
    return h('span', { class: 'num', title: String(value) !== text ? String(value) : null, text });
  }
  const s = String(value);
  if (s.length > 160) return h('span', { class: 'long', title: s.slice(0, 2000), text: truncate(s, 160) });
  return document.createTextNode(s);
}

function metaChips(meta) {
  if (!meta) return null;
  const chips = [];
  for (const [k, v] of Object.entries(meta)) {
    if (k === 'pageInfo' && v && typeof v === 'object') {
      for (const [pk, pv] of Object.entries(v)) {
        if (pv === null || pv === undefined) continue;
        const text = pk === 'endCursor' || pk === 'startCursor' ? truncate(String(pv), 18) : String(pv);
        chips.push(h('span', { class: `chip chip-meta${pk === 'hasNextPage' && pv === true ? ' chip-accent' : ''}`, title: `pageInfo.${pk} = ${pv}` }, h('span', { class: 'chip-k', text: pk }), ' ', text));
      }
    } else if (v === null || v === undefined) continue;
    else if (typeof v === 'object') chips.push(h('span', { class: 'chip chip-meta', title: JSON.stringify(v) }, h('span', { class: 'chip-k', text: k }), ' ', truncate(JSON.stringify(v), 40)));
    else {
      const text = isNumericLike(v) && !isIdentifierName(k) ? formatNumberLike(v) : String(v);
      chips.push(h('span', { class: 'chip chip-meta', title: `${k} = ${v}` }, h('span', { class: 'chip-k', text: k }), ' ', text));
    }
  }
  return chips.length ? h('div', { class: 'meta-chips' }, chips) : null;
}

function tableSection(table, ctx) {
  const state = { sortKey: null, dir: 1, shown: PAGE };
  const tbody = h('tbody');
  const thead = h('thead');
  const note = h('div', { class: 'tbl-note' });
  const moreBtn = button('', { cls: 'btn-sm', onClick: () => { state.shown = Math.min(MAX_ROWS_SHOWN, state.shown + PAGE); renderBody(); } });
  const wrap = h('div', { class: 'tbl-wrap', tabindex: '0', role: 'region', 'aria-label': `Таблиця ${table.name}` }, h('table', { class: `tbl${table.kind === 'object' ? ' tbl-kv' : ''}${table.columns.length <= 2 && table.kind === 'list' ? ' tbl-narrow' : ''}` }, thead, tbody));

  const columns = table.columns;
  const headRow = h('tr');
  columns.forEach((c) => {
    const th = h('th', { class: c.numeric ? 'num' : '', scope: 'col', title: c.key, tabindex: table.kind === 'list' ? '0' : null, 'aria-sort': 'none' }, h('span', { text: c.label }), h('span', { class: 'sort-ind' }));
    if (table.kind === 'list') {
      const toggle = () => {
        if (state.sortKey === c.key) { if (state.dir === 1) state.dir = -1; else { state.sortKey = null; state.dir = 1; } } else { state.sortKey = c.key; state.dir = 1; }
        for (const other of headRow.children) { other.setAttribute('aria-sort', 'none'); other.querySelector('.sort-ind').textContent = ''; }
        if (state.sortKey) { th.setAttribute('aria-sort', state.dir === 1 ? 'ascending' : 'descending'); th.querySelector('.sort-ind').textContent = state.dir === 1 ? '▲' : '▼'; }
        renderBody();
      };
      th.addEventListener('click', toggle);
      th.addEventListener('keydown', (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); toggle(); } });
    }
    headRow.appendChild(th);
  });
  thead.appendChild(headRow);

  const renderBody = () => {
    let rows = table.rows;
    if (state.sortKey) {
      const col = columns.find((c) => c.key === state.sortKey);
      if (col) rows = sortRows(rows, col, state.dir);
    }
    const take = rows.slice(0, state.shown);
    const frag = document.createDocumentFragment();
    for (const r of take) {
      const tr = h('tr');
      for (const c of columns) {
        const td = h('td', { class: c.numeric ? 'num' : c.date ? 'date' : c.key === 'field' && table.kind === 'object' ? 'kv-key' : '' });
        td.appendChild(renderCell(r[c.key], table.kind === 'object' ? null : c));
        tr.appendChild(td);
      }
      frag.appendChild(tr);
    }
    tbody.textContent = '';
    tbody.appendChild(frag);
    if (!table.rows.length) tbody.appendChild(h('tr', {}, h('td', { colspan: String(Math.max(1, columns.length)), class: 'empty-row', text: 'Порожній результат' })));
    const total = table.total;
    const parts = [];
    if (table.kind === 'list') {
      parts.push(`показано ${take.length} з ${total}`);
      if (total > table.rows.length) parts.push(`(у таблицю завантажено лише перші ${table.rows.length})`);
    }
    note.textContent = parts.join(' ');
    note.hidden = !parts.length || (take.length === total && total <= PAGE);
    const remaining = Math.min(table.rows.length, MAX_ROWS_SHOWN) - take.length;
    moreBtn.hidden = remaining <= 0;
    moreBtn.querySelector('.btn-label').textContent = `Показати ще ${Math.min(PAGE, remaining)}`;
  };
  moreBtn.appendChild(h('span', { class: 'btn-label' }));
  renderBody();

  const title = h('div', { class: 'tbl-head' },
    h('h3', { class: 'tbl-title' }, h('code', { text: table.name })),
    table.kind === 'list' ? h('span', { class: 'chip', text: `${table.total} ${pluralUk(table.total, 'рядок', 'рядки', 'рядків')}` }) : h('span', { class: 'chip', text: 'об\'єкт' }),
    h('span', { class: 'spacer' }),
    table.kind === 'list' && table.rows.length ? button('CSV', { icon: 'copy', cls: 'btn-sm btn-ghost', title: 'Копіювати таблицю як CSV', onClick: () => copyText(tableToCsv(table), 'CSV скопійовано') }) : null);
  const meta = metaChips(table.meta);
  const loadMore = ctx && ctx.loadMore && table.meta && table.meta.pageInfo && table.meta.pageInfo.hasNextPage && table.meta.pageInfo.endCursor
    ? button('Наступна сторінка', { icon: 'arrowRight', cls: 'btn-sm', title: 'Повторити запит з after = endCursor', onClick: () => ctx.loadMore(table.meta.pageInfo.endCursor) })
    : null;
  return h('section', { class: 'tbl-section' }, title, meta, loadMore ? h('div', { class: 'tbl-actions' }, loadMore) : null, wrap, note, moreBtn);
}

/** Render all tables for a `data` payload into a container. Returns { tables }. */
export function renderTables(container, data, ctx = {}) {
  container.textContent = '';
  const tables = ctx.tables || buildTables(data);
  if (!tables.length) {
    container.appendChild(h('div', { class: 'empty-state' }, icon('table', 28), h('p', { text: data === null || data === undefined ? 'Відповідь не містить data.' : 'У відповіді немає даних для таблиці.' }), h('p', { class: 'dim', text: 'Подивіться вкладку «JSON».' })));
    return tables;
  }
  for (const t of tables) container.appendChild(tableSection(t, ctx));
  return tables;
}
