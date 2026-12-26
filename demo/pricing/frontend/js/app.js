// App shell: header controls (role, SQL toggle, theme, health), hash router, lazy views.

import { h, icon, toast } from './dom.js';
import { settings } from './storage.js';
import { checkHealth, getConfig, schemaStore, getHttpMethod, HTTP_METHODS } from './api.js';
import { createCatalogView } from './catalog-view.js';
import { createSandboxView } from './sandbox-view.js';
import { createSchemaView } from './schema-view.js';

const root = {
  catalog: document.getElementById('view-catalog'),
  sandbox: document.getElementById('view-sandbox'),
  schema: document.getElementById('view-schema'),
  error: document.getElementById('view-error'),
};
const tools = document.getElementById('header-tools');

let catalogData = { roles: [{ id: 'default', title: 'За замовчуванням', description: '' }], blocks: [] };
let catalogError = null;
const views = {};

// ---- theme -------------------------------------------------------------------------------------

const THEME_NEXT = { auto: 'light', light: 'dark', dark: 'auto' };
const THEME_LABEL = { auto: 'Тема: як у системі', light: 'Тема: світла', dark: 'Тема: темна' };

function applyTheme() {
  const t = settings.get('theme');
  if (t === 'light' || t === 'dark') document.documentElement.setAttribute('data-theme', t);
  else document.documentElement.removeAttribute('data-theme');
}

// ---- role --------------------------------------------------------------------------------------

function getRole() {
  const id = settings.get('role');
  if (id && catalogData.roles.some((r) => r.id === id)) return id;
  return catalogData.roles[0].id;
}

function setRole(id) {
  if (!catalogData.roles.some((r) => r.id === id)) return;
  settings.set('role', id);
  roleSelect.value = id;
  updateRoleHint();
  for (const v of Object.values(views)) if (v.workbench) v.workbench._renderHeadersHint();
  schemaStore.load({ 'X-Demo-Role': id }).catch(() => {});
}

// ---- header controls ---------------------------------------------------------------------------

const roleSelect = h('select', { class: 'sel role-select', id: 'role-select', 'aria-label': 'Роль користувача', onchange: () => setRole(roleSelect.value) });
const roleHint = h('span', { class: 'sr-only' });

// HTTP method of GraphQL requests: a segmented control (radio group), persisted like the role
const METHOD_TITLES = {
  POST: 'POST — звичайний метод GraphQL over HTTP (підходить і для запитів, і для мутацій)',
  QUERY: 'QUERY — IETF HTTP QUERY: безпечний ідемпотентний метод із тілом. Мутації через нього сервер відхиляє (405, Allow: POST)',
};
const methodBtns = HTTP_METHODS.map((m) => h('button', {
  type: 'button', class: 'seg-btn', role: 'radio', 'aria-checked': 'false', 'data-method': m, title: METHOD_TITLES[m], text: m,
  onclick: () => settings.set('method', m),
  onkeydown: (e) => {
    if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight' && e.key !== 'ArrowUp' && e.key !== 'ArrowDown') return;
    e.preventDefault();
    const next = HTTP_METHODS[(HTTP_METHODS.indexOf(m) + 1) % HTTP_METHODS.length];
    settings.set('method', next);
    methodBtns[HTTP_METHODS.indexOf(next)].focus();
  },
}));
const methodGroup = h('div', { class: 'method-wrap' },
  h('span', { class: 'method-label', id: 'method-label', text: 'HTTP-метод' }),
  h('div', { class: 'seg', role: 'radiogroup', 'aria-labelledby': 'method-label' }, ...methodBtns));

function renderMethod() {
  const cur = getHttpMethod();
  for (const b of methodBtns) {
    const on = b.dataset.method === cur;
    b.setAttribute('aria-checked', String(on));
    b.classList.toggle('active', on);
    b.tabIndex = on ? 0 : -1;
  }
}
const sqlToggle = h('button', { type: 'button', class: 'switch', role: 'switch', 'aria-checked': 'false', title: 'Додає @athena(statistics: true, explain: true) до запиту: показує згенерований SQL і статистику', onclick: () => toggleSql() },
  h('span', { class: 'switch-track' }, h('span', { class: 'switch-thumb' })), h('span', { class: 'switch-label', text: 'SQL і статистика' }));
