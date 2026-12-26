// Results panel: status line, tabs (table / chart / JSON / SQL & statistics / errors), running and error states.

import { h, icon, button, copyText, clear } from './dom.js';
import { renderTables } from './tableview.js';
import { renderChartPanel } from './chartview.js';
import { jsonTree, jsonText, expandAll, collapseAll, genericTree } from './jsontree.js';
import { renderSqlStats } from './sqlstats.js';
import { buildTables } from './tablemodel.js';
import { formatBytes, formatMs, formatNumberLike, pluralUk, truncate } from './format.js';
import { BIG_RESPONSE_BYTES } from './api.js';

const TABS = [
  { id: 'table', label: 'Таблиця', icon: 'table' },
  { id: 'chart', label: 'Графік', icon: 'chart' },
  { id: 'json', label: 'JSON', icon: 'braces' },
  { id: 'sql', label: 'SQL і статистика', icon: 'db' },
  { id: 'errors', label: 'Помилки', icon: 'alert' },
];

/** Short Ukrainian explanations for well-known guard-rail codes (shown under the code badge). */
const CODE_HINTS = {
  ATHENA_SCAN_BUDGET_EXCEEDED: 'Охоронний механізм: оцінка обсягу сканування перевищує дозволений бюджет — запит не було відправлено в Athena.',
  ATHENA_PARTITION_FILTER_REQUIRED: 'Охоронний механізм: таблиця вимагає фільтра за партицією (щоб не сканувати все).',
  ATHENA_QUOTA_EXCEEDED: 'Охоронний механізм: вичерпано квоту на сканування або кількість запитів.',
  ATHENA_QUERY_TIMEOUT: 'Запит не вклався у відведений час.',
  ATHENA_INVALID_SQL: 'Згенерований або заданий SQL не пройшов перевірку.',
  AUTH_NOT_AUTHORIZED: 'Поточна роль не має права на цю операцію або поле.',
  AUTH_NOT_AUTHENTICATED: 'Потрібна автентифікація.',
};

const TRANSPORT_HINTS = {
  network: 'Перевірте, що бекенд запущено і доступний за адресою з config.js (індикатор у шапці має бути зеленим).',
  http: 'Сервер або проксі повернув помилку HTTP без тіла GraphQL. Часто це означає, що API ще стартує або недоступний за проксі.',
  parse: 'Сервер повернув відповідь, що не схожа на GraphQL JSON.',
  timeout: 'Запит виконувався занадто довго. Збільште requestTimeoutMs у config.js або спростіть запит.',
  aborted: 'Ви скасували виконання запиту.',
  method: 'Браузер не отримав відповіді на запит із нестандартним методом HTTP: проксі, шлюз або сервер міг обірвати з\'єднання або не пропустити QUERY. Запит не повторювався. Перемкніть «HTTP-метод» у шапці на POST. Якщо ж сам бекенд недоступний, помилку дасть і POST (індикатор API у шапці).',
};

export class ResultsPanel {
  /**
   * @param {object} o
   * @param {() => object} [o.getContext] returns { chartHint, expectError, enableStats, loadMore }
   */
  constructor(o = {}) {
    this.getContext = o.getContext || (() => ({}));
    this.activeTab = 'table';
    this.rendered = new Set();
    this.disposers = [];
    this.view = null;
    this.timer = null;

    this.status = h('div', { class: 'res-status', hidden: true });
    this.tabsEl = h('div', { class: 'res-tabs', role: 'tablist', hidden: true });
    this.tabButtons = {};
    this.panels = {};
    this.badgeEls = {};
    for (const t of TABS) {
      const badge = h('span', { class: 'tab-badge', hidden: true });
      const btn = h('button', { type: 'button', class: 'res-tab', role: 'tab', id: `rt-${t.id}-${Math.random().toString(36).slice(2, 7)}`, 'aria-selected': 'false', onclick: () => this.selectTab(t.id) }, icon(t.icon, 15), h('span', { text: t.label }), badge);
      this.tabButtons[t.id] = btn;
      this.badgeEls[t.id] = badge;
      this.tabsEl.appendChild(btn);
      this.panels[t.id] = h('div', { class: 'res-panel', role: 'tabpanel', hidden: true });
    }
    this.tabsEl.addEventListener('keydown', (e) => {
      if (e.key !== 'ArrowRight' && e.key !== 'ArrowLeft') return;
      const ids = TABS.map((t) => t.id);
      const i = ids.indexOf(this.activeTab);
      const next = ids[(i + (e.key === 'ArrowRight' ? 1 : ids.length - 1)) % ids.length];
      this.selectTab(next);
      this.tabButtons[next].focus();
    });
    this.body = h('div', { class: 'res-body' });
    this.placeholder = h('div', { class: 'res-placeholder' });
    this.el = h('div', { class: 'results' }, this.status, this.tabsEl, this.body);
    this.body.append(this.placeholder, ...Object.values(this.panels));
    this.showIdle();
  }

