// "SQL і статистика" tab: renders extensions.athena (summary cards, generated SQL, plans, everything else as a tree).

import { h, icon, button, copyText } from './dom.js';
import { highlightSql } from './sqlhl.js';
import { genericTree } from './jsontree.js';
import { formatBytes, formatMs, formatMoney, formatNumberLike, isNumericLike } from './format.js';

const KNOWN = new Set(['queries', 'dataScannedInBytes', 'engineExecutionTimeMs', 'queryExecutionIds', 'explain']);
const MONEY_RE = /(cost|price|usd|money|spend|charge)/i;

function card(label, value, { hint, accent } = {}) {
  return h('div', { class: `stat-card${accent ? ' accent' : ''}`, title: hint || null }, h('div', { class: 'stat-value', text: value }), h('div', { class: 'stat-label', text: label }));
}

/** Try to read a money amount from a value: number, numeric string or { usd | amount | value | total }. */
function moneyOf(v) {
  if (typeof v === 'number' || (typeof v === 'string' && isNumericLike(v))) return { amount: Number(v), currency: 'USD' };
  if (v && typeof v === 'object' && !Array.isArray(v)) {
    for (const k of ['usd', 'USD', 'amount', 'value', 'total', 'estimated']) {
      if (typeof v[k] === 'number' || (typeof v[k] === 'string' && isNumericLike(v[k]))) return { amount: Number(v[k]), currency: String(v.currency || 'USD') };
    }
  }
  return null;
}

export function sqlBlock(sql, { title, badge } = {}) {
  const pre = h('pre', { class: 'sql-block' });
  const code = h('code');
  code.innerHTML = highlightSql(sql);
  pre.appendChild(code);
  return h('div', { class: 'sql-card' },
    h('div', { class: 'sql-head' }, title ? h('strong', { class: 'sql-title', text: title }) : null, badge || null, h('span', { class: 'spacer' }),
      button('Копіювати', { icon: 'copy', cls: 'btn-sm btn-ghost', title: 'Копіювати SQL', onClick: () => copyText(sql, 'SQL скопійовано') })),
    pre);
}

