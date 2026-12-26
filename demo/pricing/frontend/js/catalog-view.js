// Catalog view: sidebar with collapsible blocks + search, block/item pages, shared workbench.

import { h, icon, button, toast, clear, debounce } from './dom.js';
import { renderMarkdown } from './markdown.js';
import { Workbench } from './workbench.js';
import { settings } from './storage.js';
import { headersToLines } from './gql.js';
import { pluralUk } from './format.js';

/** Remove common indentation and surrounding blank lines (catalog authors use indented template literals). */
export function dedent(text) {
  const lines = String(text ?? '').replace(/\r\n?/g, '\n').split('\n');
  while (lines.length && !lines[0].trim()) lines.shift();
  while (lines.length && !lines[lines.length - 1].trim()) lines.pop();
  let min = Infinity;
  for (const l of lines) {
    if (!l.trim()) continue;
    min = Math.min(min, /^[ \t]*/.exec(l)[0].length);
  }
  if (!Number.isFinite(min)) return '';
  return lines.map((l) => l.slice(Math.min(min, /^[ \t]*/.exec(l)[0].length))).join('\n');
}

function normalizeCatalog(catalog) {
  const roles = Array.isArray(catalog.roles) && catalog.roles.length ? catalog.roles : [{ id: 'default', title: 'За замовчуванням', description: '' }];
  const seen = new Set();
  const blocks = (Array.isArray(catalog.blocks) ? catalog.blocks : []).map((b, bi) => {
    const items = (Array.isArray(b.items) ? b.items : []).map((it, ii) => ({
      ...it,
      id: String(it.id ?? `item-${ii + 1}`),
      title: it.title || it.id || `Запит ${ii + 1}`,
      features: Array.isArray(it.features) ? it.features : [],
      summary: it.summary || '',
      explanation: it.explanation || '',
      query: dedent(it.query || ''),
      notes: Array.isArray(it.notes) ? it.notes : [],
    }));
    return { ...b, id: String(b.id ?? `block-${bi + 1}`), title: b.title || b.id || `Блок ${bi + 1}`, intro: b.intro || '', items };
  });
  for (const b of blocks) for (const it of b.items) { const k = `${b.id}/${it.id}`; if (seen.has(k)) console.warn('Duplicate catalog id', k); seen.add(k); it.block = b; }
  return { roles, blocks, lead: typeof catalog.lead === 'string' ? catalog.lead : '' };
}

const featureChip = (id) => h('span', { class: 'chip chip-feature', text: id });