  // ---- states ------------------------------------------------------------------------------

  _stopTimer() { if (this.timer) { clearInterval(this.timer); this.timer = null; } }
  _disposeViews() { for (const d of this.disposers.splice(0)) { try { d(); } catch { /* ignore */ } } }

  showIdle() {
    this._stopTimer();
    this._disposeViews();
    this.view = null;
    this.status.hidden = true;
    this.tabsEl.hidden = true;
    for (const p of Object.values(this.panels)) p.hidden = true;
    this.placeholder.hidden = false;
    clear(this.placeholder).append(
      icon('play', 28),
      h('p', { class: 'ph-title', text: 'Результат з\'явиться тут' }),
      h('p', { class: 'dim', html: 'Натисніть <kbd>Виконати</kbd> або <kbd>Ctrl</kbd>+<kbd>Enter</kbd> у редакторі.' }),
    );
  }

  showRunning({ onCancel }) {
    this._stopTimer();
    this.status.hidden = true;
    this.tabsEl.hidden = true;
    for (const p of Object.values(this.panels)) p.hidden = true;
    this.placeholder.hidden = false;
    const started = performance.now();
    const elapsed = h('span', { class: 'run-elapsed', text: '0.0 с' });
    clear(this.placeholder).append(
      h('div', { class: 'spinner', role: 'progressbar', 'aria-label': 'Виконується' }),
      h('p', { class: 'ph-title' }, 'Виконується… ', elapsed),
      h('p', { class: 'dim', text: 'Запити до Athena можуть тривати десятки секунд. Результат кешується, повторний виклик швидший.' }),
      button('Скасувати', { icon: 'stop', cls: 'btn-danger', onClick: onCancel }),
    );
    this.timer = setInterval(() => { elapsed.textContent = ((performance.now() - started) / 1000).toFixed(1) + ' с'; }, 100);
  }

  /** Show the result of `execute()`. */
  showResult(res, ctx = {}) {
    this._stopTimer();
    this._disposeViews();
    this.rendered.clear();
    this.placeholder.hidden = true;
    this.status.hidden = false;
    this.tabsEl.hidden = false;
    const json = res.json && typeof res.json === 'object' ? res.json : null;
    const errors = json && Array.isArray(json.errors) ? json.errors : [];
    const data = json ? json.data : null;
    let tables = [];
    try { tables = buildTables(data); } catch (e) { console.warn('buildTables failed', e); }
    this.view = { res, json, errors, data, tables, ctx, big: res.bytes > BIG_RESPONSE_BYTES };

    this._renderStatus();
    // badges
    const setBadge = (id, text, kind) => { const b = this.badgeEls[id]; b.hidden = !text; b.textContent = text || ''; b.className = 'tab-badge' + (kind ? ' ' + kind : ''); };
    const hasAthena = !!(json && json.extensions && json.extensions.athena);
    const errCount = errors.length + (res.error ? 1 : 0);
    setBadge('errors', errCount ? String(errCount) : '', 'bad');
    setBadge('sql', hasAthena ? '●' : '', 'ok');
    const listTables = tables.filter((t) => t.kind === 'list');
    setBadge('table', listTables.length ? String(listTables.reduce((a, t) => a + t.total, 0)) : '', '');
    this.tabButtons.errors.classList.toggle('has-errors', errCount > 0);

    const noData = !data || (typeof data === 'object' && Object.values(data).every((v) => v === null));
    let tab = this.activeTab;
    if (res.error || (errors.length && noData)) tab = 'errors';
    else if (tab === 'errors' && !errCount) tab = 'table';
    this.selectTab(tab, true);
  }