const themeBtn = h('button', { type: 'button', class: 'btn btn-ghost btn-icon', id: 'theme-btn', onclick: () => { settings.set('theme', THEME_NEXT[settings.get('theme')] || 'auto'); } });
const healthDot = h('span', { class: 'health unknown', role: 'status', title: 'Перевірка API…', 'aria-label': 'Стан API' }, h('span', { class: 'health-dot' }), h('span', { class: 'health-text', text: 'API' }));

function renderRoleSelect() {
  roleSelect.textContent = '';
  for (const r of catalogData.roles) roleSelect.appendChild(h('option', { value: r.id, text: r.title }));
  roleSelect.value = getRole();
  updateRoleHint();
}

function updateRoleHint() {
  const r = catalogData.roles.find((x) => x.id === getRole());
  roleSelect.title = r ? `${r.title}${r.description ? ' — ' + r.description : ''}\nНадсилається як заголовок X-Demo-Role: ${r.id}` : '';
}

function renderThemeBtn() {
  const t = settings.get('theme');
  themeBtn.textContent = '';
  themeBtn.appendChild(icon(t === 'dark' ? 'moon' : t === 'light' ? 'sun' : 'auto', 17));
  themeBtn.title = THEME_LABEL[t] + ' (натисніть, щоб змінити)';
  themeBtn.setAttribute('aria-label', THEME_LABEL[t]);
}

tools.append(
  h('label', { class: 'role-wrap', for: 'role-select' }, icon('user', 15), roleSelect),
  methodGroup,
  sqlToggle,
  themeBtn,
  healthDot,
);

settings.subscribe((key) => {
  if (key === 'theme') { applyTheme(); renderThemeBtn(); }
  if (key === 'method') renderMethod();
});
renderMethod();

// ---- SQL toggle --------------------------------------------------------------------------------

function activeWorkbench() {
  const sec = currentRoute.section;
  if (sec === 'catalog' && views.catalog) return views.catalog.workbench;
  if (sec === 'sandbox' && views.sandbox) return views.sandbox.workbench;
  return null;
}

function syncSqlToggle() {
  const wb = activeWorkbench();
  const on = wb ? wb.hasStats() : !!settings.get('sql');
  sqlToggle.setAttribute('aria-checked', String(on));
  sqlToggle.classList.toggle('on', on);
}

function toggleSql() {
  const wb = activeWorkbench();
  const next = !(wb ? wb.hasStats() : settings.get('sql'));
  settings.set('sql', next);
  for (const v of Object.values(views)) if (v.workbench) v.workbench.setStats(next);
  syncSqlToggle();
  if (wb && !wb.queryEditor.getValue().trim()) toast('Редактор порожній — директива з\'явиться разом із запитом', { timeout: 2200 });
}

// ---- health ------------------------------------------------------------------------------------

let healthBusy = false;
async function pollHealth() {
  if (healthBusy) return;
  healthBusy = true;
  const ok = await checkHealth();
  healthBusy = false;
  healthDot.className = `health ${ok ? 'ok' : 'bad'}`;
  healthDot.title = ok ? `API доступний (${getConfig().healthUrl})` : `API недоступний (${getConfig().healthUrl})`;
  healthDot.querySelector('.health-text').textContent = ok ? 'API' : 'API ✕';
}

// ---- routing -----------------------------------------------------------------------------------

let currentRoute = { section: 'catalog', rest: '', params: new URLSearchParams() };

