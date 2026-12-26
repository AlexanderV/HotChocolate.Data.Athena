// Lazy collapsible JSON tree + generic key/value tree for unknown `extensions` data.

import { h, icon } from './dom.js';
import { highlightJson } from './gql.js';
import { escapeHtml } from './format.js';

const isContainer = (v) => v !== null && typeof v === 'object';
const MAX_STR = 400;

function summary(v) {
  if (Array.isArray(v)) return `[${v.length}]`;
  return `{${Object.keys(v).length}}`;
}

function primitive(v) {
  if (v === null) return h('span', { class: 'jt-null', text: 'null' });
  switch (typeof v) {
    case 'string': {
      const shown = v.length > MAX_STR ? v.slice(0, MAX_STR) + '…' : v;
      return h('span', { class: 'jt-str', title: v.length > MAX_STR ? `${v.length} символів` : null, text: JSON.stringify(shown) });
    }
    case 'number': return h('span', { class: 'jt-num', text: String(v) });
    case 'boolean': return h('span', { class: 'jt-bool', text: String(v) });
    default: return h('span', { text: String(v) });
  }
}

/**
 * Build a tree for `value`. Children of containers are created on first expand.
 * @param {number} expandDepth how many levels are open initially
 */
export function jsonTree(value, { expandDepth = 2, pageSize = 100, rootKey = null } = {}) {
  const root = h('div', { class: 'jt', role: 'tree' });
  root.appendChild(node(rootKey, value, 0, expandDepth, pageSize));
  return root;
}

function node(key, value, depth, expandDepth, pageSize) {
  const keyEl = key === null || key === undefined ? null : h('span', { class: 'jt-key', text: typeof key === 'number' ? String(key) : JSON.stringify(key) });
  if (!isContainer(value)) {
    return h('div', { class: 'jt-row jt-leaf', role: 'treeitem' }, h('span', { class: 'jt-pad' }), keyEl, keyEl ? h('span', { class: 'jt-colon', text: ': ' }) : null, primitive(value));
  }
  const empty = Array.isArray(value) ? value.length === 0 : Object.keys(value).length === 0;
  if (empty) {
    return h('div', { class: 'jt-row jt-leaf', role: 'treeitem' }, h('span', { class: 'jt-pad' }), keyEl, keyEl ? h('span', { class: 'jt-colon', text: ': ' }) : null, h('span', { class: 'jt-sum', text: Array.isArray(value) ? '[]' : '{}' }));
  }
  const wrap = h('div', { class: 'jt-node', role: 'treeitem' });
  const toggle = h('button', { type: 'button', class: 'jt-toggle', 'aria-label': 'Згорнути/розгорнути' });
  const head = h('div', { class: 'jt-row' }, toggle, keyEl, keyEl ? h('span', { class: 'jt-colon', text: ': ' }) : null, h('span', { class: 'jt-sum', text: summary(value) }));
  const kids = h('div', { class: 'jt-kids', role: 'group' });
  wrap.append(head, kids);
  let built = false;
  let open = false;
  const build = () => {
    built = true;
    const entries = Array.isArray(value) ? value.map((v, i) => [i, v]) : Object.entries(value);
    let shown = 0;
    const more = h('button', { type: 'button', class: 'jt-more' });
    const renderMore = () => {
      const end = Math.min(entries.length, shown + pageSize);
      const frag = document.createDocumentFragment();
      for (; shown < end; shown++) frag.appendChild(node(entries[shown][0], entries[shown][1], depth + 1, expandDepth, pageSize));
      kids.insertBefore(frag, more);
      if (shown >= entries.length) more.remove();
      else more.textContent = `показати ще ${Math.min(pageSize, entries.length - shown)} з ${entries.length - shown}…`;
    };
    more.addEventListener('click', renderMore);
    kids.appendChild(more);
    renderMore();
  };
  const setOpen = (v) => {
    open = v;
    wrap.classList.toggle('open', v);
    toggle.setAttribute('aria-expanded', String(v));
    if (v && !built) build();
  };
  toggle.addEventListener('click', () => setOpen(!open));
  head.addEventListener('dblclick', () => setOpen(!open));
  setOpen(depth < expandDepth);
  wrap.expandAll = (levels) => {
    if (levels <= 0) return;
    setOpen(true);
    for (const k of kids.children) if (k.expandAll) k.expandAll(levels - 1);
  };
  wrap.collapseAll = () => { setOpen(false); };
  return wrap;
}

export function expandAll(treeEl, levels = 4) {
  for (const k of treeEl.children) if (k.expandAll) k.expandAll(levels);
}

export function collapseAll(treeEl) {
  const walk = (el) => { for (const k of el.querySelectorAll('.jt-node.open')) k.classList.remove('open'); };
  walk(treeEl);
}

/** Highlighted JSON text (truncated if huge). Returns { el, truncated }. */
export function jsonText(value, { maxChars = 400000 } = {}) {
  let text;
  try { text = JSON.stringify(value, null, 2); } catch { text = String(value); }
  const truncated = text.length > maxChars;
  const shown = truncated ? text.slice(0, maxChars) : text;
  const pre = h('pre', { class: 'json-text' });
  pre.innerHTML = highlightJson(shown);
  return { el: pre, truncated, full: text, total: text.length };
}

/** Generic key/value tree for unknown data (objects, arrays, scalars) built from <details>. */
export function genericTree(value, { open = true, depth = 0 } = {}) {
  const wrap = h('div', { class: 'gt' });
  if (!isContainer(value)) { wrap.appendChild(primitive(value)); return wrap; }
  const entries = Array.isArray(value) ? value.map((v, i) => [String(i), v]) : Object.entries(value);
  for (const [k, v] of entries) {
    if (isContainer(v)) {
      const empty = Array.isArray(v) ? v.length === 0 : Object.keys(v).length === 0;
      if (empty) { wrap.appendChild(h('div', { class: 'gt-row' }, h('span', { class: 'gt-key', text: k }), h('span', { class: 'jt-sum', text: Array.isArray(v) ? '[]' : '{}' }))); continue; }
      const d = h('details', { class: 'gt-node', open: open && depth < 2 }, h('summary', {}, h('span', { class: 'gt-key', text: k }), ' ', h('span', { class: 'jt-sum', text: summary(v) })));
      let built = false;
      const build = () => { if (built) return; built = true; d.appendChild(genericTree(v, { open, depth: depth + 1 })); };
      if (d.open) build(); else d.addEventListener('toggle', build, { once: true });
      wrap.appendChild(d);
    } else {
      wrap.appendChild(h('div', { class: 'gt-row' }, h('span', { class: 'gt-key', text: k }), primitive(v)));
    }
  }
  return wrap;
}