  _renderStatus() {
    const { res, json, tables, big } = this.view;
    const chips = [];
    if (res.method) chips.push(h('span', { class: `chip chip-method${res.method !== 'POST' ? ' chip-accent' : ''}`, title: 'Метод HTTP, яким надіслано запит (перемикач «HTTP-метод» у шапці)', text: res.method }));
    if (res.status) {
      const ok = res.status >= 200 && res.status < 300;
      chips.push(h('span', { class: `chip ${ok ? 'chip-ok' : 'chip-bad'}`, title: 'Код відповіді HTTP', text: `HTTP ${res.status}${res.statusText ? ' ' + res.statusText : ''}` }));
    } else chips.push(h('span', { class: 'chip chip-bad', text: 'без відповіді' }));
    chips.push(h('span', { class: 'chip', title: 'Час від відправлення запиту до отримання відповіді (на клієнті)', text: formatMs(res.elapsedMs) }));
    if (res.bytes) chips.push(h('span', { class: `chip${big ? ' chip-warn' : ''}`, title: 'Розмір тіла відповіді', text: formatBytes(res.bytes) }));
    const lists = tables.filter((t) => t.kind === 'list');
    if (lists.length) {
      const rows = lists.reduce((a, t) => a + t.total, 0);
      chips.push(h('span', { class: 'chip', text: `${formatNumberLike(rows)} ${pluralUk(rows, 'рядок', 'рядки', 'рядків')}` }));
    }
    const athena = json && json.extensions && json.extensions.athena;
    if (athena && typeof athena === 'object') {
      if (athena.queries !== undefined) chips.push(h('span', { class: 'chip chip-info', title: 'Кількість SQL-запитів до рушія', text: `${athena.queries} SQL` }));
      if (athena.dataScannedInBytes !== undefined) chips.push(h('span', { class: 'chip chip-info', title: 'Проскановано даних', text: formatBytes(athena.dataScannedInBytes) }));
    }
    const cost = json && json.extensions && json.extensions.operationCost;
    if (cost && typeof cost === 'object') chips.push(h('span', { class: 'chip chip-info', title: 'Статична вартість запиту за аналізом Hot Chocolate (extensions.operationCost): fieldCost — вартість виконання, typeCost — вага даних', text: `вартість ${formatNumberLike(cost.fieldCost)} / ${formatNumberLike(cost.typeCost)}` }));
    // pagination chips from the first connection-like table
    for (const t of lists) {
      if (!t.meta) continue;
      if (t.meta.totalCount !== undefined && t.meta.totalCount !== null) chips.push(h('span', { class: 'chip chip-meta', title: `${t.name}.totalCount` }, h('span', { class: 'chip-k', text: 'totalCount' }), ' ', formatNumberLike(t.meta.totalCount)));
      const pi = t.meta.pageInfo;
      if (pi && pi.hasNextPage !== undefined) chips.push(h('span', { class: `chip chip-meta${pi.hasNextPage ? ' chip-accent' : ''}`, title: `${t.name}.pageInfo.hasNextPage` }, h('span', { class: 'chip-k', text: 'hasNextPage' }), ' ', String(pi.hasNextPage)));
      break;
    }
    clear(this.status).append(...chips);
    if (big) this.status.appendChild(h('span', { class: 'chip chip-warn', text: 'велика відповідь: показ обмежено' }));
  }

  selectTab(id, force = false) {
    if (!this.view) return;
    if (!force && id === this.activeTab && this.rendered.has(id)) return;
    this.activeTab = id;
    for (const t of TABS) {
      const on = t.id === id;
      this.tabButtons[t.id].setAttribute('aria-selected', String(on));
      this.tabButtons[t.id].classList.toggle('active', on);
      this.tabButtons[t.id].tabIndex = on ? 0 : -1;
      this.panels[t.id].hidden = !on;
    }
    if (!this.rendered.has(id)) {
      this.rendered.add(id);
      try {
        this._renderPanel(id);
      } catch (e) {
        console.warn('render panel failed', id, e);
        clear(this.panels[id]).appendChild(h('div', { class: 'callout callout-warn' }, icon('alert', 16), h('div', {}, h('strong', { text: 'Не вдалося відобразити вкладку. ' }), String(e && e.message ? e.message : e))));
      }
    }
  }