function parseHash() {
  const raw = location.hash.replace(/^#/, '');
  const [path, query] = raw.split('?');
  const parts = path.split('/').filter(Boolean);
  return { section: parts[0] || '', rest: parts.slice(1).join('/'), params: new URLSearchParams(query || '') };
}

function ensureView(name) {
  if (views[name]) return views[name];
  const ctx = {
    getRole,
    setRole,
    onWorkbenchChange: () => syncSqlToggle(),
    openInSandbox: (st) => openInSandbox(st),
  };
  if (name === 'catalog') {
    views.catalog = createCatalogView({ catalog: catalogData, ctx });
    root.catalog.appendChild(views.catalog.el);
  } else if (name === 'sandbox') {
    views.sandbox = createSandboxView({ ctx });
    root.sandbox.appendChild(views.sandbox.el);
  } else if (name === 'schema') {
    views.schema = createSchemaView({ getRole, openInSandbox: (st) => openInSandbox(st) });
    root.schema.appendChild(views.schema.el);
  }
  return views[name];
}

function openInSandbox(state) {
  const sb = ensureView('sandbox');
  sb.open({ query: state.query, variables: state.variables, headers: state.headers });
  if (location.hash.startsWith('#/sandbox')) route(); else location.hash = '#/sandbox';
}

function route() {
  let r = parseHash();
  if (!r.section) {
    const last = settings.get('lastItem');
    const target = last || '';
    history.replaceState(null, '', `${location.pathname}${location.search}#/catalog${target ? '/' + target : ''}`);
    r = parseHash();
  }
  const known = ['catalog', 'sandbox', 'schema'];
  const section = known.includes(r.section) ? r.section : 'catalog';
  currentRoute = { ...r, section };
  for (const k of known) root[k].hidden = k !== section;
  root.error.hidden = true;
  for (const a of document.querySelectorAll('.main-nav a')) {
    const on = a.dataset.nav === section;
    a.classList.toggle('active', on);
    if (on) a.setAttribute('aria-current', 'page'); else a.removeAttribute('aria-current');
  }
  try {
    const view = ensureView(section);
    if (section === 'catalog') {
      // a bare #/catalog keeps showing the overview; a stale last item is validated by the view itself
      view.show(r.rest);
    } else if (section === 'sandbox') view.show(r.params);
    else view.show(r.rest);
  } catch (e) {
    console.error(e);
    showFatal(e);
  }
  syncSqlToggle();
  document.title = `${({ catalog: 'Каталог запитів', sandbox: 'Пісочниця', schema: 'Схема' })[section]} · HotChocolate.Data.Athena — демо`;
}

function showFatal(e) {
  for (const k of ['catalog', 'sandbox', 'schema']) root[k].hidden = true;
  root.error.hidden = false;
  root.error.textContent = '';
  root.error.appendChild(h('div', { class: 'empty-state' }, icon('alert', 28), h('p', { class: 'ph-title', text: 'Не вдалося відобразити розділ' }), h('p', { class: 'dim', text: String(e && e.message ? e.message : e) })));
}

// ---- boot --------------------------------------------------------------------------------------

async function boot() {
  applyTheme();
  renderThemeBtn();
  try {
    const mod = await import('../queries/catalog.js');
    catalogData = { roles: mod.roles, blocks: mod.blocks, lead: mod.lead };
  } catch (e) {
    console.error('catalog failed to load', e);
    catalogError = e;
    toast('Каталог запитів не завантажився: ' + (e && e.message ? e.message : e), { kind: 'warn', timeout: 8000 });
    catalogData = { roles: [{ id: 'analyst', title: 'Аналітик', description: '' }], blocks: [] };
  }
  if (!Array.isArray(catalogData.roles) || !catalogData.roles.length) catalogData.roles = [{ id: 'default', title: 'За замовчуванням', description: '' }];
  renderRoleSelect();
  if (getConfig().healthUrl) {
    pollHealth();
    setInterval(pollHealth, 15000);
    window.addEventListener('focus', pollHealth);
    document.addEventListener('visibilitychange', () => { if (!document.hidden) pollHealth(); });
  } else healthDot.hidden = true;
  window.addEventListener('hashchange', route);
  route();
  // warm the schema for autocomplete (silent on failure)
  setTimeout(() => schemaStore.load({ 'X-Demo-Role': getRole() }).catch(() => {}), 400);
}

window.addEventListener('error', (e) => { if (e && e.message && !/ResizeObserver loop/.test(e.message)) toast('Внутрішня помилка інтерфейсу: ' + e.message, { kind: 'warn', timeout: 6000 }); });

boot();
