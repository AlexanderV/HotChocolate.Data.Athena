// Tiny SQL (Trino / Athena dialect) syntax highlighter. Returns HTML. Pure.

import { escapeHtml } from './format.js';

const KEYWORDS = new Set((
  'select from where group by order having limit offset fetch first rows only distinct all union intersect except ' +
  'join inner left right full outer cross on using as and or not in is null like between exists case when then else end ' +
  'asc desc nulls with recursive over partition range unbounded preceding following current row values insert into ' +
  'create table view drop alter delete update set unnest lateral tablesample cast try_cast interval date timestamp time ' +
  'true false rollup cube grouping sets filter within escape any some array map row explain analyze describe show ' +
  'if coalesce nullif for to at zone'
).split(' '));

// Keywords that are still keywords when followed by "("; the others (date(, row(, if(, cast( ...) read as functions.
const STRUCTURAL = new Set('in exists over filter on using values with as and or not from where by select between like when then else case end join group order having union partition rollup cube sets grouping rows range limit offset any some all distinct'.split(' '));

const TOKEN_RE = /(--[^\n]*|\/\*[\s\S]*?(?:\*\/|$))|('(?:[^']|'')*'?)|("(?:[^"]|"")*"?)|(\b\d+(?:\.\d+)?(?:[eE][+-]?\d+)?\b)|([A-Za-z_][A-Za-z0-9_]*)|(\s+)|([\s\S])/g;

export function highlightSql(sql) {
  let html = '';
  TOKEN_RE.lastIndex = 0;
  let m;
  const text = String(sql);
  while ((m = TOKEN_RE.exec(text)) !== null) {
    const [tok, cmt, str, qid, num, word, ws] = m;
    if (cmt) html += `<span class="tk-cmt">${escapeHtml(cmt)}</span>`;
    else if (str) html += `<span class="tk-str">${escapeHtml(str)}</span>`;
    else if (qid) html += `<span class="tk-qid">${escapeHtml(qid)}</span>`;
    else if (num) html += `<span class="tk-num">${escapeHtml(num)}</span>`;
    else if (word) {
      const lower = word.toLowerCase();
      const nextCh = text[TOKEN_RE.lastIndex] === '(' ? '(' : '';
      if (KEYWORDS.has(lower) && !(nextCh && !STRUCTURAL.has(lower))) {
        html += `<span class="tk-kw">${escapeHtml(word)}</span>`;
      } else if (nextCh) html += `<span class="tk-fn">${escapeHtml(word)}</span>`;
      else html += escapeHtml(word);
    } else html += escapeHtml(ws || tok);
  }
  return html;
}
