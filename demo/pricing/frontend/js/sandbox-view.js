// Sandbox: free-form workbench with persisted text, history of the last 30 runs and share links.

import { h, icon, button, toast, copyText, clear, debounce } from './dom.js';
import { Workbench } from './workbench.js';
import { store, settings } from './storage.js';
import { toBase64Url, fromBase64Url } from './format.js';

const HISTORY_KEY = 'sandbox:history';
const STATE_KEY = 'sandbox:state';
const MAX_HISTORY = 30;

export const STARTER_QUERY = `# Пісочниця: пишіть будь-який GraphQL-запит.
# Ctrl+Пробіл — підказки зі схеми, Ctrl+Enter — виконати.
# На вкладці «Схема» біля кожного кореневого поля є кнопка «Скласти запит».
query Sandbox {
  __typename
}
`;

function firstLineOf(query) {
  const m = /(?:query|mutation|subscription)\s+([A-Za-z_]\w*)/.exec(query);
  const fields = [];
  const re = /\{\s*([A-Za-z_]\w*)/;
  const f = re.exec(query);
  if (f) fields.push(f[1]);
  return { name: m ? m[1] : null, field: fields[0] || null };
}

export function createSandboxView({ ctx }) {
  let history = store.get(HISTORY_KEY, []);
  if (!Array.isArray(history)) history = [];

  const saved = store.get(STATE_KEY, null);
  const historyPanel = h('div', { class: 'history-panel', hidden: true });

  const wb = new Workbench({
    mode: 'sandbox',
    getRole: ctx.getRole,
    onStateChange: () => { persist(); ctx.onWorkbenchChange(wb); },
    onExecuted: (entry) => pushHistory(entry),
    extraActions: [],
  });
  const historyBtn = button('Історія', { icon: 'history', cls: 'btn-ghost', title: 'Останні виконані запити', onClick: () => { historyPanel.hidden = !historyPanel.hidden; if (!historyPanel.hidden) renderHistory(); } });
  const shareBtn = button('Поділитися', { icon: 'share', cls: 'btn-ghost', title: 'Скопіювати посилання із запитом і змінними', onClick: () => share() });
  const clearBtn = button('Очистити', { icon: 'trash', cls: 'btn-ghost', title: 'Очистити редактор', onClick: () => { wb.load({ query: STARTER_QUERY, variables: '', headers: '' }); applyStatsPref(); toast('Редактор очищено', { timeout: 1500 }); } });
  wb.toolbar.querySelector('.wb-actions-more').insertBefore(historyBtn, wb.layoutBtn);
  wb.toolbar.querySelector('.wb-actions-more').insertBefore(shareBtn, wb.layoutBtn);
  wb.toolbar.querySelector('.wb-actions-more').insertBefore(clearBtn, wb.layoutBtn);

  const el = h('div', { class: 'sandbox-view' },
    h('div', { class: 'page-head' }, h('h1', { text: 'Пісочниця' }), h('span', { class: 'spacer' }), h('span', { class: 'dim', text: 'Власні запити до того самого GraphQL-ендпоінта' })),
    historyPanel, wb.el);

  function applyStatsPref() {
    if (settings.get('sql') && !wb.hasStats()) wb.setStats(true);
  }

  const persist = debounce(() => { store.set(STATE_KEY, wb.getState()); }, 300);

  function pushHistory(entry) {
    const last = history[0];
    if (last && last.query === entry.query && last.variables === entry.variables && last.headers === entry.headers) {
      history[0] = { ...last, ...entry, id: last.id };
    } else {
      history.unshift({ id: Math.random().toString(36).slice(2, 10), ...entry });
      history = history.slice(0, MAX_HISTORY);
    }
    store.set(HISTORY_KEY, history);
    if (!historyPanel.hidden) renderHistory();
    historyBtn.querySelector('.btn-label').textContent = `Історія (${history.length})`;
  }

  function renderHistory() {
    clear(historyPanel);
    historyPanel.appendChild(h('div', { class: 'history-head' }, h('strong', { text: `Історія (${history.length}/${MAX_HISTORY})` }), h('span', { class: 'spacer' }),
      history.length ? button('Очистити історію', { icon: 'trash', cls: 'btn-sm btn-ghost', onClick: () => { history = []; store.set(HISTORY_KEY, history); renderHistory(); historyBtn.querySelector('.btn-label').textContent = 'Історія'; } }) : null,
      button('', { icon: 'close', cls: 'btn-sm btn-ghost btn-icon', title: 'Закрити', onClick: () => { historyPanel.hidden = true; } })));
    if (!history.length) { historyPanel.appendChild(h('p', { class: 'dim pad', text: 'Поки порожньо. Виконані запити з\'являться тут.' })); return; }
    const list = h('ul', { class: 'history-list' });
    for (const e of history) {
      const info = firstLineOf(e.query);
      const when = new Date(e.ts);
      const li = h('li', { class: 'history-item' },
        h('button', { type: 'button', class: 'history-open', title: 'Відновити цей запит', onclick: () => { wb.load({ query: e.query, variables: e.variables, headers: e.headers }); historyPanel.hidden = true; } },
          h('span', { class: `dot ${e.ok ? 'ok' : 'bad'}`, title: e.ok ? 'без помилок' : 'з помилками' }),
          h('span', { class: 'history-title', text: info.name || info.field || 'запит' }),
          h('span', { class: 'history-time dim', text: `${when.toLocaleDateString('uk-UA')} ${when.toLocaleTimeString('uk-UA', { hour: '2-digit', minute: '2-digit' })} · ${Math.round(e.ms)} мс` }),
          h('code', { class: 'history-preview', text: e.query.replace(/\s+/g, ' ').slice(0, 140) })),
        h('button', { type: 'button', class: 'btn btn-sm btn-ghost btn-icon', title: 'Видалити з історії', 'aria-label': 'Видалити', onclick: () => { history = history.filter((x) => x.id !== e.id); store.set(HISTORY_KEY, history); renderHistory(); } }, icon('trash', 14)));
      list.appendChild(li);
    }
    historyPanel.appendChild(list);
  }

  function share() {
    const st = wb.getState();
    const payload = { q: st.query };
    if (st.variables.trim()) payload.v = st.variables;
    if (st.headers.trim()) payload.h = st.headers;
    const b64 = toBase64Url(JSON.stringify(payload));
    const url = `${location.origin}${location.pathname}#/sandbox?s=${b64}`;
    copyText(url, 'Посилання скопійовано');
    if (url.length > 8000) toast('Посилання дуже довге — деякі месенджери можуть його обрізати.', { kind: 'warn', timeout: 5000 });
  }

  function restoreFromShare(b64) {
    try {
      const p = JSON.parse(fromBase64Url(b64));
      if (!p || typeof p.q !== 'string') throw new Error('bad payload');
      wb.load({ query: p.q, variables: p.v || '', headers: p.h || '' });
      toast('Запит відновлено з посилання', { timeout: 2000 });
      return true;
    } catch {
      toast('Не вдалося прочитати запит із посилання', { kind: 'warn' });
      return false;
    }
  }

  // initial content
  wb.load({ query: saved && typeof saved.query === 'string' ? saved.query : STARTER_QUERY, variables: saved ? saved.variables : '', headers: saved ? saved.headers : '' });
  if (history.length) historyBtn.querySelector('.btn-label').textContent = `Історія (${history.length})`;

  return {
    el,
    workbench: wb,
    /** params: URLSearchParams-like of the hash query string */
    show(params) {
      const s = params && params.get ? params.get('s') : null;
      if (s) {
        restoreFromShare(s);
        // drop the payload from the URL so reloads do not overwrite later edits
        history_replace();
      } else applyStatsPref();
    },
    /** Replace the content with a query that came from elsewhere (catalog, schema). */
    open({ query, variables, headers }) {
      wb.load({ query, variables, headers: typeof headers === 'string' ? headers : '' });
      applyStatsPref();
      persist();
    },
  };

  function history_replace() {
    try { window.history.replaceState(null, '', `${location.pathname}${location.search}#/sandbox`); } catch { /* ignore */ }
  }
}