  _renderPanel(id) {
    const panel = this.panels[id];
    const { res, json, errors, data, tables, ctx, big } = this.view;
    clear(panel);
    switch (id) {
      case 'table': {
        if (big) panel.appendChild(h('div', { class: 'callout callout-warn' }, icon('alert', 16), h('div', { text: `Відповідь велика (${formatBytes(res.bytes)}). Таблиці показують лише частину рядків; повні дані — у вкладці JSON (текст обрізано).` })));
        if (res.error && !json) { panel.appendChild(h('div', { class: 'empty-state' }, icon('alert', 28), h('p', { text: res.error.message }), h('p', { class: 'dim', text: 'Деталі — у вкладці «Помилки».' }))); break; }
        if (errors.length && data) panel.appendChild(h('div', { class: 'callout callout-warn' }, icon('alert', 16), h('div', { text: 'Відповідь містить помилки — дані можуть бути частковими. Дивіться вкладку «Помилки».' })));
        const costOnly = json && json.extensions && json.extensions.operationCost && !errors.length && (data === null || data === undefined);
        if (costOnly) {
          const c = json.extensions.operationCost;
          panel.appendChild(h('div', { class: 'callout callout-info' }, icon('info', 16), h('div', {}, h('strong', { text: 'Запит не виконувався. ' }),
            `Сервер повернув лише розрахункову вартість: fieldCost ${formatNumberLike(c.fieldCost)} (вартість виконання), typeCost ${formatNumberLike(c.typeCost)} (вага даних). Дані не читалися, до Athena нічого не йшло. Повну відповідь видно у вкладці «JSON».`)));
        } else {
          const host = h('div', { class: 'tables' });
          panel.appendChild(host);
          renderTables(host, data, { tables, loadMore: ctx.loadMore });
        }
        if (ctx.notes && ctx.notes.length) panel.appendChild(h('div', { class: 'notes-box' }, h('h4', { text: 'На що звернути увагу' }), h('ul', {}, ctx.notes.map((n) => h('li', { text: n })))));
        break;
      }
      case 'chart': {
        const dispose = renderChartPanel(panel, tables, ctx.chartHint || {});
        this.disposers.push(dispose);
        if (ctx.chartHint && ctx.chartHint.type === 'none') panel.prepend(h('div', { class: 'callout' }, icon('info', 16), h('div', { text: 'Для цього запиту графік не рекомендований (автор запиту так позначив), але ви можете побудувати його вручну.' })));
        break;
      }
      case 'json': this._renderJson(panel); break;
      case 'sql': renderSqlStats(panel, json, { enableStats: ctx.enableStats }); break;
      case 'errors': this._renderErrors(panel); break;
      default: break;
    }
  }

  _renderJson(panel) {
    const { res, json, big } = this.view;
    const value = json !== null && json !== undefined ? json : null;
    if (value === null) {
      panel.appendChild(h('div', { class: 'callout callout-warn' }, icon('alert', 16), h('div', { text: 'Відповідь не є JSON. Сире тіло:' })));
      panel.appendChild(h('pre', { class: 'json-text', text: truncate(res.text || '(порожньо)', 20000) }));
      return;
    }
    let mode = 'tree';
    const holder = h('div', { class: 'json-holder' });
    const modeBtn = h('button', { type: 'button', class: 'btn btn-sm', onclick: () => { mode = mode === 'tree' ? 'text' : 'tree'; modeBtn.querySelector('.btn-label').textContent = mode === 'tree' ? 'Текст' : 'Дерево'; draw(); } }, icon('braces', 14), h('span', { class: 'btn-label', text: 'Текст' }));
    let treeEl = null;
    const expandBtn = button('Розгорнути', { icon: 'down', cls: 'btn-sm btn-ghost', onClick: () => treeEl && expandAll(treeEl, 3) });
    const collapseBtn = button('Згорнути', { icon: 'right', cls: 'btn-sm btn-ghost', onClick: () => { if (treeEl) { collapseAll(treeEl); } } });
    const copyBtn = button('Копіювати', { icon: 'copy', cls: 'btn-sm btn-ghost', onClick: () => copyText(res.text && big ? res.text : JSON.stringify(value, null, 2), 'JSON скопійовано') });
    const noteEl = h('span', { class: 'dim' });
    const draw = () => {
      clear(holder);
      noteEl.textContent = '';
      expandBtn.hidden = collapseBtn.hidden = mode !== 'tree';
      if (mode === 'tree') {
        treeEl = jsonTree(value, { expandDepth: big ? 1 : 3, pageSize: 100 });
        holder.appendChild(treeEl);
      } else {
        treeEl = null;
        const t = jsonText(value, { maxChars: big ? 200000 : 600000 });
        holder.appendChild(t.el);
        if (t.truncated) noteEl.textContent = `показано перші ${formatNumberLike(t.el.textContent.length)} з ${formatNumberLike(t.total)} символів`;
      }
    };
    panel.append(h('div', { class: 'json-toolbar' }, modeBtn, expandBtn, collapseBtn, copyBtn, noteEl), holder);
    draw();
  }