export function createCatalogView({ catalog: rawCatalog, ctx }) {
  const catalog = normalizeCatalog(rawCatalog);
  const flat = catalog.blocks.flatMap((b) => b.items);
  const state = { blockId: null, itemId: null, filter: '' };

  // ---- sidebar -----------------------------------------------------------------------------
  const search = h('input', { class: 'search', type: 'search', placeholder: 'Пошук: назва, фіча (AGG-02), текст…', 'aria-label': 'Пошук у каталозі', autocomplete: 'off' });
  const tree = h('nav', { class: 'cat-tree', 'aria-label': 'Каталог запитів' });
  const sidebar = h('aside', { class: 'cat-side' }, h('div', { class: 'cat-search' }, icon('search', 15), search), tree);

  const haystack = new Map();
  for (const it of flat) haystack.set(it, [it.id, it.title, it.summary, it.explanation, it.query, ...it.features, it.block.title].join('\n').toLowerCase());

  const matches = (it, q) => !q || haystack.get(it).includes(q);

  function renderTree() {
    clear(tree);
    const q = state.filter.trim().toLowerCase();
    let any = false;
    const collapsed = settings.get('collapsedBlocks') || {};
    for (const b of catalog.blocks) {
      const items = b.items.filter((it) => matches(it, q));
      if (q && !items.length) continue;
      any = true;
      const isCollapsed = !q && !!collapsed[b.id] && !(state.blockId === b.id && state.itemId);
      const head = h('div', { class: `cat-block-head${state.blockId === b.id && !state.itemId ? ' active' : ''}` },
        h('button', { type: 'button', class: 'cat-toggle', 'aria-expanded': String(!isCollapsed), 'aria-label': `${isCollapsed ? 'Розгорнути' : 'Згорнути'} блок ${b.title}`, onclick: () => {
          const c = { ...(settings.get('collapsedBlocks') || {}) };
          if (c[b.id]) delete c[b.id]; else c[b.id] = true;
          settings.set('collapsedBlocks', c);
          renderTree();
        } }, icon(isCollapsed ? 'right' : 'down', 14)),
        h('a', { class: 'cat-block-link', href: `#/catalog/${encodeURIComponent(b.id)}` }, b.icon ? h('span', { class: 'cat-emoji', text: b.icon }) : null, h('span', { class: 'cat-block-title', text: b.title }), h('span', { class: 'chip', text: String(items.length) })));
      const list = h('ul', { class: 'cat-items', hidden: isCollapsed });
      for (const it of items) {
        const active = state.blockId === b.id && state.itemId === it.id;
        const li = h('li', {}, h('a', { class: `cat-item${active ? ' active' : ''}`, href: `#/catalog/${encodeURIComponent(b.id)}/${encodeURIComponent(it.id)}`, 'aria-current': active ? 'page' : null },
          h('span', { class: 'cat-item-title', text: it.title }),
          it.summary ? h('span', { class: 'cat-item-sum', text: it.summary }) : null,
          it.features.length ? h('span', { class: 'cat-item-chips' }, it.features.slice(0, 4).map(featureChip), it.features.length > 4 ? h('span', { class: 'chip', text: `+${it.features.length - 4}` }) : null) : null));
        list.appendChild(li);
      }
      tree.append(head, list);
    }
    if (!any) tree.appendChild(h('p', { class: 'dim pad', text: 'Нічого не знайдено.' }));
  }
  search.addEventListener('input', debounce(() => { state.filter = search.value; renderTree(); }, 100));

  // ---- main --------------------------------------------------------------------------------
  const main = h('section', { class: 'cat-main' });
  const sideToggle = button('Каталог', { icon: 'menu', cls: 'btn-ghost cat-drawer-btn', title: 'Показати / сховати список запитів', onClick: () => { el.classList.toggle('side-open'); } });
  const el = h('div', { class: 'catalog-view' }, sidebar, main);

  const workbench = new Workbench({
    mode: 'catalog',
    getRole: ctx.getRole,
    onStateChange: () => ctx.onWorkbenchChange(workbench),
    onOpenSandbox: () => ctx.openInSandbox(workbench.getState()),
  });

  function overview() {
    clear(main);
    main.appendChild(h('div', { class: 'cat-page' },
      h('div', { class: 'page-head' }, sideToggle, h('h1', { text: 'Каталог запитів' })),
      h('p', { class: 'lead', text: catalog.lead || 'Готові GraphQL-запити з поясненнями: оберіть запит, прочитайте пояснення, виконайте його і подивіться на результат, згенерований SQL та статистику сканування.' }),
      catalog.blocks.length ? h('div', { class: 'block-cards' }, catalog.blocks.map(blockCard)) : h('div', { class: 'empty-state' }, h('p', { text: 'Каталог порожній.' }))));
  }

  function blockCard(b) {
    const features = [...new Set(b.items.flatMap((i) => i.features))];
    return h('a', { class: 'block-card', href: `#/catalog/${encodeURIComponent(b.id)}` },
      h('div', { class: 'block-card-head' }, b.icon ? h('span', { class: 'cat-emoji big', text: b.icon }) : null, h('h3', { text: b.title })),
      h('div', { class: 'md', html: renderMarkdown(b.intro) }),
      h('div', { class: 'block-card-foot' }, h('span', { class: 'chip', text: `${b.items.length} ${pluralUk(b.items.length, 'запит', 'запити', 'запитів')}` }), features.slice(0, 6).map(featureChip), features.length > 6 ? h('span', { class: 'chip', text: `+${features.length - 6}` }) : null));
  }

  function blockPage(b) {
    clear(main);
    main.appendChild(h('div', { class: 'cat-page' },
      h('div', { class: 'page-head' }, sideToggle, h('div', { class: 'crumbs' }, h('a', { href: '#/catalog', text: 'Каталог' }), ' › ', b.title), ),
      h('h1', {}, b.icon ? h('span', { class: 'cat-emoji big', text: b.icon + ' ' }) : null, b.title),
      h('div', { class: 'md intro', html: renderMarkdown(b.intro) }),
      h('div', { class: 'item-cards' }, b.items.map((it, i) => h('a', { class: 'item-card', href: `#/catalog/${encodeURIComponent(b.id)}/${encodeURIComponent(it.id)}` },
        h('div', { class: 'item-card-n', text: String(i + 1) }),
        h('div', { class: 'item-card-body' }, h('h3', { text: it.title }), it.summary ? h('p', { class: 'dim', text: it.summary }) : null, h('div', { class: 'chips' }, it.features.map(featureChip), it.expectError ? h('span', { class: 'chip chip-warn', text: 'очікується помилка' }) : null)))))));
  }

  function itemPage(b, it) {
    clear(main);
    const idx = flat.indexOf(it);
    const prev = flat[idx - 1];
    const next = flat[idx + 1];
    const navLink = (target, label, dirIcon) => target
      ? h('a', { class: 'btn btn-sm btn-ghost', href: `#/catalog/${encodeURIComponent(target.block.id)}/${encodeURIComponent(target.id)}`, title: target.title }, dirIcon === 'left' ? icon('left', 14) : null, h('span', { class: 'btn-label', text: label }), dirIcon === 'right' ? icon('arrowRight', 14) : null)
      : h('span', { class: 'btn btn-sm btn-ghost disabled', 'aria-disabled': 'true' }, dirIcon === 'left' ? icon('left', 14) : null, h('span', { class: 'btn-label', text: label }), dirIcon === 'right' ? icon('arrowRight', 14) : null);
    const role = it.role ? catalog.roles.find((r) => r.id === it.role) : null;
    const head = h('div', { class: 'item-head' },
      h('div', { class: 'page-head' }, sideToggle, h('div', { class: 'crumbs' }, h('a', { href: '#/catalog', text: 'Каталог' }), ' › ', h('a', { href: `#/catalog/${encodeURIComponent(b.id)}`, text: b.title })), h('span', { class: 'spacer' }),
        h('span', { class: 'item-counter dim', text: `${idx + 1} / ${flat.length}` }), navLink(prev, 'Назад', 'left'), navLink(next, 'Далі', 'right')),
      h('h1', { text: it.title }),
      h('div', { class: 'chips' },
        it.features.map(featureChip),
        role ? h('span', { class: 'chip chip-role', title: role.description || null }, icon('user', 12), ' ', role.title) : null,
        it.expectError ? h('span', { class: 'chip chip-warn', title: 'Цей запит має завершитися помилкою' }, 'Очікувано: помилка', typeof it.expectError === 'string' ? [' ', h('code', { text: it.expectError })] : null) : null));
    const expl = h('div', { class: 'md explanation' });
    expl.innerHTML = renderMarkdown(it.explanation);
    if (it.expectError) expl.appendChild(h('div', { class: 'callout callout-warn' }, icon('alert', 16), h('div', {}, h('strong', { text: 'Очікувано: помилка' }), typeof it.expectError === 'string' ? [' ', h('code', { text: it.expectError })] : null, '. Це не збій, а спрацювання охоронного механізму — подивіться вкладку «Помилки».')));
    const roleNotice = h('div', { class: 'role-notice callout callout-info', hidden: true });
    main.appendChild(h('div', { class: 'cat-page item-page' }, head, it.explanation ? expl : null, roleNotice, workbench.el));

    // switch role when the item asks for one
    if (it.role) {
      const target = catalog.roles.find((r) => r.id === it.role);
      if (target && ctx.getRole() !== target.id) {
        ctx.setRole(target.id);
        roleNotice.hidden = false;
        roleNotice.append(icon('user', 16), h('div', {}, 'Для цього запиту роль перемкнено на ', h('strong', { text: target.title }), target.description ? ` — ${String(target.description).replace(/[.\s]+$/, '')}` : '', '. Змінити її можна у шапці.'));
        toast(`Роль перемкнено на «${target.title}»`, { timeout: 3000 });
      } else if (target) {
        roleNotice.hidden = false;
        roleNotice.append(icon('user', 16), h('div', {}, 'Запит розрахований на роль ', h('strong', { text: target.title }), '. Вона вже активна.'));
      }
    } else {
      // an item without its own role is written for the default one: if an earlier item or the header switched the role, go back to it
      const current = catalog.roles.find((r) => r.id === ctx.getRole());
      const base = catalog.roles[0];
      if (current && base && current.id !== base.id) {
        ctx.setRole(base.id);
        roleNotice.hidden = false;
        roleNotice.append(icon('user', 16), h('div', {}, 'Роль повернуто на ', h('strong', { text: base.title }), `: цей запит розрахований на неї, а роль «${current.title}» обмежує колонки, рядки або ліміти. Щоб спробувати іншу роль, виберіть її угорі й виконайте запит ще раз.`));
        toast(`Роль повернуто на «${base.title}»`, { timeout: 3000 });
      }
    }
    workbench.load({ query: it.query, variables: it.variables, headers: it.headers ? headersToLines(it.headers) : '', original: { query: it.query, variables: it.variables, headers: it.headers ? headersToLines(it.headers) : '' }, chart: it.chart, expectError: it.expectError, notes: it.notes });
    if (settings.get('sql') && !workbench.hasStats()) workbench.setStats(true);
    window.scrollTo({ top: 0 });
  }

  return {
    el,
    workbench,
    catalog,
    firstItemPath() { const it = flat[0]; return it ? `${it.block.id}/${it.id}` : null; },
    /** sub: '' | blockId | blockId/itemId */
    show(sub) {
      const [bid, iid] = (sub || '').split('/').map((x) => (x ? decodeURIComponent(x) : null));
      const b = bid ? catalog.blocks.find((x) => x.id === bid) : null;
      const it = b && iid ? b.items.find((x) => x.id === iid) : null;
      const sameItem = it && state.blockId === b.id && state.itemId === it.id;
      state.blockId = b ? b.id : null;
      state.itemId = it ? it.id : null;
      renderTree();
      el.classList.remove('side-open');
      if (it) {
        if (!sameItem || !main.contains(workbench.el)) itemPage(b, it);
        settings.set('lastItem', `${b.id}/${it.id}`);
      } else if (b) blockPage(b);
      else overview();
      const active = tree.querySelector('.cat-item.active');
      if (active) active.scrollIntoView({ block: 'nearest' });
    },
  };
}