export function renderSqlStats(container, json, ctx = {}) {
  container.textContent = '';
  const ext = json && json.extensions;
  const athena = ext && ext.athena;
  if (!athena || typeof athena !== 'object') {
    container.appendChild(h('div', { class: 'empty-state' }, icon('db', 28),
      h('p', { text: 'У відповіді немає extensions.athena.' }),
      h('p', { class: 'dim', text: 'Увімкніть перемикач «SQL і статистика» у шапці — він додасть @athena(statistics: true, explain: true) до запиту.' }),
      ctx.enableStats ? button('Увімкнути для цього запиту', { icon: 'bolt', primary: true, onClick: ctx.enableStats }) : null));
    if (ext && Object.keys(ext).length) container.appendChild(h('details', { class: 'other-ext', open: true }, h('summary', { text: 'Інші extensions' }), genericTree(ext)));
    return;
  }

  // ---- summary cards
  const cards = h('div', { class: 'stat-cards' });
  if (athena.queries !== undefined) cards.appendChild(card('SQL-запитів', formatNumberLike(athena.queries)));
  if (athena.dataScannedInBytes !== undefined) cards.appendChild(card('Проскановано', formatBytes(athena.dataScannedInBytes), { hint: `${formatNumberLike(athena.dataScannedInBytes)} байт`, accent: true }));
  if (athena.engineExecutionTimeMs !== undefined) cards.appendChild(card('Час рушія', formatMs(athena.engineExecutionTimeMs), { hint: `${athena.engineExecutionTimeMs} мс` }));
  const moneyKeys = [];
  for (const [k, v] of Object.entries(athena)) {
    if (KNOWN.has(k) || !MONEY_RE.test(k)) continue;
    const m = moneyOf(v);
    if (m) { cards.appendChild(card(k, formatMoney(m.amount, m.currency), { hint: JSON.stringify(v), accent: true })); moneyKeys.push(k); }
  }
  if (cards.children.length) container.appendChild(cards);

  // ---- query execution ids
  const ids = Array.isArray(athena.queryExecutionIds) ? athena.queryExecutionIds : [];
  if (ids.length) {
    container.appendChild(h('div', { class: 'qids' }, h('span', { class: 'dim', text: 'QueryExecutionId:' }),
      ids.map((id) => h('button', { type: 'button', class: 'chip chip-btn mono', title: 'Копіювати', onclick: () => copyText(String(id), 'Id скопійовано') }, String(id)))));
  }

  // ---- explain
  let explain = athena.explain;
  if (explain && !Array.isArray(explain)) explain = [explain];
  if (Array.isArray(explain) && explain.length) {
    container.appendChild(h('h3', { class: 'sec-title' }, 'Згенерований SQL', h('span', { class: 'chip', text: String(explain.length) })));
    explain.forEach((e, i) => {
      if (!e || typeof e !== 'object') { container.appendChild(genericTree({ [`explain[${i}]`]: e })); return; }
      const executed = e.executed;
      const badge = h('span', { class: `chip ${executed === false ? 'chip-warn' : 'chip-ok'}`, text: executed === false ? 'не виконувався' : executed === true ? 'виконано' : 'SQL' });
      const sqlText = typeof e.sql === 'string' ? e.sql : e.sql != null ? JSON.stringify(e.sql, null, 2) : '';
      const block = h('div', { class: 'explain-item' });
      block.appendChild(sqlBlock(sqlText || '— SQL відсутній —', { title: e.field ? `поле ${e.field}` : `запит ${i + 1}`, badge }));
      if (e.queryExecutionId) block.appendChild(h('div', { class: 'explain-meta' }, h('span', { class: 'dim', text: 'QueryExecutionId: ' }), h('code', { text: String(e.queryExecutionId) })));
      if (e.planError) block.appendChild(h('div', { class: 'callout callout-warn' }, icon('alert', 16), h('div', {}, h('strong', { text: 'План не отримано: ' }), String(e.planError))));
      if (e.plan) {
        const plan = typeof e.plan === 'string' ? e.plan : JSON.stringify(e.plan, null, 2);
        block.appendChild(h('details', { class: 'plan' }, h('summary', { text: `План виконання (${plan.split('\n').length} рядків)` }), h('pre', { class: 'plan-text', text: plan })));
      }
      const rest = Object.fromEntries(Object.entries(e).filter(([k]) => !['field', 'sql', 'executed', 'plan', 'queryExecutionId', 'planError'].includes(k)));
      if (Object.keys(rest).length) block.appendChild(h('details', { class: 'other-ext' }, h('summary', { text: 'Інші поля' }), genericTree(rest)));
      container.appendChild(block);
    });
  }

  // ---- everything else, generically
  const rest = {};
  for (const [k, v] of Object.entries(athena)) if (!KNOWN.has(k) && !moneyKeys.includes(k)) rest[k] = v;
  if (Object.keys(rest).length) {
    container.appendChild(h('details', { class: 'other-ext', open: true }, h('summary', {}, 'Інші дані extensions.athena ', h('span', { class: 'chip', text: String(Object.keys(rest).length) })), genericTree(rest)));
  }
  if (moneyKeys.length) {
    // the raw money objects stay accessible
    const raw = Object.fromEntries(moneyKeys.map((k) => [k, athena[k]]));
    if (moneyKeys.some((k) => typeof athena[k] === 'object')) container.appendChild(h('details', { class: 'other-ext' }, h('summary', { text: 'Деталі вартості' }), genericTree(raw)));
  }
  const otherExt = Object.fromEntries(Object.entries(ext).filter(([k]) => k !== 'athena'));
  if (Object.keys(otherExt).length) container.appendChild(h('details', { class: 'other-ext' }, h('summary', { text: 'Інші extensions відповіді' }), genericTree(otherExt)));
}