  _renderErrors(panel) {
    const { res, errors, ctx } = this.view;
    const codes = errors.map((e) => e && e.extensions && e.extensions.code).filter(Boolean);
    // expectError: a string is the code that must come back, `true` means "any error from the server"
    const anyError = ctx.expectError === true;
    if (ctx.expectError) {
      const matched = anyError ? errors.length > 0 : codes.includes(ctx.expectError);
      const codeEl = anyError ? null : h('code', { text: ctx.expectError });
      panel.appendChild(h('div', { class: `callout ${matched ? 'callout-ok' : 'callout-warn'}` }, icon(matched ? 'check' : 'alert', 16),
        h('div', {}, matched
          ? [h('strong', { text: 'Очікувана помилка. ' }), anyError ? 'Так і задумано: сервер відхилив цей запит.' : ['Так і задумано: охоронний механізм повернув ', codeEl, '.']]
          : [h('strong', { text: 'Очікувалась помилка' }), anyError ? '' : [' ', codeEl], res.error ? ', але запит не дійшов до сервера.' : errors.length ? `, але прийшли інші коди: ${codes.join(', ') || '—'}.` : ', але запит виконався без помилок (змінились дані, роль чи налаштування?).'])));
    }
    if (res.status === 405 && res.method && res.method !== 'POST') {
      // a normal GraphQL error body is shown below as usual; this only explains why the method was refused
      panel.appendChild(h('div', { class: 'callout callout-warn' }, icon('alert', 16), h('div', {},
        h('strong', { text: `Сервер відхилив метод ${res.method} (HTTP 405). ` }),
        res.allow ? ['Дозволені методи: ', h('code', { text: res.allow }), '. '] : '',
        'Мутації виконуються лише методом POST: перемкніть «HTTP-метод» у шапці.')));
    }
    if (res.error) {
      panel.appendChild(h('div', { class: `err-card transport kind-${res.error.kind}` },
        h('div', { class: 'err-head' }, h('span', { class: 'code-badge bad', text: ({ network: 'МЕРЕЖА', method: `МЕТОД ${res.method || ''}`.trim(), http: `HTTP ${res.status || ''}`.trim(), parse: 'НЕ JSON', timeout: 'ТАЙМАУТ', aborted: 'СКАСОВАНО' })[res.error.kind] || 'ПОМИЛКА' }), h('strong', { text: res.error.message })),
        h('p', { class: 'err-hint', text: TRANSPORT_HINTS[res.error.kind] || '' }),
        res.error.detail ? h('pre', { class: 'err-detail', text: res.error.detail }) : null));
    }
    if (!errors.length && !res.error) {
      if (!ctx.expectError) panel.appendChild(h('div', { class: 'empty-state' }, icon('check', 28), h('p', { text: 'Помилок немає.' })));
      return;
    }
    errors.forEach((err, i) => {
      const e = err && typeof err === 'object' ? err : { message: String(err) };
      const ext = e.extensions && typeof e.extensions === 'object' ? e.extensions : {};
      const code = ext.code || 'GRAPHQL_ERROR';
      const expected = ctx.expectError && (anyError || code === ctx.expectError);
      const restExt = Object.fromEntries(Object.entries(ext).filter(([k]) => k !== 'code' && k !== 'stackTrace'));
      const card = h('div', { class: `err-card${expected ? ' expected' : ''}` });
      card.appendChild(h('div', { class: 'err-head' }, h('span', { class: `code-badge ${expected ? 'ok' : 'bad'}`, text: code }), h('strong', { class: 'err-msg', text: e.message || '(без повідомлення)' })));
      if (CODE_HINTS[code]) card.appendChild(h('p', { class: 'err-hint', text: CODE_HINTS[code] }));
      const meta = h('div', { class: 'err-meta' });
      if (Array.isArray(e.path) && e.path.length) meta.appendChild(h('span', {}, h('span', { class: 'dim', text: 'шлях: ' }), h('code', { text: e.path.join(' › ') })));
      if (Array.isArray(e.locations) && e.locations.length) meta.appendChild(h('span', {}, h('span', { class: 'dim', text: 'позиція: ' }), h('code', { text: e.locations.map((l) => `${l.line}:${l.column}`).join(', ') })));
      if (meta.children.length) card.appendChild(meta);
      if (Object.keys(restExt).length) card.appendChild(h('details', { class: 'err-ext', open: Object.keys(restExt).length <= 4 }, h('summary', { text: 'extensions' }), genericTree(restExt)));
      if (ext.stackTrace) card.appendChild(h('details', { class: 'err-ext' }, h('summary', { text: 'stack trace' }), h('pre', { class: 'err-detail', text: String(ext.stackTrace) })));
      panel.appendChild(card);
    });
  }
}
