// Schema explorer: type list + details, SDL, "compose a query" for root fields.

import { h, icon, button, copyText, download, toast, clear, debounce } from './dom.js';
import { schemaStore } from './api.js';
import { buildStarterQuery, schemaToSdl, typeToSdl, typeToString, unwrapType, BUILTIN_SCALARS, isRequiredArg } from './schemamodel.js';
import { renderMarkdown } from './markdown.js';
import { escapeHtml, formatBytes, formatNumberLike } from './format.js';

const GROUPS = [
  { kind: 'OBJECT', title: 'Об\'єкти' },
  { kind: 'INPUT_OBJECT', title: 'Вхідні типи' },
  { kind: 'ENUM', title: 'Переліки' },
  { kind: 'INTERFACE', title: 'Інтерфейси' },
  { kind: 'UNION', title: 'Об\'єднання' },
  { kind: 'SCALAR', title: 'Скаляри' },
];
const KIND_LABEL = { OBJECT: 'type', INPUT_OBJECT: 'input', ENUM: 'enum', INTERFACE: 'interface', UNION: 'union', SCALAR: 'scalar' };
const LIST_LIMIT = 150;
const ROW_CHUNK = 120;

const typeHref = (name) => `#/schema/${encodeURIComponent(name)}`;

/** Render a type reference as nodes with clickable named type. */
function typeNodes(t) {
  if (!t) return [h('span', { text: '?' })];
  if (t.kind === 'NON_NULL') return [...typeNodes(t.ofType), h('span', { class: 'tp', text: '!' })];
  if (t.kind === 'LIST') return [h('span', { class: 'tp', text: '[' }), ...typeNodes(t.ofType), h('span', { class: 'tp', text: ']' })];
  const builtin = BUILTIN_SCALARS.has(t.name);
  return [h('a', { class: `type-link${builtin ? ' builtin' : ''}`, href: typeHref(t.name), text: t.name })];
}

function typeSpan(t) { return h('span', { class: 'type-ref' }, typeNodes(t)); }

function highlightSdl(text) {
  return text.split('\n').map((line) => {
    const e = escapeHtml(line);
    if (/^\s*("""|")/.test(line) || /^\s*#/.test(line)) return `<span class="tk-cmt">${e}</span>`;
    return e
      .replace(/^(\s*)(type|input|enum|interface|union|scalar|schema|directive|extend)\b/, '$1<span class="tk-kw">$2</span>')
      .replace(/\b(implements|repeatable|on)\b/g, '<span class="tk-kw">$1</span>')
      .replace(/(@[A-Za-z_]\w*)/g, '<span class="tk-dir">$1</span>')
      .replace(/^(\s{2}[A-Za-z_]\w*)(\(|:)/, '<span class="tk-field">$1</span>$2')
      .replace(/(:\s*)(\[?[A-Z]\w*!?\]?!?)/g, '$1<span class="tk-type">$2</span>');
  }).join('\n');
}

export function createSchemaView({ getRole, openInSandbox }) {
  const state = { data: null, loading: false, error: null, route: { type: null, field: null, sdl: false }, filter: '', sdlText: null, expanded: {} };

  const status = h('div', { class: 'sc-status dim' });
  const searchInput = h('input', { class: 'search', type: 'search', placeholder: 'Пошук типу чи поля…', 'aria-label': 'Пошук у схемі', autocomplete: 'off' });
  const listEl = h('div', { class: 'sc-list' });
  const side = h('aside', { class: 'sc-side' }, h('div', { class: 'sc-search' }, icon('search', 15), searchInput), listEl);
  const content = h('div', { class: 'sc-content' });
  const tabTypes = h('a', { class: 'sc-tab', href: '#/schema' }, icon('braces', 15), h('span', { text: 'Типи' }));
  const tabSdl = h('a', { class: 'sc-tab', href: '#/schema/~sdl' }, icon('terminal', 15), h('span', { text: 'SDL' }));
  const reloadBtn = button('Оновити схему', { icon: 'refresh', cls: 'btn-ghost btn-sm', title: 'Повторити introspection-запит', onClick: () => load(true) });
  const head = h('div', { class: 'sc-head' }, tabTypes, tabSdl, h('span', { class: 'spacer' }), status, reloadBtn);
  const main = h('section', { class: 'sc-main' }, head, content);
  const el = h('div', { class: 'schema-view' }, side, main);

  // ---- data --------------------------------------------------------------------------------

  async function load(force = false) {
    if (state.loading) return;
    state.loading = true;
    state.error = null;
    renderAll();
    try {
      state.role = getRole();
      state.data = await schemaStore.load({ 'X-Demo-Role': state.role }, { force });
      state.sdlText = null;
      state.fieldIndex = null;
    } catch (e) {
      state.error = e && e.message ? e.message : String(e);
    } finally {
      state.loading = false;
      renderAll();
    }
  }

  function fieldIndex() {
    if (state.fieldIndex) return state.fieldIndex;
    const out = [];
    for (const t of state.data.schema.types) {
      if (t.name.startsWith('__')) continue;
      for (const f of t.fields || []) out.push({ type: t.name, field: f.name, key: (t.name + '.' + f.name).toLowerCase() });
      for (const f of t.inputFields || []) out.push({ type: t.name, field: f.name, key: (t.name + '.' + f.name).toLowerCase() });
    }
    state.fieldIndex = out;
    return out;
  }

  // ---- left list ---------------------------------------------------------------------------

  function renderList() {
    clear(listEl);
    if (!state.data) return;
    const { schema, index } = state.data;
    const q = state.filter.trim().toLowerCase();
    const link = (href, label, extra, active) => h('a', { class: `sc-item${active ? ' active' : ''}`, href }, h('span', { class: 'sc-item-name', text: label }), extra ? h('span', { class: 'sc-item-extra', text: extra }) : null);

    const roots = [['Query', index.queryType], ['Mutation', index.mutationType], ['Subscription', index.subscriptionType]].filter(([, t]) => t);
    for (const [label, t] of roots) {
      const fields = (t.fields || []).filter((f) => !q || f.name.toLowerCase().includes(q));
      if (!fields.length) continue;
      const sec = h('div', { class: 'sc-group' }, h('h4', { class: 'sc-group-title' }, label, h('span', { class: 'chip', text: String(fields.length) })));
      const cut = state.expanded['root:' + label] ? fields.length : Math.min(fields.length, LIST_LIMIT);
      for (const f of fields.slice(0, cut)) {
        const active = state.route.type === t.name && state.route.field === f.name;
        sec.appendChild(link(`${typeHref(t.name)}.${encodeURIComponent(f.name)}`, f.name, (f.args || []).length ? `(${f.args.length})` : '', active));
      }
      if (cut < fields.length) sec.appendChild(h('button', { type: 'button', class: 'sc-more', onclick: () => { state.expanded['root:' + label] = true; renderList(); } }, `ще ${fields.length - cut}…`));
      listEl.appendChild(sec);
    }

    const rootNames = new Set(roots.map(([, t]) => t.name));
    for (const g of GROUPS) {
      let types = schema.types.filter((t) => t.kind === g.kind && !t.name.startsWith('__') && !rootNames.has(t.name) && !(g.kind === 'SCALAR' && BUILTIN_SCALARS.has(t.name)));
      if (q) types = types.filter((t) => t.name.toLowerCase().includes(q));
      if (!types.length) continue;
      types.sort((a, b) => a.name.localeCompare(b.name));
      const sec = h('div', { class: 'sc-group' }, h('h4', { class: 'sc-group-title' }, g.title, h('span', { class: 'chip', text: String(types.length) })));
      const cut = state.expanded[g.kind] || q ? types.length : Math.min(types.length, LIST_LIMIT);
      for (const t of types.slice(0, Math.min(cut, q ? 300 : cut))) sec.appendChild(link(typeHref(t.name), t.name, '', state.route.type === t.name && !state.route.field));
      if (cut < types.length) sec.appendChild(h('button', { type: 'button', class: 'sc-more', onclick: () => { state.expanded[g.kind] = true; renderList(); } }, `показати ще ${types.length - cut}…`));
      listEl.appendChild(sec);
    }

    if (q.length >= 2) {
      const hits = fieldIndex().filter((x) => x.key.includes(q)).slice(0, 40);
      if (hits.length) {
        const sec = h('div', { class: 'sc-group' }, h('h4', { class: 'sc-group-title' }, 'Поля', h('span', { class: 'chip', text: hits.length >= 40 ? '40+' : String(hits.length) })));
        for (const x of hits) sec.appendChild(link(`${typeHref(x.type)}.${encodeURIComponent(x.field)}`, `${x.type}.${x.field}`, '', false));
        listEl.appendChild(sec);
      }
    }
    if (!listEl.children.length) listEl.appendChild(h('p', { class: 'dim pad', text: 'Нічого не знайдено' }));
  }

  // ---- details -----------------------------------------------------------------------------

  function description(text) {
    if (!text) return null;
    const d = h('div', { class: 'md desc' });
    d.innerHTML = renderMarkdown(text);
    return d;
  }

  function argsNodes(args) {
    if (!args || !args.length) return h('span', { class: 'dim', text: '—' });
    const items = args.map((a) => h('div', { class: `arg${isRequiredArg(a) ? ' req' : ''}`, title: a.description || null },
      h('span', { class: 'arg-name', text: a.name }), ': ', typeSpan(a.type), a.defaultValue !== null && a.defaultValue !== undefined ? h('span', { class: 'arg-default', text: ` = ${a.defaultValue}` }) : null,
      a.description ? h('div', { class: 'arg-desc dim', text: a.description }) : null));
    if (args.length <= 4) return h('div', { class: 'args' }, items);
    return h('details', { class: 'args' }, h('summary', { text: `${args.length} аргументів` }), items);
  }

  function fieldDirectives(f) {
    if (!f.appliedDirectives || !f.appliedDirectives.length) return null;
    return h('div', { class: 'applied' }, f.appliedDirectives.map((d) => h('span', { class: 'chip chip-dir', title: (d.args || []).map((a) => `${a.name}: ${a.value}`).join(', ') || null, text: '@' + d.name })));
  }

  function rowsTable({ head, rows, build }) {
    const tbody = h('tbody');
    const table = h('table', { class: 'tbl sc-table' }, h('thead', {}, h('tr', {}, head.map((x) => h('th', { text: x })))), tbody);
    let shown = 0;
    const more = h('button', { type: 'button', class: 'btn btn-sm', hidden: true });
    const renderMore = () => {
      const end = Math.min(rows.length, shown + ROW_CHUNK);
      const frag = document.createDocumentFragment();
      for (; shown < end; shown++) frag.appendChild(build(rows[shown], shown));
      tbody.appendChild(frag);
      more.hidden = shown >= rows.length;
      more.textContent = `Показати ще ${Math.min(ROW_CHUNK, rows.length - shown)} з ${rows.length - shown}`;
    };
    more.addEventListener('click', renderMore);
    renderMore();
    return h('div', { class: 'tbl-wrap sc-wrap' }, table, more);
  }

  function renderType(t, focusField) {
    const wrap = h('div', { class: 'sc-type' });
    const isRoot = [state.data.index.queryType, state.data.index.mutationType, state.data.index.subscriptionType].some((r) => r && r.name === t.name);
    wrap.appendChild(h('div', { class: 'sc-type-head' }, h('span', { class: `kind-badge k-${t.kind}`, text: KIND_LABEL[t.kind] || t.kind }), h('h2', { text: t.name }),
      h('span', { class: 'spacer' }),
      button('SDL', { icon: 'copy', cls: 'btn-ghost btn-sm', title: 'Копіювати SDL цього типу', onClick: () => copyText(typeToSdl(t), 'SDL типу скопійовано') })));
    const d = description(t.description);
    if (d) wrap.appendChild(d);
    if (t.specifiedByURL) wrap.appendChild(h('p', { class: 'dim' }, 'Специфікація скаляра: ', h('a', { href: t.specifiedByURL, target: '_blank', rel: 'noopener noreferrer', text: t.specifiedByURL })));
    if (t.interfaces && t.interfaces.length) wrap.appendChild(h('p', { class: 'dim' }, 'implements ', t.interfaces.map((i, k) => [k ? ', ' : '', typeSpan(i)])));
    if (t.possibleTypes && t.possibleTypes.length) wrap.appendChild(h('p', { class: 'dim' }, 'Можливі типи: ', t.possibleTypes.map((i, k) => [k ? ', ' : '', typeSpan(i)])));
    if (t.appliedDirectives && t.appliedDirectives.length) wrap.appendChild(fieldDirectives(t));

    if (t.fields && t.fields.length) {
      wrap.appendChild(h('h3', { class: 'sec-title' }, 'Поля', h('span', { class: 'chip', text: String(t.fields.length) })));
      wrap.appendChild(rowsTable({
        head: ['Поле', 'Тип', 'Аргументи', 'Опис'],
        rows: t.fields,
        build: (f) => {
          const tr = h('tr', { id: `f-${f.name}`, class: focusField === f.name ? 'focus' : '' },
            h('td', { class: 'nm' }, h('code', { class: f.isDeprecated ? 'deprecated' : '', text: f.name }), f.isDeprecated ? h('span', { class: 'chip chip-warn', title: f.deprecationReason || null, text: 'deprecated' }) : null, fieldDirectives(f)),
            h('td', {}, typeSpan(f.type)),
            h('td', {}, argsNodes(f.args)),
            h('td', {}, description(f.description) || '', f.isDeprecated && f.deprecationReason ? h('div', { class: 'dim', text: 'Застаріле: ' + f.deprecationReason }) : null,
              isRoot ? button('Скласти запит', { icon: 'bolt', cls: 'btn-sm', title: 'Згенерувати запит і відкрити в пісочниці', onClick: () => composeQuery(t, f) }) : null));
          return tr;
        },
      }));
    }
    if (t.inputFields && t.inputFields.length) {
      wrap.appendChild(h('h3', { class: 'sec-title' }, 'Поля вводу', h('span', { class: 'chip', text: String(t.inputFields.length) })));
      wrap.appendChild(rowsTable({
        head: ['Поле', 'Тип', 'За замовчуванням', 'Опис'],
        rows: t.inputFields,
        build: (f) => h('tr', { id: `f-${f.name}`, class: focusField === f.name ? 'focus' : '' },
          h('td', { class: 'nm' }, h('code', { text: f.name }), isRequiredArg(f) ? h('span', { class: 'chip chip-accent', text: 'обов\'язкове' }) : null),
          h('td', {}, typeSpan(f.type)),
          h('td', {}, f.defaultValue !== null && f.defaultValue !== undefined ? h('code', { text: f.defaultValue }) : h('span', { class: 'dim', text: '—' })),
          h('td', {}, description(f.description) || '')),
      }));
    }
    if (t.enumValues && t.enumValues.length) {
      wrap.appendChild(h('h3', { class: 'sec-title' }, 'Значення', h('span', { class: 'chip', text: String(t.enumValues.length) })));
      wrap.appendChild(rowsTable({
        head: ['Значення', 'Опис'],
        rows: t.enumValues,
        build: (v) => h('tr', {}, h('td', { class: 'nm' }, h('code', { class: v.isDeprecated ? 'deprecated' : '', text: v.name }), v.isDeprecated ? h('span', { class: 'chip chip-warn', title: v.deprecationReason || null, text: 'deprecated' }) : null),
          h('td', {}, description(v.description) || '', v.isDeprecated && v.deprecationReason ? h('div', { class: 'dim', text: 'Застаріле: ' + v.deprecationReason }) : null)),
      }));
    }
    const sdlDetails = h('details', { class: 'wb-details sc-sdl' }, h('summary', { text: 'SDL цього типу' }));
    sdlDetails.addEventListener('toggle', () => { if (sdlDetails.open && !sdlDetails.querySelector('pre')) sdlDetails.appendChild(h('pre', { class: 'sdl', html: highlightSdl(typeToSdl(t)) })); }, { once: true });
    wrap.appendChild(sdlDetails);
    return wrap;
  }

  function composeQuery(rootType, field) {
    const { index } = state.data;
    const kind = rootType === index.mutationType ? 'mutation' : rootType === index.subscriptionType ? 'subscription' : 'query';
    const { query, variables } = buildStarterQuery(index, kind, field);
    openInSandbox({ query, variables });
  }

  function renderSdl() {
    const wrap = h('div', { class: 'sc-sdl-view' });
    if (state.sdlText === null) state.sdlText = schemaToSdl(state.data.schema);
    const text = state.sdlText;
    const lines = text.split('\n').length;
    wrap.appendChild(h('div', { class: 'json-toolbar' },
      button('Копіювати', { icon: 'copy', cls: 'btn-sm', onClick: () => copyText(text, 'SDL скопійовано') }),
      button('Завантажити .graphql', { icon: 'download', cls: 'btn-sm', onClick: () => download('schema.graphql', text, 'text/plain') }),
      h('span', { class: 'dim', text: `${formatNumberLike(lines)} рядків · ${formatBytes(text.length)}` })));
    const pre = h('pre', { class: 'sdl' });
    const chunk = 1500;
    const all = text.split('\n');
    let shown = 0;
    const more = h('button', { type: 'button', class: 'btn btn-sm', hidden: true });
    const draw = () => {
      const part = all.slice(shown, shown + chunk).join('\n');
      const span = h('span');
      span.innerHTML = (shown ? '\n' : '') + highlightSdl(part);
      pre.appendChild(span);
      shown += chunk;
      more.hidden = shown >= all.length;
      more.textContent = `Показати ще ${Math.min(chunk, all.length - shown)} рядків`;
    };
    more.addEventListener('click', draw);
    draw();
    wrap.append(pre, more);
    return wrap;
  }

  // ---- shell -------------------------------------------------------------------------------

  function renderAll() {
    tabTypes.classList.toggle('active', !state.route.sdl);
    tabSdl.classList.toggle('active', state.route.sdl);
    reloadBtn.disabled = state.loading;
    if (state.loading && !state.data) {
      clear(listEl);
      clear(content).appendChild(h('div', { class: 'res-placeholder' }, h('div', { class: 'spinner' }), h('p', { class: 'ph-title', text: 'Завантажую схему (introspection)…' })));
      status.textContent = '';
      return;
    }
    if (state.error && !state.data) {
      clear(listEl);
      clear(content).appendChild(h('div', { class: 'empty-state' }, icon('alert', 28), h('p', { class: 'ph-title', text: 'Не вдалося завантажити схему' }), h('p', { class: 'dim', text: state.error }),
        button('Спробувати ще', { icon: 'refresh', primary: true, onClick: () => load(true) })));
      status.textContent = '';
      return;
    }
    if (!state.data) return;
    const { schema, bytes } = state.data;
    const typeCount = schema.types.filter((t) => !t.name.startsWith('__')).length;
    status.textContent = `${typeCount} типів · ${formatBytes(bytes || 0)}${state.loading ? ' · оновлюю…' : ''}`;
    renderList();
    renderContent();
  }

  function renderContent() {
    const { index } = state.data;
    clear(content);
    if (state.route.sdl) { content.appendChild(renderSdl()); return; }
    const name = state.route.type || (index.queryType && index.queryType.name);
    const t = name ? index.types.get(name) : null;
    if (!t) {
      content.appendChild(h('div', { class: 'empty-state' }, icon('search', 28), h('p', { text: `Тип «${state.route.type}» не знайдено у схемі.` }), h('a', { href: '#/schema', text: 'До кореня схеми' })));
      return;
    }
    content.appendChild(renderType(t, state.route.field));
    if (state.route.field) {
      const row = content.querySelector(`#f-${CSS.escape(state.route.field)}`);
      if (row) requestAnimationFrame(() => row.scrollIntoView({ block: 'center' }));
    } else content.scrollTop = 0;
  }

  searchInput.addEventListener('input', debounce(() => { state.filter = searchInput.value; if (state.data) renderList(); }, 120));

  return {
    el,
    /** route: '' | '~sdl' | 'Type' | 'Type.field' */
    show(sub) {
      let route = { type: null, field: null, sdl: false };
      if (sub === '~sdl') route.sdl = true;
      else if (sub) {
        const dec = decodeURIComponent(sub);
        const i = dec.indexOf('.');
        if (i > 0) { route.type = dec.slice(0, i); route.field = dec.slice(i + 1); } else route.type = dec;
      }
      state.route = route;
      if (state.data && state.role !== getRole() && !state.loading) { state.data = null; load(false); }
      else if (!state.data && !state.loading) load(false);
      else renderAll();
    },
    reload: () => load(true),
  };
}
